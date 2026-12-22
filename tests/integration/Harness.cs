using System.Diagnostics;
using Microsoft.Win32;
using Themify.Core.Engine;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Themify.Integration.Tests;

/// <summary>Locates the staged layout produced by scripts/build-all.ps1 (override with THEMIFY_STAGE_DIR).</summary>
public static class Stage
{
    public static string RepoRoot { get; } = FindRoot();
    public static string Dir => Environment.GetEnvironmentVariable("THEMIFY_STAGE_DIR") is { Length: > 0 } d
        ? d : Path.Combine(RepoRoot, "out", "Themify");

    public static string Exe(string name)
    {
        var p = Path.Combine(Dir, name);
        Assert.True(File.Exists(p), $"{p} not found. Run scripts\\build-all.ps1 first (or the owning workstream has not delivered it).");
        return p;
    }

    static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Themify.sln"))) return d.FullName;
        throw new InvalidOperationException("Themify.sln not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>
/// Throwaway THEMIFY_DATA_DIR + HKCU\Software\ThemifyTest\&lt;guid&gt; registry root + private engine pipe name.
/// Everything is removed on Dispose, including any process started through it.
/// </summary>
public sealed class Sandbox : IDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string DataDir { get; }
    public string RegRoot => $@"Software\ThemifyTest\{Id}";
    public string PipeName => $"Themify.Engine.test.{Id}";
    public string Journal => Path.Combine(DataDir, "recovery", "journal.json");
    readonly List<Process> _procs = new();

    public Sandbox()
    {
        DataDir = Path.Combine(Path.GetTempPath(), "ThemifyIT", Id);
        Directory.CreateDirectory(DataDir);
    }

    /// <summary>Starts a staged exe with the sandbox environment (data dir, registry roots).</summary>
    public Process Start(string exeName, string args = "")
    {
        var psi = new ProcessStartInfo(Stage.Exe(exeName), args) { UseShellExecute = false, WorkingDirectory = Stage.Dir };
        psi.Environment["THEMIFY_DATA_DIR"] = DataDir;
        psi.Environment["THEMIFY_REG_ROOT"] = RegRoot;
        psi.Environment["THEMIFY_MODS_REGROOT"] = RegRoot + @"\Mods";
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + exeName);
        _procs.Add(p);
        return p;
    }

    /// <summary>Starts ThemifyEngine on the private pipe and waits until it answers engine.ping.</summary>
    public async Task<(Process Proc, EngineClient Client)> StartEngineAsync()
    {
        var p = Start("ThemifyEngine.exe", $"--pipe {PipeName}");
        var c = new EngineClient(PipeName);
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            try { await c.PingAsync(); return (p, c); }
            catch (EngineException) when (DateTime.UtcNow < until && !p.HasExited) { await Task.Delay(200); }
        }
    }

    /// <summary>Path as the engine sees it under THEMIFY_REG_ROOT.</summary>
    public RegistryKey TestKey(string hkcuPath) => Registry.CurrentUser.CreateSubKey($@"{RegRoot}\{hkcuPath}");

    public static async Task<bool> WaitUntil(Func<bool> cond, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until) { if (cond()) return true; await Task.Delay(200); }
        return cond();
    }

    public void Dispose()
    {
        foreach (var p in _procs)
        {
            try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } } catch (InvalidOperationException) { }
            p.Dispose();
        }
        Registry.CurrentUser.DeleteSubKeyTree(RegRoot, throwOnMissingSubKey: false);
        try { Directory.Delete(DataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
