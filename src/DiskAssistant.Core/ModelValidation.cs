using System.Text;
using System.Text.Json;

namespace DiskAssistant.Core;

internal static class ModelValidation
{
    public static bool Validate(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            return Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase) ? Gguf(reader) : Safetensors(reader);
        }
        catch (Exception e) when (e is IOException or JsonException or OverflowException or ArgumentException or InvalidOperationException) { return false; }
    }
    private static bool Safetensors(BinaryReader reader)
    {
        var length = reader.ReadUInt64();
        if (length < 2 || length > 16 * 1024 * 1024 || length > (ulong)(reader.BaseStream.Length - 8)) return false;
        var bytes = reader.ReadBytes((int)length);
        if (bytes[0] != (byte)'{') return false;
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>();
        var ranges = new List<(long Start, long End)>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!names.Add(property.Name)) return false;
            var value = property.Value;
            if (value.ValueKind != JsonValueKind.Object) return false;
            if (property.Name == "__metadata__")
            {
                if (value.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String)) return false;
                continue;
            }
            if (!value.TryGetProperty("dtype", out var dtype) || !value.TryGetProperty("shape", out var shape) || !value.TryGetProperty("data_offsets", out var offsets) || dtype.ValueKind != JsonValueKind.String || shape.ValueKind != JsonValueKind.Array || offsets.ValueKind != JsonValueKind.Array || offsets.GetArrayLength() != 2) return false;
            var size = dtype.GetString() switch { "BOOL" or "U8" or "I8" or "F8_E4M3" or "F8_E5M2" => 1, "U16" or "I16" or "F16" or "BF16" => 2, "U32" or "I32" or "F32" => 4, "U64" or "I64" or "F64" => 8, _ => 0 };
            if (size == 0 || shape.GetArrayLength() > 32) return false;
            long elements = 1;
            foreach (var dimension in shape.EnumerateArray())
            {
                if (!dimension.TryGetInt64(out var count) || count < 0) return false;
                elements = checked(elements * count);
            }
            if (!offsets[0].TryGetInt64(out var start) || !offsets[1].TryGetInt64(out var end) || start < 0 || end < start || end - start != checked(elements * size)) return false;
            ranges.Add((start, end));
        }
        if (ranges.Count == 0) return false;
        long previous = 0;
        foreach (var range in ranges.OrderBy(r => r.Start).ThenBy(r => r.End)) { if (range.Start != previous) return false; previous = range.End; }
        return previous == reader.BaseStream.Length - 8 - (long)length;
    }
    private static string ReadString(BinaryReader reader)
    {
        if (reader.BaseStream.Position > 32 * 1024 * 1024) throw new InvalidDataException();
        var length = reader.ReadUInt64();
        if (length > 1024 * 1024 || length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position)) throw new InvalidDataException();
        return new UTF8Encoding(false, true).GetString(reader.ReadBytes((int)length));
    }
    private static void SkipValue(BinaryReader reader, uint type, bool array = false)
    {
        if (reader.BaseStream.Position > 32 * 1024 * 1024) throw new InvalidDataException();
        var length = type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };
        if (length > 0) { if (reader.ReadBytes(length).Length != length) throw new EndOfStreamException(); return; }
        if (type == 8) { ReadString(reader); return; }
        if (type != 9 || array) throw new InvalidDataException();
        var itemType = reader.ReadUInt32(); var count = reader.ReadUInt64();
        if (count > 1_000_000) throw new InvalidDataException();
        for (ulong index = 0; index < count; index++) SkipValue(reader, itemType, true);
    }
    private static bool Gguf(BinaryReader reader)
    {
        if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() is not (2 or 3)) return false;
        var tensors = reader.ReadUInt64(); var metadata = reader.ReadUInt64();
        if (tensors == 0 || tensors > 100000 || metadata > 100000) return false;
        uint alignment = 32; bool architecture = false;
        var keys = new HashSet<string>();
        for (ulong index = 0; index < metadata; index++)
        {
            var key = ReadString(reader); if (!keys.Add(key)) return false;
            var type = reader.ReadUInt32();
            if (key == "general.architecture") { if (type != 8 || ReadString(reader).Length == 0) return false; architecture = true; }
            else if (key == "general.alignment") { if (type != 4) return false; alignment = reader.ReadUInt32(); }
            else SkipValue(reader, type);
            if (reader.BaseStream.Position > 32 * 1024 * 1024) return false;
        }
        if (!architecture || alignment == 0 || alignment > 4096 || (alignment & (alignment - 1)) != 0) return false;
        var names = new HashSet<string>(); var ranges = new List<(long Start, long End)>();
        for (ulong index = 0; index < tensors; index++)
        {
            if (!names.Add(ReadString(reader))) return false;
            var dimensions = reader.ReadUInt32(); if (dimensions is < 1 or > 4) return false;
            long elements = 1;
            for (var dim = 0; dim < dimensions; dim++) { var count = reader.ReadUInt64(); if (count == 0 || count > long.MaxValue) return false; elements = checked(elements * (long)count); }
            var type = reader.ReadUInt32();
            var (block, size) = type switch { 0 => (1, 4), 1 => (1, 2), 2 => (32, 18), 3 => (32, 20), 6 => (32, 22), 7 => (32, 24), 8 => (32, 34), 10 => (256, 84), 11 => (256, 110), 12 => (256, 144), 13 => (256, 176), 14 => (256, 210), _ => (0, 0) };
            var offset = reader.ReadUInt64();
            if (block == 0 || elements % block != 0 || offset > long.MaxValue || offset % alignment != 0) return false;
            ranges.Add(((long)offset, checked((long)offset + elements / block * size)));
        }
        var startData = checked((reader.BaseStream.Position + alignment - 1) / alignment * alignment);
        long endData = 0;
        foreach (var range in ranges.OrderBy(r => r.Start)) { if (range.Start < endData || range.Start != (endData + alignment - 1) / alignment * alignment) return false; endData = range.End; }
        var remaining = reader.BaseStream.Length - startData;
        return endData > 0 && endData <= remaining && remaining - endData < alignment;
    }
}
