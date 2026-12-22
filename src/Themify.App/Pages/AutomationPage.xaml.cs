using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.Pages;

/// <summary>Rule list + editor. Arg names follow AutomationEngine's documented trigger/action args.</summary>
public sealed partial class AutomationPage : Page
{
    static readonly (string Id, string Label)[] Triggers =
    {
        ("time", "At a time of day"), ("colorMode", "Windows color mode changes"), ("power", "Power source or battery"),
        ("appLaunch", "An app starts"), ("appClose", "An app closes"), ("monitor", "A monitor connects or disconnects"),
        ("fullscreen", "A full-screen app starts or ends"), ("gaming", "A game starts or ends"), ("manual", "Manually (Run now)"),
    };

    static readonly (string Id, string Label)[] Actions =
    {
        ("applyTheme", "Apply a theme"), ("toggleUtility", "Turn a desktop utility on or off"), ("setColorMode", "Set Windows color mode"),
    };

    List<AutomationRule> _rules = new();
    List<ThemeSummary> _themes = new();
    AutomationRule? _current;
    bool _dirty;

    public AutomationPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        RulesState.Set(ViewState.Loading);
        try
        {
            await AppServices.Ready;
            _themes = (await AppServices.Library.ListAsync(new ThemeQuery())).ToList();
            // Work on copies; nothing changes until Save
            _rules = AppServices.Automation.Rules.Select(Copy).ToList();
            OverrideToggle.IsOn = AppServices.Automation.ManualOverride;
            UpdateOverrideText();
            RenderList();
        }
        catch (Exception ex)
        {
            Log.Error("Automation load failed", ex);
            RulesState.Set(ViewState.Error, "Couldn't load rules", ex.Message);
        }
    }

    static AutomationRule Copy(AutomationRule r) => new()
    {
        Id = r.Id, Name = r.Name, Enabled = r.Enabled, Trigger = r.Trigger, Action = r.Action,
        TriggerArgs = new(r.TriggerArgs), ActionArgs = new(r.ActionArgs),
    };

    static Style S(string k) => (Style)Application.Current.Resources[k];

    void UpdateOverrideText() => OverrideText.Text = OverrideToggle.IsOn
        ? "All rules are paused until you turn this off."
        : "Rules run automatically. Turn on to pause every rule (for example while presenting).";

    void OnOverride(object sender, RoutedEventArgs e)
    {
        if (AppServices.Automation is null || AppServices.Automation.ManualOverride == OverrideToggle.IsOn) return;
        AppServices.Automation.ManualOverride = OverrideToggle.IsOn;
        UpdateOverrideText();
    }

    void MarkDirty() { _dirty = true; SaveButton.Content = "Save rules •"; }

    void RenderList()
    {
        var keep = _current?.Id;
        Rules.Items.Clear();
        foreach (var r in _rules)
        {
            var fired = AppServices.RuleLastFired.TryGetValue(r.Id, out var t) ? "last fired " + Format.When(t.ToUniversalTime()) : "not fired this session";
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(4, 8, 4, 8), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            row.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = r.Name.Length > 0 ? r.Name : "Untitled rule", Style = S("TfBodyText") },
                    new TextBlock { Text = $"{Label(Triggers, r.Trigger)} → {Label(Actions, r.Action)}", Style = S("TfCaptionText") },
                    new TextBlock { Text = fired, Style = S("TfCaptionText") },
                },
            });
            var badge = new StatusBadge(r.Enabled ? "Enabled" : "Disabled");
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);
            Rules.Items.Add(new ListViewItem { Content = row, Tag = r });
        }
        RulesState.Set(_rules.Count == 0 ? ViewState.Empty : ViewState.Hidden, "No rules yet", "Rules switch themes and utilities for you.", "Create a rule");
        Rules.SelectedItem = Rules.Items.Cast<ListViewItem>().FirstOrDefault(i => ((AutomationRule)i.Tag).Id == keep) ?? Rules.Items.FirstOrDefault();
        if (Rules.SelectedItem is null) { _current = null; RenderEditor(); }
    }

    static string Label((string Id, string Label)[] list, string id) => list.FirstOrDefault(x => x.Id == id).Label ?? id;

    void OnRuleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Rules.SelectedItem is ListViewItem { Tag: AutomationRule r }) { _current = r; RenderEditor(); }
    }

    void OnNew(object sender, RoutedEventArgs e) => AddRule();
    void OnNewFromEmpty(object? sender, EventArgs e) => AddRule();

    void AddRule()
    {
        var r = new AutomationRule { Name = "New rule", Trigger = "time", TriggerArgs = { ["at"] = "19:00" }, Action = "setColorMode", ActionArgs = { ["mode"] = "dark" } };
        _rules.Add(r);
        _current = r;
        MarkDirty();
        RenderList();
    }

    void RenderEditor()
    {
        Editor.Children.Clear();
        if (_current is not { } r)
        {
            Editor.Children.Add(new TextBlock { Text = "Select or create a rule.", Style = S("TfSecondaryText") });
            return;
        }
        var name = new TextBox { Header = "Name", Text = r.Name };
        name.TextChanged += (_, _) => { r.Name = name.Text; MarkDirty(); };
        name.LostFocus += (_, _) => RenderList();
        Editor.Children.Add(name);

        var enabled = new ToggleSwitch { Header = "Enabled", IsOn = r.Enabled };
        enabled.Toggled += (_, _) => { r.Enabled = enabled.IsOn; MarkDirty(); RenderList(); };
        Editor.Children.Add(enabled);

        Editor.Children.Add(new TextBlock { Text = "When", Style = S("TfSectionLabel") });
        Editor.Children.Add(Choice("Trigger", Triggers, r.Trigger, v => { r.Trigger = v; r.TriggerArgs.Clear(); MarkDirty(); RenderList(); RenderEditor(); }));
        switch (r.Trigger)
        {
            case "time":
                Editor.Children.Add(Text("Time (HH:mm, 24-hour)", r.TriggerArgs, "at", "19:00"));
                Editor.Children.Add(Text("Days (optional, e.g. Mon,Tue,Fri — empty = every day)", r.TriggerArgs, "days", ""));
                break;
            case "colorMode":
                Editor.Children.Add(Choice("Becomes", [("light", "Light"), ("dark", "Dark")], Arg(r.TriggerArgs, "mode", "dark"), v => Set(r.TriggerArgs, "mode", v)));
                break;
            case "power":
                var kind = r.TriggerArgs.ContainsKey("batteryBelow") ? "battery" : "source";
                Editor.Children.Add(Choice("Condition", [("source", "Power source changes"), ("battery", "Battery drops below a level")], kind, v =>
                {
                    r.TriggerArgs.Clear();
                    if (v == "battery") r.TriggerArgs["batteryBelow"] = "20"; else r.TriggerArgs["source"] = "battery";
                    MarkDirty(); RenderEditor();
                }));
                if (kind == "battery") Editor.Children.Add(Number("Battery below (%)", r.TriggerArgs, "batteryBelow", 20, 1, 100));
                else Editor.Children.Add(Choice("Switches to", [("battery", "Battery"), ("ac", "Plugged in")], Arg(r.TriggerArgs, "source", "battery"), v => Set(r.TriggerArgs, "source", v)));
                break;
            case "appLaunch" or "appClose":
                Editor.Children.Add(Text("Process name (e.g. code.exe)", r.TriggerArgs, "process", ""));
                break;
            case "monitor":
                Editor.Children.Add(Choice("Event", [("connect", "Connected"), ("disconnect", "Disconnected")], Arg(r.TriggerArgs, "event", "connect"), v => Set(r.TriggerArgs, "event", v)));
                break;
            case "fullscreen" or "gaming":
                Editor.Children.Add(Choice("When it", [("enter", "Starts"), ("exit", "Ends")], Arg(r.TriggerArgs, "state", "enter"), v => Set(r.TriggerArgs, "state", v)));
                break;
            case "manual":
                var run = new Button { Content = "Run now", Style = S("TfButton") };
                run.Click += async (_, _) =>
                {
                    if (_dirty && !await Ui.ConfirmAsync("Save first?", "Running uses the saved rule. Save your changes now?", "Save and run")) return;
                    Save();
                    if (AppServices.Automation is AutomationEngine engine)
                        await Ui.RunAsync("Run rule", async () =>
                        {
                            await engine.RunRuleAsync(r.Id);
                            if (engine.LastError is { } err) await Ui.ShowAsync("Rule failed", err);
                        });
                };
                Editor.Children.Add(run);
                break;
        }

        Editor.Children.Add(new TextBlock { Text = "Then", Style = S("TfSectionLabel") });
        Editor.Children.Add(Choice("Action", Actions, r.Action, v => { r.Action = v; r.ActionArgs.Clear(); MarkDirty(); RenderList(); RenderEditor(); }));
        switch (r.Action)
        {
            case "applyTheme":
                if (_themes.Count == 0) Editor.Children.Add(new TextBlock { Text = "Your library has no themes yet.", Style = S("TfSecondaryText") });
                else Editor.Children.Add(Choice("Theme", _themes.Select(t => (t.Id, t.Name)).ToArray(), Arg(r.ActionArgs, "themeId", ""), v => Set(r.ActionArgs, "themeId", v)));
                break;
            case "toggleUtility":
                Editor.Children.Add(Choice("Utility", ComponentIds.RuntimeUtilities.Select(u => (u, Components.Name(u))).ToArray(), Arg(r.ActionArgs, "utility", ""), v => Set(r.ActionArgs, "utility", v)));
                Editor.Children.Add(Choice("Turn", [("true", "On"), ("false", "Off")], Arg(r.ActionArgs, "enabled", "true"), v => Set(r.ActionArgs, "enabled", v)));
                break;
            case "setColorMode":
                Editor.Children.Add(Choice("Mode", [("dark", "Dark"), ("light", "Light")], Arg(r.ActionArgs, "mode", "dark"), v => Set(r.ActionArgs, "mode", v)));
                break;
        }

        var delete = new Button { Content = "Delete rule", Style = S("TfButton"), Margin = new Thickness(0, 12, 0, 0) };
        delete.Click += async (_, _) =>
        {
            if (!await Ui.ConfirmAsync("Delete rule?", $"“{r.Name}” is removed when you save.", "Delete", destructive: true)) return;
            _rules.Remove(r);
            _current = null;
            MarkDirty();
            RenderList();
        };
        Editor.Children.Add(delete);
    }

    static string Arg(Dictionary<string, string> args, string key, string fallback)
    {
        if (!args.ContainsKey(key) && fallback.Length > 0) args[key] = fallback; // make the shown default real
        return args.GetValueOrDefault(key, fallback);
    }

    void Set(Dictionary<string, string> args, string key, string value) { args[key] = value; MarkDirty(); }

    UIElement Choice(string header, (string Id, string Label)[] options, string current, Action<string> onChange)
    {
        var box = new ComboBox { Header = header, MinWidth = 280 };
        foreach (var (id, label) in options) box.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current);
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: string v } && v != current) { current = v; onChange(v); } };
        return box;
    }

    UIElement Text(string header, Dictionary<string, string> args, string key, string fallback)
    {
        var box = new TextBox { Header = header, Text = Arg(args, key, fallback), MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 280 };
        box.TextChanged += (_, _) => { if (box.Text.Length == 0) args.Remove(key); else args[key] = box.Text.Trim(); MarkDirty(); };
        return box;
    }

    UIElement Number(string header, Dictionary<string, string> args, string key, int fallback, int min, int max)
    {
        var n = new NumberBox { Header = header, Minimum = min, Maximum = max, Value = int.TryParse(Arg(args, key, fallback.ToString()), out var v) ? v : fallback, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 160 };
        n.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) { args[key] = ((int)e.NewValue).ToString(); MarkDirty(); } };
        return n;
    }

    void OnSave(object sender, RoutedEventArgs e) => Save();

    void Save()
    {
        if (_rules.FirstOrDefault(r => r.Trigger == "time" && !TimeSpan.TryParse(r.TriggerArgs.GetValueOrDefault("at"), out _)) is { } bad)
        {
            _ = Ui.ShowAsync("Invalid time", $"“{bad.Name}” needs a time like 19:30.");
            return;
        }
        AppServices.Automation.Save(_rules.Select(Copy).ToList());
        _dirty = false;
        SaveButton.Content = "Save rules";
        AppServices.Activity.Add("automation", $"Saved {_rules.Count} automation rules");
    }
}
