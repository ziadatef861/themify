using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Themify.Core.Services;
using Themify.Desktop.QuickControls;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Themify.Desktop.Notifications;

/// <summary>Notification Center + Quick Controls panel. History needs UserNotificationListener access.</summary>
public sealed class NotificationsUtility : IDesktopUtility
{
    public string Id => "notifications";
    public string DisplayName => "Notification Center";
    public UtilityStatus Status { get; private set; }
    public string? StatusReason { get; private set; }
    internal UtilitySettings Settings { get; private set; } = new();
    internal MicMuteController Mic { get; } = new();
    NotificationPanel? _panel;
    internal string? HistoryUnavailable { get; private set; }

    public void Start(UtilitySettings settings)
    {
        Apply(settings);
        HistoryUnavailable = Probe();
        Status = UtilityStatus.Running;
        UpdateReason();
    }

    /// <summary>Exact reason notification history cannot be read, or null when access is allowed.</summary>
    internal static string? Probe()
    {
        try
        {
            var s = UserNotificationListener.Current.GetAccessStatus();
            return s == UserNotificationListenerAccessStatus.Allowed ? null : $"Notification history: access {s} (Settings › Privacy › Notifications)";
        }
        catch (Exception e)
        {
            return $"Notification history unavailable: UserNotificationListener requires package identity with the userNotificationListener capability; this unpackaged app got {e.GetType().Name} 0x{e.HResult:X8}: {e.Message.Trim()}";
        }
    }

    internal void UpdateReason()
    {
        var parts = new List<string>();
        if (HistoryUnavailable is not null) parts.Add(HistoryUnavailable);
        parts.Add("Do Not Disturb: Unavailable (no documented API)");
        parts.Add(Mic.HotkeyUsed is { } h ? $"mic hotkey {h}" : "mic hotkey: " + Mic.HotkeyError);
        StatusReason = string.Join(" · ", parts);
    }

    public void Apply(UtilitySettings settings)
    {
        Settings = settings;
        Mic.Configure((string?)settings.Config.GetValueOrDefault("micHotkey"));
        UpdateReason();
    }

    public void Stop()
    {
        Mic.Dispose();
        _panel?.Close();
        _panel = null;
        Status = UtilityStatus.Stopped;
    }

    public void Activate()
    {
        if (_panel is null)
        {
            _panel = new NotificationPanel(this);
            _panel.Closed += (_, _) => _panel = null;
        }
        _panel.Toggle();
    }
}

internal sealed class NotificationPanel : UtilityWindow
{
    readonly NotificationsUtility _u;
    readonly StackPanel _groups = new() { Spacing = 12 };
    readonly QuickControlsPanel _quick;
    readonly HashSet<string> _expanded = [];
    readonly TextBlock _status = new() { FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };
    UserNotificationListener? _listener;
    bool _visible;

    public NotificationPanel(NotificationsUtility u) : base("Themify Notification Center", WindowLayer.Topmost)
    {
        _u = u;
        Acrylic = true;
        _quick = new QuickControlsPanel(u.Mic, () => new JsonObject(u.Settings.Config.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))));
        var clearAll = new Button { Content = "Clear all" };
        clearAll.Click += (_, _) => { try { _listener?.ClearNotifications(); } catch (Exception e) { _status.Text = e.Message; } _ = Load(); };
        var header = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        header.Children.Add(new TextBlock { Text = "Notifications", FontSize = 20, FontWeight = FontWeights.SemiBold });
        Grid.SetColumn(clearAll, 1); header.Children.Add(clearAll);
        var root = new Grid
        {
            Padding = new Thickness(16), RowSpacing = 12,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } },
        };
        root.Children.Add(header);
        Grid.SetRow(_status, 1); root.Children.Add(_status);
        var sv = new ScrollViewer { Content = _groups };
        Grid.SetRow(sv, 2); root.Children.Add(sv);
        var qTitle = new TextBlock { Text = "Quick controls", FontSize = 16, FontWeight = FontWeights.SemiBold };
        Grid.SetRow(qTitle, 3); root.Children.Add(qTitle);
        Grid.SetRow(_quick.Root, 4); root.Children.Add(_quick.Root);
        Content = root;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated && _visible) Hide(); };
    }

    public void Toggle() { if (_visible) Hide(); else Show(); }

    void Hide() { _visible = false; AppWindow.Hide(); }

    void Show()
    {
        var mon = Native.Monitors().FirstOrDefault(m => m.Primary) ?? Native.Monitors()[0];
        int w = PlacementMath.Scale(400, mon.Dpi), margin = PlacementMath.Scale(12, mon.Dpi);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(mon.Work.Right - w - margin, mon.Work.Top + margin, w, mon.Work.Height - 2 * margin));
        _visible = true;
        AppWindow.Show(true);
        Activate();
        Native.SetForegroundWindow(Hwnd);
        _ = Load();
        _ = _quick.RefreshAsync();
    }

    async Task Load()
    {
        _groups.Children.Clear();
        try
        {
            _listener ??= UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                _status.Text = $"Notification history unavailable: access {access}. Allow it in Settings › Privacy & security › Notifications.";
                return;
            }
            var list = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            _status.Text = list.Count == 0 ? "No notifications" : "";
            foreach (var g in list.GroupBy(AppName).OrderByDescending(g => g.Max(n => n.CreationTime)))
                _groups.Children.Add(Group(g.Key, g.OrderByDescending(n => n.CreationTime).ToList()));
        }
        catch (Exception e)
        {
            _status.Text = NotificationsUtility.Probe() ?? ("Notification history unavailable: " + e.Message);
        }
        // Focus/DND has no documented toggle API: stated, not faked.
        _status.Text += (_status.Text.Length > 0 ? "\n" : "") + "Do Not Disturb: Unavailable — Windows offers no documented API for third-party apps to toggle it.";
    }

    static string AppName(UserNotification n)
    {
        try { return n.AppInfo.DisplayInfo.DisplayName; } catch (Exception) { return n.AppInfo?.AppUserModelId ?? "App"; }
    }

    FrameworkElement Group(string app, List<UserNotification> items)
    {
        var expanded = _expanded.Contains(app) || items.Count == 1;
        var toggle = new Button { Content = expanded ? "Show less" : $"+{items.Count - 1} more", Padding = new Thickness(8, 2, 8, 2), FontSize = 12, Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed };
        toggle.Click += (_, _) => { if (!_expanded.Remove(app)) _expanded.Add(app); _ = Load(); };
        var clear = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Padding = new Thickness(6) };
        ToolTipService.SetToolTip(clear, $"Clear {app}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(clear, $"Clear all from {app}");
        clear.Click += (_, _) => { foreach (var n in items) Remove(n.Id); _ = Load(); };
        var header = new Grid { ColumnSpacing = 6, ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } } };
        header.Children.Add(new TextBlock { Text = app, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(toggle, 1); header.Children.Add(toggle);
        Grid.SetColumn(clear, 2); header.Children.Add(clear);
        var panel = new StackPanel { Spacing = 6, Children = { header } };
        if (expanded) foreach (var n in items) panel.Children.Add(Card(n));
        else
        {
            // collapsed stack: newest card with the edges of the next ones peeking out underneath
            var stack = new Grid();
            for (var i = Math.Min(2, items.Count - 1); i >= 1; i--)
                stack.Children.Add(new Border { Height = 20, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10 * i, 0, 10 * i, -6 * i), CornerRadius = new CornerRadius(8), Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"] });
            stack.Children.Add(Card(items[0]));
            stack.Margin = new Thickness(0, 0, 0, 12);
            panel.Children.Add(stack);
        }
        return panel;
    }

    FrameworkElement Card(UserNotification n)
    {
        var texts = new List<string>();
        try { texts = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric)?.GetTextElements().Select(t => t.Text).ToList() ?? []; }
        catch (Exception) { }
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(new TextBlock { Text = n.CreationTime.LocalDateTime.ToString("t"), FontSize = 11, Opacity = 0.6 });
        if (texts.Count > 0) body.Children.Add(new TextBlock { Text = texts[0], FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        foreach (var t in texts.Skip(1)) body.Children.Add(new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, MaxLines = 4 });
        var dismiss = new Button { Content = new FontIcon { Glyph = "", FontSize = 10 }, Padding = new Thickness(6), VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dismiss, "Dismiss");
        dismiss.Click += (_, _) => { Remove(n.Id); _ = Load(); };
        var g = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        g.Children.Add(body); Grid.SetColumn(dismiss, 1); g.Children.Add(dismiss);
        var card = new Border
        {
            Child = g, Padding = new Thickness(12), CornerRadius = new CornerRadius(8), IsTabStop = true,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateInertia, RenderTransform = new TranslateTransform(),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, string.Join(". ", texts));
        // swipe to dismiss, Delete key equivalent, click/Enter opens the app
        card.ManipulationDelta += (_, e) => { ((TranslateTransform)card.RenderTransform).X += e.Delta.Translation.X; card.Opacity = Math.Max(0.2, 1 - Math.Abs(((TranslateTransform)card.RenderTransform).X) / 300); };
        card.ManipulationCompleted += (_, e) =>
        {
            var x = ((TranslateTransform)card.RenderTransform).X;
            if (Math.Abs(x) > 110) { Remove(n.Id); _ = Load(); }
            else { ((TranslateTransform)card.RenderTransform).X = 0; card.Opacity = 1; }
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Delete) { Remove(n.Id); _ = Load(); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Enter) { Open(n); e.Handled = true; }
        };
        card.Tapped += (_, e) => { if (Math.Abs(((TranslateTransform)card.RenderTransform).X) < 4) Open(n); };
        return card;
    }

    void Remove(uint id) { try { _listener?.RemoveNotification(id); } catch (Exception e) { _status.Text = e.Message; } }

    void Open(UserNotification n)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\" + n.AppInfo.AppUserModelId) { UseShellExecute = true });
            Hide();
        }
        catch (Exception e) { _status.Text = "Could not open the app: " + e.Message; }
    }
}
