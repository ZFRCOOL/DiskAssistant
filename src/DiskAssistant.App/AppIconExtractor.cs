using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public static class AppIconExtractor
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? TryExtract(InstalledApp app)
    {
        var candidate = ResolveIconSourcePath(app);
        if (string.IsNullOrWhiteSpace(candidate)) return null;

        return Cache.GetOrAdd(candidate, LoadFrozenIcon);
    }

    private static string? ResolveIconSourcePath(InstalledApp app)
    {
        if (!string.IsNullOrWhiteSpace(app.DisplayIconPath) && File.Exists(app.DisplayIconPath))
            return app.DisplayIconPath;

        var cmdExe = AppLocationResolver.TryExtractExecutablePath(app.Command);
        if (!string.IsNullOrWhiteSpace(cmdExe) &&
            !Path.GetFileName(cmdExe).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(cmdExe).StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(cmdExe))
            return cmdExe;

        if (!string.IsNullOrWhiteSpace(app.Location) && Directory.Exists(app.Location))
        {
            try
            {
                return Directory.EnumerateFiles(app.Location, "*.exe", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(p => !Path.GetFileName(p).StartsWith("unins", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        return !string.IsNullOrWhiteSpace(cmdExe) && File.Exists(cmdExe) ? cmdExe : null;
    }

    private static ImageSource? LoadFrozenIcon(string path)
    {
        try
        {
            var ext = Path.GetExtension(path);
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(path, UriKind.Absolute);
                    bmp.DecodePixelWidth = 32;
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
                catch
                {
                    if (!ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
                        return null;
                }
            }

            var info = new SHFILEINFOW();
            var ptr = SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFOW>(), SHGFI_ICON | SHGFI_LARGEICON);
            if (ptr == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;

            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                src.Freeze();
                return src;
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
