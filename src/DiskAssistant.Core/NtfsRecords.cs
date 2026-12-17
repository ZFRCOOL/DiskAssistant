using System.Buffers.Binary;
using System.Text;

namespace DiskAssistant.Core;

public record NtfsRecord(ulong Id, ulong ParentId, string Name, FileAttributes Attributes, long Bytes, long? AllocatedBytes);
public record NtfsSnapshot(string VolumeRoot, string VolumeIdentity, ulong JournalId, long NextUsn, IReadOnlyList<NtfsRecord> Records);
internal record NtfsRun(long Vcn, long Lcn, long Clusters);
internal record NtfsParsed(IReadOnlyList<NtfsRecord> Rows, IReadOnlyList<NtfsRun> DataRuns, long DataLength, ulong BaseReference, long? Usn = null);

internal static class NtfsParser
{
    private record Attribute(uint Type, ushort Id, string Name, bool Nonresident, ushort Flags, byte[] Value);

    internal static NtfsParsed Parse(byte[] bytes, ulong index, int sectorSize, bool cooked, Func<ulong, byte[]>? resolve = null, Func<IReadOnlyList<NtfsRun>, long, byte[]>? readAttribute = null)
    {
        var record = Prepare(bytes, sectorSize, cooked);
        if (record.Length == 0 || (U16(record, 22) & 1) == 0) return new([], [], 0, 0);
        ulong baseReference = U64(record, 32);
        if (baseReference != 0) return new([], [], 0, baseReference);
        ulong id = (index & 0x0000ffffffffffffUL) | (ulong)U16(record, 16) << 48;
        var attributes = Attributes(record);
        var list = attributes.Where(a => a.Type == 0x20).ToArray();
        if (list.Length > 0)
        {
            if (resolve == null || list.Length != 1)
                throw new InvalidDataException("NTFS attribute list requires a complete supported extension lookup.");
            var loaded = new Dictionary<ulong, List<Attribute>> { [id] = attributes };
            var entries = list[0].Value;
            if (list[0].Nonresident)
            {
                if (readAttribute == null || list[0].Flags != 0 || I64(entries, 16) != 0)
                    throw new InvalidDataException("NTFS nonresident attribute list cannot be read completely.");
                int mappingOffset = U16(entries, 32);
                if (mappingOffset < 64 || mappingOffset >= entries.Length) throw new InvalidDataException("Invalid attribute list mapping pairs.");
                entries = readAttribute(DecodeRuns(entries.AsSpan(mappingOffset), 0), I64(entries, 48));
            }
            for (int at = 0; at < entries.Length;)
            {
                Require(entries, at, 26);
                int length = U16(entries, at + 4);
                Require(entries, at, length);
                if (length < 26) throw new InvalidDataException("Invalid NTFS attribute list length.");
                int nameLength = entries[at + 6] * 2;
                int nameOffset = entries[at + 7];
                if (nameLength > 0 && (nameOffset < 26 || nameOffset + nameLength > length)) throw new InvalidDataException("Invalid NTFS attribute list name.");
                string name = nameLength == 0 ? "" : Encoding.Unicode.GetString(entries, at + nameOffset, nameLength);
                ulong reference = U64(entries, at + 16);
                if (!loaded.TryGetValue(reference, out var extension))
                {
                    var extensionRecord = Prepare(resolve(reference), sectorSize, cooked);
                    if (extensionRecord.Length == 0 || U64(extensionRecord, 32) != id || U16(extensionRecord, 16) != (ushort)(reference >> 48) || (U16(extensionRecord, 22) & 1) == 0)
                        throw new InvalidDataException("NTFS extension identity changed during scan.");
                    extension = Attributes(extensionRecord);
                    loaded.Add(reference, extension);
                    attributes.AddRange(extension);
                }
                long lowestVcn = I64(entries, at + 8);
                if (!extension.Any(a => a.Type == U32(entries, at) && a.Id == U16(entries, at + 24) && a.Name == name && (!a.Nonresident || I64(a.Value, 16) == lowestVcn)))
                    throw new InvalidDataException("NTFS attribute list references a missing extent.");
                at += length;
            }
        }
        bool directory = (U16(record, 22) & 2) != 0;
        FileAttributes flags = directory ? FileAttributes.Directory : 0;
        var standard = attributes.FirstOrDefault(a => a.Type == 0x10);
        if (standard != null) { Require(standard.Value, 0, 36); flags |= (FileAttributes)U32(standard.Value, 32); }
        var links = new HashSet<(ulong Parent, string Name)>();
        foreach (var attribute in attributes.Where(a => a.Type == 0x30))
        {
            if (attribute.Nonresident) throw new InvalidDataException("Nonresident NTFS filename.");
            var value = attribute.Value; Require(value, 0, 66);
            Require(value, 66, value[64] * 2);
            if (value[65] > 3) throw new InvalidDataException("Unknown NTFS filename namespace.");
            if (value[65] == 2) continue;
            string name = Encoding.Unicode.GetString(value, 66, value[64] * 2);
            if (name.Length == 0 || name.IndexOfAny(['\\', '/', '\0']) >= 0) throw new InvalidDataException("Invalid NTFS filename.");
            links.Add((U64(value, 0), name));
            flags |= (FileAttributes)U32(value, 56) & (FileAttributes.ReparsePoint | FileAttributes.Compressed | FileAttributes.SparseFile);
        }
        var data = attributes.Where(a => a.Type == 0x80).ToArray();
        var main = data.Where(a => a.Name.Length == 0 && (!a.Nonresident || I64(a.Value, 16) == 0)).ToArray();
        bool systemMetadata = (flags & FileAttributes.System) != 0 && links.Any(link => link.Name.StartsWith('$'));
        bool metadataWithoutData = main.Length == 0 && (index < 16 || systemMetadata);
        if (!directory && links.Count > 0 && main.Length != 1 && !metadataWithoutData)
            throw new InvalidDataException($"NTFS unnamed DATA length is unavailable or ambiguous in record {index} ({links.First().Name}), flags {flags}, attributes {string.Join(',', attributes.Select(a => a.Type.ToString("X")))}.");
        long logical = 0;
        long? allocated = 0;
        var runs = new List<NtfsRun>();
        long dataLength = 0;
        foreach (var attribute in data)
        {
            if (!attribute.Nonresident)
            {
                if (attribute.Name.Length == 0) logical = attribute.Value.Length;
                continue;
            }
            var value = attribute.Value;
            long lowestVcn = I64(value, 16);
            if (attribute.Name.Length == 0)
            {
                int offset = U16(value, 32);
                if (offset < 64 || offset >= value.Length) throw new InvalidDataException("NTFS mapping-pair offset is invalid.");
                runs.AddRange(DecodeRuns(value.AsSpan(offset), lowestVcn));
            }
            if (lowestVcn != 0) continue;
            long size = I64(value, 48);
            long allocation = I64(value, 40);
            if (size < 0 || allocation < 0) throw new InvalidDataException("Negative NTFS stream size.");
            if (attribute.Name.Length == 0) { logical = size; dataLength = size; }
            if ((attribute.Flags & 1) != 0) allocated = null;
            else if ((attribute.Flags & 0x8000) != 0)
            {
                if (U16(value, 32) < 72) allocated = null;
                else { allocation = I64(value, 64); if (allocation < 0) throw new InvalidDataException("Negative NTFS sparse allocation."); }
            }
            if (allocated.HasValue) allocated = checked(allocated.Value + allocation);
        }
        if ((flags & FileAttributes.ReparsePoint) != 0) allocated = null;
        if (directory) logical = 0;
        long? usn = standard != null && standard.Value.Length >= 72 ? I64(standard.Value, 64) : null;
        return new(links.Select(link => new NtfsRecord(id, link.Parent, link.Name, flags, logical, allocated)).ToArray(), runs.OrderBy(r => r.Vcn).ToArray(), dataLength, 0, usn);
    }

    private static byte[] Prepare(byte[] source, int sectorSize, bool cooked)
    {
        if (source.All(b => b == 0)) return [];
        var bytes = (byte[])source.Clone();
        Require(bytes, 0, 48);
        if (!bytes.AsSpan(0, 4).SequenceEqual("FILE"u8)) throw new InvalidDataException("Invalid NTFS FILE signature.");
        int used = checked((int)U32(bytes, 24));
        if (used < 48 || used > bytes.Length) throw new InvalidDataException("Invalid NTFS record used length.");
        if (!cooked)
        {
            int offset = U16(bytes, 4), count = U16(bytes, 6);
            if (sectorSize < 256 || bytes.Length % sectorSize != 0 || count != bytes.Length / sectorSize + 1 || offset < 42)
                throw new InvalidDataException("Invalid NTFS update sequence bounds.");
            Require(bytes, offset, count * 2);
            ushort sequence = U16(bytes, offset);
            for (int sector = 1; sector < count; sector++)
            {
                int tail = sector * sectorSize - 2;
                if (U16(bytes, tail) != sequence) throw new InvalidDataException("Torn NTFS file record, retry with a fresh scan.");
                bytes.AsSpan(offset + sector * 2, 2).CopyTo(bytes.AsSpan(tail, 2));
            }
        }
        return bytes;
    }

    private static List<Attribute> Attributes(byte[] bytes)
    {
        var result = new List<Attribute>();
        int used = checked((int)U32(bytes, 24));
        int at = U16(bytes, 20);
        if (at < 42 || at >= used) throw new InvalidDataException("Invalid NTFS first attribute offset.");
        while (true)
        {
            Require(bytes.AsSpan(0, used), at, 4);
            uint type = U32(bytes, at);
            if (type == uint.MaxValue) break;
            Require(bytes.AsSpan(0, used), at, 24);
            uint rawLength = U32(bytes, at + 4);
            if (rawLength > int.MaxValue) throw new InvalidDataException("NTFS attribute length exceeds supported bounds.");
            int length = (int)rawLength;
            if (length < 24 || (length & 7) != 0) throw new InvalidDataException("Invalid NTFS attribute length.");
            Require(bytes.AsSpan(0, used), at, length);
            bool nonresident = bytes[at + 8] == 1;
            if (bytes[at + 8] > 1 || (nonresident && length < 64)) throw new InvalidDataException("Invalid NTFS residency header.");
            int nameLength = bytes[at + 9] * 2, nameOffset = U16(bytes, at + 10);
            if (nameLength > 0 && (nameOffset < 24 || nameOffset + nameLength > length)) throw new InvalidDataException("Invalid NTFS stream name bounds.");
            string name = nameLength == 0 ? "" : Encoding.Unicode.GetString(bytes, at + nameOffset, nameLength);
            byte[] value;
            if (nonresident) value = bytes.AsSpan(at, length).ToArray();
            else
            {
                int valueLength = checked((int)U32(bytes, at + 16));
                int valueOffset = U16(bytes, at + 20);
                if (valueOffset < 24 || valueOffset > length - valueLength) throw new InvalidDataException("Invalid NTFS resident value bounds.");
                value = bytes.AsSpan(at + valueOffset, valueLength).ToArray();
            }
            result.Add(new(type, U16(bytes, at + 14), name, nonresident, U16(bytes, at + 12), value));
            at += length;
        }
        return result;
    }

    internal static List<NtfsRun> DecodeRuns(ReadOnlySpan<byte> bytes, long firstVcn)
    {
        var runs = new List<NtfsRun>();
        long vcn = firstVcn, lcn = 0;
        for (int at = 0; at < bytes.Length;)
        {
            byte header = bytes[at++];
            if (header == 0) return runs;
            int countBytes = header & 15, offsetBytes = header >> 4;
            if (countBytes is < 1 or > 8 || offsetBytes > 8) throw new InvalidDataException("Invalid NTFS mapping-pair header.");
            Require(bytes, at, countBytes + offsetBytes);
            ulong count = 0;
            for (int i = 0; i < countBytes; i++) count |= (ulong)bytes[at++] << (i * 8);
            if (count == 0 || count > long.MaxValue) throw new InvalidDataException("Invalid NTFS cluster count.");
            long delta = 0;
            if (offsetBytes > 0)
            {
                ulong raw = 0;
                for (int i = 0; i < offsetBytes; i++) raw |= (ulong)bytes[at++] << (i * 8);
                if (offsetBytes < 8 && (raw & (1UL << (offsetBytes * 8 - 1))) != 0) raw |= ulong.MaxValue << (offsetBytes * 8);
                delta = unchecked((long)raw);
                lcn = checked(lcn + delta);
                if (lcn < 0) throw new InvalidDataException("Negative NTFS physical cluster.");
            }
            runs.Add(new(vcn, offsetBytes == 0 ? -1 : lcn, (long)count));
            vcn = checked(vcn + (long)count);
        }
        throw new InvalidDataException("Unterminated NTFS mapping pairs.");
    }

    internal static void Require(ReadOnlySpan<byte> bytes, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > bytes.Length - length) throw new InvalidDataException("NTFS field exceeds its containing buffer.");
    }
    internal static ushort U16(ReadOnlySpan<byte> b, int at) { Require(b, at, 2); return BinaryPrimitives.ReadUInt16LittleEndian(b[at..]); }
    internal static uint U32(ReadOnlySpan<byte> b, int at) { Require(b, at, 4); return BinaryPrimitives.ReadUInt32LittleEndian(b[at..]); }
    internal static ulong U64(ReadOnlySpan<byte> b, int at) { Require(b, at, 8); return BinaryPrimitives.ReadUInt64LittleEndian(b[at..]); }
    internal static long I64(ReadOnlySpan<byte> b, int at) => unchecked((long)U64(b, at));
}


