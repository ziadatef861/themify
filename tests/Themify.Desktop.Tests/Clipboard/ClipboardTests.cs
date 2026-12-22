using Themify.Desktop.ClipboardHistory;
using Themify.Desktop.Tests.Productivity;

namespace Themify.Desktop.Tests.Clipboard;

public class ClipboardStoreTests
{
    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ClipItem Text(string s) { var k = ClipClassifier.Classify(s); return new ClipItem { Kind = k, Text = s, Hash = ClipClassifier.Hash(k, s) }; }

    [Fact]
    public void SameContent_IsDeduped_AndBumpedToTop()
    {
        using var d = new TempDir();
        using var s = new ClipboardStore(d.Db);
        var (first, added1) = s.Add(Text("hello"), T0);
        s.Add(Text("world"), T0.AddMinutes(1));
        var (again, added2) = s.Add(Text("hello"), T0.AddMinutes(2));
        Assert.True(added1);
        Assert.False(added2);
        Assert.Equal(first.Id, again.Id);
        var all = s.Search(null);
        Assert.Equal(2, all.Count);
        Assert.Equal("hello", all[0].Text);
    }

    [Fact]
    public void Expiry_RemovesOldUnpinned_KeepsPinned()
    {
        using var d = new TempDir();
        using var s = new ClipboardStore(d.Db);
        var old = s.Add(Text("old"), T0).item;
        var pinned = s.Add(Text("pinned"), T0).item;
        s.SetPinned(pinned.Id, true);
        s.Add(Text("fresh"), T0.AddDays(6));
        var removed = s.Prune(T0.AddDays(7).AddMinutes(1), TimeSpan.FromDays(7), 100);
        Assert.Equal(1, removed);
        Assert.Null(s.Get(old.Id));
        Assert.NotNull(s.Get(pinned.Id));
        Assert.Equal(2, s.Search(null).Count);
    }

    [Fact]
    public void MaxItems_KeepsNewest_AndPinnedDoNotCount()
    {
        using var d = new TempDir();
        using var s = new ClipboardStore(d.Db);
        var p = s.Add(Text("pin"), T0).item;
        s.SetPinned(p.Id, true);
        for (int i = 0; i < 5; i++) s.Add(Text("item" + i), T0.AddMinutes(i + 1));
        s.Prune(T0.AddMinutes(10), TimeSpan.FromDays(7), 3);
        var texts = s.Search(null).Select(x => x.Text).ToList();
        Assert.Equal(new[] { "pin", "item4", "item3", "item2" }, texts);
    }

    [Fact]
    public void Prune_DeletesImageFile()
    {
        using var d = new TempDir();
        using var s = new ClipboardStore(d.Db);
        var png = d.File("img.png");
        s.Add(new ClipItem { Kind = ClipKind.Image, FilePath = png, Hash = ClipClassifier.Hash(ClipKind.Image, null, new byte[] { 1 }) }, T0);
        s.Prune(T0.AddDays(8), TimeSpan.FromDays(7), 100);
        Assert.False(File.Exists(png));
    }

    [Fact]
    public void Search_MatchesTextAppAndCategory_FiltersByKindAndPinned_EscapesWildcards()
    {
        using var d = new TempDir();
        using var s = new ClipboardStore(d.Db);
        var a = Text("Quarterly report"); a.SourceApp = "WINWORD";
        s.Add(a, T0);
        s.Add(Text("https://example.com/x"), T0.AddSeconds(1));
        var c = s.Add(Text("100% done"), T0.AddSeconds(2)).item;
        s.SetCategory(c.Id, "status");
        s.SetPinned(c.Id, true);

        Assert.Single(s.Search("quarterly"));
        Assert.Single(s.Search("winword"));
        Assert.Single(s.Search("status"));
        Assert.Single(s.Search("100%"));
        Assert.Empty(s.Search("_"));
        Assert.Single(s.Search(null, "Link"));
        Assert.Single(s.Search(null, "pinned"));
        Assert.Single(s.Search(null, "cat:status"));
        Assert.Equal(new[] { "status" }, s.Categories());
        Assert.Equal("100% done", s.Search(null)[0].Text); // pinned first
    }

    [Fact]
    public void ClearAll_KeepsPinnedUnlessAsked()
    {
        using var d = new TempDir();
        using var s = new ClipboardStore(d.Db);
        s.SetPinned(s.Add(Text("keep"), T0).item.Id, true);
        s.Add(Text("drop"), T0);
        Assert.Equal(1, s.ClearAll(includePinned: false));
        Assert.Equal("keep", Assert.Single(s.Search(null)).Text);
        Assert.Equal(1, s.ClearAll(includePinned: true));
        Assert.Empty(s.Search(null));
    }

    [Fact]
    public void History_PersistsAcrossReopen()
    {
        using var d = new TempDir();
        using (var s = new ClipboardStore(d.Db)) s.Add(Text("persist me"), T0);
        using var s2 = new ClipboardStore(d.Db);
        Assert.Equal("persist me", Assert.Single(s2.Search(null)).Text);
    }
}

public class ClipboardPrivacyTests
{
    private static string? Skip(Dictionary<string, uint?> f, string? app = "notepad", bool paused = false, params string[] excluded) =>
        ClipboardPrivacy.SkipReason(f, app, excluded, paused);

    [Fact] public void PlainContent_IsCaptured() => Assert.Null(Skip(new()));
    [Fact] public void ExcludeFromMonitor_Skips() => Assert.NotNull(Skip(new() { [ClipboardPrivacy.ExcludeFormat] = null }));
    [Fact] public void ViewerIgnore_Skips() => Assert.NotNull(Skip(new() { [ClipboardPrivacy.ViewerIgnoreFormat] = null }));
    [Fact] public void HistoryZero_Skips() => Assert.NotNull(Skip(new() { [ClipboardPrivacy.HistoryFormat] = 0 }));
    [Fact] public void HistoryOne_Captures() => Assert.Null(Skip(new() { [ClipboardPrivacy.HistoryFormat] = 1 }));
    [Fact] public void CloudZero_Skips() => Assert.NotNull(Skip(new() { [ClipboardPrivacy.CloudFormat] = 0 }));
    [Fact] public void Paused_Skips() => Assert.Equal("paused", Skip(new(), paused: true));

    [Theory]
    [InlineData("KeePassXC", "keepassxc.exe")]
    [InlineData("1Password", "1password")]
    [InlineData("bitwarden", @"C:\Program Files\Bitwarden\Bitwarden.exe")]
    public void ExcludedApp_MatchesByProcessName(string process, string rule) => Assert.NotNull(Skip(new(), process, false, rule));

    [Fact] public void OtherApp_NotExcluded() => Assert.Null(Skip(new(), "notepad", false, "keepass"));
}

public class ClipClassifierTests
{
    [Theory]
    [InlineData("https://example.com/a?b=c", ClipKind.Link)]
    [InlineData("  http://x.org  ", ClipKind.Link)]
    [InlineData("mailto:a@b.c", ClipKind.Link)]
    [InlineData("see https://example.com", ClipKind.Text)]
    [InlineData("C:\\Windows", ClipKind.Text)]
    [InlineData("javascript:alert(1)", ClipKind.Text)]
    [InlineData("hello", ClipKind.Text)]
    public void Classify(string input, ClipKind expected) => Assert.Equal(expected, ClipClassifier.Classify(input));

    [Fact]
    public void LinkAndTextOfSameString_HashEqual() =>
        Assert.Equal(ClipClassifier.Hash(ClipKind.Link, "x"), ClipClassifier.Hash(ClipKind.Text, "x"));

    [Fact]
    public void BottomUp24bppDib_DecodesToTopDownBgra()
    {
        // 2x2, 24 bpp, rows padded to 8 bytes; bottom row first: blue, green / top row: red, white
        var dib = new byte[40 + 16];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(2).CopyTo(dib, 4);
        BitConverter.GetBytes(2).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)24).CopyTo(dib, 14);
        new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 0, 0, 255, 255, 255, 255, 0, 0 }.CopyTo(dib, 40);
        var px = ClipboardReader.DibToBgra(dib, out var w, out var h)!;
        Assert.Equal((2, 2), (w, h));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, px[0..4]);    // top-left red
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, px[8..12]);   // bottom-left blue
    }
}
