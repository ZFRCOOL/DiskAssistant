using System.Runtime.InteropServices;

namespace DiskAssistant.Core;

public static class RecycleBinService
{
    private static readonly Guid ClsidFileOperation = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid IidIShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    private const uint RecycleFlags =
        0x0004 |     // FOF_SILENT
        0x0010 |     // FOF_NOCONFIRMATION
        0x0040 |     // FOF_ALLOWUNDO
        0x0400 |     // FOF_NOERRORUI
        0x00080000 | // FOFX_RECYCLEONDELETE
        0x00100000 | // FOFX_EARLYFAILURE
        0x20000000;  // FOFX_ADDUNDORECORD

    public static void MoveToRecycleBin(string path)
    {
        var check = SafetyGuard.CanRecycle(path);
        if (!check.Allowed) throw new InvalidOperationException(check.Reason);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        RunSta(() => ExecuteRecycle(full, perform: true));

        if (File.Exists(full) || Directory.Exists(full))
            throw new IOException("目标未能完整移入回收站，请确认未被其他程序占用。");
    }

    internal static void VerifyComBinding(string existingPath)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(existingPath));
        RunSta(() => ExecuteRecycle(full, perform: false));
    }

    private static void ExecuteRecycle(string fullPath, bool perform)
    {
        IFileOperation? fileOp = null;
        IShellItem? shellItem = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidFileOperation) ?? throw new COMException("无法定位 Windows FileOperation 组件。");
            fileOp = (IFileOperation)Activator.CreateInstance(type)!;

            var hr = fileOp.SetOperationFlags(RecycleFlags);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            var iid = IidIShellItem;
            hr = SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iid, out shellItem);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = fileOp.DeleteItem(shellItem, IntPtr.Zero);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            if (!perform) return;

            hr = fileOp.PerformOperations();
            if (hr < 0)
                throw new IOException($"无法安全移入回收站（目标可能被占用或超过该盘回收站容量上限，HRESULT=0x{hr:X8}），已中止操作且未永久删除。");

            hr = fileOp.GetAnyOperationsAborted(out var aborted);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            if (aborted)
                throw new IOException("移入回收站操作已被中止（可能被占用或超出回收站配额），目标未被永久删除。");
        }
        finally
        {
            if (shellItem != null && Marshal.IsComObject(shellItem)) Marshal.FinalReleaseComObject(shellItem);
            if (fileOp != null && Marshal.IsComObject(fileOp)) Marshal.FinalReleaseComObject(fileOp);
        }
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(IntPtr popd);
        [PreserveSig] int SetProperties(IntPtr pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        [PreserveSig] int DeleteItems(IntPtr punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}
