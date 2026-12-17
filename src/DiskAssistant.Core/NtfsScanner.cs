using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static DiskAssistant.Core.NtfsParser;

namespace DiskAssistant.Core;

/// <summary>Read-only bulk MFT scanner. Unsupported metadata invalidates the whole native result.</summary>
public static class NtfsScanner
{
    private const uint EnumUsn = 0x900b3;
    private const uint GetVolumeData = 0x90064, GetFileRecord = 0x90068, QueryJournal = 0x900f4, ReadJournal = 0x900bb;
    private const ulong IndexMask = 0x0000ffffffffffffUL;
    private record Journal(ulong Id, long First, long Next, long Lowest);

    private sealed class VolumeReader(SafeFileHandle handle) : IDisposable
    {
        private SafeFileHandle? physical;
        private long partitionOffset;
        private long partitionLength;
        public static implicit operator SafeFileHandle(VolumeReader reader) => reader.physical ?? reader.ControlHandle;
        public SafeFileHandle ControlHandle => handle;

        public long MapOffset(long offset, int length)
        {
            if (physical == null) return offset;
            if (offset < 0 || offset > partitionLength - length) throw new InvalidDataException("NTFS physical read exceeds its partition.");
            return checked(partitionOffset + offset);
        }

        public void UsePhysicalDisk()
        {
            if (physical != null) throw new InvalidDataException("Physical storage driver also rejected the NTFS read.");
            byte[] extents = Control(this, 0x560000, [], 1024);
            Require(extents, 0, 32);
            if (U32(extents, 0) != 1) throw new InvalidDataException("Raw-read fallback requires a single physical disk extent.");
            uint disk = U32(extents, 8);
            partitionOffset = I64(extents, 16);
            partitionLength = I64(extents, 24);
            if (partitionOffset < 0 || partitionLength <= 0) throw new InvalidDataException("Invalid physical partition bounds.");
            var opened = CreateFileW(@"\\.\PhysicalDrive" + disk, 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (opened.IsInvalid) { int error = Marshal.GetLastWin32Error(); opened.Dispose(); throw new Win32Exception(error); }
            physical = opened;
        }

        public void Dispose() { physical?.Dispose(); handle.Dispose(); }
    }

    public static bool TryScan(string volumeRoot, CancellationToken token, IProgress<ScanProgress>? progress, out NtfsSnapshot? snapshot, out string reason)
    {
        token.ThrowIfCancellationRequested();
        snapshot = null;
        try
        {
            using var volume = Open(volumeRoot);
            byte[] geometry = Control(volume, GetVolumeData, [], 128);
            var (sector, cluster, recordSize, identity) = Geometry(geometry);
            var before = JournalState(volume);
            if (before == null) return TryCookedScan(volumeRoot, token, progress, out snapshot, out reason);
            var first = FileRecord(volume, 0, recordSize) ?? throw new InvalidDataException("NTFS MFT record zero is unavailable.");
            var mft = Parse(first, 0, sector, true, reference => ExactRecord(volume, reference, recordSize), (runs, length) => ReadAttribute(volume, runs, length, cluster));
            long valid = I64(geometry, 56);
            if (valid < recordSize || valid > mft.DataLength || valid % recordSize != 0) throw new InvalidDataException("NTFS MFT valid length is inconsistent.");
            ValidateMftRuns(mft.DataRuns, valid, cluster);
            var records = new Dictionary<ulong, IReadOnlyList<NtfsRecord>>();
            // Keep extension records only. Ordinary records are parsed directly from bounded read batches.
            var rawUsns = new Dictionary<ulong, (ulong Id, long? Usn)>();
            var basesWithLists = new List<(ulong Index, byte[] Bytes)>();
            var extensions = new Dictionary<ulong, byte[]>();
            byte[] batch = new byte[Math.Max(1024 * 1024, recordSize)];
            long files = 0, bytes = 0;
            for (long offset = 0; offset < valid;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(batch.Length - batch.Length % recordSize, valid - offset);
                ReadMft(volume, mft.DataRuns, cluster, offset, batch.AsSpan(0, count));
                for (int at = 0; at < count; at += recordSize)
                {
                    token.ThrowIfCancellationRequested();
                    ulong index = (ulong)((offset + at) / recordSize);
                    var raw = batch.AsSpan(at, recordSize).ToArray();
                    if (raw.AsSpan().IndexOfAnyExcept((byte)0) < 0) continue;
                    if (raw.Length < 48 || !raw.AsSpan(0, 4).SequenceEqual("FILE"u8)) throw new InvalidDataException("Unexpected MFT record signature.");
                    if ((U16(raw, 22) & 1) == 0) continue;
                    if (U64(raw, 32) != 0) { extensions[index] = raw; continue; }
                    try
                    {
                        var parsed = Parse(raw, index, sector, false);
                        records[index] = parsed.Rows;
                        if (parsed.Rows.Count > 0) rawUsns[index] = (parsed.Rows[0].Id, parsed.Usn);
                        files += parsed.Rows.Count(r => (r.Attributes & FileAttributes.Directory) == 0);
                        bytes = checked(bytes + parsed.Rows.Sum(r => r.Bytes));
                    }
                    catch (InvalidDataException ex) when (ex.Message.StartsWith("NTFS attribute list requires", StringComparison.Ordinal))
                    {
                        basesWithLists.Add((index, raw));
                    }
                }
                offset += count;
                progress?.Report(new(files, bytes, volumeRoot + " $MFT"));
            }
            foreach (var item in basesWithLists)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var parsed = Parse(item.Bytes, item.Index, sector, false, reference =>
                        extensions.TryGetValue(reference & IndexMask, out var extension) ? extension : throw new InvalidDataException("NTFS attribute extension is missing from bulk scan."),
                        (runs, length) => ReadAttribute(volume, runs, length, cluster));
                    records[item.Index] = parsed.Rows;
                    if (parsed.Rows.Count > 0) rawUsns[item.Index] = (parsed.Rows[0].Id, parsed.Usn);
                }
                catch (InvalidDataException)
                {
                    // A cached, changed or deleted extension can differ from its raw disk image.
                    // Current enumeration will either reread this base record or discard it.
                    rawUsns.Remove(item.Index);
                }
            }
            ValidateCurrentMetadata(volume, records, rawUsns, sector, cluster, recordSize, token);
            long checkpoint = Reconcile(volume, before.Id, before.Next, records, sector, cluster, recordSize, token, progress, volumeRoot);
            CompleteParentGraph(volume, records, sector, cluster, recordSize, token);
            snapshot = new(NormalizeRoot(volumeRoot), identity, before.Id, checkpoint, records.Values.SelectMany(r => r).ToArray());
            reason = "";
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 50 && ex.Message.StartsWith("Raw MFT read", StringComparison.Ordinal))
        {
            return TryCookedScan(volumeRoot, token, progress, out snapshot, out reason);
        }
        catch (Exception ex) when (Recoverable(ex)) { reason = "NTFS 快速扫描不可用，使用普通扫描。" + ex.Message; return false; }
    }

    private static bool TryCookedScan(string volumeRoot, CancellationToken token, IProgress<ScanProgress>? progress, out NtfsSnapshot? snapshot, out string reason)
    {
        snapshot = null;
        try
        {
            using var volume = Open(volumeRoot);
            byte[] geometry = Control(volume, GetVolumeData, [], 128);
            var (sector, cluster, recordSize, identity) = Geometry(geometry);
            var before = JournalState(volume);
            long valid = I64(geometry, 56);
            if (valid < recordSize || valid % recordSize != 0) throw new InvalidDataException("NTFS MFT valid length is inconsistent.");
            ulong cursor = (ulong)(valid / recordSize - 1);
            var records = new Dictionary<ulong, IReadOnlyList<NtfsRecord>>();
            long files = 0, bytes = 0, visited = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var item = FileRecordAtOrBelow(volume, cursor, recordSize);
                if (item == null) break;
                ulong index = item.Value.Index;
                var parsed = Parse(item.Value.Bytes, index, sector, true, reference => ExactRecord(volume, reference, recordSize),
                    (runs, length) => ReadAttribute(volume, runs, length, cluster));
                if (parsed.BaseReference == 0)
                {
                    records[index] = parsed.Rows;
                    files += parsed.Rows.Count(r => (r.Attributes & FileAttributes.Directory) == 0);
                    bytes = checked(bytes + parsed.Rows.Sum(r => r.Bytes));
                }
                if (++visited % 2048 == 0) progress?.Report(new(files, bytes, volumeRoot + " $MFT metadata"));
                if (index == 0) break;
                cursor = index - 1;
            }
            long checkpoint = before == null ? 0 : Reconcile(volume, before.Id, before.Next, records, sector, cluster, recordSize, token, progress, volumeRoot);
            if (before == null && JournalState(volume) != null) throw new InvalidDataException("USN journal appeared during the metadata scan.");
            CompleteParentGraph(volume, records, sector, cluster, recordSize, token);
            snapshot = new(NormalizeRoot(volumeRoot), identity, before?.Id ?? 0, checkpoint, records.Values.SelectMany(r => r).ToArray());
            reason = "";
            return true;
        }
        catch (Exception ex) when (Recoverable(ex)) { reason = "NTFS 元数据扫描不可用，使用普通扫描。" + ex.Message; return false; }
    }

    public static bool TryRefresh(NtfsSnapshot previous, CancellationToken token, IProgress<ScanProgress>? progress, out NtfsSnapshot? snapshot, out string reason)
    {
        token.ThrowIfCancellationRequested();
        snapshot = null;
        try
        {
            if (previous.JournalId == 0) throw new InvalidDataException("上次扫描没有有效的 USN 日志检查点。");
            using var volume = Open(previous.VolumeRoot);
            var (sector, cluster, recordSize, identity) = Geometry(Control(volume, GetVolumeData, [], 128));
            if (identity != previous.VolumeIdentity) throw new InvalidDataException("卷标识已变化，需要重新扫描。");
            var records = previous.Records.GroupBy(r => r.Id & IndexMask).ToDictionary(g => g.Key, g => (IReadOnlyList<NtfsRecord>)g.ToArray());
            long checkpoint = Reconcile(volume, previous.JournalId, previous.NextUsn, records, sector, cluster, recordSize, token, progress, previous.VolumeRoot);
            CompleteParentGraph(volume, records, sector, cluster, recordSize, token);
            snapshot = previous with { NextUsn = checkpoint, Records = records.Values.SelectMany(r => r).ToArray() };
            reason = "";
            return true;
        }
        catch (Exception ex) when (Recoverable(ex)) { reason = "NTFS 增量检查点无效，需要重新扫描。" + ex.Message; return false; }
    }

    private static long Reconcile(VolumeReader volume, ulong journalId, long start, Dictionary<ulong, IReadOnlyList<NtfsRecord>> records, int sector, int cluster, int recordSize, CancellationToken token, IProgress<ScanProgress>? progress, string root)
    {
        var endpoint = JournalState(volume) ?? throw new InvalidDataException("USN journal is disabled.");
        Continuity(endpoint, journalId, start);
        long cursor = start;
        var changed = new HashSet<ulong>();
        long journalBytes = 0;
        // NextUsn is captured once so a busy volume cannot extend the work indefinitely.
        while (cursor < endpoint.Next)
        {
            token.ThrowIfCancellationRequested();
            var input = new byte[40];
            BinaryPrimitives.WriteInt64LittleEndian(input, cursor);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), uint.MaxValue);
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), journalId);
            byte[] output = Control(volume, ReadJournal, input, 1024 * 1024);
            cursor = CollectChanges(output, cursor, endpoint.Next, changed);
            journalBytes += output.Length;
            if (journalBytes > 256L * 1024 * 1024) throw new InvalidDataException("USN replay exceeds the bounded incremental work limit.");
        }
        foreach (ulong index in changed)
        {
            token.ThrowIfCancellationRequested();
            var raw = FileRecord(volume, index, recordSize);
            records.Remove(index);
            if (raw != null)
            {
                var parsed = Parse(raw, index, sector, true, reference => ExactRecord(volume, reference, recordSize), (runs, length) => ReadAttribute(volume, runs, length, cluster));
                if (parsed.BaseReference != 0) throw new InvalidDataException("USN references an attribute extension requiring a full rebuild.");
                records[index] = parsed.Rows;
            }
            progress?.Report(new(changed.Count, 0, root + " USN"));
        }
        Continuity(JournalState(volume) ?? throw new InvalidDataException("USN journal was removed during replay."), journalId, start);
        return endpoint.Next;
    }

    private static void Continuity(Journal state, ulong id, long start)
    {
        if (state.Id != id || start < Math.Max(state.First, state.Lowest) || start > state.Next || start < 0)
            throw new InvalidDataException("USN journal was replaced, truncated, or its checkpoint is outside retained history.");
    }

    private static void CompleteParentGraph(VolumeReader volume, Dictionary<ulong, IReadOnlyList<NtfsRecord>> records,
        int sector, int cluster, int recordSize, CancellationToken token)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var directories = records.Values.SelectMany(r => r).Where(r => (r.Attributes & FileAttributes.Directory) != 0).Select(r => r.Id).ToHashSet();
            var orphanGroups = records.Values.SelectMany(r => r).Where(r => (r.Id & IndexMask) != 5 && !directories.Contains(r.ParentId)).GroupBy(r => r.ParentId).ToArray();
            if (orphanGroups.Length == 0) return;
            if (orphanGroups.Length > 10000) throw new InvalidDataException("Too many missing NTFS parents for bounded metadata repair.");
            foreach (var group in orphanGroups)
            {
                token.ThrowIfCancellationRequested();
                ulong parentIndex = group.Key & IndexMask;
                Reread(parentIndex);
                if (records.TryGetValue(parentIndex, out var parentRows) && parentRows.Any(r => r.Id == group.Key && (r.Attributes & FileAttributes.Directory) != 0)) continue;
                foreach (ulong childIndex in group.Select(r => r.Id & IndexMask).Distinct()) Reread(childIndex);
            }
        }
        var directoryIds = records.Values.SelectMany(r => r).Where(r => (r.Attributes & FileAttributes.Directory) != 0).Select(r => r.Id).ToHashSet();
        var missing = records.Values.SelectMany(r => r).FirstOrDefault(r => (r.Id & IndexMask) != 5 && !directoryIds.Contains(r.ParentId) &&
            ((r.Attributes & FileAttributes.Directory) != 0 || r.Bytes != 0 || r.AllocatedBytes != 0));
        if (missing != null) throw new InvalidDataException($"NTFS parent remains unresolved for {missing.Name} (ID {missing.Id:X16}, parent {missing.ParentId:X16}).");

        void Reread(ulong index)
        {
            token.ThrowIfCancellationRequested();
            var cooked = FileRecord(volume, index, recordSize);
            records.Remove(index);
            if (cooked == null) return;
            var parsed = Parse(cooked, index, sector, true, reference => ExactRecord(volume, reference, recordSize),
                (runs, length) => ReadAttribute(volume, runs, length, cluster));
            if (parsed.BaseReference == 0) records[index] = parsed.Rows;
        }
    }

    private static void ValidateCurrentMetadata(VolumeReader volume, Dictionary<ulong, IReadOnlyList<NtfsRecord>> records,
        Dictionary<ulong, (ulong Id, long? Usn)> rawUsns, int sector, int cluster, int recordSize, CancellationToken token)
    {
        ulong cursor = 0;
        long total = 0;
        var seen = new HashSet<ulong>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            byte[] input = new byte[24];
            BinaryPrimitives.WriteUInt64LittleEndian(input, cursor);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16), long.MaxValue);
            byte[] output;
            try { output = Control(volume, EnumUsn, input, 1024 * 1024); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 38) { break; }
            Require(output, 0, 8);
            ulong next = U64(output, 0);
            if (next <= cursor) throw new InvalidDataException("Current MFT enumeration did not advance.");
            foreach (var current in CurrentIdentities(output, cursor, next))
            {
                ulong index = current.Id & IndexMask;
                if (!seen.Add(index)) throw new InvalidDataException("Current MFT enumeration repeated a file record.");
                if (rawUsns.TryGetValue(index, out var raw) && raw.Id == current.Id && raw.Usn == current.Usn) continue;
                token.ThrowIfCancellationRequested();
                var cooked = FileRecord(volume, index, recordSize);
                records.Remove(index);
                if (cooked == null) continue;
                var parsed = Parse(cooked, index, sector, true, reference => ExactRecord(volume, reference, recordSize),
                    (runs, length) => ReadAttribute(volume, runs, length, cluster));
                if (parsed.BaseReference != 0) throw new InvalidDataException("Current metadata enumeration returned an extension record.");
                records[index] = parsed.Rows;
            }
            cursor = next;
            total += output.Length;
            if (total > 256L * 1024 * 1024) throw new InvalidDataException("Current MFT reconciliation exceeds the bounded metadata limit.");
        }
        // USN-zero records can be omitted, so absence from enumeration alone cannot prove deletion.
        var omitted = records.Keys.Where(index => !seen.Contains(index)).Concat(Enumerable.Range(0, 16).Select(index => (ulong)index)).Distinct().ToArray();
        foreach (ulong index in omitted)
        {
            token.ThrowIfCancellationRequested();
            var cooked = FileRecord(volume, index, recordSize);
            records.Remove(index);
            if (cooked == null) continue;
            var parsed = Parse(cooked, index, sector, true, reference => ExactRecord(volume, reference, recordSize),
                (runs, length) => ReadAttribute(volume, runs, length, cluster));
            if (parsed.BaseReference == 0) records[index] = parsed.Rows;
        }
    }

    internal static IReadOnlyList<(ulong Id, long Usn)> CurrentIdentities(byte[] output, ulong start, ulong next)
    {
        var result = new List<(ulong, long)>();
        ulong prior = start;
        for (int at = 8; at < output.Length;)
        {
            Require(output, at, 60);
            uint rawLength = U32(output, at);
            if (rawLength > int.MaxValue) throw new InvalidDataException("Current MFT record is too large.");
            int length = (int)rawLength;
            if (length < 60 || (length & 7) != 0) throw new InvalidDataException("Current MFT record length is invalid.");
            Require(output, at, length);
            if (U16(output, at + 4) != 2) throw new InvalidDataException("Unsupported current MFT record version.");
            int nameLength = U16(output, at + 56), nameOffset = U16(output, at + 58);
            if ((nameLength & 1) != 0 || nameOffset < 60 || nameOffset > length - nameLength) throw new InvalidDataException("Current MFT filename bounds are invalid.");
            ulong id = U64(output, at + 8), index = id & IndexMask;
            if (index < prior || index >= next) throw new InvalidDataException("Current MFT identities are outside their ordered interval.");
            prior = index;
            long usn = I64(output, at + 24);
            if (usn < 0) throw new InvalidDataException("Current MFT USN is invalid.");
            result.Add((id, usn));
            at += length;
        }
        return result;
    }

    private static byte[] ReadAttribute(VolumeReader volume, IReadOnlyList<NtfsRun> runs, long length, int cluster)
    {
        if (length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException("Attribute list exceeds the supported bounded size.");
        int aligned = checked((int)((length + cluster - 1) / cluster * cluster));
        ValidateMftRuns(runs, aligned, cluster);
        byte[] bytes = new byte[aligned];
        ReadMft(volume, runs, cluster, 0, bytes);
        return bytes.AsSpan(0, (int)length).ToArray();
    }

    internal static long CollectChanges(byte[] output, long cursor, long endpoint, HashSet<ulong> changed)
    {
        Require(output, 0, 8);
        long next = I64(output, 0);
        if (next <= cursor) throw new InvalidDataException("USN journal stopped before the bounded endpoint.");
        long previousUsn = cursor;
        for (int at = 8; at < output.Length;)
        {
            Require(output, at, 60);
            uint rawLength = U32(output, at);
            if (rawLength > int.MaxValue) throw new InvalidDataException("USN record exceeds supported bounds.");
            int length = (int)rawLength;
            if (length < 60 || (length & 7) != 0) throw new InvalidDataException("Invalid USN record length.");
            Require(output, at, length);
            if (U16(output, at + 4) != 2) throw new InvalidDataException("Unsupported USN record version requires a full rebuild.");
            int nameLength = U16(output, at + 56), nameOffset = U16(output, at + 58);
            if ((nameLength & 1) != 0 || nameOffset < 60 || nameOffset > length - nameLength)
                throw new InvalidDataException("Invalid USN filename bounds.");
            long usn = I64(output, at + 24);
            if (usn < previousUsn || usn >= next) throw new InvalidDataException("USN records are outside their ordered interval.");
            previousUsn = usn;
            if (usn < endpoint) changed.Add(U64(output, at + 8) & IndexMask);
            at += length;
        }
        return next;
    }

    private static Journal? JournalState(VolumeReader volume)
    {
        try
        {
            byte[] data = Control(volume, QueryJournal, [], 128);
            Require(data, 0, 56);
            return new(U64(data, 0), I64(data, 8), I64(data, 16), I64(data, 24));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1179) { return null; }
    }

    private static (int Sector, int Cluster, int Record, string Identity) Geometry(byte[] data)
    {
        Require(data, 0, 96);
        int sector = checked((int)U32(data, 40)), cluster = checked((int)U32(data, 44)), record = checked((int)U32(data, 48));
        if (sector is < 256 or > 65536 || cluster < sector || cluster % sector != 0 || record < sector || record > 65536 || record % sector != 0)
            throw new InvalidDataException("Unsupported NTFS sector, cluster or file record geometry.");
        return (sector, cluster, record, $"NTFS:{U64(data, 0):X16}");
    }

    private static void ValidateMftRuns(IReadOnlyList<NtfsRun> runs, long valid, int cluster)
    {
        long next = 0;
        foreach (var run in runs)
        {
            if (run.Vcn != next || run.Lcn < 0) throw new InvalidDataException("MFT runlist is sparse, overlapping or incomplete.");
            next = checked(next + run.Clusters);
        }
        if (checked(next * cluster) < valid) throw new InvalidDataException("MFT data extents do not cover the valid data length.");
    }

    private static void ReadMft(VolumeReader volume, IReadOnlyList<NtfsRun> runs, int cluster, long offset, Span<byte> output)
    {
        while (!output.IsEmpty)
        {
            long vcn = offset / cluster;
            var run = runs.FirstOrDefault(r => vcn >= r.Vcn && vcn - r.Vcn < r.Clusters) ?? throw new InvalidDataException("Missing MFT physical extent.");
            long within = offset - checked(run.Vcn * cluster);
            int length = (int)Math.Min(Math.Min(output.Length, 1024 * 1024), checked(run.Clusters * cluster) - within);
            long physical = checked(run.Lcn * cluster + within);
            byte[] buffer = new byte[length];
            long mapped = volume.MapOffset(physical, length);
            if (!SetFilePointerEx(volume, mapped, out _, 0) || !ReadFile(volume, buffer, length, out int read, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 50)
                {
                    volume.UsePhysicalDisk();
                    mapped = volume.MapOffset(physical, length);
                    if (SetFilePointerEx(volume, mapped, out _, 0) && ReadFile(volume, buffer, length, out read, IntPtr.Zero))
                    {
                        if (read != length) throw new InvalidDataException("Short physical read from the NTFS MFT.");
                        buffer.AsSpan().CopyTo(output);
                        output = output[length..]; offset += length;
                        continue;
                    }
                    error = Marshal.GetLastWin32Error();
                }
                throw new Win32Exception(error, $"Raw MFT read at {physical} for {length} bytes failed ({error}). " + new Win32Exception(error).Message);
            }
            if (read != length) throw new InvalidDataException("Short read from the NTFS MFT.");
            buffer.AsSpan().CopyTo(output);
            output = output[length..]; offset += length;
        }
    }

    private static byte[] ExactRecord(VolumeReader volume, ulong reference, int size)
    {
        var bytes = FileRecord(volume, reference & IndexMask, size) ?? throw new InvalidDataException("NTFS attribute extension has been deleted.");
        if (U16(bytes, 16) != (ushort)(reference >> 48)) throw new InvalidDataException("NTFS attribute extension sequence was reused.");
        return bytes;
    }

    private static byte[]? FileRecord(VolumeReader volume, ulong index, int size)
    {
        var item = FileRecordAtOrBelow(volume, index, size);
        return item != null && item.Value.Index == index ? item.Value.Bytes : null;
    }

    private static (ulong Index, byte[] Bytes)? FileRecordAtOrBelow(VolumeReader volume, ulong index, int size)
    {
        byte[] input = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(input, index);
        byte[] result;
        try { result = Control(volume, GetFileRecord, input, size + 16); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 38) { return null; }
        Require(result, 0, 12);
        ulong actual = U64(result, 0) & IndexMask;
        if (actual > index) throw new InvalidDataException("Native MFT record enumeration moved forward.");
        int length = checked((int)U32(result, 8));
        if (length != size) throw new InvalidDataException("Unexpected native NTFS file record length.");
        Require(result, 12, length);
        // The filesystem returns an in-memory FILE record with update-sequence fixups already applied.
        return (actual, result.AsSpan(12, length).ToArray());
    }

    private static string NormalizeRoot(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        if (root.Length != 3 || root[1] != ':' || !full.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("NTFS bulk scanning requires a local drive root.");
        return root.ToUpperInvariant();
    }

    private static VolumeReader Open(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native NTFS scanning requires Windows.");
        string root = NormalizeRoot(path);
        var handle = CreateFileW(@"\\.\" + root[..2], 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, $"Opening NTFS volume {root} failed ({error}). " + new Win32Exception(error).Message);
        }
        return new VolumeReader(handle);
    }

    private static byte[] Control(VolumeReader volume, uint code, byte[] input, int capacity)
    {
        byte[] output = new byte[capacity];
        if (!DeviceIoControl(volume.ControlHandle, code, input, input.Length, output, output.Length, out int length, IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, $"NTFS control 0x{code:X} failed ({error}). " + new Win32Exception(error).Message);
        }
        if (length < 0 || length > output.Length) throw new InvalidDataException("Native control returned an invalid length.");
        return output.AsSpan(0, length).ToArray();
    }

    private static bool Recoverable(Exception ex) => ex is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException or OverflowException;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFilePointerEx(SafeFileHandle handle, long offset, out long newPosition, uint origin);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, int count, out int read, IntPtr overlapped);
}



