using System.Text;

namespace Themify.Desktop.Shelf;

/// <summary>
/// Minimal QR encoder: byte mode, error-correction level M, versions 1–10 (up to 213 bytes), fixed mask 0.
/// Construction follows ISO/IEC 18004 as laid out in Nayuki's reference implementation (MIT).
/// </summary>
public static class QrCode
{
    // Level M, index = version
    private static readonly int[] EccPerBlock = { 0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26 };
    private static readonly int[] Blocks = { 0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5 };
    private const int FormatBitsM = 0;

    public static bool[,] Encode(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        int ver = 1;
        for (; ver <= 10; ver++)
            if (DataCodewords(ver) * 8 >= 4 + (ver < 10 ? 8 : 16) + data.Length * 8) break;
        if (ver > 10) throw new ArgumentException("Text too long for QR versions 1-10.");

        var bits = new List<bool>();
        void Put(int v, int n) { for (int i = n - 1; i >= 0; i--) bits.Add(((v >> i) & 1) != 0); }
        Put(4, 4);
        Put(data.Length, ver < 10 ? 8 : 16);
        foreach (var b in data) Put(b, 8);
        int cap = DataCodewords(ver) * 8;
        Put(0, Math.Min(4, cap - bits.Count));
        Put(0, (8 - bits.Count % 8) % 8);
        for (int pad = 0xEC; bits.Count < cap; pad ^= 0xEC ^ 0x11) Put(pad, 8);
        var codewords = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++) if (bits[i]) codewords[i >> 3] |= (byte)(1 << (7 - (i & 7)));

        int size = ver * 4 + 17;
        var m = new bool[size, size];       // [y, x]
        var fn = new bool[size, size];
        void Set(int x, int y, bool dark) { m[y, x] = dark; fn[y, x] = true; }

        for (int i = 0; i < size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx, y = cy + dy, d = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    if (x >= 0 && x < size && y >= 0 && y < size) Set(x, y, d != 2 && d != 4);
                }
        var align = AlignmentPositions(ver);
        for (int i = 0; i < align.Length; i++)
            for (int j = 0; j < align.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0)) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++) Set(align[i] + dx, align[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        DrawFormat(Set, size, 0); // reserve format areas (redrawn below)
        if (ver >= 7)
        {
            int rem = ver;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            long vbits = ((long)ver << 12) | (long)rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((vbits >> i) & 1) != 0;
                int a = size - 11 + i % 3, b = i / 3;
                Set(a, b, bit); Set(b, a, bit);
            }
        }

        var all = Interleave(codewords, ver);
        int k = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (fn[y, x] || k >= all.Length * 8) continue;
                    m[y, x] = ((all[k >> 3] >> (7 - (k & 7))) & 1) != 0;
                    k++;
                }
        }
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                if (!fn[y, x] && (x + y) % 2 == 0) m[y, x] = !m[y, x]; // mask 0
        DrawFormat(Set, size, 0);
        return m;
    }

    private static void DrawFormat(Action<int, int, bool> set, int size, int mask)
    {
        int data = (FormatBitsM << 3) | mask, rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        for (int i = 0; i <= 5; i++) set(8, i, Bit(i));
        set(8, 7, Bit(6)); set(8, 8, Bit(7)); set(7, 8, Bit(8));
        for (int i = 9; i < 15; i++) set(14 - i, 8, Bit(i));
        for (int i = 0; i < 8; i++) set(size - 1 - i, 8, Bit(i));
        for (int i = 8; i < 15; i++) set(8, size - 15 + i, Bit(i));
        set(8, size - 8, true);
    }

    private static int RawModules(int ver)
    {
        int r = (16 * ver + 128) * ver + 64;
        if (ver >= 2) { int n = ver / 7 + 2; r -= (25 * n - 10) * n - 55; if (ver >= 7) r -= 36; }
        return r;
    }

    private static int DataCodewords(int ver) => RawModules(ver) / 8 - EccPerBlock[ver] * Blocks[ver];

    private static int[] AlignmentPositions(int ver)
    {
        if (ver == 1) return Array.Empty<int>();
        int n = ver / 7 + 2, size = ver * 4 + 17;
        int step = (ver * 4 + n * 2 + 1) / (n * 2 - 2) * 2;
        var r = new int[n];
        r[0] = 6;
        for (int i = n - 1, pos = size - 7; i >= 1; i--, pos -= step) r[i] = pos;
        return r;
    }

    private static byte[] Interleave(byte[] data, int ver)
    {
        int nb = Blocks[ver], ecc = EccPerBlock[ver], raw = RawModules(ver) / 8;
        int shortCount = nb - raw % nb, shortLen = raw / nb;
        var div = Divisor(ecc);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < nb; i++)
        {
            int len = shortLen - ecc + (i < shortCount ? 0 : 1);
            var dat = data.AsSpan(k, len).ToArray();
            k += len;
            var block = new byte[shortLen + 1];
            dat.CopyTo(block, 0);
            Remainder(dat, div).CopyTo(block, shortLen + 1 - ecc);
            blocks.Add(block);
        }
        var result = new List<byte>();
        for (int i = 0; i < shortLen + 1; i++)
            for (int j = 0; j < nb; j++)
                if (i != shortLen - ecc || j >= shortCount) result.Add(blocks[j][i]);
        return result.ToArray();
    }

    private static byte[] Divisor(int degree)
    {
        var r = new byte[degree];
        r[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                r[j] = Mul(r[j], root);
                if (j + 1 < degree) r[j] ^= r[j + 1];
            }
            root = Mul(root, 2);
        }
        return r;
    }

    private static byte[] Remainder(byte[] data, byte[] div)
    {
        var r = new byte[div.Length];
        foreach (var b in data)
        {
            int f = b ^ r[0];
            Array.Copy(r, 1, r, 0, r.Length - 1);
            r[^1] = 0;
            for (int i = 0; i < r.Length; i++) r[i] ^= Mul(div[i], f);
        }
        return r;
    }

    private static byte Mul(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >> 7) * 0x11D); z ^= ((y >> i) & 1) * x; }
        return (byte)z;
    }
}
