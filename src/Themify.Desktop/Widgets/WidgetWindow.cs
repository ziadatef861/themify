using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop.Widgets;

/// <summary>One desktop-level window per widget instance.</summary>
internal sealed class WidgetWindow : UtilityWindow
{
    WidgetInstance _i;
    WidgetContent? _content;
    readonly Action _save;
    readonly Action<string> _remove;
    readonly Grid _host = new() { RequestedTheme = ElementTheme.Dark };
    bool _closing;

    public WidgetWindow(WidgetInstance i, Action save, Action<string> remove) : base("Widget " + i.Type + " " + i.Style, WindowLayer.Desktop)
    {
        _i = i; _save = save; _remove = remove;
        Content = _host;
        EnableDrag(_host, 16, () => { _i.Placement = CapturePlacement(_i.Placement.Width, _i.Placement.Height); _save(); });
        Reload(i);
        ShowNoActivate();
    }

    public void Reload(WidgetInstance i)
    {
        _i = i;
        _content?.Dispose();
        var th = WidgetTheme.For(i);
        Acrylic = th.Acrylic;
        _content = WidgetContent.Create(i.Type, i, th, _save, () => Reload(_i), Hwnd);
        FrameworkElement body;
        try { body = _content.Build(); }
        catch (Exception e)
        {
            Runtime.Log.Error($"widget {i.Type}", e);
            body = new TextBlock { Text = $"This widget failed: {e.Message}", TextWrapping = TextWrapping.Wrap, Foreground = th.Muted };
        }
        _host.Background = th.Background;
        _host.Padding = _content.Padded ? new Thickness(18) : new Thickness(0);
        _host.Children.Clear();
        _host.Children.Add(body);
        _host.ContextFlyout = BuildMenu();
        Place(i.Placement);
        SetOpacity(i.Opacity);
        SetClickThrough(i.ClickThrough);
        SetLayer(i.Config["topmost"] is { } t && (bool)t ? WindowLayer.Topmost : WindowLayer.Desktop);
    }

    public void Tick(DateTime now)
    {
        try { _content?.Tick(now); }
        catch (Exception e) { Runtime.Log.Error($"widget tick {_i.Type}", e); }
    }

    MenuFlyout BuildMenu()
    {
        var m = new MenuFlyout();
        foreach (var x in _content!.Menu()) m.Items.Add(x);
        if (m.Items.Count > 0) m.Items.Add(new MenuFlyoutSeparator());

        var style = new MenuFlyoutSubItem { Text = "Style" };
        foreach (var (id, name) in new[] { ("glass", "Glass"), ("solid", "Solid"), ("bold", "Bold colour") })
            style.Items.Add(Radio(name, _i.Style == id, () => _i.Style = id));
        m.Items.Add(style);
        if (_i.Style != "glass")
        {
            var color = new MenuFlyoutSubItem { Text = "Colour" };
            foreach (var hex in WidgetTheme.BoldPalette)
                color.Items.Add(new MenuFlyoutItem { Text = hex, Icon = new FontIcon { Glyph = "", Foreground = Brush(hex) } }.With(x => x.Click += (_, _) => Change(() => _i.Color = hex)));
            m.Items.Add(color);
        }
        var size = new MenuFlyoutSubItem { Text = "Size" };
        var (dw, dh) = WidgetLayout.DefaultSize(_i.Type);
        foreach (var (name, f) in new[] { ("Small", 0.8), ("Medium", 1.0), ("Large", 1.3), ("Wide", 0) })
        {
            var (w, h) = f == 0 ? (dw * 1.6, dh) : (dw * f, dh * f);
            size.Items.Add(Radio(name, Math.Abs(_i.Placement.Width - w) < 1 && Math.Abs(_i.Placement.Height - h) < 1, () => { _i.Placement.Width = w; _i.Placement.Height = h; }));
        }
        m.Items.Add(size);
        var opacity = new MenuFlyoutSubItem { Text = "Opacity" };
        foreach (var o in new[] { 1.0, 0.85, 0.7, 0.5 })
            opacity.Items.Add(Radio($"{o:P0}", Math.Abs(_i.Opacity - o) < 0.01, () => _i.Opacity = o));
        m.Items.Add(opacity);
        var top = new ToggleMenuFlyoutItem { Text = "Keep above windows", IsChecked = _i.Config["topmost"] is { } t && (bool)t };
        top.Click += (_, _) => Change(() => _i.Config["topmost"] = top.IsChecked);
        m.Items.Add(top);
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(new MenuFlyoutItem { Text = "Remove widget", Icon = new FontIcon { Glyph = "" } }.With(x => x.Click += (_, _) => _remove(_i.Id)));
        return m;
    }

    RadioMenuFlyoutItem Radio(string text, bool on, Action set)
    {
        var r = new RadioMenuFlyoutItem { Text = text, IsChecked = on };
        r.Click += (_, _) => Change(set);
        return r;
    }

    void Change(Action set) { set(); _save(); Reload(_i); }

    public void CloseWidget()
    {
        if (_closing) return;
        _closing = true;
        _content?.Dispose();
        _content = null;
        Close();
    }
}
