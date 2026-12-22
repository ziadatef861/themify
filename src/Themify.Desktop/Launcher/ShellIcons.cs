using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Themify.Desktop.Launcher;

/// <summary>Icons for any shell parsing name (file, .lnk, shell:AppsFolder\AUMID) via IShellItemImageFactory. Small LRU-less cache.</summary>
internal static class ShellIcons
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbm); }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
    [DllImport("gdi32")] static extern int GetObject(IntPtr h, int size, out BITMAP bmp);
    [DllImport("gdi32")] static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32")] static extern int ReleaseDC(IntPtr h, IntPtr dc);

    static readonly Dictionary<string, WriteableBitmap?> Cache = new();

    public static async Task<WriteableBitmap?> GetAsync(string parsingName, int px)
    {
        if (Cache.TryGetValue(parsingName, out var c)) return c;
        var pixels = await Task.Run(() => Load(parsingName, px));
        WriteableBitmap? bmp = null;
        if (pixels is { } p)
        {
            bmp = new WriteableBitmap(p.W, p.H);
            using var s = bmp.PixelBuffer.AsStream();
            s.Write(p.Bgra);
            bmp.Invalidate();
        }
        if (Cache.Count > 400) Cache.Clear();
        if (bmp is not null) Cache[parsingName] = bmp;
        return bmp;
    }

    static (int W, int H, byte[] Bgra)? Load(string path, int px)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var f) != 0) return null;
        try
        {
            if (f.GetImage(new SIZE { cx = px, cy = px }, 0x4 /*SIIGBF_ICONONLY*/, out var hbm) != 0
                && f.GetImage(new SIZE { cx = px, cy = px }, 0x1 /*SIIGBF_BIGGERSIZEOK*/, out hbm) != 0) return null;
            try
            {
                GetObject(hbm, Marshal.SizeOf<BITMAP>(), out var bm);
                var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = bm.bmWidth, biHeight = -bm.bmHeight, biPlanes = 1, biBitCount = 32 };
                var bits = new byte[bm.bmWidth * bm.bmHeight * 4];
                var dc = GetDC(IntPtr.Zero);
                GetDIBits(dc, hbm, 0, (uint)bm.bmHeight, bits, ref bi, 0);
                ReleaseDC(IntPtr.Zero, dc);
                return (bm.bmWidth, bm.bmHeight, bits);
            }
            finally { DeleteObject(hbm); }
        }
        finally { Marshal.ReleaseComObject(f); }
    }
}
