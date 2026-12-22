using Themify.Core.Services;
using Themify.Desktop.Productivity.Common;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Shelf;

public sealed class ShelfUtility : IDesktopUtility
{
    public string Id => "shelf";
    public string DisplayName => "File Shelf";
    public UtilityStatus Status { get; private set; } = UtilityStatus.Stopped;
    public string? StatusReason { get; private set; }

    private ShelfStore? _store;
    private ShelfWindow? _window;
    private bool _copy;

    public void Start(UtilitySettings settings)
    {
        try
        {
            _store = new ShelfStore();
            Status = UtilityStatus.Running;
            Apply(settings);
        }
        catch (Exception ex)
        {
            Stop();
            Status = UtilityStatus.Failed;
            StatusReason = "Shelf could not start: " + ex.Message;
        }
    }

    public void Apply(UtilitySettings s)
    {
        if (Status != UtilityStatus.Running || _store is null) return;
        _copy = Cfg.Get(s, "copyIntoStorage", false);
        _window?.StopShare();
        _window?.CloseForGood();
        _window = new ShelfWindow(_store, Palette.For(s.Preset, Cfg.Get<string?>(s, "accent", null)), Cfg.Get(s, "edge", "right") == "left", () => _copy);
    }

    public void Stop()
    {
        _window?.StopShare();
        _window?.CloseForGood(); _window = null;
        _store?.Dispose(); _store = null;
        Status = UtilityStatus.Stopped;
        StatusReason = null;
    }

    public void Activate() => _window?.ExpandPinned();
}
