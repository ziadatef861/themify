namespace Themify.Desktop.Tests.Productivity;

/// <summary>Per-test temp folder with a productivity.db path; deleted on dispose.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "themify-prod-" + Guid.NewGuid().ToString("N"));
    public string Db => System.IO.Path.Combine(Path, "productivity.db");
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name, string content = "x")
    {
        var p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, content);
        return System.IO.Path.GetFullPath(p);
    }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}
