using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Themify.Desktop.Productivity.Common;
using Windows.Graphics;
using Windows.UI;

namespace Themify.Desktop.Productivity;

/// <summary>One floating note. Text, color, position and size are persisted (debounced) as they change.</summary>
internal sealed class StickyNoteWindow : ThemedWindow
{
    public static readonly Dictionary<string, (Color Bg, Color Fg)> Colors = new()
    {
        ["yellow"] = (Ui.Hex("#FDE68A")!.Value, Ui.Hex("#1C1917")!.Value),
        ["pink"] = (Ui.Hex("#FBCFE8")!.Value, Ui.Hex("#1C1917")!.Value),
        ["green"] = (Ui.Hex("#BBF7D0")!.Value, Ui.Hex("#1C1917")!.Value),
        ["blue"] = (Ui.Hex("#BFDBFE")!.Value, Ui.Hex("#1C1917")!.Value),
        ["violet"] = (Ui.Hex("#DDD6FE")!.Value, Ui.Hex("#1C1917")!.Value),
        ["charcoal"] = (Ui.Hex("#2A2A2E")!.Value, Ui.Hex("#F4F4F5")!.Value),
    };

    public Note Note { get; }
    private readonly ProductivityStore _store;
    private readonly Action<long> _delete;
    private readonly DispatcherQueueTimer _save;
    private readonly Grid _root;
    private readonly TextBox _text;

    public StickyNoteWindow(Note note, ProductivityStore store, Palette p, Action<long> delete) : base("Sticky note", p, note.W, note.H, topmost: false)
    {
        Note = note;
        _store = store;
        _delete = delete;
        Presenter.SetBorderAndTitleBar(true, false); // thin border so the note can be resized
        Presenter.IsResizable = true;

        _root = MakeRoot();
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { Height = 32, Padding = new Thickness(6, 0, 2, 0) };
        header.Children.Add(MakeDragHandle(new Border { Background = Ui.B(Microsoft.UI.Colors.Transparent) }));
        var tools = Ui.Row(0);
        tools.HorizontalAlignment = HorizontalAlignment.Right;
        header.Children.Add(tools);
        _root.Children.Add(header);
        _text = new TextBox
        {
            Text = note.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
            Background = Ui.B(Microsoft.UI.Colors.Transparent), PlaceholderText = "Write something…", FontSize = 15, Padding = new Thickness(12, 4, 12, 12),
        };
        _text.Named("Note text");
        _text.Resources["TextControlBackgroundFocused"] = Ui.B(Microsoft.UI.Colors.Transparent);
        _text.Resources["TextControlBackgroundPointerOver"] = Ui.B(Microsoft.UI.Colors.Transparent);
        Grid.SetRow(_text, 1);
        _root.Children.Add(_text);
        Content = _root;

        _save = DispatcherQueue.CreateTimer();
        _save.Interval = TimeSpan.FromMilliseconds(600);
        _save.IsRepeating = false;
        _save.Tick += (_, _) => Persist();
        _text.TextChanged += (_, _) => { Note.Text = _text.Text; _save.Start(); };
        AppWindow.Changed += (_, e) => { if (e.DidPositionChange || e.DidSizeChange) _save.Start(); };

        tools.Children.Add(ColorButton());
        tools.Children.Add(Ui.IconButton("", "Delete note", P, () => _delete(Note.Id), 12));
        tools.Children.Add(Ui.IconButton("", "Close note", P, () => { Note.Open = false; Persist(); Hide(); }, 12));
        ApplyColor();
        if (note.X is { } x && note.Y is { } y) AppWindow.Move(new PointInt32(x, y));
    }

    private Button ColorButton()
    {
        var b = Ui.IconButton("", "Note color", P, () => { }, 12);
        var fly = new Flyout();
        var row = Ui.Row(6);
        foreach (var (name, c) in Colors)
        {
            var sw = new Button { Width = 28, Height = 28, Background = Ui.B(c.Bg), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), BorderBrush = Ui.B(P.Border) };
            sw.Named(name);
            sw.Click += (_, _) => { Note.Color = name; ApplyColor(); Persist(); fly.Hide(); };
            row.Children.Add(sw);
        }
        fly.Content = row;
        b.Flyout = fly;
        return b;
    }

    private void ApplyColor()
    {
        var (bg, fg) = Colors.GetValueOrDefault(Note.Color, Colors["yellow"]);
        _root.Background = Ui.B(bg);
        _root.RequestedTheme = Note.Color == "charcoal" ? ElementTheme.Dark : ElementTheme.Light;
        _text.Foreground = Ui.B(fg);
        foreach (var btn in ((StackPanel)((Grid)_root.Children[0]).Children[1]).Children.OfType<Button>())
            if (btn.Content is FontIcon f) f.Foreground = Ui.B(fg);
    }

    public void Persist()
    {
        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        (Note.X, Note.Y) = (pos.X, pos.Y);
        (Note.W, Note.H) = ((int)(size.Width / Scale), (int)(size.Height / Scale));
        _store.SaveNote(Note);
    }

    protected override void OnEscape() { }
}
