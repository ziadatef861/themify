using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace Themify.Desktop.Runtime;

/// <summary>
/// \.\pipe\Themify.Desktop.v1, current user only. One UTF-8 JSON line per connection:
/// {"cmd":"show"|"reload"|"quit"|"openUtility","utility":"..."} → reply {"ok":true} or {"ok":false,"error":"..."}.
/// </summary>
public sealed class ActivationPipe(Func<string, string?, string?> handle) : IDisposable
{
    public const string Name = "Themify.Desktop.v1";
    readonly CancellationTokenSource _cts = new();

    public void Start() => _ = Task.Run(Loop);

    async Task Loop()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);
                await server.WaitForConnectionAsync(_cts.Token);
                var line = await ReadLine(server, _cts.Token);
                string? error;
                try
                {
                    var o = JsonNode.Parse(line) as JsonObject;
                    error = handle((string?)o?["cmd"] ?? "", (string?)o?["utility"]);
                }
                catch (System.Text.Json.JsonException) { error = "bad json"; }
                var reply = new JsonObject { ["ok"] = error is null, ["error"] = error }.ToJsonString() + "\n";
                await server.WriteAsync(Encoding.UTF8.GetBytes(reply), _cts.Token);
                server.Flush();
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }  // client too slow to send its line
            catch (IOException e) { Log.Error("activation pipe", e); await Task.Delay(200); }
        }
    }

    static async Task<string> ReadLine(Stream s, CancellationToken ct)
    {
        var buf = new byte[4096];
        int n = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(2000);
        while (n < buf.Length)
        {
            var r = await s.ReadAsync(buf.AsMemory(n, 1), timeout.Token);
            if (r == 0 || buf[n] == (byte)'\n') break;
            n += r;
        }
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    /// <summary>Client side, used by a second instance to forward its command.</summary>
    public static bool Send(string cmd, string? utility = null)
    {
        try
        {
            using var c = new NamedPipeClientStream(".", Name, PipeDirection.InOut);
            c.Connect(1500);
            var msg = new JsonObject { ["cmd"] = cmd, ["utility"] = utility }.ToJsonString() + "\n";
            c.Write(Encoding.UTF8.GetBytes(msg));
            c.Flush();
            using var r = new StreamReader(c);
            return r.ReadLine()?.Contains("\"ok\":true") == true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => _cts.Cancel();
}
