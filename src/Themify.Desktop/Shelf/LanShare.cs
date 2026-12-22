using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Themify.Core.Services;

namespace Themify.Desktop.Shelf;

public sealed record SharedFile(string Name, string Path, bool IsFolder);

/// <summary>Pure rules for the LAN share: token, address choice, routing, upload names. Unit-tested.</summary>
public static class LanShareRules
{
    public const long MaxUploadBytes = 2L * 1024 * 1024 * 1024;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>128-bit random token, lowercase hex.</summary>
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static bool TokenMatches(string expected, string? candidate) =>
        candidate is not null && candidate.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(candidate));

    /// <summary>RFC 1918 IPv4 only (10/8, 172.16/12, 192.168/16). Link-local, CGNAT and public addresses are refused.</summary>
    public static bool IsPrivate(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public enum RouteKind { NotFound, Index, Download, Upload }

    /// <summary>"/&lt;token&gt;/" index, "/&lt;token&gt;/f/&lt;n&gt;" download, POST "/&lt;token&gt;/upload" (only if receiving). Wrong token = NotFound.</summary>
    public static (RouteKind Kind, int Index) Route(string method, string target, string token, int fileCount, bool receive)
    {
        var path = target.Split('?')[0];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !TokenMatches(token, parts[0])) return (RouteKind.NotFound, -1);
        if (method is "GET" or "HEAD")
        {
            if (parts.Length == 1) return (RouteKind.Index, -1);
            if (parts.Length == 3 && parts[1] == "f" && int.TryParse(parts[2], out var n) && n >= 0 && n < fileCount && parts[2] == n.ToString())
                return (RouteKind.Download, n);
        }
        if (method == "POST" && receive && parts.Length == 2 && parts[1] == "upload") return (RouteKind.Upload, -1);
        return (RouteKind.NotFound, -1);
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Client-supplied filename → safe leaf name (no directories, no invalid chars, no device names).</summary>
    public static string SanitizeFileName(string? raw)
    {
        var name = (raw ?? "").Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Where(c => !invalid.Contains(c) && c >= 32).ToArray()).Trim().TrimStart('.').TrimEnd('.', ' ');
        if (name.Length > 120) name = name[..80] + Path.GetExtension(name)[..Math.Min(40, Path.GetExtension(name).Length)];
        if (name.Length == 0) name = "upload";
        if (Reserved.Contains(Path.GetFileNameWithoutExtension(name))) name = "_" + name;
        return name;
    }

    /// <summary>Unique path for an upload inside dir; throws if the result would escape dir.</summary>
    public static string ResolveUploadPath(string dir, string? rawName)
    {
        var root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        var name = SanitizeFileName(rawName);
        var p = Path.GetFullPath(Path.Combine(root, name));
        for (int n = 2; File.Exists(p); n++) p = Path.GetFullPath(Path.Combine(root, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}"));
        if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("Upload path escapes the shelf folder.");
        return p;
    }
}

/// <summary>
/// Read-only HTTP share of one shelf collection on a private LAN address, with optional opt-in uploads.
/// Stops itself after 10 minutes. Every download/upload is logged to logs\shelf-share.log.
/// </summary>
public sealed class LanShare : IDisposable
{
    private readonly IReadOnlyList<SharedFile> _files;
    private readonly string? _receiveDir;
    private readonly Action<string>? _onReceived;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _expiry;
    private readonly SemaphoreSlim _slots = new(8);
    private readonly string _log;
    private int _stopped;

    public string Token { get; } = LanShareRules.NewToken();
    public string Url { get; }
    public DateTime ExpiresUtc { get; }
    public bool Receiving => _receiveDir is not null;
    public event Action? Stopped;

    /// <param name="receiveDir">Non-null enables uploads into this folder (the caller creates a shelf collection for it).</param>
    public LanShare(IReadOnlyList<SharedFile> files, string? receiveDir, Action<string>? onReceived, TimeSpan? lifetime = null, IPAddress? bindTo = null, string? logPath = null)
    {
        _files = files;
        _receiveDir = receiveDir;
        _onReceived = onReceived;
        _log = logPath ?? Path.Combine(ThemifyPaths.Logs, "shelf-share.log");
        var ip = bindTo ?? PrivateAddress() ?? throw new InvalidOperationException("No connected private network (Wi-Fi/Ethernet with a 10.x, 172.16-31.x or 192.168.x address).");
        _listener = new TcpListener(ip, 0);
        _listener.Start();
        Url = $"http://{ip}:{((IPEndPoint)_listener.LocalEndpoint).Port}/{Token}/";
        var life = lifetime ?? LanShareRules.Lifetime;
        ExpiresUtc = DateTime.UtcNow + life;
        _expiry = new Timer(_ => Stop(), null, life, Timeout.InfiniteTimeSpan);
        Log($"start {Url.Replace(Token, "<token>")} files={files.Count} receive={Receiving}");
        _ = AcceptLoop();
    }

    /// <summary>Address of an up, non-virtual adapter with a gateway, RFC 1918 only.</summary>
    public static IPAddress? PrivateAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)))
            .SelectMany(p => p.UnicastAddresses.Select(u => u.Address))
            .FirstOrDefault(LanShareRules.IsPrivate);

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        _cts.Cancel();
        _listener.Stop();
        _expiry.Dispose();
        Log("stop");
        Stopped?.Invoke();
    }

    public void Dispose() => Stop();

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            if (!await _slots.WaitAsync(0)) { c.Dispose(); continue; }
            _ = Task.Run(async () => { try { await Handle(c); } catch { } finally { c.Dispose(); _slots.Release(); } });
        }
    }

    private async Task Handle(TcpClient client)
    {
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        using var stream = client.GetStream();
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        headerCts.CancelAfter(TimeSpan.FromSeconds(15));
        var (method, target, headers, leftover) = await ReadHead(stream, headerCts.Token);
        if (method is null) return;
        var (kind, index) = LanShareRules.Route(method, target!, Token, _files.Count, Receiving);
        switch (kind)
        {
            case LanShareRules.RouteKind.Index:
                await Respond(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(IndexHtml()), method == "HEAD");
                break;
            case LanShareRules.RouteKind.Download:
                await Download(stream, _files[index], method == "HEAD", remote);
                break;
            case LanShareRules.RouteKind.Upload:
                await Upload(stream, headers!, leftover!, remote);
                break;
            default:
                await Respond(stream, 404, "text/plain", "Not found"u8.ToArray(), false);
                break;
        }
    }

    private async Task Download(NetworkStream s, SharedFile f, bool head, string remote)
    {
        if (f.IsFolder ? !Directory.Exists(f.Path) : !File.Exists(f.Path)) { await Respond(s, 410, "text/plain", "Gone"u8.ToArray(), head); return; }
        var name = f.IsFolder ? f.Name + ".zip" : f.Name;
        var disp = $"attachment; filename=\"{Ascii(name)}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}";
        if (f.IsFolder)
        {
            await WriteHead(s, 200, "application/zip", null, disp);
            if (head) return;
            using (var zip = new ZipArchive(s, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var file in Directory.EnumerateFiles(f.Path, "*", SearchOption.AllDirectories))
                    zip.CreateEntryFromFile(file, Path.GetRelativePath(f.Path, file), CompressionLevel.Fastest);
        }
        else
        {
            await using var fs = File.OpenRead(f.Path);
            await WriteHead(s, 200, "application/octet-stream", fs.Length, disp);
            if (head) return;
            await fs.CopyToAsync(s, _cts.Token);
        }
        Log($"download {remote} \"{name}\"");
    }

    private async Task Upload(NetworkStream s, Dictionary<string, string> headers, byte[] leftover, string remote)
    {
        if (!headers.TryGetValue("content-length", out var lenText) || !long.TryParse(lenText, out var len) || len < 0)
        { await Respond(s, 411, "text/plain", "Length required"u8.ToArray(), false); return; }
        if (len > LanShareRules.MaxUploadBytes) { await Respond(s, 413, "text/plain", "Upload exceeds 2 GB"u8.ToArray(), false); Log($"upload-rejected {remote} size={len}"); return; }
        var ct = headers.GetValueOrDefault("content-type") ?? "";
        var bIdx = ct.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (!ct.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) || bIdx < 0)
        { await Respond(s, 415, "text/plain", "multipart/form-data required"u8.ToArray(), false); return; }
        var boundary = ct[(bIdx + 9)..].Split(';')[0].Trim('"', ' ');
        var body = new LimitedStream(new PrefixStream(leftover, s), len);
        var saved = await MultipartReader.SaveFiles(body, boundary, _receiveDir!, _cts.Token);
        foreach (var p in saved) { Log($"upload {remote} \"{Path.GetFileName(p)}\" {new FileInfo(p).Length} bytes"); _onReceived?.Invoke(p); }
        await Respond(s, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page($"<p>Received {saved.Count} file(s).</p><p><a href=\"/{Token}/\">Back</a></p>")), false);
    }

    private string IndexHtml()
    {
        var sb = new StringBuilder("<h1>Themify Shelf</h1><ul>");
        for (int i = 0; i < _files.Count; i++)
            sb.Append($"<li><a href=\"/{Token}/f/{i}\">{WebUtility.HtmlEncode(_files[i].Name)}{(_files[i].IsFolder ? ".zip" : "")}</a></li>");
        sb.Append("</ul>");
        if (Receiving)
            sb.Append($"<h2>Send to PC</h2><form method=\"post\" action=\"/{Token}/upload\" enctype=\"multipart/form-data\"><input type=\"file\" name=\"f\" multiple> <button>Upload</button></form><p>Max 2 GB.</p>");
        return Page(sb.ToString());
    }

    private static string Page(string body) =>
        "<!doctype html><meta name=viewport content=\"width=device-width\"><title>Themify Shelf</title>" +
        "<style>body{font-family:system-ui;background:#1c1c1e;color:#f4f4f5;padding:16px}a{color:#a78bfa;font-size:18px}li{margin:12px 0}button{padding:8px 16px}</style>" + body;

    private static string Ascii(string s) => new(s.Select(c => c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_').ToArray());

    private static async Task Respond(Stream s, int code, string type, byte[] body, bool head)
    {
        await WriteHead(s, code, type, body.Length, null);
        if (!head) await s.WriteAsync(body);
    }

    private static Task WriteHead(Stream s, int code, string type, long? length, string? disposition)
    {
        var h = new StringBuilder($"HTTP/1.1 {code} {(code == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n");
        if (length is { } l) h.Append($"Content-Length: {l}\r\n");
        if (disposition is not null) h.Append($"Content-Disposition: {disposition}\r\n");
        h.Append("\r\n");
        return s.WriteAsync(Encoding.ASCII.GetBytes(h.ToString())).AsTask();
    }

    /// <summary>Reads request line + headers (max 16 KB). Returns any body bytes read past the header end.</summary>
    private static async Task<(string? method, string? target, Dictionary<string, string>? headers, byte[]? leftover)> ReadHead(Stream s, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        int n = 0, end = -1;
        while (end < 0)
        {
            if (n == buf.Length) return default;
            int r;
            try { r = await s.ReadAsync(buf.AsMemory(n), ct); } catch { return default; }
            if (r == 0) return default;
            n += r;
            end = buf.AsSpan(0, n).IndexOf("\r\n\r\n"u8);
        }
        var lines = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3) return default;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Skip(1))
        {
            var i = l.IndexOf(':');
            if (i > 0) headers[l[..i].Trim().ToLowerInvariant()] = l[(i + 1)..].Trim();
        }
        return (first[0], first[1], headers, buf[(end + 4)..n]);
    }

    private void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_log)!);
            lock (_log) File.AppendAllText(_log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch { /* logging must not break the share */ }
    }
}

/// <summary>Streaming multipart/form-data: writes each file part to a sanitised path in dir.</summary>
public static class MultipartReader
{
    public static async Task<List<string>> SaveFiles(Stream body, string boundary, string dir, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var saved = new List<string>();
        var delim = Encoding.ASCII.GetBytes("\r\n--" + boundary);
        var buf = new Buffered(body);
        // preamble up to and including the first boundary line
        if (!await buf.SkipPast(Encoding.ASCII.GetBytes("--" + boundary), ct)) return saved;
        while (true)
        {
            var after = await buf.ReadLine(ct);           // "" after boundary, or "--" at the end
            if (after is null || after.StartsWith("--")) break;
            string? filename = null;
            for (var line = await buf.ReadLine(ct); !string.IsNullOrEmpty(line); line = await buf.ReadLine(ct))
            {
                if (!line.StartsWith("Content-Disposition", StringComparison.OrdinalIgnoreCase)) continue;
                var i = line.IndexOf("filename=\"", StringComparison.OrdinalIgnoreCase);
                if (i >= 0) filename = line[(i + 10)..].Split('"')[0];
            }
            if (filename is { Length: > 0 })
            {
                var path = LanShareRules.ResolveUploadPath(dir, filename);
                bool ok;
                await using (var fs = File.Create(path)) ok = await buf.CopyUntil(delim, fs, ct);
                if (ok) saved.Add(path); else { File.Delete(path); break; }
            }
            else if (!await buf.CopyUntil(delim, Stream.Null, ct)) break;
        }
        return saved;
    }

    private sealed class Buffered(Stream s)
    {
        private readonly byte[] _buf = new byte[64 * 1024];
        private int _start, _end;

        private async Task<bool> Fill(CancellationToken ct)
        {
            if (_start > 0) { Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start); _end -= _start; _start = 0; }
            if (_end == _buf.Length) return false;
            var r = await s.ReadAsync(_buf.AsMemory(_end), ct);
            _end += r;
            return r > 0;
        }

        public async Task<string?> ReadLine(CancellationToken ct)
        {
            while (true)
            {
                var i = _buf.AsSpan(_start, _end - _start).IndexOf("\r\n"u8);
                if (i >= 0) { var line = Encoding.UTF8.GetString(_buf, _start, i); _start += i + 2; return line; }
                if (!await Fill(ct)) return null;
            }
        }

        private int Find(byte[] marker) => _buf.AsSpan(_start, _end - _start).IndexOf(marker);

        public async Task<bool> SkipPast(byte[] marker, CancellationToken ct) => await CopyUntil(marker, Stream.Null, ct);

        /// <summary>Copies bytes to dst until marker; consumes the marker. False if the stream ended first.</summary>
        public async Task<bool> CopyUntil(byte[] marker, Stream dst, CancellationToken ct)
        {
            while (true)
            {
                var i = Find(marker);
                if (i >= 0) { await dst.WriteAsync(_buf.AsMemory(_start, i), ct); _start += i + marker.Length; return true; }
                var safe = Math.Max(0, _end - _start - marker.Length + 1); // keep a possible partial marker
                if (safe > 0) { await dst.WriteAsync(_buf.AsMemory(_start, safe), ct); _start += safe; }
                if (!await Fill(ct)) return false;
            }
        }
    }
}

internal sealed class PrefixStream(byte[] prefix, Stream inner) : Stream
{
    private int _pos;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_pos < prefix.Length)
        {
            var n = Math.Min(buffer.Length, prefix.Length - _pos);
            prefix.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        return await inner.ReadAsync(buffer, ct);
    }
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { } public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

/// <summary>Never reads past Content-Length, so a lying client can't push more than the declared (capped) size.</summary>
internal sealed class LimitedStream(Stream inner, long limit) : Stream
{
    private long _left = limit;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_left <= 0) return 0;
        var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], ct);
        _left -= n;
        return n;
    }
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { } public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
