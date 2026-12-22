using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.Pages;

/// <summary>
/// Theme Editor: component tree, interactive desktop preview and a property inspector generated from engine capabilities,
/// hosted-mod setting descriptors and the theme's own runtime keys. All edits go through IThemeEditSession (undo/redo/autosave).
/// </summary>
public sealed partial class EditorPage : Page
{
    sealed record Node(string Id, string Label, bool IsComponent)
    {
        public override string ToString() => Label;
    }

    sealed record Scope(string Kind, string? Key, string Label)
    {
        public override string ToString() => Label;
    }

    IThemeEditSession? _session;
    bool _builtIn;
    string _selected = ComponentIds.Taskbar;
    Scope _scope = new("theme", null, "Whole theme (all monitors, all apps)");
    IReadOnlyList<ComponentCapability>? _caps;
    IReadOnlyList<MonitorInfo> _monitors = [];
    bool _fieldEdit;           // set while an inspector field writes, so the inspector isn't rebuilt under the user
    bool _loadingScopes;
    readonly DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(20) };
    long? _compareHistoryId;

    bool Advanced => AdvancedMode.IsChecked == true;

    public EditorPage()
    {
        InitializeComponent();
        _autosave.Tick += async (_, _) =>
        {
            if (_session is { IsDirty: true } s)
                try { await s.AutosaveDraftAsync(); SubTitle.Text = $"Draft autosaved at {DateTime.Now:HH:mm:ss}"; }
                catch (Exception ex) { Log.Error("Autosave failed", ex); }
        };
        Unloaded += (_, _) => _autosave.Stop();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        State.Set(ViewState.Loading);
        EditorRoot.Visibility = Visibility.Collapsed;
        try
        {
            await AppServices.Ready;
            var param = e.Parameter as string;
            string? presetToApply = param?.StartsWith("applyPreset:") == true ? param["applyPreset:".Length..] : null;
            string? focus = param?.StartsWith("component:") == true ? param["component:".Length..] : null;
            string? id = presetToApply is null && focus is null ? param : null;
            id ??= AppServices.Settings.Current.ActiveThemeId;
            var all = await AppServices.Library.ListAsync(new ThemeQuery(Sort: ThemeSort.LastUsed));
            id ??= all.FirstOrDefault()?.Id;
            var doc = id is null ? null : await AppServices.Library.GetAsync(id);
            if (doc is null)
            {
                State.Set(ViewState.Empty, "No theme to edit", "Create a theme or pick one in the Theme Library.", "New theme");
                return;
            }
            _builtIn = all.FirstOrDefault(t => t.Id == doc.Id)?.IsBuiltIn ?? false;
            StandardMode.IsChecked = !AppServices.Settings.Current.AdvancedEditorByDefault;
            AdvancedMode.IsChecked = AppServices.Settings.Current.AdvancedEditorByDefault;
            _monitors = await Task.Run(Win32.Monitors);
            OpenSession(doc);
            EditorRoot.Visibility = Visibility.Visible;
            State.Set(ViewState.Hidden);

            _caps = await AppServices.EngineStatus.CapabilitiesAsync();
            BuildTree();
            RebuildInspector();
            if (focus is not null) Select(focus);
            await OfferDraftAsync(doc);
            if (presetToApply is not null && AppServices.Presets.Find(presetToApply) is { } preset)
            {
                Select(preset.ComponentId);
                await ApplyPresetAsync(preset);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Editor load failed", ex);
            State.Set(ViewState.Error, "Couldn't open the editor", ex.Message);
        }
    }

    void OpenSession(ThemeDocument doc)
    {
        if (_session is not null) _session.Changed -= OnSessionChanged;
        _session = AppServices.NewEditSession(doc);
        _session.Changed += OnSessionChanged;
        _autosave.Start();
        BuiltInBar.IsOpen = _builtIn;
        LoadScopes();
        Refresh(rebuildInspector: true);
    }

    async Task OfferDraftAsync(ThemeDocument saved)
    {
        var draft = ThemeEditSession.LoadDraft(ThemifyPaths.Root, saved.Id);
        if (draft is null) return;
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        if (JsonSerializer.Serialize(draft, o) == JsonSerializer.Serialize(saved, o)) return;
        if (await Ui.ConfirmAsync("Restore unsaved draft?", $"There are autosaved edits to “{saved.Name}” that were never saved.", "Restore draft"))
            _session!.Apply(_ => draft, "Restore draft");
    }

    void OnSessionChanged(object? sender, EventArgs e) => Ui.OnUi(() => Refresh(rebuildInspector: !_fieldEdit));

    void Refresh(bool rebuildInspector)
    {
        if (_session is null) return;
        var doc = _session.Current;
        if (FocusManager.GetFocusedElement(XamlRoot) != NameBox) NameBox.Text = doc.Name;
        DirtyBadge.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(DirtyBadge, _session.IsDirty ? "Unsaved changes" : "Saved");
        DirtyBadge.Status = _session.IsDirty ? "Unsaved" : "Saved";
        SubTitle.Text = $"{(doc.Author.Length > 0 ? doc.Author + " · " : "")}{doc.Category} · {doc.Components.Count} components configured";
        UndoButton.IsEnabled = _session.CanUndo;
        RedoButton.IsEnabled = _session.CanRedo;
        Preview.MonitorDeviceId = _scope.Kind == "monitor" ? _scope.Key : null;
        Preview.Theme = null;
        Preview.Theme = doc;
        Preview.Selected = _selected;
        var conflicts = AppServices.Composer.Validate(doc);
        ConflictBar.IsOpen = conflicts.Count > 0;
        ConflictBar.Message = string.Join("\n", conflicts.Select(c => $"{c.Key}: {Components.Name(c.ComponentId)} ({c.CurrentOwner}) vs {c.IncomingOwner}"));
        if (rebuildInspector) { BuildTree(); RebuildInspector(); }
    }

    // ---------------- Tree ----------------

    void BuildTree()
    {
        if (_session is null) return;
        var doc = _session.Current;
        Tree.RootNodes.Clear();
        TreeViewNode Group(string label, IEnumerable<Node> children)
        {
            var g = new TreeViewNode { Content = new Node("", label, false), IsExpanded = true };
            foreach (var c in children) g.Children.Add(new TreeViewNode { Content = c });
            Tree.RootNodes.Add(g);
            return g;
        }
        string Mark(string id) => doc.Components.ContainsKey(id) ? "  •" : "";
        Group("Windows", ComponentIds.WindowsComponents.Select(id => new Node(id, Components.Name(id) + Mark(id), true)));
        Group("Desktop utilities", ComponentIds.RuntimeUtilities.Select(id => new Node(id, Components.Name(id) + Mark(id), true)));
        Group("Hosted mods", AppServices.Mods.Mods.Select(m => new Node(Components.ComponentForMod(m.Id) ?? "", m.Name, true)).Where(n => n.Id.Length > 0));
        foreach (var g in Tree.RootNodes)
            foreach (var n in g.Children)
                if (n.Content is Node { Id: var id } && id == _selected) { Tree.SelectedNode = n; return; }
    }

    void OnTreeInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is TreeViewNode { Content: Node { IsComponent: true, Id: { Length: > 0 } id } }) Select(id);
    }

    void OnSurfaceClicked(object? sender, string id) => Select(id);

    void Select(string id)
    {
        _selected = id;
        Preview.Selected = id;
        BuildTree();
        RebuildInspector();
    }

    // ---------------- Scopes (per-monitor / per-app) ----------------

    void LoadScopes()
    {
        if (_session is null) return;
        _loadingScopes = true;
        var doc = _session.Current;
        ScopeBox.Items.Clear();
        var theme = new Scope("theme", null, "Whole theme (all monitors, all apps)");
        ScopeBox.Items.Add(theme);
        foreach (var m in _monitors) ScopeBox.Items.Add(new Scope("monitor", m.DeviceName, "Monitor override · " + m.Label));
        foreach (var r in doc.AppRules) ScopeBox.Items.Add(new Scope("app", r.ProcessName, "App rule · " + r.ProcessName));
        ScopeBox.SelectedItem = ScopeBox.Items.Cast<Scope>().FirstOrDefault(s => s == _scope) ?? theme;
        _scope = (Scope)ScopeBox.SelectedItem;
        _loadingScopes = false;
        UpdateScopeNote();
    }

    void UpdateScopeNote()
    {
        RemoveRuleButton.IsEnabled = _scope.Kind != "theme";
        ScopeNote.Text = _scope.Kind switch
        {
            "monitor" => "Edits go to this monitor's override. Applied where the component supports per-monitor settings.",
            "app" => $"Edits apply while {_scope.Key} is in the foreground. Applied where the component supports per-app rules.",
            _ => "Edits apply everywhere.",
        };
    }

    void OnScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingScopes || ScopeBox.SelectedItem is not Scope s) return;
        _scope = s;
        UpdateScopeNote();
        Refresh(rebuildInspector: true);
    }

    async void OnAddAppRule(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var name = await Ui.PromptAsync("Per-app rule", "Process name (for example: code.exe)");
        if (name is null) return;
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";
        if (_session.Current.AppRules.Any(r => r.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))) return;
        _scope = new Scope("app", name, "App rule · " + name);
        _session.Apply(d => { d.AppRules.Add(new AppRule { ProcessName = name }); return d; }, $"Add app rule {name}");
        LoadScopes();
    }

    async void OnRemoveScope(object sender, RoutedEventArgs e)
    {
        if (_session is null || _scope.Kind == "theme") return;
        if (!await Ui.ConfirmAsync("Remove override?", $"Removes every property in “{_scope.Label}”.", "Remove", destructive: true)) return;
        var s = _scope;
        _session.Apply(d =>
        {
            if (s.Kind == "app") d.AppRules.RemoveAll(r => r.ProcessName == s.Key);
            else d.MonitorOverrides.RemoveAll(m => m.MonitorDeviceId == s.Key);
            return d;
        }, "Remove " + s.Label);
        _scope = new("theme", null, "Whole theme (all monitors, all apps)");
        LoadScopes();
    }

    Dictionary<string, ComponentConfig>? ScopeComponents(ThemeDocument d, bool create)
    {
        switch (_scope.Kind)
        {
            case "monitor":
                var mo = d.MonitorOverrides.FirstOrDefault(m => m.MonitorDeviceId == _scope.Key);
                if (mo is null && create) d.MonitorOverrides.Add(mo = new MonitorOverride { MonitorDeviceId = _scope.Key! });
                return mo?.Components;
            case "app":
                var ar = d.AppRules.FirstOrDefault(r => r.ProcessName == _scope.Key);
                if (ar is null && create) d.AppRules.Add(ar = new AppRule { ProcessName = _scope.Key! });
                return ar?.Components;
            default:
                return d.Components;
        }
    }

    // ---------------- Inspector ----------------

    JsonNode? ValueOf(string key)
    {
        var d = _session!.Current;
        if (ScopeComponents(d, false)?.GetValueOrDefault(_selected)?.Properties.TryGetValue(key, out var v) == true) return v;
        return d.Components.GetValueOrDefault(_selected)?.Properties.GetValueOrDefault(key);
    }

    string? OwnerOf(string key)
    {
        var cfg = ScopeComponents(_session!.Current, false)?.GetValueOrDefault(_selected);
        return cfg?.Ownership.GetValueOrDefault(key) ?? (cfg?.Properties.ContainsKey(key) == true ? Owners.User : null);
    }

    void SetValue(string key, JsonNode? value)
    {
        if (_session is null) return;
        var comp = _selected;
        _fieldEdit = true;
        try
        {
            if (_scope.Kind == "theme")
                _session.Apply(d => AppServices.Composer.SetUserProperty(d, comp, key, value), $"Set {key}");
            else
                _session.Apply(d =>
                {
                    var comps = ScopeComponents(d, true)!;
                    if (!comps.TryGetValue(comp, out var cfg)) comps[comp] = cfg = new ComponentConfig();
                    if (value is null) { cfg.Properties.Remove(key); cfg.Ownership.Remove(key); }
                    else { cfg.Properties[key] = value.DeepClone(); cfg.Ownership[key] = Owners.User; }
                    return d;
                }, $"Set {key} ({_scope.Label})");
        }
        catch (Exception ex) { _ = Ui.ShowAsync("Couldn't set property", ex.Message); }
        finally { _fieldEdit = false; }
    }

    Style S(string k) => (Style)Application.Current.Resources[k];

    void Section(string title, string? caption = null)
    {
        Inspector.Children.Add(new TextBlock { Text = title, Style = S("TfSectionLabel"), Margin = new Thickness(0, 16, 0, 0) });
        if (caption is not null) Inspector.Children.Add(new TextBlock { Text = caption, Style = S("TfCaptionText"), Margin = new Thickness(0, 0, 0, 4) });
    }

    void RebuildInspector()
    {
        if (_session is null) return;
        Inspector.Children.Clear();
        var doc = _session.Current;
        var meta = Components.Get(_selected);
        var cap = _caps?.FirstOrDefault(c => c.Id == _selected);
        var handled = new HashSet<string>();

        // Header
        var head = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() }, ColumnSpacing = 10 };
        head.Children.Add(new FontIcon { Glyph = meta.Glyph, FontSize = 20 });
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new TextBlock { Text = meta.Name, Style = S("TfTitleText") });
        title.Children.Add(cap is not null ? new StatusBadge(cap.DerivedStatus.ToString())
            : new TextBlock { Text = meta.Group == "Utilities" ? "Desktop runtime utility" : "Windows component", Style = S("TfCaptionText") });
        Grid.SetColumn(title, 1);
        head.Children.Add(title);
        Inspector.Children.Add(head);

        // Presets
        var presets = AppServices.Presets.ForComponent(_selected);
        Section("Preset");
        if (presets.Count == 0)
            Inspector.Children.Add(new TextBlock { Text = "No presets exist for this component yet.", Style = S("TfSecondaryText") });
        else
        {
            var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose a preset", IsEnabled = _scope.Kind == "theme" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, "Preset for " + meta.Name);
            foreach (var p in presets) box.Items.Add(new ComboBoxItem { Content = p.DisplayName, Tag = p });
            var current = doc.Components.GetValueOrDefault(_selected)?.PresetId;
            box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => ((ComponentPreset)i.Tag).Id == current);
            box.SelectionChanged += async (_, _) =>
            {
                if (box.SelectedItem is ComboBoxItem { Tag: ComponentPreset p } && p.Id != _session.Current.Components.GetValueOrDefault(_selected)?.PresetId)
                    await ApplyPresetAsync(p);
            };
            Inspector.Children.Add(box);
            if (_scope.Kind != "theme") Inspector.Children.Add(new TextBlock { Text = "Presets apply to the whole theme. Switch scope to change them.", Style = S("TfCaptionText") });
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var reset = new Button { Content = "Reset component", Style = S("TfButton") };
        reset.Click += async (_, _) =>
        {
            if (!await Ui.ConfirmAsync($"Reset {meta.Name}?", "Removes the preset and every property of this component from the theme (undo is available).", "Reset")) return;
            _session.Apply(d => AppServices.Composer.ResetComponent(d, _selected), $"Reset {meta.Name}");
        };
        actions.Children.Add(reset);
        Inspector.Children.Add(actions);

        // Native (engine)
        Section("Windows settings", "Applied by ThemifyEngine through documented Windows settings.");
        if (_caps is null)
        {
            Inspector.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Title = "Engine not running",
                Message = "Native properties are listed by ThemifyEngine. Start it from the Dashboard to edit them; preset values below still work.",
            });
        }
        else if (cap is null || cap.Properties.Count == 0)
            Inspector.Children.Add(new TextBlock { Text = "The engine exposes no native properties for this component.", Style = S("TfSecondaryText") });
        else
            foreach (var p in cap.Properties.Where(p => !p.Key.StartsWith("mod.")))
            {
                handled.Add(p.Key);
                var key = p.Key;
                var why = p.Reason ?? (p.RequiresElevation ? "Requires administrator rights." : p.RequiresRestart ? "Takes effect after sign-out or restart." : null);
                Inspector.Children.Add(FormBuilder.Typed(key, Pretty(key), p.Type, ValueOf(key), v => SetValue(key, v), Advanced,
                    new StatusBadge(p.Support.ToString()), Advanced ? $"{why} Owner: {OwnerOf(key) ?? "default"}".Trim() : why,
                    enabled: p.Support is not (SupportStatus.Unavailable or SupportStatus.Failed)));
            }

        // Hosted mods
        if (Components.ModsByComponent.TryGetValue(_selected, out var modIds))
            foreach (var modId in modIds)
            {
                var mod = AppServices.Mods.Mods.FirstOrDefault(m => m.Id == modId);
                if (mod is null) continue;
                Section($"{mod.Name} (hosted mod)", $"v{mod.Version} by {mod.Author} · status {AppServices.Mods.GetStatus(modId)}");
                foreach (var d in mod.Settings)
                {
                    // Advanced-only: raw style arrays and resource variables are long lists of XAML selectors
                    bool raw = d.Type == "array" && (d.Key.Contains("Styles", StringComparison.OrdinalIgnoreCase) || d.Key.Contains("Variables") || d.Key.Contains("Constants"));
                    var key = $"mod.{modId}.{d.Key}";
                    handled.Add(key);
                    if (raw && !Advanced) continue;
                    var cap2 = AppServices.EngineStatus.Find(_selected, key);
                    Inspector.Children.Add(FormBuilder.Field(d, ValueOf(key), v => SetValue(key, v), Advanced, key,
                        cap2 is null ? null : new StatusBadge(cap2.Support.ToString())));
                    if (Advanced && OwnerOf(key) is { } owner)
                        Inspector.Children.Add(new TextBlock { Text = "Owner: " + owner, Style = S("TfCaptionText") });
                }
                if (!Advanced && mod.Settings.Any(d => d.Type == "array"))
                    Inspector.Children.Add(new TextBlock { Text = "Raw style arrays (controlStyles, resource variables) are in Advanced mode.", Style = S("TfCaptionText") });
            }

        // Remaining keys (runtime utility config, preset-provided keys the engine didn't list)
        var cfg = ScopeComponents(doc, false)?.GetValueOrDefault(_selected);
        var rest = (cfg?.Properties.Keys ?? Enumerable.Empty<string>()).Concat(doc.Components.GetValueOrDefault(_selected)?.Properties.Keys ?? Enumerable.Empty<string>())
            .Distinct().Where(k => !handled.Contains(k)).OrderBy(k => k).ToList();
        if (rest.Count > 0 || meta.Group == "Utilities" || Advanced)
        {
            Section(meta.Group == "Utilities" ? "Runtime settings" : "Other properties",
                meta.Group == "Utilities" ? "Applied by Themify.Desktop when this utility runs." : "Keys set by presets or by hand.");
            foreach (var k in rest)
            {
                var key = k;
                var v = ValueOf(key);
                var row = FormBuilder.Typed(key, Pretty(key), FormBuilder.Kind(v), v, nv => SetValue(key, nv), Advanced,
                    description: Advanced ? "Owner: " + (OwnerOf(key) ?? "inherited from theme") : null);
                Inspector.Children.Add(row);
            }
            if (rest.Count == 0) Inspector.Children.Add(new TextBlock { Text = "No properties set.", Style = S("TfSecondaryText") });
            if (Advanced || meta.Group == "Utilities")
            {
                var add = new Button { Content = "Add property…", Style = S("TfButton"), Margin = new Thickness(0, 8, 0, 0) };
                add.Click += async (_, _) => await AddRawPropertyAsync();
                Inspector.Children.Add(add);
            }
        }
    }

    async Task AddRawPropertyAsync()
    {
        var prefix = Components.Get(_selected).Group == "Utilities" ? $"runtime.{_selected}." : "native.";
        var key = await Ui.PromptAsync("Add property", "Key (native.*, mod.<id>.*, runtime.*)", prefix);
        if (key is null) return;
        var raw = await Ui.PromptAsync("Add property", $"Value for {key} (JSON, or plain text)", "");
        if (raw is null) return;
        JsonNode? value;
        try { value = JsonNode.Parse(raw); } catch (JsonException) { value = JsonValue.Create(raw); }
        _fieldEdit = false;
        try { SetValue(key, value); RebuildInspector(); }
        catch (Exception ex) { await Ui.ShowAsync("Invalid property", ex.Message); }
    }

    static string Pretty(string key)
    {
        var name = key[(key.LastIndexOf('.') + 1)..];
        return name.Length == 0 ? key : char.ToUpper(name[0]) + System.Text.RegularExpressions.Regex.Replace(name[1..], "([a-z])([A-Z])", "$1 $2").ToLowerInvariant();
    }

    async Task ApplyPresetAsync(ComponentPreset preset)
    {
        if (_session is null) return;
        var result = AppServices.Composer.ApplyPreset(_session.Current, preset);
        var final = result.Theme;
        if (result.Conflicts.Count > 0)
        {
            var list = new StackPanel { Spacing = 6 };
            list.Children.Add(new TextBlock { Text = $"“{preset.DisplayName}” wants to change properties you edited by hand:", TextWrapping = TextWrapping.Wrap });
            foreach (var c in result.Conflicts)
                list.Children.Add(new TextBlock
                {
                    Text = $"{c.Key}\n   yours: {c.CurrentValue?.ToJsonString() ?? "—"}   preset: {c.IncomingValue?.ToJsonString() ?? "—"}",
                    FontFamily = new("Cascadia Mono,Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                });
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "Property conflicts", Content = new ScrollViewer { Content = list, MaxHeight = 360 },
                PrimaryButtonText = "Keep mine", SecondaryButtonText = "Take preset", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary, RequestedTheme = ActualTheme,
            };
            var r = await dlg.ShowAsync();
            if (r == ContentDialogResult.None) { RebuildInspector(); return; }
            if (r == ContentDialogResult.Secondary) final = AppServices.Composer.ApplyPreset(_session.Current, preset, ConflictPolicy.TakeIncoming).Theme;
        }
        _session.Apply(_ => final, $"Apply preset {preset.DisplayName}");
    }

    // ---------------- Toolbar ----------------

    void OnUndo(object sender, RoutedEventArgs e) => _session?.Undo();
    void OnRedo(object sender, RoutedEventArgs e) => _session?.Redo();
    void OnUndoKey(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { if (FocusManager.GetFocusedElement(XamlRoot) is not TextBox) { _session?.Undo(); a.Handled = true; } }
    void OnRedoKey(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { if (FocusManager.GetFocusedElement(XamlRoot) is not TextBox) { _session?.Redo(); a.Handled = true; } }
    void OnSaveKey(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs a) { a.Handled = true; OnSave(this, new RoutedEventArgs()); }

    void OnModeChanged(object sender, RoutedEventArgs e) { if (_session is not null) RebuildInspector(); }

    void OnNameCommitted(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (_session is null || name.Length == 0 || name == _session.Current.Name) return;
        _session.Apply(d => { d.Name = name; return d; }, "Rename");
    }

    async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        if (_builtIn)
        {
            var name = await Ui.PromptAsync("Save as your own theme", "Built-in themes are read-only. Name for your copy", _session.Current.Name + " (custom)");
            if (name is null) return;
            await Ui.RunAsync("Save copy", async () =>
            {
                var copy = Components.Clone(_session.Current);
                copy.Id = Guid.NewGuid().ToString("N");
                copy.Name = name;
                await AppServices.Library.SaveAsync(copy);
                AppServices.Activity.Add("editor", $"Saved {name} as a copy of a built-in theme");
                App.Window.Navigate("editor", copy.Id);
            });
            return;
        }
        if (await Ui.RunAsync("Save", () => _session.SaveAsync()))
        {
            AppServices.Activity.Add("editor", $"Saved {_session.Current.Name}");
            SubTitle.Text = $"Saved at {DateTime.Now:HH:mm:ss}";
        }
    }

    async void OnTryOn(object sender, RoutedEventArgs e) { if (_session is not null) await ThemeActions.TryOnDesktopAsync(_session.Current); }
    async void OnApply(object sender, RoutedEventArgs e) { if (_session is not null) await ThemeActions.ApplyAsync(_session.Current); }

    async void OnDuplicate(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var name = await Ui.PromptAsync("Duplicate theme", "Name", _session.Current.Name + " copy");
        if (name is null) return;
        await Ui.RunAsync("Duplicate", async () =>
        {
            var copy = Components.Clone(_session.Current);
            copy.Id = Guid.NewGuid().ToString("N");
            copy.Name = name;
            await AppServices.Library.SaveAsync(copy);
            App.Window.Navigate("editor", copy.Id);
        });
    }

    async void OnImport(object sender, RoutedEventArgs e)
    {
        var path = await Ui.PickOpenAsync(".themify");
        if (path is null) return;
        await Ui.RunAsync("Import", async () =>
        {
            var doc = await AppServices.Library.ImportAsync(path);
            App.Window.Navigate("editor", doc.Id);
        });
    }

    async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        if (_session.IsDirty && !await Ui.ConfirmAsync("Export saved version?", "Export writes the last saved version. Save first to include your current edits.", "Export saved version")) return;
        var path = await Ui.PickSaveAsync(_session.Current.Name, "Themify theme", ".themify");
        if (path is null) return;
        await Ui.RunAsync("Export", () => AppServices.Library.ExportAsync(_session.Current.Id, path));
    }

    async void OnHistory(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var id = _session.Current.Id;
        var entries = await AppServices.Library.HistoryAsync(id);
        var list = new StackPanel { Spacing = 6, MinWidth = 440 };
        ContentDialog? dlg = null;
        if (entries.Count == 0) list.Children.Add(new TextBlock { Text = "No saved versions yet. Every save adds one.", Style = S("TfSecondaryText") });
        foreach (var h in entries)
        {
            var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } } };
            row.Children.Add(new StackPanel { Children = { new TextBlock { Text = h.Summary, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = Format.When(h.SavedUtc), Style = S("TfCaptionText") } } });
            var compare = new Button { Content = "Compare", Style = S("TfButton") };
            var restore = new Button { Content = "Restore", Style = S("TfButton") };
            Grid.SetColumn(compare, 1); Grid.SetColumn(restore, 2);
            compare.Click += (_, _) => { _compareHistoryId = h.HistoryId; CompareToggle.IsChecked = true; dlg?.Hide(); _ = UpdateCompareAsync(); };
            restore.Click += async (_, _) =>
            {
                dlg?.Hide();
                if (await AppServices.Library.GetHistoryVersionAsync(id, h.HistoryId) is { } v)
                    _session.Apply(_ => v, $"Restore version from {Format.When(h.SavedUtc)}");
            };
            row.Children.Add(compare);
            row.Children.Add(restore);
            list.Children.Add(row);
        }
        dlg = new ContentDialog { XamlRoot = XamlRoot, Title = "Theme history", Content = new ScrollViewer { Content = list, MaxHeight = 420 }, CloseButtonText = "Close", RequestedTheme = ActualTheme };
        await dlg.ShowAsync();
    }

    void OnCompareToggled(object sender, RoutedEventArgs e)
    {
        if (CompareToggle.IsChecked != true) _compareHistoryId = null;
        _ = UpdateCompareAsync();
    }

    async Task UpdateCompareAsync()
    {
        bool on = CompareToggle.IsChecked == true && _session is not null;
        ComparePane.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        CompareColumn.Width = on ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        EditedLabel.Text = on ? "Edited (unsaved changes included)" : "Live preview — click a surface to edit it";
        if (!on) return;
        var id = _session!.Current.Id;
        var other = _compareHistoryId is { } hid ? await AppServices.Library.GetHistoryVersionAsync(id, hid) : await AppServices.Library.GetAsync(id);
        CompareLabel.Text = _compareHistoryId is null ? "Saved version" : "History version";
        ComparePreview.MonitorDeviceId = Preview.MonitorDeviceId;
        ComparePreview.Theme = other;
        ComparePreview.Selected = _selected;
    }

    async void OnStateAction(object? sender, EventArgs e)
    {
        var name = await Ui.PromptAsync("New theme", "Name", "My theme");
        if (name is null) return;
        await Ui.RunAsync("Create theme", async () =>
        {
            var doc = new ThemeDocument { Name = name, Author = Environment.UserName };
            await AppServices.Library.SaveAsync(doc);
            App.Window.Navigate("editor", doc.Id);
        });
    }
}
