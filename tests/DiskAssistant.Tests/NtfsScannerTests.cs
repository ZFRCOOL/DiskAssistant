using System.Buffers.Binary;
using DiskAssistant.Core;

internal static class NtfsScannerTests
{
    public static void Run(Action<bool, string> check)
    {
        var bytes = Record();
        var parsed = NtfsParser.Parse(bytes, 42, 512, false);
        check(parsed.Rows.Count == 2 && parsed.Rows.All(r => r.Id == (7UL << 48 | 42)), "NTFS preserves sequence and both Win32 hard links");
        check(parsed.Rows.All(r => r.Bytes == 123 && r.AllocatedBytes == 4096), "NTFS uses DATA lengths rather than stale filename sizes");
        check(parsed.Rows.Select(r => r.Name).SequenceEqual(new[] { "first.bin", "second.bin" }), "NTFS excludes DOS-only filename aliases");
        var torn = Record(); torn[510] = 0;
        Refused(() => NtfsParser.Parse(torn, 42, 512, false), "NTFS rejects torn update sequence", check);
        var bad = Record(); BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(60), uint.MaxValue);
        Refused(() => NtfsParser.Parse(bad, 42, 512, false), "NTFS rejects out-of-bounds attribute length", check);
        var missing = Record(data: false);
        Refused(() => NtfsParser.Parse(missing, 42, 512, false), "NTFS rejects unknown logical file size", check);
        check(NtfsParser.Parse(missing, 3, 512, false).Rows.All(r => r.Bytes == 0), "NTFS reserved volume metadata with no DATA has zero logical data");
        var compressed = Record(compressed: true);
        check(NtfsParser.Parse(compressed, 42, 512, false).Rows.All(r => r.AllocatedBytes == null), "NTFS compressed allocation remains explicitly unknown");
        var resident = Record(resident: true);
        check(NtfsParser.Parse(resident, 42, 512, false).Rows.All(r => r.Bytes == 3 && r.AllocatedBytes == 0), "NTFS resident data consumes no additional data clusters");
        var withList = Record(attributeList: true);
        Refused(() => NtfsParser.Parse(withList, 42, 512, false), "NTFS unresolved attribute lists trigger fallback", check);
        var nonresidentList = Record(attributeList: true, listNonresident: true);
        var listValue = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(listValue, 0x80);
        BinaryPrimitives.WriteUInt16LittleEndian(listValue.AsSpan(4), 32);
        BinaryPrimitives.WriteUInt64LittleEndian(listValue.AsSpan(16), 7UL << 48 | 42);
        check(NtfsParser.Parse(nonresidentList, 42, 512, false, _ => throw new Exception("Unexpected extension"), (_, _) => listValue).Rows.Count == 2,
            "NTFS nonresident attribute lists are read and validated before sizes are accepted");
        var cooked = Record(); cooked[510] = 0xff;
        check(NtfsParser.Parse(cooked, 42, 512, true).Rows.Count == 2, "NTFS native cooked records bypass already-applied sector fixups");
        var withUsn = Record();
        BinaryPrimitives.WriteUInt32LittleEndian(withUsn.AsSpan(56), 0x10);
        BinaryPrimitives.WriteInt64LittleEndian(withUsn.AsSpan(56 + 24 + 64), 987);
        check(NtfsParser.Parse(withUsn, 42, 512, false).Usn == 987, "NTFS standard-information USN is retained for raw-cache reconciliation");
        var extension = Record(data: false);
        BinaryPrimitives.WriteUInt64LittleEndian(extension.AsSpan(32), 7UL << 48 | 42);
        System.Text.Encoding.Unicode.GetBytes("third.bin").CopyTo(extension, 56 + 24 + 66);
        var residentList = Record(attributeList: true);
        int listAt = 472;
        BinaryPrimitives.WriteUInt32LittleEndian(residentList.AsSpan(listAt + 4), 56);
        BinaryPrimitives.WriteUInt32LittleEndian(residentList.AsSpan(listAt + 16), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(listValue, 0x30);
        BinaryPrimitives.WriteUInt64LittleEndian(listValue.AsSpan(16), 7UL << 48 | 99);
        listValue.CopyTo(residentList, listAt + 24);
        BinaryPrimitives.WriteUInt32LittleEndian(residentList.AsSpan(listAt + 56), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(residentList.AsSpan(24), (uint)(listAt + 60));
        // The enlarged fixture crosses the first sector trailer, so apply its USA before parsing as a cooked buffer.
        var linked = NtfsParser.Parse(residentList, 42, 512, true, _ => extension);
        check(linked.Rows.Any(r => r.Name == "third.bin") && linked.Rows.Count == 3, "NTFS resident attribute lists resolve additional hardlink records");
        var directoryData = Record();
        BinaryPrimitives.WriteUInt16LittleEndian(directoryData.AsSpan(22), 3);
        var directory = NtfsParser.Parse(directoryData, 42, 512, false);
        check(directory.Rows.All(r => r.Bytes == 0 && r.AllocatedBytes == 4096), "NTFS directory data-stream allocation survives folder aggregation");
        var run = NtfsParser.DecodeRuns(new byte[] { 0x11, 3, 10, 0x11, 2, 0xfe, 0 }, 0);
        check(run.Count == 2 && run[0].Lcn == 10 && run[1].Lcn == 8 && run[1].Vcn == 3, "NTFS runlists preserve signed relative cluster offsets");
        Refused(() => NtfsParser.DecodeRuns(new byte[] { 0x81, 1 }, 0), "NTFS truncated runlists rejected", check);
        var journal = new byte[72];
        BinaryPrimitives.WriteInt64LittleEndian(journal, 200);
        BinaryPrimitives.WriteUInt32LittleEndian(journal.AsSpan(8), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(journal.AsSpan(12), 2);
        BinaryPrimitives.WriteUInt64LittleEndian(journal.AsSpan(16), 7UL << 48 | 42);
        BinaryPrimitives.WriteInt64LittleEndian(journal.AsSpan(32), 150);
        BinaryPrimitives.WriteUInt16LittleEndian(journal.AsSpan(66), 60);
        var changed = new HashSet<ulong>();
        check(NtfsScanner.CollectChanges(journal, 100, 180, changed) == 200 && changed.SetEquals([42UL]), "USN replay captures changed identity through bounded endpoint");
        var current = NtfsScanner.CurrentIdentities(journal, 40, 50);
        check(current.Count == 1 && current[0].Id == (7UL << 48 | 42) && current[0].Usn == 150, "Current MFT enumeration preserves full identity and cached metadata USN");
        Refused(() => NtfsScanner.CurrentIdentities(journal, 40, 42), "Current MFT enumeration rejects out-of-range identities", check);
        changed.Clear();
        NtfsScanner.CollectChanges(journal, 100, 140, changed);
        check(changed.Count == 0, "USN replay leaves later records for the next checkpoint");
        BinaryPrimitives.WriteUInt16LittleEndian(journal.AsSpan(12), 3);
        Refused(() => NtfsScanner.CollectChanges(journal, 100, 180, changed), "USN unsupported record versions force rebuild", check);
        BinaryPrimitives.WriteUInt16LittleEndian(journal.AsSpan(12), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(journal.AsSpan(64), 100);
        Refused(() => NtfsScanner.CollectChanges(journal, 100, 180, changed), "USN malformed filename bounds force rebuild", check);
        bool canceled = false;
        try { NtfsScanner.TryScan("C:\\", new CancellationToken(true), null, out _, out _); }
        catch (OperationCanceledException) { canceled = true; }
        check(canceled, "NTFS cancellation is propagated before native access");
        check(!NtfsScanner.TryRefresh(new("C:\\", "fixture", 0, 0, []), CancellationToken.None, null, out var unavailable, out var why) && unavailable == null && why.Length > 0,
            "NTFS journal-free checkpoints explicitly require a full rebuild");
    }

    private static void Refused(Action action, string name, Action<bool, string> check)
    {
        bool refused = false;
        try { action(); } catch (InvalidDataException) { refused = true; }
        check(refused, name);
    }

    private static byte[] Record(bool data = true, bool compressed = false, bool resident = false, bool attributeList = false, bool listNonresident = false)
    {
        var bytes = new byte[1024];
        void U16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        "FILE"u8.CopyTo(bytes); U16(4, 48); U16(6, 3); U16(16, 7); U16(20, 56); U16(22, 1); U32(28, 1024);
        U16(48, 0xaaaa); U16(50, 0); U16(52, 0); U16(510, 0xaaaa); U16(1022, 0xaaaa);
        int at = 56;
        foreach (var (name, ns) in new[] { ("first.bin", 1), ("FIRST~1.BIN", 2), ("second.bin", 1) })
        {
            int length = (24 + 66 + name.Length * 2 + 7) & ~7;
            U32(at, 0x30); U32(at + 4, (uint)length); U32(at + 16, (uint)(66 + name.Length * 2)); U16(at + 20, 24);
            U64(at + 24, 5UL | 2UL << 48); U64(at + 24 + 48, 999); bytes[at + 24 + 64] = (byte)name.Length; bytes[at + 24 + 65] = (byte)ns;
            System.Text.Encoding.Unicode.GetBytes(name).CopyTo(bytes, at + 24 + 66); at += length;
        }
        if (data)
        {
            U32(at, 0x80); U32(at + 4, 80);
            if (resident) { U32(at + 16, 3); U16(at + 20, 24); }
            else { bytes[at + 8] = 1; U16(at + 12, compressed ? (ushort)1 : (ushort)0); U64(at + 40, 4096); U64(at + 48, 123); U16(at + 32, 64); bytes[at + 64] = 0; }
            at += 80;
        }
        if (attributeList)
        {
            U32(at, 0x20); U32(at + 4, listNonresident ? 80U : 24U);
            if (listNonresident)
            {
                bytes[at + 8] = 1; U64(at + 48, 32); U16(at + 32, 64);
                bytes[at + 64] = 0x11; bytes[at + 65] = 1; bytes[at + 66] = 8;
            }
            else U16(at + 20, 24);
            at += listNonresident ? 80 : 24;
        }
        U32(at, uint.MaxValue); U32(24, (uint)(at + 4));
        return bytes;
    }
}
