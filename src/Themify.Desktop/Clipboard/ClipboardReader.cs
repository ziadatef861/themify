using System.Runtime.InteropServices;
using System.Text;
using Themify.Desktop.Productivity.Common;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Themify.Desktop.ClipboardHistory; // not ".Clipboard": would shadow the WinRT Clipboard type in Themify.Desktop.*

public sealed record ClipCapture(string? Text, string[]? Files, byte[]? Png, byte[]? Dib, string? Skipped);

/// <summary>Reads the Win32 clipboard. Privacy formats and the owner are checked before any content is read.</summary>
internal static class ClipboardReader
{
    private const uint CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIB = 8;
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint f);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClipboardFormatName(uint f, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint f);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr h);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(IntPtr hDrop, uint i, StringBuilder? sb, uint max);

    private static readonly HashSet<string> PrivacyFormats = new(StringComparer.OrdinalIgnoreCase)
        { ClipboardPrivacy.ExcludeFormat, ClipboardPrivacy.HistoryFormat, ClipboardPrivacy.CloudFormat, ClipboardPrivacy.ViewerIgnoreFormat };

    /// <param name="skip">Given privacy formats and owner process, returns a skip reason or null.</param>
    public static ClipCapture? Read(IntPtr hwnd, Func<IReadOnlyDictionary<string, uint?>, string?, string?> skip, long maxImageBytes, bool images, bool files)
    {
        bool opened = false;
        for (int i = 0; i < 5 && !(opened = OpenClipboard(hwnd)); i++) Thread.Sleep(10); // another app may hold it briefly
        if (!opened) return null;
        try
        {
            var formats = new Dictionary<string, uint?>(StringComparer.OrdinalIgnoreCase);
            var present = new HashSet<uint>();
            uint pngFormat = 0;
            var sb = new StringBuilder(256);
            for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f))
            {
                present.Add(f);
                if (f < 0xC000) continue;
                sb.Clear();
                if (GetClipboardFormatName(f, sb, sb.Capacity) <= 0) continue;
                var name = sb.ToString();
                if (name == "PNG") pngFormat = f;
                // Exclude/ViewerIgnore are presence-only; don't touch any data once seen.
                if (PrivacyFormats.Contains(name))
                    formats[name] = name is ClipboardPrivacy.ExcludeFormat or ClipboardPrivacy.ViewerIgnoreFormat ? null : ReadDword(f);
            }
            var reason = skip(formats, Native.ProcessNameOf(GetClipboardOwner()) ?? Native.ProcessNameOf(Native.GetForegroundWindow()));
            if (reason is not null) return new(null, null, null, null, reason);

            if (files && present.Contains(CF_HDROP) && ReadFiles() is { Length: > 0 } paths) return new(null, paths, null, null, null);
            if (present.Contains(CF_UNICODETEXT) && ReadText() is { Length: > 0 } text) return new(text, null, null, null, null);
            if (!images) return null;
            if (pngFormat != 0 && ReadBytes(pngFormat, maxImageBytes, out var tooBig) is { } png) return new(null, null, png, null, null);
            if (present.Contains(CF_DIB))
            {
                var dib = ReadBytes(CF_DIB, maxImageBytes, out tooBig);
                return dib is null ? (tooBig ? new(null, null, null, null, "image exceeds size cap") : null) : new(null, null, null, dib, null);
            }
            return null;
        }
        finally { CloseClipboard(); }
    }

    private static uint? ReadDword(uint f)
    {
        var b = ReadBytes(f, 64, out _);
        return b is { Length: >= 4 } ? BitConverter.ToUInt32(b, 0) : null;
    }

    private static string? ReadText()
    {
        var h = GetClipboardData(CF_UNICODETEXT);
        var p = h == IntPtr.Zero ? IntPtr.Zero : GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p, (int)((ulong)GlobalSize(h) / 2))?.Split('\0')[0]; }
        finally { GlobalUnlock(h); }
    }

    private static string[]? ReadFiles()
    {
        var h = GetClipboardData(CF_HDROP);
        if (h == IntPtr.Zero) return null;
        var n = DragQueryFile(h, 0xFFFFFFFF, null, 0);
        var list = new string[n];
        for (uint i = 0; i < n; i++)
        {
            var sb = new StringBuilder((int)DragQueryFile(h, i, null, 0) + 1);
            DragQueryFile(h, i, sb, (uint)sb.Capacity);
            list[i] = sb.ToString();
        }
        return list;
    }

    private static byte[]? ReadBytes(uint f, long max, out bool tooBig)
    {
        tooBig = false;
        var h = GetClipboardData(f);
        if (h == IntPtr.Zero) return null;
        var size = (long)(ulong)GlobalSize(h);
        if (size > max) { tooBig = true; return null; }
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try { var b = new byte[size]; Marshal.Copy(p, b, 0, (int)size); return b; }
        finally { GlobalUnlock(h); }
    }

    /// <summary>CF_DIB (24/32 bpp, BI_RGB or BI_BITFIELDS) → top-down BGRA. Null for formats we don't decode.</summary>
    public static byte[]? DibToBgra(byte[] dib, out int width, out int height)
    {
        width = height = 0;
        if (dib.Length < 40) return null;
        int hdr = BitConverter.ToInt32(dib, 0), w = BitConverter.ToInt32(dib, 4), h = BitConverter.ToInt32(dib, 8);
        int bpp = BitConverter.ToInt16(dib, 14), comp = BitConverter.ToInt32(dib, 16), clrUsed = BitConverter.ToInt32(dib, 32);
        if (bpp is not (24 or 32) || comp is not (0 or 3) || w <= 0 || h == 0 || w > 16384 || Math.Abs(h) > 16384) return null;
        bool topDown = h < 0; h = Math.Abs(h);
        int offset = hdr + (hdr == 40 && comp == 3 ? 12 : 0) + clrUsed * 4;
        int stride = (w * bpp + 31) / 32 * 4, px = bpp / 8;
        if (offset + (long)stride * h > dib.Length) return null;
        var outp = new byte[w * h * 4];
        bool anyAlpha = false;
        for (int y = 0; y < h; y++)
        {
            int src = offset + (topDown ? y : h - 1 - y) * stride, dst = y * w * 4;
            for (int x = 0; x < w; x++, src += px, dst += 4)
            {
                outp[dst] = dib[src]; outp[dst + 1] = dib[src + 1]; outp[dst + 2] = dib[src + 2];
                outp[dst + 3] = px == 4 ? dib[src + 3] : (byte)255;
                anyAlpha |= px == 4 && dib[src + 3] != 0;
            }
        }
        if (px == 4 && !anyAlpha) for (int i = 3; i < outp.Length; i += 4) outp[i] = 255; // BI_RGB 32bpp usually leaves alpha 0
        width = w; height = h;
        return outp;
    }

    public static async Task<byte[]?> DibToPngAsync(byte[] dib)
    {
        var bgra = DibToBgra(dib, out var w, out var h);
        if (bgra is null) return null;
        using var ms = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
        enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)w, (uint)h, 96, 96, bgra);
        await enc.FlushAsync();
        var bytes = new byte[ms.Size];
        using var reader = new DataReader(ms.GetInputStreamAt(0));
        await reader.LoadAsync((uint)ms.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
