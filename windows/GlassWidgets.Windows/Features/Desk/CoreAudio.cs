using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using GlassWidgets.Features.Desk;

namespace GlassWidgets.Windows.Features.Desk;

/// <summary>
/// Speakers and microphones through Windows' Core Audio. Its objects belong to background threads, so call everything
/// here from Task.Run or a store's Refresh, never from the UI thread. Needs no microphone permission: no sound is read.
/// </summary>
internal sealed class CoreAudio : IDisposable
{
    private readonly Lock _gate = new();
    private readonly IMMDeviceEnumerator _all = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
    private readonly Listener _listener;
    private bool _closed;

    /// <summary>`changed` is called on one of Windows' own threads and must return at once.</summary>
    public CoreAudio(Action changed)
    {
        _listener = new Listener(changed);
        Check(_all.RegisterEndpointNotificationCallback(_listener));
    }

    /// <summary>The level each side is listening to, so changes made elsewhere show up. Under the lock.</summary>
    private readonly (string Id, IAudioEndpointVolume Level)?[] _heard = new (string, IAudioEndpointVolume)?[2];

    // ---- Reading

    public AudioSide Read(bool output)
    {
        var flow = output ? 0 : 1;
        var endpoints = new List<AudioNames.Endpoint>();
        Check(_all.EnumAudioEndpoints(flow, StateActive, out var devices));
        try
        {
            Check(devices.GetCount(out var count));
            for (uint i = 0; i < Math.Min(count, 64); i++)
            {
                // One can be unplugged between counting and asking.
                if (devices.Item(i, out var device) != 0) continue;
                try { if (Describe(device) is { } e) endpoints.Add(e); }
                finally { Free(device); }
            }
        }
        finally { Free(devices); }
        string? current = null;
        double? volume = null;
        bool? muted = null;
        if (_all.GetDefaultAudioEndpoint(flow, RoleMultimedia, out var chosen) == 0)
        {
            try
            {
                current = IdOf(chosen);
                if (current != null && Level(chosen) is { } level)
                {
                    if (level.GetMasterVolumeLevelScalar(out var v) == 0 && float.IsFinite(v)) volume = Math.Clamp(v, 0, 1);
                    if (level.GetMute(out var m) == 0) muted = m != 0;
                    Hear(output ? 0 : 1, current, level);
                }
                else Hear(output ? 0 : 1, null, null);
            }
            finally { Free(chosen); }
        }
        else Hear(output ? 0 : 1, null, null);
        return new AudioSide(AudioNames.Devices(endpoints, output), current, volume, muted);
    }

    private static AudioNames.Endpoint? Describe(IMMDevice device)
    {
        if (IdOf(device) is not { } id || device.OpenPropertyStore(0, out var store) != 0) return null;
        try { return new(id, Text(store, DeviceDescription), Text(store, AdapterName), Text(store, FriendlyName), Number(store, FormFactor)); }
        finally { Free(store); }
    }

    private static string? IdOf(IMMDevice device) => device.GetId(out var id) == 0 ? id : null;

    private static IAudioEndpointVolume? Level(IMMDevice device)
    {
        var iid = typeof(IAudioEndpointVolume).GUID;
        return device.Activate(in iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var level) == 0 ? level as IAudioEndpointVolume : null;
    }

    private void Hear(int side, string? id, IAudioEndpointVolume? level)
    {
        lock (_gate)
        {
            if (_heard[side]?.Id == id && id != null || _closed) { if (level != null) Free(level); return; }
            if (_heard[side] is { } old) { old.Level.UnregisterControlChangeNotify(_listener); Free(old.Level); }
            _heard[side] = null;
            if (id == null || level == null) return;
            level.RegisterControlChangeNotify(_listener);
            _heard[side] = (id, level);
        }
    }

    // ---- Changing

    /// <summary>Makes a device the one Windows uses, for everything: sounds, music and calls. False when it's gone or Windows refused.</summary>
    public bool Use(string id, bool output)
    {
        // It may have been unplugged since the list was drawn.
        if (_all.GetDevice(id, out var device) != 0) return false;
        try { if (device.GetState(out var state) != 0 || state != StateActive) return false; }
        finally { Free(device); }
        var policy = (IPolicyConfig)new PolicyConfigClass();
        try { foreach (var role in new[] { 0, RoleMultimedia, 2 }) if (policy.SetDefaultEndpoint(id, role) != 0) return false; }
        finally { Free(policy); }
        if (_all.GetDefaultAudioEndpoint(output ? 0 : 1, RoleMultimedia, out var now) != 0) return false;
        try { return IdOf(now) == id; }
        finally { Free(now); }
    }

    /// <summary>Changes the device with this id only, so a level never lands on the one that replaced it a moment ago.</summary>
    public bool Set(string id, double? volume, bool? muted)
    {
        if (_all.GetDevice(id, out var device) != 0) return false;
        try
        {
            if (Level(device) is not { } level) return false;
            try
            {
                var ours = Guid.Empty;
                var ok = volume is not { } v || level.SetMasterVolumeLevelScalar((float)Math.Clamp(v, 0, 1), in ours) >= 0;
                return (muted is not { } m || level.SetMute(m ? 1 : 0, in ours) >= 0) && ok;      // 1 means it already was
            }
            finally { Free(level); }
        }
        finally { Free(device); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            for (var i = 0; i < 2; i++) if (_heard[i] is { } h) { h.Level.UnregisterControlChangeNotify(_listener); Free(h.Level); _heard[i] = null; }
        }
        _all.UnregisterEndpointNotificationCallback(_listener);
        Free(_all);
    }

    // ---- Plumbing

    private const uint StateActive = 1;
    private const int RoleMultimedia = 1;

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);
    private static void Free(object o) => Marshal.ReleaseComObject(o);

    private static readonly PROPERTYKEY
        DeviceDescription = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2),
        FriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14),
        AdapterName = new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2),
        FormFactor = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    private static string Text(IPropertyStore store, PROPERTYKEY key)
    {
        if (store.GetValue(in key, out var v) != 0) return "";
        try { return v.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(v.Pointer) ?? "" : ""; }
        finally { PropVariantClear(ref v); }
    }

    private static int Number(IPropertyStore store, PROPERTYKEY key)
    {
        if (store.GetValue(in key, out var v) != 0) return -1;
        try { return v.Type == 19 /* VT_UI4 */ ? (int)(v.Pointer.ToInt64() & 0xFFFF) : -1; }
        finally { PropVariantClear(ref v); }
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT v);

    [StructLayout(LayoutKind.Sequential)] public readonly struct PROPERTYKEY(Guid set, uint id) { public readonly Guid Set = set; public readonly uint Id = id; }
    [StructLayout(LayoutKind.Sequential)] public struct PROPVARIANT { public ushort Type, R1, R2, R3; public IntPtr Pointer, More; }

    /// <summary>Told by Windows about new, gone and default devices, and about levels.</summary>
    private sealed class Listener(Action changed) : IMMNotificationClient, IAudioEndpointVolumeCallback
    {
        private int Tell() { try { changed(); } catch (Exception e) { Log.Error("CoreAudio", e); } return 0; }
        public int OnDeviceStateChanged(string id, uint state) => Tell();
        public int OnDeviceAdded(string id) => Tell();
        public int OnDeviceRemoved(string id) => Tell();
        public int OnDefaultDeviceChanged(int flow, int role, string? id) => Tell();
        // Names change rarely, and this one fires for every small thing.
        public int OnPropertyValueChanged(string id, PROPERTYKEY key) => 0;
        public int OnNotify(IntPtr data) => Tell();
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumeratorClass;
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] private class PolicyConfigClass;

    // The methods of each interface have to stay in this order, the ones that aren't used too.

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint states, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object? made);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(in PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(in PROPERTYKEY key, in PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PROPERTYKEY key);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback { [PreserveSig] int OnNotify(IntPtr data); }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback client);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback client);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float decibels, in Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, in Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float decibels);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float decibels, in Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, in Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float decibels);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute(int muted, in Guid context);
        [PreserveSig] int GetMute(out int muted);
    }

    /// <summary>What the Sound page of Settings uses to change the default device. Not documented, but the same since Windows 7.</summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility();
    }
}
