using System.Data.OleDb;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Themify.Desktop.Launcher;

public enum EntryKind { App, File, Folder, Power }

/// <summary>Launchable thing. Id is stable: the .lnk path, "shell:AppsFolder\&lt;AUMID&gt;", a file path or "power:&lt;verb&gt;".</summary>
public sealed record LaunchEntry(string Id, string Name, EntryKind Kind, string Subtitle);

/// <summary>Start Menu shortcuts (common + user) and packaged apps from the shell AppsFolder.</summary>
public static class AppIndex
{
    public static List<LaunchEntry> Build()
    {
        var list = new List<LaunchEntry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var f in SafeEnumerate(root))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || !names.Add(name)) continue;
                list.Add(new LaunchEntry(f, name, EntryKind.App, Path.GetFileName(Path.GetDirectoryName(f)) ?? ""));
            }
        }
        // AppsFolder: adds packaged (Store/MSIX) apps that have no .lnk. Shell.Application is the scripting view of FOLDERID_AppsFolder.
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application")!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic folder = shell.NameSpace("shell:AppsFolder");
            foreach (dynamic item in folder.Items())
            {
                string name = item.Name, path = item.Path;
                if (string.IsNullOrEmpty(path) || !path.Contains('!') || !names.Add(name)) continue;
                list.Add(new LaunchEntry(@"shell:AppsFolder\" + path, name, EntryKind.App, "App"));
            }
            Marshal.FinalReleaseComObject(shell);
        }
        catch (Exception e) when (e is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            Runtime.Log.Error("AppsFolder enumeration", e);
        }
        return list;
    }

    static IEnumerable<string> SafeEnumerate(string root)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        return Directory.EnumerateFiles(root, "*.lnk", opts).Concat(Directory.EnumerateFiles(root, "*.url", opts));
    }

    public static void Launch(LaunchEntry e)
    {
        if (e.Id.StartsWith(@"shell:AppsFolder\", StringComparison.Ordinal))
            Process.Start(new ProcessStartInfo("explorer.exe", e.Id) { UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo(e.Id) { UseShellExecute = true });
    }

    public static void OpenLocation(LaunchEntry e)
    {
        if (File.Exists(e.Id) || Directory.Exists(e.Id)) Process.Start("explorer.exe", $"/select,\"{e.Id}\"");
    }
}

/// <summary>Windows Search (indexer) file search over OLE DB Search.CollatorDSO.</summary>
public static class FileSearch
{
    /// <summary>Escapes a user string for a LIKE pattern inside a single-quoted Windows Search SQL literal.</summary>
    public static string LikeLiteral(string q) =>
        q.Replace("'", "''").Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    public static Task<List<LaunchEntry>> SearchAsync(string query, int max, CancellationToken ct) => Task.Run(() =>
    {
        var list = new List<LaunchEntry>();
        if (query.Trim().Length < 2) return list;
        using var conn = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
        conn.Open();
        ct.ThrowIfCancellationRequested();
        var sql = $"SELECT TOP {max} System.ItemPathDisplay, System.ItemNameDisplay, System.ItemType FROM SYSTEMINDEX " +
                  $"WHERE SCOPE='file:' AND System.ItemNameDisplay LIKE '%{LikeLiteral(query.Trim())}%' ORDER BY System.DateModified DESC";
        using var cmd = new OleDbCommand(sql, conn);
        using var reg = ct.Register(() => { try { cmd.Cancel(); } catch (Exception) { } });
        using var r = cmd.ExecuteReader();
        while (r.Read() && !ct.IsCancellationRequested)
        {
            var path = r.GetValue(0) as string;
            if (string.IsNullOrEmpty(path)) continue;
            var dir = (r.GetValue(2) as string) == "Directory";
            list.Add(new LaunchEntry(path, r.GetValue(1) as string ?? Path.GetFileName(path), dir ? EntryKind.Folder : EntryKind.File, Path.GetDirectoryName(path) ?? ""));
        }
        ct.ThrowIfCancellationRequested();
        return list;
    }, ct);
}
