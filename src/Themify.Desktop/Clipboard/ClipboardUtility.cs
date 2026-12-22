using Microsoft.UI.Dispatching;
using Themify.Core.Services;
using Themify.Desktop.Productivity.Common;
using Themify.Desktop.Runtime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Themify.Desktop.ClipboardHistory; // not ".Clipboard": would shadow the WinRT Clipboard type in Themify.Desktop.*

public sealed class ClipboardUtility : IDesktopUtility
{
    public string Id => "clipboard";
    public string DisplayName => "Clipboard Manager";
    public UtilityStatus Status { get; private set; } = UtilityStatus.Stopped;
    public string? StatusReason { get; private set; }

    internal ClipboardStore? Store { get; private set; }
    internal bool Paused { get; set; }
    internal string? LastSkip { get; private set; }
    internal Palette Palette { get; private set; } = Palette.For(null, null);

    private MessageWindow? _listener;
    private HotkeyHost? _hotkeys;
    private int _hotkeyId;
    private QuickPasteWindow? _popup;
    private DispatcherQueueTimer? _pruneTimer;
    private TimeSpan _expiry = TimeSpan.FromDays(7);
    private int _maxItems = 500;
    private long _maxImageBytes = 8L << 20;
    private bool _images = true, _files = true;
    private List<string> _excluded = new();
    private DateTime _ignoreUntilUtc;

    public static string ImageDir => Path.Combine(ThemifyPaths.Root, "clipboard");

    public void Start(UtilitySettings settings)
    {
        try
        {
            Store = new ClipboardStore();
            _listener = new MessageWindow("ClipboardListener");
            _listener.Message += (m, _, _) => { if (m == Native.WM_CLIPBOARDUPDATE) _ = CaptureAsync(); };
            if (!Native.AddClipboardFormatListener(_listener.Handle)) throw new System.ComponentModel.Win32Exception();
            _hotkeys = new HotkeyHost();
            _pruneTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _pruneTimer.Interval = TimeSpan.FromMinutes(30);
            _pruneTimer.Tick += (_, _) => Store?.Prune(DateTime.UtcNow, _expiry, _maxItems);
            _pruneTimer.Start();
            Paused = Cfg.Get(settings, "paused", false);
            Status = UtilityStatus.Running;
            Apply(settings);
        }
        catch (Exception ex)
        {
            Stop();
            Status = UtilityStatus.Failed;
            StatusReason = "Clipboard listener could not start: " + ex.Message;
        }
    }

    public void Apply(UtilitySettings s)
    {
        if (Status != UtilityStatus.Running) return;
        _expiry = TimeSpan.FromDays(Cfg.Int(s, "expirationDays", 7, 1, 3650));
        _maxItems = Cfg.Int(s, "maxItems", 500, 10, 10000);
        _maxImageBytes = Cfg.Int(s, "maxImageMB", 8, 1, 64) * (1L << 20);
        _images = Cfg.Get(s, "captureImages", true);
        _files = Cfg.Get(s, "captureFiles", true);
        _excluded = Cfg.List(s, "excludedApps");
        Palette = Palette.For(s.Preset, Cfg.Get<string?>(s, "accent", null));
        _hotkeys!.Unregister(_hotkeyId);
        StatusReason = _hotkeys.Register(Cfg.Get(s, "hotkey", "Ctrl+Shift+V"), () => ShowPopup(), out _hotkeyId);
        if (StatusReason is not null) StatusReason += " Quick paste is still available from the tray.";
        Store!.Prune(DateTime.UtcNow, _expiry, _maxItems);
        _popup?.CloseForGood();
        _popup = null;
    }

    public void Stop()
    {
        if (_listener is not null) Native.RemoveClipboardFormatListener(_listener.Handle);
        _listener?.Dispose(); _listener = null;
        _hotkeys?.Dispose(); _hotkeys = null; _hotkeyId = 0;
        _pruneTimer?.Stop(); _pruneTimer = null;
        _popup?.CloseForGood(); _popup = null;
        Store?.Dispose(); Store = null;
        Status = UtilityStatus.Stopped;
        StatusReason = null;
    }

    public void Activate() => ShowPopup();

    private void ShowPopup()
    {
        if (Store is null) return;
        var target = Native.GetForegroundWindow();
        _popup ??= new QuickPasteWindow(this);
        _popup.Open(target);
    }

    private async Task CaptureAsync()
    {
        if (Store is null || _listener is null || DateTime.UtcNow < _ignoreUntilUtc) return;
        try
        {
            var cap = ClipboardReader.Read(_listener.Handle,
                (formats, owner) => ClipboardPrivacy.SkipReason(formats, owner, _excluded, Paused), _maxImageBytes, _images, _files);
            if (cap is null) return;
            if (cap.Skipped is not null) { LastSkip = cap.Skipped; return; }
            var source = Native.ProcessNameOf(Native.GetForegroundWindow());
            ClipItem item;
            if (cap.Files is not null)
            {
                var text = string.Join("\n", cap.Files);
                item = new ClipItem { Kind = ClipKind.Files, Text = text, Hash = ClipClassifier.Hash(ClipKind.Files, text) };
            }
            else if (cap.Text is not null)
            {
                var kind = ClipClassifier.Classify(cap.Text);
                item = new ClipItem { Kind = kind, Text = kind == ClipKind.Link ? cap.Text.Trim() : cap.Text, Hash = ClipClassifier.Hash(kind, cap.Text) };
            }
            else
            {
                var raw = cap.Png ?? cap.Dib!;
                var hash = ClipClassifier.Hash(ClipKind.Image, null, raw);
                if (Store.Get(hash) is null)
                {
                    var png = cap.Png ?? await ClipboardReader.DibToPngAsync(cap.Dib!);
                    if (png is null) { LastSkip = "unsupported image format"; return; }
                    if (png.Length > _maxImageBytes) { LastSkip = "image exceeds size cap"; return; }
                    Directory.CreateDirectory(ImageDir);
                    var path = Path.Combine(ImageDir, hash[..32] + ".png");
                    await File.WriteAllBytesAsync(path, png);
                    item = new ClipItem { Kind = ClipKind.Image, FilePath = path, Hash = hash };
                }
                else item = new ClipItem { Kind = ClipKind.Image, Hash = hash };
            }
            if (Store is null) return;
            item.SourceApp = source;
            Store.Add(item, DateTime.UtcNow);
            Store.Prune(DateTime.UtcNow, _expiry, _maxItems);
            LastSkip = null;
            if (_popup?.IsShown == true) _popup.Refresh();
        }
        catch (Exception ex) { LastSkip = "capture failed: " + ex.Message; }
    }

    /// <summary>Puts the item on the clipboard, then (if a target window is known) focuses it and sends Ctrl+V.</summary>
    internal async Task<string?> PasteAsync(ClipItem item, IntPtr target)
    {
        var dp = new DataPackage();
        switch (item.Kind)
        {
            case ClipKind.Text or ClipKind.Link:
                dp.SetText(item.Text ?? "");
                break;
            case ClipKind.Files:
                var storage = new List<IStorageItem>();
                foreach (var p in item.Paths)
                {
                    if (File.Exists(p)) storage.Add(await StorageFile.GetFileFromPathAsync(p));
                    else if (Directory.Exists(p)) storage.Add(await StorageFolder.GetFolderFromPathAsync(p));
                }
                if (storage.Count == 0) return "The files no longer exist.";
                dp.SetStorageItems(storage);
                break;
            case ClipKind.Image:
                if (item.FilePath is null || !File.Exists(item.FilePath)) return "The image file is missing.";
                dp.SetBitmap(RandomAccessStreamReference.CreateFromFile(await StorageFile.GetFileFromPathAsync(item.FilePath)));
                break;
        }
        _ignoreUntilUtc = DateTime.UtcNow.AddSeconds(1); // our own write must not create a duplicate (bitmap re-encodes differ)
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        try { Windows.ApplicationModel.DataTransfer.Clipboard.Flush(); } catch { /* data stays available while we run */ }
        Store?.Touch(item.Id, DateTime.UtcNow);
        if (target != IntPtr.Zero)
        {
            Native.SetForegroundWindow(target);
            await Task.Delay(120);
            Native.SendChord(0x11 /*VK_CONTROL*/, 0x56 /*V*/);
        }
        return null;
    }
}
