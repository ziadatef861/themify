using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Themify.Desktop.Shelf;
using Themify.Desktop.Tests.Productivity;

namespace Themify.Desktop.Tests.Shelf;

public class ShelfStoreTests
{
    [Fact]
    public void Collections_AndItems_PersistAcrossReopen()
    {
        using var d = new TempDir();
        var file = d.File("docs/report.pdf");
        long cid;
        using (var s = new ShelfStore(d.Db, Path.Combine(d.Path, "shelf")))
        {
            cid = s.EnsureDefault().Id;
            s.AddPath(cid, file, copyIntoStorage: false);
            s.AddPath(cid, file, copyIntoStorage: false); // duplicate reference ignored
            s.AddText(cid, "a note");
            var other = s.CreateCollection("Trip");
            s.Rename(other, "Trip photos");
        }
        using var s2 = new ShelfStore(d.Db, Path.Combine(d.Path, "shelf"));
        Assert.Equal(new[] { "Shelf", "Trip photos" }, s2.Collections().Select(c => c.Name));
        var items = s2.Items(cid);
        Assert.Equal(2, items.Count);
        Assert.Equal(file, items[0].Path);
        Assert.False(items[0].Stored);
        Assert.Equal("a note", items[1].Text);
    }

    [Fact]
    public void CopyIntoStorage_ClearDeletesCopyButKeepsOriginal()
    {
        using var d = new TempDir();
        var file = d.File("a.txt");
        var folder = Path.GetDirectoryName(d.File("dir/sub/b.txt"))!;
        using var s = new ShelfStore(d.Db, Path.Combine(d.Path, "shelf"));
        var cid = s.EnsureDefault().Id;
        var copy = s.AddPath(cid, file, copyIntoStorage: true);
        var dirCopy = s.AddPath(cid, Path.Combine(d.Path, "dir"), copyIntoStorage: true);
        Assert.True(copy.Stored);
        Assert.NotEqual(file, copy.Path);
        Assert.True(File.Exists(Path.Combine(dirCopy.Path!, "sub", "b.txt")));
        s.Clear(cid);
        Assert.False(File.Exists(copy.Path));
        Assert.False(Directory.Exists(dirCopy.Path));
        Assert.True(File.Exists(file));
        Assert.True(Directory.Exists(folder));
        Assert.Empty(s.Items(cid));
    }

    [Fact]
    public void Export_MoveUpdatesReference_CopyKeepsOriginal()
    {
        using var d = new TempDir();
        var f = d.File("src/x.txt");
        var dest = Directory.CreateDirectory(Path.Combine(d.Path, "dest")).FullName;
        using var s = new ShelfStore(d.Db, Path.Combine(d.Path, "shelf"));
        var cid = s.EnsureDefault().Id;
        var item = s.AddPath(cid, f, false);
        Assert.Empty(s.Export(new[] { item }, dest, move: false));
        Assert.True(File.Exists(f));
        Assert.Empty(s.Export(new[] { item }, dest, move: true)); // second name gets " (2)"
        Assert.False(File.Exists(f));
        Assert.Equal(Path.Combine(dest, "x (2).txt"), s.Items(cid)[0].Path);
    }

    [Fact]
    public void DeleteCollection_RemovesItems()
    {
        using var d = new TempDir();
        using var s = new ShelfStore(d.Db, Path.Combine(d.Path, "shelf"));
        var c = s.CreateCollection("tmp");
        s.AddText(c, "x");
        s.DeleteCollection(c);
        Assert.Empty(s.Items(c));
        Assert.DoesNotContain(s.Collections(), x => x.Id == c);
    }
}

public class LanShareRulesTests
{
    [Fact]
    public void Token_Is128BitHex_AndUnique()
    {
        var a = LanShareRules.NewToken();
        Assert.Matches("^[0-9a-f]{32}$", a);
        Assert.NotEqual(a, LanShareRules.NewToken());
    }

    [Fact]
    public void Route_RequiresExactToken()
    {
        var t = LanShareRules.NewToken();
        Assert.Equal(LanShareRules.RouteKind.Index, LanShareRules.Route("GET", $"/{t}/", t, 2, false).Kind);
        Assert.Equal(LanShareRules.RouteKind.NotFound, LanShareRules.Route("GET", "/", t, 2, false).Kind);
        Assert.Equal(LanShareRules.RouteKind.NotFound, LanShareRules.Route("GET", $"/{t[..31]}/", t, 2, false).Kind);
        Assert.Equal(LanShareRules.RouteKind.NotFound, LanShareRules.Route("GET", $"/{t.ToUpperInvariant()}/", t, 2, false).Kind);
        Assert.Equal(LanShareRules.RouteKind.NotFound, LanShareRules.Route("GET", $"/{LanShareRules.NewToken()}/f/0", t, 2, false).Kind);
    }

    [Theory]
    [InlineData("/f/0", LanShareRules.RouteKind.Download, 0)]
    [InlineData("/f/1", LanShareRules.RouteKind.Download, 1)]
    [InlineData("/f/2", LanShareRules.RouteKind.NotFound, -1)]
    [InlineData("/f/-1", LanShareRules.RouteKind.NotFound, -1)]
    [InlineData("/f/01", LanShareRules.RouteKind.NotFound, -1)]
    [InlineData("/f/../../windows/win.ini", LanShareRules.RouteKind.NotFound, -1)]
    [InlineData("/upload", LanShareRules.RouteKind.NotFound, -1)]
    public void Route_DownloadsOnlyByIndex(string suffix, LanShareRules.RouteKind kind, int index)
    {
        var t = LanShareRules.NewToken();
        Assert.Equal((kind, index), LanShareRules.Route("GET", $"/{t}{suffix}", t, 2, receive: true));
    }

    [Fact]
    public void Upload_OnlyWhenReceiveEnabled()
    {
        var t = LanShareRules.NewToken();
        Assert.Equal(LanShareRules.RouteKind.NotFound, LanShareRules.Route("POST", $"/{t}/upload", t, 0, false).Kind);
        Assert.Equal(LanShareRules.RouteKind.Upload, LanShareRules.Route("POST", $"/{t}/upload", t, 0, true).Kind);
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("fe80::1", false)]
    public void OnlyRfc1918Addresses(string ip, bool expected) => Assert.Equal(expected, LanShareRules.IsPrivate(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("../../evil.exe", "evil.exe")]
    [InlineData(@"..\..\Windows\System32\drivers\etc\hosts", "hosts")]
    [InlineData("C:\\Users\\x\\photo.jpg", "photo.jpg")]
    [InlineData("/etc/passwd", "passwd")]
    [InlineData("..", "upload")]
    [InlineData("", "upload")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("a<b>c|d?.png", "abcd.png")]
    [InlineData(".hidden", "hidden")]
    public void SanitizeFileName_StripsPathsAndDevices(string raw, string expected) => Assert.Equal(expected, LanShareRules.SanitizeFileName(raw));

    [Fact]
    public void ResolveUploadPath_StaysInsideFolder_AndIsUnique()
    {
        using var d = new TempDir();
        var p1 = LanShareRules.ResolveUploadPath(d.Path, "../../../x.txt");
        Assert.Equal(Path.Combine(d.Path, "x.txt"), p1);
        File.WriteAllText(p1, "1");
        Assert.Equal(Path.Combine(d.Path, "x (2).txt"), LanShareRules.ResolveUploadPath(d.Path, "x.txt"));
    }
}

/// <summary>End-to-end on loopback (bindTo overrides the private-address requirement for tests only).</summary>
public class LanShareServerTests
{
    private static LanShare Start(TempDir d, string? receiveDir, TimeSpan? life = null, Action<string>? received = null)
    {
        var f = d.File("share/hello.txt", "hello phone");
        Directory.CreateDirectory(Path.Combine(d.Path, "share", "folder"));
        File.WriteAllText(Path.Combine(d.Path, "share", "folder", "in.txt"), "zip me");
        return new LanShare(new[] { new SharedFile("hello.txt", f, false), new SharedFile("folder", Path.Combine(d.Path, "share", "folder"), true) },
            receiveDir, received, life, IPAddress.Loopback, Path.Combine(d.Path, "share.log"));
    }

    [Fact]
    public async Task Download_WithToken_WrongTokenIs404_AndLogged()
    {
        using var d = new TempDir();
        using var share = Start(d, null);
        using var http = new HttpClient();
        Assert.Equal("hello phone", await http.GetStringAsync(share.Url + "f/0"));
        var zip = await http.GetByteArrayAsync(share.Url + "f/1");
        Assert.Equal((byte)'P', zip[0]);
        var wrong = share.Url.Replace(share.Token, LanShareRules.NewToken());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(wrong + "f/0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(share.Url + "f/5")).StatusCode);
        var index = await http.GetStringAsync(share.Url);
        Assert.Contains("hello.txt", index);
        Assert.DoesNotContain("upload", index);
        share.Stop();
        var log = File.ReadAllText(Path.Combine(d.Path, "share.log"));
        Assert.Contains("download 127.0.0.1 \"hello.txt\"", log);
        Assert.DoesNotContain(share.Token, log);
    }

    [Fact]
    public async Task Upload_IsRejectedUnlessReceiving()
    {
        using var d = new TempDir();
        using var share = Start(d, null);
        using var http = new HttpClient();
        var form = new MultipartFormDataContent { { new ByteArrayContent("x"u8.ToArray()), "f", "x.txt" } };
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync(share.Url + "upload", form)).StatusCode);
    }

    [Fact]
    public async Task Upload_SanitisesTraversalNames()
    {
        using var d = new TempDir();
        var inbox = Path.Combine(d.Path, "inbox");
        var got = new List<string>();
        using var share = Start(d, inbox, received: p => { lock (got) got.Add(p); });
        using var http = new HttpClient();
        var body = new byte[300_000];
        new Random(1).NextBytes(body);
        var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(body), "f", "../../evil.bin" },
            { new ByteArrayContent("two"u8.ToArray()), "f", @"..\..\b.txt" },
        };
        var res = await http.PostAsync(share.Url + "upload", form);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(inbox, "evil.bin")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(inbox, "b.txt")));
        Assert.False(File.Exists(Path.Combine(d.Path, "evil.bin")));
        Assert.Equal(2, got.Count);
    }

    [Fact]
    public async Task Upload_OverSizeCap_Gets413WithoutReadingBody()
    {
        using var d = new TempDir();
        using var share = Start(d, Path.Combine(d.Path, "inbox"));
        var uri = new Uri(share.Url);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, uri.Port);
        var s = tcp.GetStream();
        var head = $"POST /{share.Token}/upload HTTP/1.1\r\nHost: x\r\nContent-Type: multipart/form-data; boundary=zz\r\nContent-Length: {LanShareRules.MaxUploadBytes + 1}\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head));
        var buf = new byte[256];
        var n = await s.ReadAsync(buf);
        Assert.StartsWith("HTTP/1.1 413", Encoding.ASCII.GetString(buf, 0, n));
        Assert.Empty(Directory.Exists(Path.Combine(d.Path, "inbox")) ? Directory.GetFiles(Path.Combine(d.Path, "inbox")) : Array.Empty<string>());
    }

    [Fact]
    public async Task AutoStops_AfterLifetime()
    {
        using var d = new TempDir();
        var stopped = new TaskCompletionSource();
        using var share = Start(d, null, TimeSpan.FromMilliseconds(300));
        share.Stopped += () => stopped.TrySetResult();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync(share.Url));
    }

    [Fact]
    public void DefaultLifetime_IsTenMinutes() => Assert.Equal(TimeSpan.FromMinutes(10), LanShareRules.Lifetime);
}

public class QrCodeTests
{
    [Theory]
    [InlineData("hi", 21)]
    [InlineData("http://192.168.100.200:65535/0123456789abcdef0123456789abcdef/", 33)]
    public void PicksSmallestVersion(string text, int size) => Assert.Equal(size, QrCode.Encode(text).GetLength(0));

    [Fact]
    public void HasFinderPatterns()
    {
        var m = QrCode.Encode("http://10.0.0.2:5000/abc/");
        int n = m.GetLength(0);
        foreach (var (x, y) in new[] { (0, 0), (n - 7, 0), (0, n - 7) })
        {
            for (int i = 0; i < 7; i++) { Assert.True(m[y, x + i]); Assert.True(m[y + 6, x + i]); Assert.True(m[y + i, x]); Assert.True(m[y + i, x + 6]); }
            Assert.False(m[y + 1, x + 1]);
            Assert.True(m[y + 3, x + 3]);
        }
    }
}
