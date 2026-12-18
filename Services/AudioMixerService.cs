using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TrayControl.Services;

public enum AudioSessionActivityState
{
    Inactive = 0,
    Active = 1,
    Expired = 2
}

public sealed record RawAudioSession(
    uint ProcessId,
    bool IsSystemSounds,
    string DisplayName,
    string? ExecutablePath,
    int VolumePercent,
    bool IsMuted,
    AudioSessionActivityState State);

public sealed record AudioAppEntry(
    string GroupKey,
    uint ProcessId,
    bool IsSystemSounds,
    string DisplayName,
    string? ExecutablePath,
    int VolumePercent,
    bool IsMuted,
    bool IsActive,
    int SessionCount);

public sealed record AudioMixerSnapshot(
    bool Available,
    string DeviceName,
    int MasterVolumePercent,
    bool MasterMuted,
    IReadOnlyList<AudioAppEntry> Apps,
    string? StatusMessage);

public sealed record AudioControlResult(bool Succeeded, string? Message = null);

public sealed record AudioOutputDevice(string Id, string Name, bool IsDefault);

public static class AudioOutputDeviceSorter
{
    public static IReadOnlyList<AudioOutputDevice> SortAndMarkDefault(
        IEnumerable<(string Id, string Name)> devices,
        string? defaultDeviceId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<AudioOutputDevice>();
        foreach ((string id, string name) in devices)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            string cleanName = string.IsNullOrWhiteSpace(name) ? "Ses Çıkış Aygıtı" : name.Trim();
            bool isDefault = !string.IsNullOrWhiteSpace(defaultDeviceId) &&
                             string.Equals(id, defaultDeviceId, StringComparison.OrdinalIgnoreCase);
            list.Add(new AudioOutputDevice(id, cleanName, isDefault));
        }

        return list
            .OrderByDescending(d => d.IsDefault)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}

public static class AudioVolumeMath
{
    public static int ScalarToPercent(float scalar)
    {
        if (float.IsNaN(scalar) || float.IsNegativeInfinity(scalar)) return 0;
        if (float.IsPositiveInfinity(scalar)) return 100;
        float clamped = Math.Clamp(scalar, 0f, 1f);
        return (int)Math.Round(clamped * 100f, MidpointRounding.AwayFromZero);
    }

    public static float PercentToScalar(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        return clamped / 100f;
    }
}

public static class AudioSessionGrouper
{
    public static string CreateKey(uint processId, bool isSystemSounds) =>
        isSystemSounds ? "SYSTEM" : $"PID:{processId}";

    public static IReadOnlyList<AudioAppEntry> Group(IReadOnlyList<RawAudioSession> sessions)
    {
        var grouped = new Dictionary<string, List<RawAudioSession>>(StringComparer.Ordinal);
        foreach (RawAudioSession session in sessions)
        {
            if (session.State == AudioSessionActivityState.Expired) continue;
            if (!session.IsSystemSounds && session.ProcessId == 0) continue;

            string key = CreateKey(session.ProcessId, session.IsSystemSounds);
            if (!grouped.TryGetValue(key, out List<RawAudioSession>? list))
                grouped[key] = list = new List<RawAudioSession>();
            list.Add(session);
        }

        var entries = new List<AudioAppEntry>(grouped.Count);
        foreach ((string key, List<RawAudioSession> list) in grouped)
        {
            RawAudioSession representative = list.FirstOrDefault(s => s.State == AudioSessionActivityState.Active) ?? list[0];
            bool isSystem = list.Any(s => s.IsSystemSounds);
            bool isActive = list.Any(s => s.State == AudioSessionActivityState.Active);
            bool isMuted = list.All(s => s.IsMuted);
            string displayName = isSystem
                ? "Sistem Sesleri"
                : list.Select(s => s.DisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? $"Uygulama ({representative.ProcessId})";
            string? exePath = isSystem
                ? null
                : list.Select(s => s.ExecutablePath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));

            entries.Add(new AudioAppEntry(
                key,
                representative.ProcessId,
                isSystem,
                displayName,
                exePath,
                Math.Clamp(representative.VolumePercent, 0, 100),
                isMuted,
                isActive,
                list.Count));
        }

        return entries
            .OrderBy(e => e.IsSystemSounds ? 1 : (e.IsActive ? 0 : 2))
            .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}

public sealed class AudioMixerService : IDisposable
{
    private const uint ClsCtxAll = 0x17;
    private const uint StgmRead = 0;
    private const uint DeviceStateActive = 0x00000001;
    private const ushort VtLpwstr = 31;

    public static readonly Guid PolicyConfigClsid = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    public static readonly Guid PolicyConfigIid = new("F8679F50-850A-41CF-9C72-430F290290C8");

    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private readonly object _sync = new();
    private IAudioEndpointVolume? _masterVolume;
    private readonly Dictionary<string, List<ISimpleAudioVolume>> _appVolumes = new(StringComparer.Ordinal);
    private bool _disposed;

    public static bool HasSafePropVariantLayout => Marshal.SizeOf<PropVariant>() == 24;

    public static bool HasValidPolicyConfigContract()
    {
        var comGuid = typeof(PolicyConfigClientComObject).GetCustomAttributes(typeof(GuidAttribute), false)
            .OfType<GuidAttribute>().FirstOrDefault()?.Value;
        var ifaceGuid = typeof(IPolicyConfig).GetCustomAttributes(typeof(GuidAttribute), false)
            .OfType<GuidAttribute>().FirstOrDefault()?.Value;
        var methods = typeof(IPolicyConfig).GetMethods();
        int setDefaultIndex = Array.FindIndex(methods, m => m.Name == nameof(IPolicyConfig.SetDefaultEndpoint));
        return Guid.TryParse(comGuid, out Guid parsedClsid) && parsedClsid == PolicyConfigClsid &&
               Guid.TryParse(ifaceGuid, out Guid parsedIid) && parsedIid == PolicyConfigIid &&
               methods.Length == 12 &&
               setDefaultIndex == 10;
    }

    public AudioMixerSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return new AudioMixerSnapshot(false, "Ses aygıtı yok", 0, false, Array.Empty<AudioAppEntry>(), "Ses servisi kapatıldı.");
            }

            ReleaseSessionsCore();

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? defaultDevice = null;
            IAudioSessionManager2? sessionManager = null;
            IAudioSessionEnumerator? sessionEnumerator = null;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                int hr = enumerator.GetDefaultAudioEndpoint(AudioDataFlow.Render, AudioRole.Multimedia, out defaultDevice);
                if (hr < 0 || defaultDevice is null)
                {
                    return new AudioMixerSnapshot(false, "Aktif çıkış aygıtı bulunamadı", 0, false, Array.Empty<AudioAppEntry>(),
                        "Varsayılan ses çıkış aygıtı bulunamadı.");
                }

                string deviceName = ReadDeviceFriendlyName(defaultDevice) ?? "Varsayılan Ses Çıkışı";

                Guid endpointVolIid = IidAudioEndpointVolume;
                hr = defaultDevice.Activate(ref endpointVolIid, ClsCtxAll, IntPtr.Zero, out object endpointVolObj);
                if (hr < 0 || endpointVolObj is not IAudioEndpointVolume endpointVolume)
                {
                    ReleaseCom(endpointVolObj);
                    return new AudioMixerSnapshot(false, deviceName, 0, false, Array.Empty<AudioAppEntry>(),
                        "Ana ses denetimi başlatılamadı.");
                }

                _masterVolume = endpointVolume;

                float masterScalar = 0f;
                bool masterMuted = false;
                if (_masterVolume.GetMasterVolumeLevelScalar(out masterScalar) < 0) masterScalar = 0f;
                if (_masterVolume.GetMute(out masterMuted) < 0) masterMuted = false;
                int masterPercent = AudioVolumeMath.ScalarToPercent(masterScalar);

                var rawSessions = new List<RawAudioSession>();
                var pendingVolumes = new List<(string Key, ISimpleAudioVolume Volume)>();

                Guid sessionMgrIid = IidAudioSessionManager2;
                hr = defaultDevice.Activate(ref sessionMgrIid, ClsCtxAll, IntPtr.Zero, out object sessionMgrObj);
                if (hr >= 0 && sessionMgrObj is IAudioSessionManager2 manager)
                {
                    sessionManager = manager;
                    if (sessionManager.GetSessionEnumerator(out sessionEnumerator) >= 0 && sessionEnumerator is not null)
                    {
                        if (sessionEnumerator.GetCount(out int count) >= 0 && count > 0)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                IAudioSessionControl? control = null;
                                try
                                {
                                    if (sessionEnumerator.GetSession(i, out control) < 0 || control is null) continue;
                                    if (control.GetState(out AudioSessionActivityState state) < 0 || state == AudioSessionActivityState.Expired)
                                    {
                                        ReleaseCom(control);
                                        continue;
                                    }

                                    if (control is not IAudioSessionControl2 control2 || control is not ISimpleAudioVolume simpleVolume)
                                    {
                                        ReleaseCom(control);
                                        continue;
                                    }

                                    bool isSystemSounds = control2.IsSystemSoundsSession() == 0;
                                    uint pid = 0;
                                    if (!isSystemSounds && control2.GetProcessId(out pid) < 0) pid = 0;
                                    if (!isSystemSounds && pid == 0)
                                    {
                                        ReleaseCom(control);
                                        continue;
                                    }

                                    float level = 1f;
                                    bool muted = false;
                                    if (simpleVolume.GetMasterVolume(out level) < 0) level = 1f;
                                    if (simpleVolume.GetMute(out muted) < 0) muted = false;

                                    string? comDisplayName = null;
                                    try { if (control.GetDisplayName(out string dn) >= 0) comDisplayName = dn; } catch { }

                                    (string displayName, string? exePath) = ResolveAppIdentity(pid, isSystemSounds, comDisplayName);
                                    string key = AudioSessionGrouper.CreateKey(pid, isSystemSounds);

                                    rawSessions.Add(new RawAudioSession(
                                        pid,
                                        isSystemSounds,
                                        displayName,
                                        exePath,
                                        AudioVolumeMath.ScalarToPercent(level),
                                        muted,
                                        state));

                                    pendingVolumes.Add((key, simpleVolume));
                                    control = null; // Ownership transferred to pendingVolumes (same RCW)
                                }
                                catch
                                {
                                    ReleaseCom(control);
                                }
                            }
                        }
                    }
                }
                else
                {
                    ReleaseCom(sessionMgrObj);
                }

                foreach ((string key, ISimpleAudioVolume vol) in pendingVolumes)
                {
                    if (!_appVolumes.TryGetValue(key, out List<ISimpleAudioVolume>? list))
                        _appVolumes[key] = list = new List<ISimpleAudioVolume>();
                    list.Add(vol);
                }

                IReadOnlyList<AudioAppEntry> apps = AudioSessionGrouper.Group(rawSessions);
                return new AudioMixerSnapshot(true, deviceName, masterPercent, masterMuted, apps, null);
            }
            catch (COMException)
            {
                ReleaseSessionsCore();
                return new AudioMixerSnapshot(false, "Ses aygıtı kullanılamıyor", 0, false, Array.Empty<AudioAppEntry>(),
                    "Windows ses servisi şu anda yanıt vermiyor.");
            }
            catch (Exception)
            {
                ReleaseSessionsCore();
                return new AudioMixerSnapshot(false, "Ses aygıtı kullanılamıyor", 0, false, Array.Empty<AudioAppEntry>(),
                    "Ses oturumları okunamadı.");
            }
            finally
            {
                ReleaseCom(sessionEnumerator);
                ReleaseCom(sessionManager);
                ReleaseCom(defaultDevice);
                ReleaseCom(enumerator);
            }
        }
    }

    public AudioControlResult SetMasterVolume(int percent)
    {
        lock (_sync)
        {
            if (_masterVolume is null) return new AudioControlResult(false, "Ana ses denetimi hazır değil.");
            try
            {
                Guid ctx = Guid.Empty;
                int hr = _masterVolume.SetMasterVolumeLevelScalar(AudioVolumeMath.PercentToScalar(percent), ref ctx);
                return hr >= 0
                    ? new AudioControlResult(true)
                    : new AudioControlResult(false, "Ana ses seviyesi ayarlanamadı.");
            }
            catch
            {
                return new AudioControlResult(false, "Ana ses seviyesi ayarlanırken hata oluştu.");
            }
        }
    }

    public AudioControlResult SetMasterMute(bool muted)
    {
        lock (_sync)
        {
            if (_masterVolume is null) return new AudioControlResult(false, "Ana ses denetimi hazır değil.");
            try
            {
                Guid ctx = Guid.Empty;
                int hr = _masterVolume.SetMute(muted, ref ctx);
                return hr >= 0
                    ? new AudioControlResult(true)
                    : new AudioControlResult(false, "Sessize alma durumu değiştirilemedi.");
            }
            catch
            {
                return new AudioControlResult(false, "Sessize alma işlemi başarısız oldu.");
            }
        }
    }

    public AudioControlResult SetAppVolume(string groupKey, int percent)
    {
        lock (_sync)
        {
            if (!_appVolumes.TryGetValue(groupKey, out List<ISimpleAudioVolume>? volumes) || volumes.Count == 0)
                return new AudioControlResult(false, "Uygulama ses oturumu artık aktif değil.");

            float scalar = AudioVolumeMath.PercentToScalar(percent);
            int succeeded = 0;
            foreach (ISimpleAudioVolume volume in volumes)
            {
                try
                {
                    Guid ctx = Guid.Empty;
                    if (volume.SetMasterVolume(scalar, ref ctx) >= 0) succeeded++;
                }
                catch { }
            }

            return succeeded > 0
                ? new AudioControlResult(true)
                : new AudioControlResult(false, "Uygulama ses seviyesi güncellenemedi.");
        }
    }

    public AudioControlResult SetAppMute(string groupKey, bool muted)
    {
        lock (_sync)
        {
            if (!_appVolumes.TryGetValue(groupKey, out List<ISimpleAudioVolume>? volumes) || volumes.Count == 0)
                return new AudioControlResult(false, "Uygulama ses oturumu artık aktif değil.");

            int succeeded = 0;
            foreach (ISimpleAudioVolume volume in volumes)
            {
                try
                {
                    Guid ctx = Guid.Empty;
                    if (volume.SetMute(muted, ref ctx) >= 0) succeeded++;
                }
                catch { }
            }

            return succeeded > 0
                ? new AudioControlResult(true)
                : new AudioControlResult(false, "Uygulama sessize alma durumu değiştirilemedi.");
        }
    }

    public IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? defaultDevice = null;
        IMMDeviceCollection? collection = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(AudioDataFlow.Render, AudioRole.Multimedia, out defaultDevice) >= 0 && defaultDevice is not null)
            {
                if (defaultDevice.GetId(out string id) >= 0) defaultId = id;
            }

            if (enumerator.EnumAudioEndpoints(AudioDataFlow.Render, DeviceStateActive, out collection) < 0 || collection is null)
                return Array.Empty<AudioOutputDevice>();

            if (collection.GetCount(out uint count) < 0 || count == 0)
                return Array.Empty<AudioOutputDevice>();

            var items = new List<(string Id, string Name)>((int)count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) < 0 || device is null) continue;
                    if (device.GetId(out string id) < 0 || string.IsNullOrWhiteSpace(id)) continue;
                    string name = ReadDeviceFriendlyName(device) ?? "Ses Çıkış Aygıtı";
                    items.Add((id, name));
                }
                catch { }
                finally { ReleaseCom(device); }
            }

            return AudioOutputDeviceSorter.SortAndMarkDefault(items, defaultId);
        }
        catch
        {
            return Array.Empty<AudioOutputDevice>();
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(defaultDevice);
            ReleaseCom(enumerator);
        }
    }

    public AudioControlResult SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return new AudioControlResult(false, "Geçersiz ses çıkış aygıtı.");

        IPolicyConfig? policyConfig = null;
        try
        {
            policyConfig = (IPolicyConfig)new PolicyConfigClientComObject();
            int hrConsole = policyConfig.SetDefaultEndpoint(deviceId, AudioRole.Console);
            int hrMultimedia = policyConfig.SetDefaultEndpoint(deviceId, AudioRole.Multimedia);
            int hrComm = policyConfig.SetDefaultEndpoint(deviceId, AudioRole.Communications);
            if (hrConsole < 0 && hrMultimedia < 0 && hrComm < 0)
                return new AudioControlResult(false, "Varsayılan ses çıkış aygıtı değiştirilemedi.");
            return new AudioControlResult(true);
        }
        catch (COMException)
        {
            return new AudioControlResult(false, "Windows ses çıkış aygıtı değiştirilemedi.");
        }
        catch
        {
            return new AudioControlResult(false, "Ses çıkış aygıtı değiştirilirken hata oluştu.");
        }
        finally
        {
            ReleaseCom(policyConfig);
        }
    }

    public void ReleaseSessions()
    {
        lock (_sync)
        {
            ReleaseSessionsCore();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseSessionsCore();
        }
    }

    private void ReleaseSessionsCore()
    {
        foreach (List<ISimpleAudioVolume> list in _appVolumes.Values)
        {
            foreach (ISimpleAudioVolume vol in list) ReleaseCom(vol);
        }
        _appVolumes.Clear();

        ReleaseCom(_masterVolume);
        _masterVolume = null;
    }

    private static (string DisplayName, string? ExePath) ResolveAppIdentity(uint pid, bool isSystemSounds, string? comDisplayName)
    {
        if (isSystemSounds) return ("Sistem Sesleri", null);

        string? exePath = null;
        string? name = null;

        try
        {
            using Process process = Process.GetProcessById((int)pid);
            try
            {
                exePath = process.MainModule?.FileName;
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(exePath))
            {
                try
                {
                    FileVersionInfo version = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(version.FileDescription))
                        name = version.FileDescription.Trim();
                    else if (!string.IsNullOrWhiteSpace(version.ProductName))
                        name = version.ProductName.Trim();
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(process.MainWindowTitle))
                name = process.MainWindowTitle.Trim();

            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(process.ProcessName))
                name = process.ProcessName.Trim();
        }
        catch { }

        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(comDisplayName) && !comDisplayName.StartsWith('@'))
            name = comDisplayName.Trim();

        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(exePath))
            name = Path.GetFileNameWithoutExtension(exePath);

        return (string.IsNullOrWhiteSpace(name) ? $"Uygulama ({pid})" : name, exePath);
    }

    private static string? ReadDeviceFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(StgmRead, out store) < 0 || store is null) return null;
            PropertyKey key = PkeyDeviceFriendlyName;
            if (store.GetValue(ref key, out PropVariant prop) < 0) return null;
            try
            {
                if (prop.VarType == VtLpwstr && prop.PointerValue != IntPtr.Zero)
                    return Marshal.PtrToStringUni(prop.PointerValue)?.Trim();
                return null;
            }
            finally
            {
                _ = PropVariantClear(ref prop);
            }
        }
        catch { return null; }
        finally { ReleaseCom(store); }
    }

    private static void ReleaseCom(object? value)
    {
        try
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        catch { }
    }

    private enum AudioDataFlow { Render = 0, Capture = 1, All = 2 }
    private enum AudioRole { Console = 0, Multimedia = 1, Communications = 2 }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClientComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(AudioDataFlow flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(AudioDataFlow flow, AudioRole role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int defaultFormat, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int defaultFormat, out long defaultPeriod, out long minPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, AudioRole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid eventContext);
        [PreserveSig] int VolumeStepDown(ref Guid eventContext);
        [PreserveSig] int QueryHardwareSupport(out uint hardwareSupportMask);
        [PreserveSig] int GetVolumeRange(out float minDb, out float maxDb, out float incrementDb);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        // IAudioSessionManager methods
        [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);

        // IAudioSessionManager2 methods
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
        [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out AudioSessionActivityState state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl methods (9)
        [PreserveSig] int GetState(out AudioSessionActivityState state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);

        // IAudioSessionControl2 methods (5)
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string sessionId);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string sessionInstanceId);
        [PreserveSig] int GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(Guid formatId, uint propertyId) { FormatId = formatId; PropertyId = propertyId; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public IntPtr PointerValue;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
