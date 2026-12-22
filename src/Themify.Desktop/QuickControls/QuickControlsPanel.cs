using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Win32;
using Themify.Core.Engine;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;
using Windows.Devices.Radios;

namespace Themify.Desktop.QuickControls;

/// <summary>
/// Quick Controls section of the Notification Center panel. Everything is read when the panel opens (no polling);
/// each control shows why it is disabled when the capability is not available.
/// </summary>
internal sealed class QuickControlsPanel
{
    readonly MicMuteController _mic;
    readonly Func<JsonObject?> _config;
    readonly VariableSizedWrapGrid _tiles = new() { Orientation = Orientation.Horizontal, ItemWidth = 112, ItemHeight = 76, MaximumRowsOrColumns = 3 };
    readonly Slider _bright = new() { Minimum = 0, Maximum = 100, IsThumbToolTipEnabled = false };
    readonly TextBlock _brightStatus = new() { FontSize = 11, Opacity = 0.6, TextWrapping = TextWrapping.Wrap };
    readonly Slider _vol = new() { Minimum = 0, Maximum = 100, IsThumbToolTipEnabled = false };
    readonly ToggleButton _volMute = new() { Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(8) };
    readonly TextBlock _footer = new() { FontSize = 11, Opacity = 0.6, TextWrapping = TextWrapping.Wrap };
    readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    bool _sync;
    CancellationTokenSource? _brightCts;
    public StackPanel Root { get; }

    public QuickControlsPanel(MicMuteController mic, Func<JsonObject?> config)
    {
        _mic = mic; _config = config;
        _bright.ValueChanged += (_, e) =>
        {
            if (_sync) return;
            _brightCts?.Cancel();
            var cts = _brightCts = new CancellationTokenSource();
            var v = (int)e.NewValue;
            _ = Task.Delay(150, cts.Token).ContinueWith(_ => Brightness.Set(v), cts.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default)
                .ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) DesktopServices.Post(() => _brightStatus.Text = t.Result); }, TaskScheduler.Default);
        };
        _vol.ValueChanged += (_, e) => { if (!_sync) Audio(ep => ep.Volume = (float)(e.NewValue / 100)); };
        _volMute.Click += (_, _) => Audio(ep => ep.Mute = _volMute.IsChecked == true);
        Root = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                _tiles,
                Row("", _bright), _brightStatus,
                Row(null, _vol, _volMute),
                _actions, _footer,
            },
        };
        _mic.Changed += () => DesktopServices.Post(() => _ = RefreshAsync());
    }

    static Grid Row(string? glyph, FrameworkElement main, FrameworkElement? right = null)
    {
        var g = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        if (glyph is not null) g.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, Opacity = 0.8 });
        Grid.SetColumn(main, 1); g.Children.Add(main);
        if (right is not null) { Grid.SetColumn(right, 2); g.Children.Add(right); }
        return g;
    }

    static void Audio(Action<IAudioEndpoint> a)
    {
        try { if (CoreAudio.Instance.DefaultRender() is { } ep) a(ep); }
        catch (Exception e) { Log.Error("volume", e); }
    }

    ToggleButton Tile(string glyph, string label, bool? on, string? disabledReason, Func<bool, Task<string?>> set)
    {
        var text = new TextBlock { Text = label, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var t = new ToggleButton
        {
            IsChecked = on == true, IsEnabled = disabledReason is null, Width = 106, Height = 70, CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(10, 8, 10, 8),
            Content = new StackPanel { Spacing = 8, Children = { new FontIcon { Glyph = glyph, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Left }, text } },
        };
        ToolTipService.SetToolTip(t, disabledReason ?? label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(t, label);
        t.Click += async (_, _) =>
        {
            var err = await set(t.IsChecked == true);
            if (err is not null) { t.IsChecked = !t.IsChecked; ToolTipService.SetToolTip(t, err); _footer.Text = err; }
        };
        return t;
    }

    public async Task RefreshAsync()
    {
        _tiles.Children.Clear();
        var footer = new List<string>();

        // Wi-Fi / Bluetooth (Windows.Devices.Radios)
        try
        {
            var access = await Radio.RequestAccessAsync();
            var radios = access == RadioAccessStatus.Allowed ? await Radio.GetRadiosAsync() : null;
            foreach (var (kind, glyph, label) in new[] { (RadioKind.WiFi, "", "Wi-Fi"), (RadioKind.Bluetooth, "", "Bluetooth") })
            {
                var r = radios?.FirstOrDefault(x => x.Kind == kind);
                var reason = access != RadioAccessStatus.Allowed ? $"Radio access: {access}" : r is null ? $"No {label} radio" : null;
                _tiles.Children.Add(Tile(glyph, label, r?.State == RadioState.On, reason, async on =>
                {
                    var res = await r!.SetStateAsync(on ? RadioState.On : RadioState.Off);
                    return res == RadioAccessStatus.Allowed ? null : $"{label}: access {res}";
                }));
            }
        }
        catch (Exception e)
        {
            footer.Add("Radios unavailable: " + e.Message);
            _tiles.Children.Add(Tile("", "Wi-Fi", null, "Radios unavailable: " + e.Message, _ => Task.FromResult<string?>(null)));
            _tiles.Children.Add(Tile("", "Bluetooth", null, "Radios unavailable: " + e.Message, _ => Task.FromResult<string?>(null)));
        }

        // Dark mode through the Themify engine (persist session on the colors component)
        var dark = ReadDarkMode();
        var engineReason = await EngineReason();
        _tiles.Children.Add(Tile("", "Dark mode", dark, engineReason, async on =>
        {
            try
            {
                using var c = new EngineClient();
                var light = JsonValue.Create(!on);
                var res = await c.BeginSessionAsync([new ComponentChange("colors", new Dictionary<string, JsonNode?> { ["native.appsUseLightTheme"] = light, ["native.systemUsesLightTheme"] = JsonValue.Create(!on) })], preview: false);
                return res.Failed.Count == 0 ? null : string.Join("; ", res.Failed.Select(f => $"{f.Key}: {f.Message}"));
            }
            catch (EngineException e) { return "Engine: " + e.Message; }
        }));

        // Microphone (Core Audio, all active capture endpoints)
        var mic = MicMuteController.State();
        _tiles.Children.Add(Tile("", "Mute mic", mic, mic is null ? "No active microphone" : null, _ => { _mic.Toggle(); return Task.FromResult<string?>(null); }));

        // Power mode
        var (mode, perr) = PowerMode.Get();
        var pm = Tile("", mode >= 0 ? PowerMode.Modes[mode].Name : "Power mode", mode == 2, perr, on =>
            Task.FromResult(PowerMode.Set(on ? 2 : 1)));
        _tiles.Children.Add(pm);

        // Focus / Do Not Disturb: no documented public API to toggle it
        _tiles.Children.Add(Tile("", "Do not disturb", null,
            "Unavailable: Windows has no documented public API to toggle Do Not Disturb/Focus for third-party apps (FocusSessionManager is a Limited Access Feature).", _ => Task.FromResult<string?>(null)));

        // Brightness (slow: worker thread)
        _sync = true;
        var (pct, bstatus) = await Task.Run(Brightness.Read);
        _bright.IsEnabled = pct is not null;
        _bright.Value = pct ?? 0;
        _brightStatus.Text = bstatus;

        // Volume
        try
        {
            if (CoreAudio.Instance.DefaultRender() is { } ep) { _vol.Value = Math.Round(ep.Volume * 100); _volMute.IsChecked = ep.Mute; _vol.IsEnabled = _volMute.IsEnabled = true; }
            else { _vol.IsEnabled = _volMute.IsEnabled = false; footer.Add("No audio output device"); }
        }
        catch (Exception e) { _vol.IsEnabled = _volMute.IsEnabled = false; footer.Add("Volume unavailable: " + e.Message); }
        _sync = false;

        // Battery
        if (Native.GetSystemPowerStatus(out var ps) && (ps.BatteryFlag & 128) == 0 && ps.BatteryFlag != 255)
            footer.Insert(0, $"Battery {ps.BatteryLifePercent}%{((ps.BatteryFlag & 8) != 0 ? " · charging" : ps.ACLineStatus == 1 ? " · plugged in" : "")}");
        else footer.Insert(0, "No battery");
        footer.Add("Island space: " + DesktopServices.IslandSpace());
        footer.Add(_mic.HotkeyUsed is { } h ? $"Mic mute hotkey: {h}" : "Mic mute hotkey unavailable: " + _mic.HotkeyError);
        _footer.Text = string.Join(" · ", footer);

        // Custom quick actions: utilities.notifications.config.quickActions = [{name, target, args?}]
        _actions.Children.Clear();
        foreach (var a in (_config()?["quickActions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = (string?)a["name"]; var target = (string?)a["target"];
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(target)) continue;
            var b = new Button { Content = name };
            b.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(target, (string?)a["args"] ?? "") { UseShellExecute = true }); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { _footer.Text = $"{name}: {e.Message}"; }
            };
            _actions.Children.Add(b);
        }
    }

    static bool? ReadDarkMode()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is int v ? v == 0 : null;
    }

    static async Task<string?> EngineReason()
    {
        try
        {
            using var c = new EngineClient();
            using var cts = new CancellationTokenSource(1500);
            await c.PingAsync(cts.Token);
            return null;
        }
        catch (Exception e) when (e is EngineException or OperationCanceledException or IOException or TimeoutException)
        {
            return "Disabled: the Themify engine is not running (dark mode is applied through it).";
        }
    }
}
