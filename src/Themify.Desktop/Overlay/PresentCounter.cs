using System.Diagnostics;
using System.Runtime.InteropServices;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.Overlay;

/// <summary>
/// FPS of the foreground process from a real-time ETW session (admin only) on the Microsoft-Windows-DXGI
/// (Present_Start, id 42) and Microsoft-Windows-D3D9 (Present_Start, id 1) providers. Vulkan/OpenGL apps
/// that don't present through DXGI are not counted. Session lives only while the overlay is visible.
/// </summary>
internal sealed class PresentCounter : IDisposable
{
    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private const string SessionName = "Themify.Overlay.Present";
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x100, WNODE_FLAG_TRACED_GUID = 0x20000, CONTROL_STOP = 1;
    private const int PropsSize = 120, NameBytes = 256, LogfileSize = 448;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int StartTrace(out ulong h, string name, IntPtr props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int ControlTrace(ulong h, string name, IntPtr props, uint code);
    [DllImport("advapi32.dll")] private static extern int EnableTraceEx2(ulong h, ref Guid provider, uint ctl, byte level, ulong any, ulong all, uint timeout, IntPtr p);
    [DllImport("advapi32.dll")] private static extern ulong OpenTrace(IntPtr logfile);
    [DllImport("advapi32.dll")] private static extern int ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] private static extern int CloseTrace(ulong h);

    private delegate void EventRecordCallback(IntPtr record);
    private readonly EventRecordCallback _callback; // kept alive for the native session
    private readonly IntPtr _props, _logfile, _namePtr;
    private readonly ulong _session, _trace;
    private readonly Thread _thread;
    private int _targetPid, _count;
    private long _windowStart = Stopwatch.GetTimestamp();

    public PresentCounter()
    {
        _props = NewProps();
        int rc = StartTrace(out _session, SessionName, _props);
        if (rc == 183) // ERROR_ALREADY_EXISTS: stale session from a crash
        {
            ControlTrace(0, SessionName, NewPropsInto(_props), CONTROL_STOP);
            rc = StartTrace(out _session, SessionName, NewPropsInto(_props));
        }
        if (rc != 0) { Marshal.FreeHGlobal(_props); throw new System.ComponentModel.Win32Exception(rc); }
        var g1 = DxgiProvider; var g2 = D3D9Provider;
        EnableTraceEx2(_session, ref g1, 1, 4, 0, 0, 0, IntPtr.Zero);
        EnableTraceEx2(_session, ref g2, 1, 4, 0, 0, 0, IntPtr.Zero);

        _callback = OnEvent;
        _namePtr = Marshal.StringToHGlobalUni(SessionName);
        _logfile = Marshal.AllocHGlobal(LogfileSize);
        for (int i = 0; i < LogfileSize; i++) Marshal.WriteByte(_logfile, i, 0);
        Marshal.WriteIntPtr(_logfile, 8, _namePtr);                                        // LoggerName
        Marshal.WriteInt32(_logfile, 28, 0x100 | 0x10000000);                              // REAL_TIME | EVENT_RECORD
        Marshal.WriteIntPtr(_logfile, 424, Marshal.GetFunctionPointerForDelegate(_callback)); // EventRecordCallback
        _trace = OpenTrace(_logfile);
        if (_trace == ulong.MaxValue) { Dispose(); throw new InvalidOperationException("OpenTrace failed"); }
        _thread = new Thread(() => ProcessTrace(new[] { _trace }, 1, IntPtr.Zero, IntPtr.Zero)) { IsBackground = true, Name = "Themify ETW present" };
        _thread.Start();
    }

    private void OnEvent(IntPtr rec)
    {
        // EVENT_RECORD.EventHeader: ProcessId @12, ProviderId @24, EventDescriptor.Id @40
        if (Marshal.ReadInt32(rec, 12) != Volatile.Read(ref _targetPid)) return;
        var id = (ushort)Marshal.ReadInt16(rec, 40);
        var provider = new Guid(ReadBytes(rec + 24, 16));
        if ((provider == DxgiProvider && id == 42) || (provider == D3D9Provider && id == 1)) Interlocked.Increment(ref _count);
    }

    private static byte[] ReadBytes(IntPtr p, int n) { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }

    /// <summary>Presents per second of the foreground process since the previous call; retargets to the current foreground.</summary>
    public double? SampleForeground()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = (now - _windowStart) / (double)Stopwatch.Frequency;
        var count = Interlocked.Exchange(ref _count, 0);
        _windowStart = now;
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out var pid);
        var hadTarget = Interlocked.Exchange(ref _targetPid, (int)pid) == (int)pid;
        return hadTarget && seconds > 0.2 ? count / seconds : null;
    }

    public void Dispose()
    {
        ControlTrace(_session, SessionName, NewPropsInto(_props), CONTROL_STOP);
        if (_trace != 0 && _trace != ulong.MaxValue) CloseTrace(_trace);
        _thread?.Join(2000);
        if (_logfile != IntPtr.Zero) Marshal.FreeHGlobal(_logfile);
        if (_namePtr != IntPtr.Zero) Marshal.FreeHGlobal(_namePtr);
        Marshal.FreeHGlobal(_props);
    }

    private static IntPtr NewProps() => NewPropsInto(Marshal.AllocHGlobal(PropsSize + NameBytes));

    private static IntPtr NewPropsInto(IntPtr p)
    {
        for (int i = 0; i < PropsSize + NameBytes; i++) Marshal.WriteByte(p, i, 0);
        Marshal.WriteInt32(p, 0, PropsSize + NameBytes);           // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);                              // Wnode.ClientContext = QPC
        Marshal.WriteInt32(p, 44, (int)WNODE_FLAG_TRACED_GUID);    // Wnode.Flags
        Marshal.WriteInt32(p, 64, (int)EVENT_TRACE_REAL_TIME_MODE); // LogFileMode
        Marshal.WriteInt32(p, 68, 1);                              // FlushTimer (s)
        Marshal.WriteInt32(p, 116, PropsSize);                     // LoggerNameOffset
        return p;
    }
}
