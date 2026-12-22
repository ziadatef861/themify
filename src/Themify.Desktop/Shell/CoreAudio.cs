using System.Runtime.InteropServices;

namespace Themify.Desktop.Shell;

/// <summary>One audio endpoint's master volume/mute.</summary>
public interface IAudioEndpoint
{
    bool Mute { get; set; }
    float Volume { get; set; }   // 0..1 scalar
}

public interface IAudioEndpoints
{
    IAudioEndpoint? DefaultRender();
    IReadOnlyList<IAudioEndpoint> ActiveCapture();
}

public static class MicMute
{
    /// <summary>Any active microphone live → mute all; all muted → unmute all. Returns the new muted state, null if no capture device.</summary>
    public static bool? Toggle(IAudioEndpoints audio)
    {
        var mics = audio.ActiveCapture();
        if (mics.Count == 0) return null;
        var mute = mics.Any(m => !m.Mute);
        foreach (var m in mics) m.Mute = mute;
        return mute;
    }

    public static bool? State(IAudioEndpoints audio)
    {
        var mics = audio.ActiveCapture();
        return mics.Count == 0 ? null : mics.All(m => m.Mute);
    }
}

/// <summary>Core Audio (MMDevice API) endpoints via COM interop.</summary>
public sealed class CoreAudio : IAudioEndpoints
{
    public static readonly CoreAudio Instance = new();

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint i, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr n);
        int UnregisterControlChangeNotify(IntPtr n);
        int GetChannelCount(out uint c);
        int SetMasterVolumeLevel(float db, ref Guid ctx);
        int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        int GetMasterVolumeLevel(out float db);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
        int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        int GetChannelVolumeLevel(uint ch, out float db);
        int GetChannelVolumeLevelScalar(uint ch, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    sealed class Endpoint(IAudioEndpointVolume v) : IAudioEndpoint
    {
        Guid _ctx = Guid.Empty;
        public bool Mute { get { v.GetMute(out var m); return m; } set => v.SetMute(value, ref _ctx); }
        public float Volume { get { v.GetMasterVolumeLevelScalar(out var l); return l; } set => v.SetMasterVolumeLevelScalar(Math.Clamp(value, 0, 1), ref _ctx); }
    }

    static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();

    static IAudioEndpoint? Wrap(IMMDevice d)
    {
        var iid = typeof(IAudioEndpointVolume).GUID;
        return d.Activate(ref iid, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out var o) == 0 ? new Endpoint((IAudioEndpointVolume)o) : null;
    }

    public IAudioEndpoint? DefaultRender() =>
        Enumerator().GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var d) == 0 ? Wrap(d) : null;

    public IReadOnlyList<IAudioEndpoint> ActiveCapture()
    {
        var list = new List<IAudioEndpoint>();
        if (Enumerator().EnumAudioEndpoints(1 /*eCapture*/, 1 /*DEVICE_STATE_ACTIVE*/, out var c) != 0) return list;
        c.GetCount(out var n);
        for (uint i = 0; i < n; i++)
            if (c.Item(i, out var d) == 0 && Wrap(d) is { } e) list.Add(e);
        return list;
    }
}
