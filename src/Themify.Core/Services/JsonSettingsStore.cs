using System.Text.Json;
using System.Text.Json.Nodes;

namespace Themify.Core.Services;

/// <summary>
/// JSON file-backed settings. Writes are atomic; external edits raise <see cref="Changed"/> on a thread-pool thread.
/// A corrupt or schema-invalid file is moved to <c>&lt;path&gt;.bad</c> and defaults are used.
/// </summary>
public sealed class JsonSettingsStore<T> : ISettingsStore<T>, IDisposable where T : class, new()
{
    readonly string _path;
    readonly object _gate = new();
    readonly FileSystemWatcher? _watcher;
    readonly Timer _debounce;
    string? _lastText;
    T _current;

    public JsonSettingsStore(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _current = Load();
        _debounce = new Timer(_ => OnFileChanged());
        try
        {
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(_path)!, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            FileSystemEventHandler h = (_, _) => _debounce.Change(150, Timeout.Infinite);
            _watcher.Changed += h;
            _watcher.Created += h;
            _watcher.Renamed += (_, _) => _debounce.Change(150, Timeout.Infinite);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _watcher = null; // no live reload on this volume; Load/Save still work
        }
    }

    public T Current { get { lock (_gate) return _current; } }

    public event EventHandler? Changed;

    public T Load()
    {
        lock (_gate)
        {
            string? text = null;
            for (var attempt = 0; ; attempt++)
            {
                try { text = File.Exists(_path) ? File.ReadAllText(_path) : null; break; }
                catch (IOException) when (attempt < 3) { Thread.Sleep(50); } // writer still holds the file
            }
            _lastText = text;
            _current = text is null ? new T() : Parse(text) ?? Quarantine();
            return _current;
        }
    }

    public void Save(T value)
    {
        var text = JsonSerializer.Serialize(value, CoreJson.Options);
        lock (_gate)
        {
            CoreJson.WriteAtomic(_path, text);
            _lastText = text;
            _current = value;
        }
    }

    T? Parse(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            if (typeof(T) == typeof(AppSettings) && CoreJson.ValidateSettings(node).Count > 0) return null;
            return node.Deserialize<T>(CoreJson.Options);
        }
        catch (JsonException) { return null; }
    }

    T Quarantine()
    {
        try { File.Move(_path, _path + ".bad", overwrite: true); }
        catch (IOException) { /* keep running on defaults even if the backup cannot be made */ }
        catch (UnauthorizedAccessException) { }
        _lastText = null;
        return new T();
    }

    void OnFileChanged()
    {
        try
        {
            string? text;
            try { text = File.Exists(_path) ? File.ReadAllText(_path) : null; }
            catch (IOException) { _debounce.Change(150, Timeout.Infinite); return; }
            lock (_gate)
            {
                if (text == _lastText) return; // our own write, or no real change
            }
            Load();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce.Dispose();
    }
}
