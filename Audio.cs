using System.Runtime.InteropServices;

namespace Islet;

/// Volume and mute for the default speaker and microphone (Windows Core Audio).
public static class Audio
{
    // Windows hands out one shared object for this, so the whole app must use this one class.
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] internal class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object? o);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out int n);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float v, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float v);
        [PreserveSig] int SetChannelVolumeLevel(int c, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(int c, float v, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(int c, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(int c, out float v);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
    }

    static Guid _ctx = Guid.Empty;

    static IAudioEndpointVolume? Endpoint(bool mic, int role)
    {
        try
        {
            var e = (IMMDeviceEnumerator)new DeviceEnumerator();
            if (e.GetDefaultAudioEndpoint(mic ? 1 : 0, role, out var d) != 0 || d == null) return null;
            var iid = typeof(IAudioEndpointVolume).GUID;
            return d.Activate(ref iid, 23, IntPtr.Zero, out var o) == 0 ? o as IAudioEndpointVolume : null;
        }
        catch (COMException) { return null; }
    }

    public static float? Volume
    {
        get { float v = 0; return Endpoint(false, 1)?.GetMasterVolumeLevelScalar(out v) == 0 ? v : null; }
        set { if (value is { } v) Endpoint(false, 1)?.SetMasterVolumeLevelScalar(Math.Clamp(v, 0, 1), ref _ctx); }
    }

    public static bool Muted
    {
        get { var m = false; Endpoint(false, 1)?.GetMute(out m); return m; }
        set => Endpoint(false, 1)?.SetMute(value, ref _ctx);
    }

    /// null when the PC has no microphone.
    public static bool? MicMuted
    {
        get { var m = false; return Endpoint(true, 1)?.GetMute(out m) == 0 ? m : null; }
    }

    /// The everyday mic and the calls mic can be two devices, so both are set.
    public static void SetMic(bool muted)
    {
        Endpoint(true, 1)?.SetMute(muted, ref _ctx);
        Endpoint(true, 2)?.SetMute(muted, ref _ctx);
    }
}
