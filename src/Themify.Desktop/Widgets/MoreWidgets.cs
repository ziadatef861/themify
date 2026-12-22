using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Themify.Core.Services;
using Themify.Desktop.Launcher;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Widgets;

/// <summary>Read-only access to productivity.db (owned by the productivity utility).</summary>
internal static class ProductivityData
{
    public static T Read<T>(Func<SqliteConnection, T> q)
    {
        if (!File.Exists(ThemifyPaths.ProductivityDb)) throw new FileNotFoundException("No productivity data yet — enable Productivity in Themify first.");
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ThemifyPaths.ProductivityDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        return q(c);
    }

    public static string Explain(Exception e) => e switch
    {
        FileNotFoundException f => f.Message,
        SqliteException s when s.Message.Contains("no such table") => "Productivity data has not been created yet.",
        _ => "Productivity data unavailable: " + e.Message,
    };
}

// ---------------- World clock ----------------
internal sealed class WorldClockWidget : WidgetContent
{
    readonly StackPanel _rows = new() { Spacing = 6 };
    List<string> Zones => (I.Config["zones"] as JsonArray)?.Select(n => (string?)n).OfType<string>().ToList() is { Count: > 0 } z ? z : [TimeZoneInfo.Local.Id, "UTC"];

    public override FrameworkElement Build() { var p = new StackPanel { Spacing = 8 }; Header(p, "", "World clock"); p.Children.Add(_rows); Tick(DateTime.Now); return p; }

    public override void Tick(DateTime now)
    {
        if (now.Second != 0 && _rows.Children.Count > 0) return;
        _rows.Children.Clear();
        foreach (var id in Zones)
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz)) continue;
            var t = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, tz);
            var day = t.Date == DateTime.Today ? "" : t.Date > DateTime.Today ? " +1" : " −1";
            var name = tz.Id == TimeZoneInfo.Local.Id ? "Local" : tz.Id == "UTC" ? "UTC" : tz.StandardName.Replace(" Standard Time", "");
            _rows.Children.Add(Fill(Col(0, T(name, 13), T($"UTC{(t.Offset >= TimeSpan.Zero ? "+" : "−")}{t.Offset:hh\\:mm}{day}", 11, true)), T(t.ToString("t", CultureInfo.CurrentCulture), 22, weight: FontWeights.SemiBold)));
        }
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu()
    {
        var add = new MenuFlyoutSubItem { Text = "Add time zone" };
        foreach (var grp in TimeZoneInfo.GetSystemTimeZones().GroupBy(z => z.BaseUtcOffset))
        {
            var sub = new MenuFlyoutSubItem { Text = $"UTC{(grp.Key >= TimeSpan.Zero ? "+" : "−")}{grp.Key:hh\\:mm}" };
            foreach (var z in grp) sub.Items.Add(Item(z.DisplayName, () => { var zs = Zones; if (!zs.Contains(z.Id)) zs.Add(z.Id); I.Config["zones"] = new JsonArray(zs.Select(x => (JsonNode)x).ToArray()); Save(); Rebuild(); }));
            add.Items.Add(sub);
        }
        var remove = new MenuFlyoutSubItem { Text = "Remove time zone" };
        foreach (var id in Zones) remove.Items.Add(Item(id, () => { var zs = Zones; zs.Remove(id); I.Config["zones"] = new JsonArray(zs.Select(x => (JsonNode)x).ToArray()); Save(); Rebuild(); }));
        return [add, remove];
    }
}

// ---------------- Countdown ----------------
internal sealed class CountdownWidget : WidgetContent
{
    TextBlock? _big, _sub;
    DateTime? Target => DateTime.TryParse(S("target"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;

    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 6 };
        if (Target is not { } target)
        {
            Header(p, "", "Countdown");
            var title = PlainTextBox("", "What are you counting down to?", false);
            var date = new CalendarDatePicker { PlaceholderText = "Pick a date", HorizontalAlignment = HorizontalAlignment.Stretch };
            var ok = new Button { Content = "Start countdown" };
            ok.Click += (_, _) =>
            {
                if (date.Date is not { } d) return;
                I.Config["title"] = title.Text.Trim(); I.Config["target"] = d.Date.ToString("O", CultureInfo.InvariantCulture);
                Save(); Rebuild();
            };
            p.Children.Add(title); p.Children.Add(date); p.Children.Add(ok);
            return p;
        }
        p.Children.Add(T(S("title") is { Length: > 0 } t ? t : target.ToString("D", CultureInfo.CurrentCulture), 14, true));
        _big = T("", 48, weight: FontWeights.SemiBold);
        _sub = T("", 13, true);
        p.Children.Add(_big); p.Children.Add(_sub);
        Tick(DateTime.Now);
        return p;
    }

    public override void Tick(DateTime now)
    {
        if (_big is null || Target is not { } t) return;
        var left = t.Date - now;
        if (left <= TimeSpan.Zero) { _big.Text = "Today"; _sub!.Text = t.Date == now.Date ? "It's here" : $"{(int)-left.TotalDays} days ago"; return; }
        _big.Text = left.TotalDays >= 1 ? $"{(int)Math.Ceiling(left.TotalDays)} days" : $"{left.Hours}h {left.Minutes}m";
        _sub!.Text = t.ToString("dddd, d MMMM yyyy", CultureInfo.CurrentCulture);
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu() => [Item("Change date…", () => { I.Config.Remove("target"); Save(); Rebuild(); })];
}

// ---------------- Sunrise / sunset ----------------
internal sealed class SunWidget : WidgetContent
{
    DateOnly _day;
    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 6 };
        Header(p, "", "Sunrise & sunset");
        if (SunCalc.ParseLatLon(S("latlon")) is not { } ll)
        {
            p.Children.Add(T("Enter latitude, longitude (computed on this PC, no network)", 12, true).With(t => t.TextWrapping = TextWrapping.Wrap));
            var box = PlainTextBox("", "e.g. 52.37, 4.89", false);
            box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter && SunCalc.ParseLatLon(box.Text) is not null) { I.Config["latlon"] = box.Text.Trim(); Save(); Rebuild(); } };
            p.Children.Add(box);
            return p;
        }
        _day = DateOnly.FromDateTime(DateTime.Now);
        var (rise, set, up) = SunCalc.Times(_day, ll.Lat, ll.Lon);
        string L(DateTime? d) => d?.ToLocalTime().ToString("t", CultureInfo.CurrentCulture) ?? "—";
        if (rise is null) p.Children.Add(T(up ? "Sun up all day" : "Sun down all day", 20, weight: FontWeights.SemiBold));
        else
        {
            p.Children.Add(Row(10, Glyph("", 20, Th.Accent), T(L(rise), 28, weight: FontWeights.SemiBold)));
            p.Children.Add(Row(10, Glyph("", 20, Th.Accent), T(L(set), 28, weight: FontWeights.SemiBold)));
            p.Children.Add(T($"Daylight {(set!.Value - rise.Value):h\\h\\ mm\\m}", 12, true));
        }
        return p;
    }

    public override void Tick(DateTime now) { if (DateOnly.FromDateTime(now) != _day && _day != default) Rebuild(); }
    public override IEnumerable<MenuFlyoutItemBase> Menu() => [Item("Change location…", () => { I.Config.Remove("latlon"); Save(); Rebuild(); })];
}

// ---------------- Disk usage ----------------
internal sealed class DiskWidget : WidgetContent
{
    readonly StackPanel _rows = new() { Spacing = 8 };
    public override FrameworkElement Build() { var p = new StackPanel { Spacing = 8 }; Header(p, "", "Disks"); p.Children.Add(_rows); Refresh(); return p; }

    void Refresh()
    {
        _rows.Children.Clear();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Take(4))
        {
            const double gb = 1024.0 * 1024 * 1024;
            var used = (d.TotalSize - d.TotalFreeSpace) / gb;
            _rows.Children.Add(Col(4, Fill(T(d.Name.TrimEnd('\\') + " " + d.VolumeLabel, 13, true), T($"{used:0} / {d.TotalSize / gb:0} GB", 13, weight: FontWeights.SemiBold)),
                new ProgressBar { Maximum = 1, Value = used / (d.TotalSize / gb), Foreground = Th.Accent, Background = Th.Surface, MinHeight = 6 }));
        }
    }

    public override void Tick(DateTime now) { if (now.Second == 30) Refresh(); }
}

// ---------------- Uptime ----------------
internal sealed class UptimeWidget : WidgetContent
{
    TextBlock? _t, _since;
    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 4 };
        Header(p, "", "Uptime");
        _t = T("", 34, weight: FontWeights.SemiBold); _since = T("", 12, true);
        p.Children.Add(_t); p.Children.Add(_since);
        Tick(DateTime.Now);
        return p;
    }
    public override void Tick(DateTime now)
    {
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        _t!.Text = up.TotalDays >= 1 ? $"{(int)up.TotalDays}d {up.Hours}h {up.Minutes}m" : $"{up.Hours}h {up.Minutes}m";
        _since!.Text = "Since " + (now - up).ToString("g", CultureInfo.CurrentCulture);
    }
}

// ---------------- Bluetooth battery (BLE Battery Service) ----------------
internal sealed class BluetoothBatteryWidget : WidgetContent
{
    readonly StackPanel _rows = new() { Spacing = 6 };
    bool _busy;
    DateTime _next;

    public override FrameworkElement Build() { var p = new StackPanel { Spacing = 8 }; Header(p, "", "Bluetooth battery"); p.Children.Add(_rows); _rows.Children.Add(T("Reading…", 12, true)); return p; }

    public override void Tick(DateTime now) { if (now >= _next) { _next = now.AddMinutes(1); _ = Refresh(); } }

    async Task Refresh()
    {
        if (_busy) return;
        _busy = true;
        var rows = new List<(string, int)>();
        string? reason = null;
        try
        {
            var devices = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected));
            foreach (var di in devices.Take(6))
            {
                using var dev = await Windows.Devices.Bluetooth.BluetoothLEDevice.FromIdAsync(di.Id);
                if (dev is null) continue;
                var svc = await dev.GetGattServicesForUuidAsync(Windows.Devices.Bluetooth.GenericAttributeProfile.GattServiceUuids.Battery, Windows.Devices.Bluetooth.BluetoothCacheMode.Uncached);
                if (svc.Status != Windows.Devices.Bluetooth.GenericAttributeProfile.GattCommunicationStatus.Success || svc.Services.Count == 0) continue;
                using var s = svc.Services[0];
                var ch = await s.GetCharacteristicsForUuidAsync(Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristicUuids.BatteryLevel);
                if (ch.Characteristics.Count == 0) continue;
                var v = await ch.Characteristics[0].ReadValueAsync(Windows.Devices.Bluetooth.BluetoothCacheMode.Uncached);
                if (v.Status != Windows.Devices.Bluetooth.GenericAttributeProfile.GattCommunicationStatus.Success) continue;
                var reader = Windows.Storage.Streams.DataReader.FromBuffer(v.Value);
                rows.Add((dev.Name, reader.ReadByte()));
            }
            if (devices.Count == 0) reason = "No connected Bluetooth LE devices.";
            else if (rows.Count == 0) reason = "Connected devices don't expose a readable BLE Battery Service (classic Bluetooth headsets are not readable here).";
        }
        catch (Exception e) { reason = "Unavailable: " + e.Message; }
        finally { _busy = false; }
        _rows.Children.Clear();
        foreach (var (name, pct) in rows) _rows.Children.Add(Fill(T(name, 13), T($"{pct}%", 16, weight: FontWeights.SemiBold)));
        if (reason is not null) _rows.Children.Add(T(reason, 12, true).With(t => t.TextWrapping = TextWrapping.Wrap));
    }
}

// ---------------- Agenda (productivity.db, read-only) ----------------
internal sealed class AgendaWidget : WidgetContent
{
    readonly StackPanel _rows = new() { Spacing = 6 };
    public override FrameworkElement Build() { var p = new StackPanel { Spacing = 8 }; Header(p, "", "Upcoming"); p.Children.Add(_rows); Refresh(); return p; }

    void Refresh()
    {
        _rows.Children.Clear();
        try
        {
            var now = DateTime.Now;
            var events = ProductivityData.Read(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT title, start_local, end_local FROM prod_events WHERE end_local >= $from AND start_local < $to ORDER BY start_local LIMIT 6";
                cmd.Parameters.AddWithValue("$from", now.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$to", now.AddDays(7).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture));
                using var r = cmd.ExecuteReader();
                var l = new List<(string, DateTime)>();
                while (r.Read()) l.Add((r.GetString(0), DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture)));
                return l;
            });
            if (events.Count == 0) _rows.Children.Add(T("Nothing in the next 7 days.", 12, true));
            foreach (var (title, start) in events)
                _rows.Children.Add(Col(0, T(title, 13, weight: FontWeights.SemiBold), T(start.Date == now.Date ? "Today " + start.ToString("t", CultureInfo.CurrentCulture) : start.ToString("ddd d MMM, t", CultureInfo.CurrentCulture), 11, true)));
        }
        catch (Exception e) { _rows.Children.Add(T(ProductivityData.Explain(e), 12, true).With(t => t.TextWrapping = TextWrapping.Wrap)); }
    }

    public override void Tick(DateTime now) { if (now.Second == 0) Refresh(); }
}

// ---------------- Focus / pomodoro (productivity.db, read-only) ----------------
internal sealed class FocusWidget : WidgetContent
{
    readonly StackPanel _p = new() { Spacing = 4 };
    public override FrameworkElement Build() { Refresh(); return _p; }

    void Refresh()
    {
        _p.Children.Clear();
        Header(_p, "", "Focus");
        try
        {
            var today = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds();
            var week = new DateTimeOffset(DateTime.Today.AddDays(-6)).ToUnixTimeMilliseconds();
            var (tc, tm, wc, wm, state) = ProductivityData.Read(c =>
            {
                (long, double) Q(long from)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(minutes),0) FROM prod_focus WHERE completed=1 AND started_utc >= $f";
                    cmd.Parameters.AddWithValue("$f", from);
                    using var r = cmd.ExecuteReader(); r.Read();
                    return (r.GetInt64(0), r.GetDouble(1));
                }
                var (a, b) = Q(today); var (x, y) = Q(week);
                using var kv = c.CreateCommand();
                kv.CommandText = "SELECT value FROM prod_kv WHERE key='pomodoro'";
                return (a, b, x, y, kv.ExecuteScalar() as string);
            });
            var phase = state is null ? null : (string?)(JsonNode.Parse(state) as JsonObject)?.FirstOrDefault(kv => kv.Key.Equals("phase", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
            _p.Children.Add(T(phase is null or "Idle" or "0" ? "Not focusing" : $"Pomodoro: {phase}", 15));
            _p.Children.Add(T($"{tm:0} min", 38, weight: FontWeights.SemiBold));
            _p.Children.Add(T($"Today · {tc} sessions   Week · {wm:0} min / {wc}", 12, true));
        }
        catch (Exception e) { _p.Children.Add(T(ProductivityData.Explain(e), 12, true).With(t => t.TextWrapping = TextWrapping.Wrap)); }
    }

    public override void Tick(DateTime now) { if (now.Second % 15 == 0) Refresh(); }
}

// ---------------- Clipboard recent (productivity.db, read-only) ----------------
internal sealed class ClipboardWidget : WidgetContent
{
    readonly StackPanel _rows = new() { Spacing = 4 };
    public override FrameworkElement Build() { var p = new StackPanel { Spacing = 8 }; Header(p, "", "Clipboard"); p.Children.Add(_rows); Refresh(); return p; }

    void Refresh()
    {
        _rows.Children.Clear();
        try
        {
            var items = ProductivityData.Read(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT text FROM clip_items WHERE kind='text' AND text IS NOT NULL ORDER BY last_used_utc DESC LIMIT 5";
                using var r = cmd.ExecuteReader();
                var l = new List<string>();
                while (r.Read()) l.Add(r.GetString(0));
                return l;
            });
            if (items.Count == 0) _rows.Children.Add(T("Clipboard history is empty.", 12, true));
            foreach (var text in items)
            {
                var b = new Button { Content = T(text.ReplaceLineEndings(" "), 12), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Background = Th.Surface, BorderThickness = new Thickness(0) };
                ToolTipService.SetToolTip(b, "Copy again");
                b.Click += (_, _) => { var dp = new Windows.ApplicationModel.DataTransfer.DataPackage(); dp.SetText(text); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp); };
                _rows.Children.Add(b);
            }
        }
        catch (Exception e) { _rows.Children.Add(T(ProductivityData.Explain(e), 12, true).With(t => t.TextWrapping = TextWrapping.Wrap)); }
    }

    public override void Tick(DateTime now) { if (now.Second % 10 == 0) Refresh(); }
}

// ---------------- Quick-launch grid ----------------
internal sealed class QuickLaunchWidget : WidgetContent
{
    List<string> Apps => (I.Config["apps"] as JsonArray)?.Select(n => (string?)n).OfType<string>().ToList() ?? [];

    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 8 };
        Header(p, "", "Quick launch");
        var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 56, ItemHeight = 56 };
        foreach (var id in Apps)
        {
            var img = new Image { Width = 32, Height = 32 };
            _ = Icon(img, id);
            var b = new Button { Content = img, Width = 50, Height = 50, Background = Th.Surface, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(12) };
            var name = Path.GetFileNameWithoutExtension(id.Split('\\').Last());
            ToolTipService.SetToolTip(b, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
            b.Click += (_, _) => { try { AppIndex.Launch(new LaunchEntry(id, name, EntryKind.App, "")); } catch (Exception e) { ToolTipService.SetToolTip(b, e.Message); } };
            grid.Children.Add(b);
        }
        p.Children.Add(grid);
        if (Apps.Count == 0) p.Children.Add(T("Right-click → Add app", 12, true));
        return p;
    }

    static async Task Icon(Image img, string id) { if (await ShellIcons.GetAsync(id, 32) is { } b) img.Source = b; }

    public override IEnumerable<MenuFlyoutItemBase> Menu()
    {
        var add = Item("Add app…", () => { });
        add.Click += async (_, _) =>
        {
            var index = await Task.Run(AppIndex.Build);
            var box = new AutoSuggestBox { PlaceholderText = "Type an app name", Width = 260 };
            box.TextChanged += (_, e) => { if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput) box.ItemsSource = Ranker.Rank(index, box.Text, x => x.Name, _ => 0, _ => false).Take(8).Select(x => x.Name).ToList(); };
            var fly = new Flyout { Content = box };
            box.QuerySubmitted += (_, e) =>
            {
                var pick = index.FirstOrDefault(x => x.Name == (e.ChosenSuggestion as string ?? box.Text));
                if (pick is null) return;
                var apps = Apps; if (!apps.Contains(pick.Id)) apps.Add(pick.Id);
                I.Config["apps"] = new JsonArray(apps.Select(a => (JsonNode)a).ToArray());
                fly.Hide(); Save(); Rebuild();
            };
            fly.ShowAt(null, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions());
        };
        var remove = new MenuFlyoutSubItem { Text = "Remove app" };
        foreach (var id in Apps) remove.Items.Add(Item(Path.GetFileNameWithoutExtension(id.Split('\\').Last()), () => { var a = Apps; a.Remove(id); I.Config["apps"] = new JsonArray(a.Select(x => (JsonNode)x).ToArray()); Save(); Rebuild(); }));
        return Apps.Count > 0 ? [add, remove] : [add];
    }
}

// ---------------- System info ----------------
internal sealed class SystemInfoWidget : WidgetContent
{
    readonly StackPanel _rows = new() { Spacing = 4 };
    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 8 };
        Header(p, "", Environment.MachineName);
        using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        var build = int.TryParse(cv?.GetValue("CurrentBuild") as string, out var b) ? b : 0;
        var product = (cv?.GetValue("ProductName") as string ?? "Windows").Replace("Windows 10", build >= 22000 ? "Windows 11" : "Windows 10");
        Add("OS", $"{product} {cv?.GetValue("DisplayVersion")} ({build}.{cv?.GetValue("UBR")})");
        Add("CPU", ((cpu?.GetValue("ProcessorNameString") as string) ?? "").Trim() + $" · {Environment.ProcessorCount} threads");
        Add("RAM", $"{Sensors.Memory().TotalGb:0} GB");
        p.Children.Add(_rows);
        _ = Gpu();
        return p;
    }

    void Add(string k, string v) => _rows.Children.Add(Col(0, T(k, 11, true), T(v, 13).With(t => t.TextWrapping = TextWrapping.Wrap)));

    async Task Gpu()
    {
        try
        {
            var names = await Task.Run(() =>
            {
                using var s = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
                return s.Get().Cast<System.Management.ManagementObject>().Select(o => (string)o["Name"]).ToList();
            });
            if (names.Count > 0) Add("GPU", string.Join(", ", names));
        }
        catch (Exception e) { Add("GPU", "Unavailable: " + e.Message); }
    }
}
