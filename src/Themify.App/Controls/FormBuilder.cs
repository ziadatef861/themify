using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Themify.Core.Services;

namespace Themify.App.Controls;

/// <summary>
/// Generates editors from setting descriptors: enum → ComboBox, bool → ToggleSwitch, int → NumberBox,
/// string → TextBox, arrays/objects → repeatable groups. Used by the Theme Editor, Modules and Desktop Utilities pages.
/// </summary>
public static class FormBuilder
{
    static Style S(string k) => (Style)Application.Current.Resources[k];

    public static FrameworkElement Field(ModSettingDescriptor d, JsonNode? value, Action<JsonNode?> onChanged,
        bool advanced = false, string? rawKey = null, UIElement? badge = null)
    {
        value ??= d.Default?.DeepClone();
        var editor = Editor(d, value, onChanged, advanced);
        return Row(d.Title.Length > 0 ? d.Title : d.Key, d.Description, advanced ? rawKey ?? d.Key : null, editor, badge,
            stacked: IsArray(d) || IsObject(d) || editor is ComboBox or TextBox);
    }

    /// <summary>Editor for a property known only by its type name (engine capabilities, runtime config).</summary>
    public static FrameworkElement Typed(string key, string title, string type, JsonNode? value, Action<JsonNode?> onChanged,
        bool advanced = false, UIElement? badge = null, string? description = null, bool enabled = true)
    {
        var d = new ModSettingDescriptor(key, title, description, type, null, Array.Empty<(string, string)>(), Array.Empty<ModSettingDescriptor>());
        if (value is JsonArray or JsonObject && !IsArray(d) && !IsObject(d))
            d = d with { Type = value is JsonArray ? "array" : "object" };
        var editor = Editor(d, value, onChanged, advanced);
        if (editor is Control c) c.IsEnabled = enabled;
        return Row(title, description, advanced ? key : null, editor, badge, stacked: value is JsonArray or JsonObject || editor is ComboBox or TextBox);
    }

    static bool IsArray(ModSettingDescriptor d) => d.Type.Contains("array", StringComparison.OrdinalIgnoreCase) || d.Type.EndsWith("[]");
    static bool IsObject(ModSettingDescriptor d) => d.Type.Contains("object", StringComparison.OrdinalIgnoreCase) || (!IsArray(d) && d.Children.Count > 0);

    static FrameworkElement Row(string title, string? description, string? rawKey, FrameworkElement editor, UIElement? badge, bool stacked)
    {
        var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        // Grid, not a horizontal StackPanel: the title gets a finite width and wraps instead of clipping.
        var head = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        head.Children.Add(new TextBlock { Text = title, Style = S("TfBodyText"), VerticalAlignment = VerticalAlignment.Center });
        if (badge is FrameworkElement b) { Grid.SetColumn(b, 1); b.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(b); }
        label.Children.Add(head);
        if (!string.IsNullOrWhiteSpace(description)) label.Children.Add(new TextBlock { Text = description, Style = S("TfCaptionText"), MaxLines = 3 });
        if (rawKey is not null) label.Children.Add(new TextBlock { Text = rawKey, Style = S("TfCaptionText"), FontFamily = new("Cascadia Mono,Consolas"), IsTextSelectionEnabled = true });
        AutomationProperties.SetName(editor, title);

        if (stacked)
        {
            if (editor is ComboBox or TextBox) { editor.HorizontalAlignment = HorizontalAlignment.Stretch; editor.MaxWidth = double.PositiveInfinity; }
            return new StackPanel { Spacing = 8, Padding = new Thickness(0, 6, 0, 6), Children = { label, editor } };
        }
        var g = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 6, 0, 6), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        g.Children.Add(label);
        editor.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(editor, 1);
        g.Children.Add(editor);
        return g;
    }

    static FrameworkElement Editor(ModSettingDescriptor d, JsonNode? value, Action<JsonNode?> onChanged, bool advanced)
    {
        var type = d.Type.ToLowerInvariant();
        if (d.Options.Count > 0)
        {
            var cb = new ComboBox { MinWidth = 200, MaxWidth = 320 };
            foreach (var (v, l) in d.Options) cb.Items.Add(new ComboBoxItem { Content = string.IsNullOrEmpty(l) ? v : l, Tag = v });
            var cur = Str(value);
            cb.SelectedItem = cb.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == cur);
            cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem i) onChanged(JsonValue.Create((string)i.Tag)); };
            return cb;
        }
        if (IsArray(d)) return ArrayEditor(d, value as JsonArray, onChanged, advanced);
        if (IsObject(d)) return ObjectEditor(d.Children, value as JsonObject, onChanged, advanced);
        if (type.Contains("bool"))
        {
            var t = new ToggleSwitch { IsOn = Bool(value), OnContent = "", OffContent = "", MinWidth = 0 };
            t.Toggled += (_, _) => onChanged(JsonValue.Create(t.IsOn));
            return t;
        }
        if (type.Contains("int") || type.Contains("number") || type.Contains("float") || type.Contains("double") || type == "dword")
        {
            var n = new NumberBox { Value = Num(value), MinWidth = 140, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, SmallChange = 1 };
            bool isInt = !type.Contains("float") && !type.Contains("double");
            n.ValueChanged += (_, e) =>
            {
                if (double.IsNaN(e.NewValue)) return;
                onChanged(isInt ? JsonValue.Create((long)Math.Round(e.NewValue)) : JsonValue.Create(e.NewValue));
            };
            return n;
        }
        if (type.Contains("color"))
        {
            var box = new TextBox { Text = Str(value), MinWidth = 140, PlaceholderText = "#RRGGBB" };
            var swatch = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TfStrokeStrongBrush"] };
            void Paint() => swatch.Background = Services.Accent.Parse(box.Text) is { } c ? new Microsoft.UI.Xaml.Media.SolidColorBrush(c) : null;
            Paint();
            box.LostFocus += (_, _) => { Paint(); onChanged(JsonValue.Create(box.Text)); };
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, box } };
        }
        var tb = new TextBox { Text = Str(value), MinWidth = 220, MaxWidth = 420, TextWrapping = TextWrapping.Wrap, AcceptsReturn = advanced && Str(value).Contains('\n') };
        tb.LostFocus += (_, _) => { if (tb.Text != Str(value)) { value = JsonValue.Create(tb.Text); onChanged(value); } };
        return tb;
    }

    static FrameworkElement ObjectEditor(IReadOnlyList<ModSettingDescriptor> children, JsonObject? value, Action<JsonNode?> onChanged, bool advanced)
    {
        var current = value?.DeepClone().AsObject() ?? new JsonObject();
        var panel = new StackPanel { Spacing = 2 };
        if (children.Count == 0)
        {
            foreach (var (k, v) in current.ToList())
            {
                var key = k;
                panel.Children.Add(Typed(key, key, Kind(v), v?.DeepClone(), nv => { current[key] = nv; onChanged(current.DeepClone()); }, advanced));
            }
            return panel;
        }
        foreach (var c in children)
        {
            var child = c;
            panel.Children.Add(Field(child, current[child.Key]?.DeepClone(), nv => { current[child.Key] = nv; onChanged(current.DeepClone()); }, advanced));
        }
        return panel;
    }

    static FrameworkElement ArrayEditor(ModSettingDescriptor d, JsonArray? value, Action<JsonNode?> onChanged, bool advanced)
    {
        var current = value?.DeepClone().AsArray() ?? (d.Default as JsonArray)?.DeepClone().AsArray() ?? new JsonArray();
        var host = new StackPanel { Spacing = 8 };
        bool primitive = d.Children.Count == 0 || (d.Children.Count == 1 && string.IsNullOrEmpty(d.Children[0].Key));
        var itemDescriptor = primitive
            ? (d.Children.Count == 1 ? d.Children[0] : new ModSettingDescriptor("", "", null, "string", JsonValue.Create(""), Array.Empty<(string, string)>(), Array.Empty<ModSettingDescriptor>()))
            : new ModSettingDescriptor("", "", null, "object", null, Array.Empty<(string, string)>(), d.Children);

        void Rebuild()
        {
            host.Children.Clear();
            for (int i = 0; i < current.Count; i++)
            {
                int idx = i;
                var editor = Editor(itemDescriptor, current[idx]?.DeepClone(), nv => { current[idx] = nv; onChanged(current.DeepClone()); }, advanced);
                if (primitive && editor is TextBox tbx) tbx.MinWidth = 260;
                var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 13 }, Style = S("TfIconButton"), VerticalAlignment = VerticalAlignment.Top };
                AutomationProperties.SetName(remove, $"Remove item {idx + 1}");
                ToolTipService.SetToolTip(remove, "Remove");
                remove.Click += (_, _) => { current.RemoveAt(idx); onChanged(current.DeepClone()); Rebuild(); };
                var g = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
                g.Children.Add(editor);
                Grid.SetColumn(remove, 1);
                g.Children.Add(remove);
                host.Children.Add(primitive ? g : new Border { Style = S("TfInsetCard"), Child = g });
            }
            var add = new Button { Style = S("TfButton"), Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "", FontSize = 12 }, new TextBlock { Text = "Add item" } } } };
            AutomationProperties.SetName(add, $"Add item to {(d.Title.Length > 0 ? d.Title : d.Key)}");
            add.Click += (_, _) =>
            {
                current.Add(primitive ? (itemDescriptor.Default?.DeepClone() ?? JsonValue.Create("")) : Blank(d.Children));
                onChanged(current.DeepClone());
                Rebuild();
            };
            host.Children.Add(add);
        }
        Rebuild();
        return host;
    }

    static JsonObject Blank(IReadOnlyList<ModSettingDescriptor> children)
    {
        var o = new JsonObject();
        foreach (var c in children) o[c.Key] = c.Default?.DeepClone();
        return o;
    }

    public static string Kind(JsonNode? v) => v switch
    {
        JsonArray => "array",
        JsonObject => "object",
        JsonValue jv when jv.TryGetValue<bool>(out _) => "bool",
        JsonValue jv when jv.TryGetValue<long>(out _) => "int",
        JsonValue jv when jv.TryGetValue<double>(out _) => "double",
        _ => "string",
    };

    public static string Str(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v?.ToJsonString() ?? "";
    static bool Bool(JsonNode? v) => v is JsonValue jv && (jv.TryGetValue<bool>(out var b) ? b : jv.TryGetValue<long>(out var l) && l != 0);
    static double Num(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : 0;
}
