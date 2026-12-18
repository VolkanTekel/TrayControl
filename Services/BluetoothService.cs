using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace TrayControl.Services;

public sealed record BluetoothDeviceEntry(
    string Id,
    string Name,
    string Status,
    string? Battery,
    bool Connected,
    bool RadioEnabled,
    BluetoothEndpointIdentity Identity);

public sealed record BluetoothConnectionResult(bool Success, bool? Connected, bool RadioEnabled, string Message);
public sealed record BluetoothDevicePresentation(string Status, string ButtonText, bool Connected, bool ButtonEnabled);

public static class BluetoothPresentationPolicy
{
    public static BluetoothDevicePresentation Create(bool radioEnabled, bool connected) =>
        !radioEnabled
            ? new BluetoothDevicePresentation("Bluetooth Kapalı / Bağlı Değil", "Bluetooth Kapalı", false, false)
            : connected
                ? new BluetoothDevicePresentation("Bağlı", "Bağlantıyı Kes", true, true)
                : new BluetoothDevicePresentation("Eşleşmiş", "Bağlan", false, true);
}

public sealed class BluetoothService : IDisposable
{
    private static readonly string[] RequestedProperties =
    [
        "System.Devices.ContainerId",
        "System.Devices.DeviceInstanceId",
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.IsConnected"
    ];

    private readonly Dictionary<string, BluetoothLEDevice> _ownedLeConnections = new(StringComparer.Ordinal);
    private readonly BluetoothAudioEndpointController _audioEndpoints = new();
    private DeviceWatcher? _watcher;
    private Radio? _radio;
    private Task? _initializeTask;
    public event Action? Changed;
    public event Action<string>? Notification;

    public bool? RadioEnabled => _radio is null ? null : _radio.State == RadioState.On;

    public Task InitializeAsync() => _initializeTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        try
        {
            var radios = await Radio.GetRadiosAsync();
            _radio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            if (_radio is not null) _radio.StateChanged += OnRadioStateChanged;
        }
        catch (Exception ex) { Notification?.Invoke($"Bluetooth radyosu alınamadı: {ShortError(ex)}"); }
        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            _watcher = DeviceInformation.CreateWatcher(selector, RequestedProperties);
            _watcher.Added += OnDeviceChanged;
            _watcher.Updated += OnDeviceUpdated;
            _watcher.Removed += OnDeviceRemoved;
            _watcher.EnumerationCompleted += OnEnumerationCompleted;
            _watcher.Start();
        }
        catch (Exception ex) { Notification?.Invoke($"Bluetooth cihaz izleyicisi başlatılamadı: {ShortError(ex)}"); }
    }

    public async Task<bool?> GetRadioEnabledAsync()
    {
        try
        {
            if (_radio is null) await InitializeAsync();
            return RadioEnabled;
        }
        catch { return null; }
    }

    public async Task SetRadioEnabledAsync(bool enabled)
    {
        try
        {
            if (_radio is null) await InitializeAsync();
            if (_radio is null) { Notification?.Invoke("Bluetooth radyosu bulunamadı."); return; }
            RadioAccessStatus access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed) { Notification?.Invoke("Bluetooth'u değiştirmek için Windows erişim izni vermedi."); return; }
            RadioAccessStatus status = await _radio.SetStateAsync(enabled ? RadioState.On : RadioState.Off);
            if (status != RadioAccessStatus.Allowed) Notification?.Invoke("Bluetooth durumu değiştirilemedi.");
            Changed?.Invoke();
        }
        catch (Exception ex) { Notification?.Invoke($"Bluetooth durumu değiştirilemedi: {ShortError(ex)}"); }
    }

    public async Task<IReadOnlyList<BluetoothDeviceEntry>> GetPairedDevicesAsync()
    {
        var entries = new List<BluetoothDeviceEntry>();
        try
        {
            bool radioOn = await GetRadioEnabledAsync() == true;
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(selector, RequestedProperties);
            foreach (DeviceInformation info in devices)
            {
                BluetoothEndpointIdentity identity = ReadIdentity(info);
                bool connected = false;
                string? battery = null;
                if (radioOn)
                {
                    try
                    {
                        using BluetoothDevice? classic = await BluetoothDevice.FromIdAsync(info.Id);
                        if (classic is not null)
                        {
                            connected = classic.ConnectionStatus == BluetoothConnectionStatus.Connected;
                            string classicAddress = FormatAddress(classic.BluetoothAddress);
                            if (!string.IsNullOrWhiteSpace(classicAddress))
                                identity = identity with { BluetoothAddress = classicAddress };
                        }
                    }
                    catch { }
                    try
                    {
                        using BluetoothLEDevice? ble = await BluetoothLEDevice.FromIdAsync(info.Id);
                        if (ble is not null)
                        {
                            connected |= ble.ConnectionStatus == BluetoothConnectionStatus.Connected;
                            if (string.IsNullOrWhiteSpace(identity.BluetoothAddress))
                            {
                                string bleAddress = FormatAddress(ble.BluetoothAddress);
                                if (!string.IsNullOrWhiteSpace(bleAddress))
                                    identity = identity with { BluetoothAddress = bleAddress };
                            }
                            battery = await ReadBatteryAsync(ble);
                        }
                    }
                    catch { }
                    bool? audioConnected = await Task.Run(() => _audioEndpoints.ReadConnectedState(identity));
                    connected |= audioConnected == true;
                }

                BluetoothDevicePresentation presentation = BluetoothPresentationPolicy.Create(radioOn, connected);
                entries.Add(new BluetoothDeviceEntry(
                    info.Id,
                    info.Name,
                    presentation.Status,
                    battery,
                    presentation.Connected,
                    radioOn,
                    identity));
            }
        }
        catch (Exception ex) { Notification?.Invoke($"Eşleşmiş cihazlar alınamadı: {ShortError(ex)}"); }
        return entries;
    }

    public async Task<BluetoothConnectionResult> SetConnectionAsync(BluetoothDeviceEntry device, bool connect)
    {
        string operation = connect ? "connect" : "disconnect";
        BluetoothDebugLog.Write($"BEGIN operation={operation}; name=\"{device.Name}\"; id=\"{device.Id}\"; " +
                                $"address={device.Identity.BluetoothAddress ?? "<null>"}; container={device.Identity.ContainerId ?? "<null>"}");
        if (await GetRadioEnabledAsync() != true)
        {
            BluetoothDebugLog.Write($"END operation={operation}; result=radio-off");
            return new(false, false, false, "Bluetooth kapalı; cihaz bağlantısı kullanılamıyor.");
        }

        try
        {
            BluetoothAudioCommandResult audio = await Task.Run(() => _audioEndpoints.Execute(device.Identity, connect));
            BluetoothDebugLog.Write($"CORE_AUDIO operation={operation}; matches={audio.HasMatchedEndpoint}; " +
                                    $"attempted={audio.Attempted}; succeeded={audio.Succeeded}; " +
                                    $"lastHRESULT=0x{unchecked((uint)audio.LastHResult):X8}; trace=\"{audio.Trace}\"");

            bool? actual = null;
            if (audio.HasMatchedEndpoint && audio.Succeeded > 0)
            {
                await Task.Delay(350);
                actual = await ReadConnectedAsync(device);
                BluetoothDebugLog.Write($"CORE_AUDIO_VERIFY operation={operation}; actualConnected={actual}");
                if (actual == connect)
                {
                    string successMessage = connect ? $"{device.Name}: ses bağlantısı kuruldu." : $"{device.Name}: ses bağlantısı kesildi.";
                    BluetoothDebugLog.Write($"END operation={operation}; success=true; source=KsProperty");
                    return new(true, actual, true, successMessage);
                }
            }

            if (!audio.HasMatchedEndpoint)
            {
                await TryWinRtConnectionAsync(device, connect);
                BluetoothDebugLog.Write($"WINRT_BLE_ATTEMPT operation={operation}; requested={connect}");
            }

            BluetoothProfileServiceResult profiles = await Task.Run(() =>
                BluetoothProfileServices.SetServices(device.Identity.BluetoothAddress, device.Name, connect));
            BluetoothDebugLog.Write($"PROFILE_FALLBACK operation={operation}; attempted={profiles.Attempts.Count}; " +
                                    $"successes={profiles.Attempts.Count(attempt => attempt.Succeeded)}; result=\"{profiles.Summary}\"");

            await Task.Delay(350);
            actual = await ReadConnectedAsync(device);
            bool success = actual == connect;
            string message = success
                ? (connect ? $"{device.Name}: bağlantı durumu doğrulandı." : $"{device.Name}: bağlantı kesildi.")
                : BluetoothConnectionFailureMessages.Describe(audio, profiles, actual, connect);
            BluetoothDebugLog.Write($"END operation={operation}; success={success}; actualConnected={actual}; message=\"{message}\"");
            return new(success, actual, true, message);
        }
        catch (Exception ex)
        {
            bool? actual = null;
            try { actual = await ReadConnectedAsync(device); } catch { }
            string message = $"{device.Name}: {ShortError(ex)}";
            BluetoothDebugLog.Write($"END operation={operation}; exception={ex}");
            return new(false, actual, RadioEnabled == true, message);
        }
    }

    private async Task TryWinRtConnectionAsync(BluetoothDeviceEntry device, bool connect)
    {
        if (!connect)
        {
            if (_ownedLeConnections.Remove(device.Id, out BluetoothLEDevice? owned)) owned.Dispose();
            return;
        }

        BluetoothLEDevice? ble = null;
        try { ble = await BluetoothLEDevice.FromIdAsync(device.Id); }
        catch { }
        if (ble is not null)
        {
            try
            {
                GattDeviceServicesResult result = await ble.GetGattServicesAsync(BluetoothCacheMode.Uncached);
                foreach (GattDeviceService service in result.Services) service.Dispose();
                if (result.Status == GattCommunicationStatus.Success)
                {
                    if (_ownedLeConnections.Remove(device.Id, out BluetoothLEDevice? previous)) previous.Dispose();
                    _ownedLeConnections[device.Id] = ble;
                    ble = null;
                }
            }
            finally { ble?.Dispose(); }
        }

        // Opening BluetoothDevice only reads Windows' live state; it is deliberately
        // not treated as a successful connect/disconnect operation by itself.
        try
        {
            using BluetoothDevice? classic = await BluetoothDevice.FromIdAsync(device.Id);
            _ = classic?.ConnectionStatus;
        }
        catch { }
    }

    private async Task<bool> ReadConnectedAsync(BluetoothDeviceEntry device)
    {
        bool connected = false;
        try
        {
            DeviceInformation? fresh = await DeviceInformation.CreateFromIdAsync(device.Id, RequestedProperties);
            if (fresh is not null) connected = ReadBoolean(fresh, "System.Devices.Aep.IsConnected") == true;
        }
        catch { }
        try
        {
            using BluetoothDevice? classic = await BluetoothDevice.FromIdAsync(device.Id);
            connected |= classic?.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }
        catch { }
        try
        {
            using BluetoothLEDevice? ble = await BluetoothLEDevice.FromIdAsync(device.Id);
            connected |= ble?.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }
        catch { }
        bool? audioConnected = await Task.Run(() => _audioEndpoints.ReadConnectedState(device.Identity));
        connected |= audioConnected == true;
        return connected;
    }

    private static BluetoothEndpointIdentity ReadIdentity(DeviceInformation info)
    {
        string? containerId = ReadString(info, "System.Devices.ContainerId");
        string? deviceInstanceId = ReadString(info, "System.Devices.DeviceInstanceId");
        string? address = ReadString(info, "System.Devices.Aep.DeviceAddress");
        if (string.IsNullOrWhiteSpace(address) && info.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out object? value))
            address = value?.ToString();
        return new BluetoothEndpointIdentity(containerId, address, deviceInstanceId, info.Id, deviceInstanceId, info.Name);
    }

    private static string? ReadString(DeviceInformation info, string key) =>
        info.Properties.TryGetValue(key, out object? value) ? value?.ToString() : null;

    private static bool? ReadBoolean(DeviceInformation info, string key) =>
        info.Properties.TryGetValue(key, out object? value) && value is bool connected ? connected : null;

    private static string FormatAddress(ulong address) =>
        address == 0 ? string.Empty : address.ToString("X12");

    private static async Task<string?> ReadBatteryAsync(BluetoothLEDevice device)
    {
        try
        {
            var result = await device.GetGattServicesForUuidAsync(Guid.Parse("0000180f-0000-1000-8000-00805f9b34fb"), BluetoothCacheMode.Uncached);
            var service = result.Services.FirstOrDefault();
            if (service is null) return null;
            using (service)
            {
                var chars = await service.GetCharacteristicsForUuidAsync(Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb"), BluetoothCacheMode.Uncached);
                var characteristic = chars.Characteristics.FirstOrDefault();
                if (characteristic is null) return null;
                var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached);
                if (read.Status != GattCommunicationStatus.Success) return null;
                using var reader = DataReader.FromBuffer(read.Value);
                return $"Pil: {reader.ReadByte()}%";
            }
        }
        catch { return null; }
    }

    private void OnRadioStateChanged(Radio sender, object args) => Changed?.Invoke();
    private void OnDeviceChanged(DeviceWatcher sender, DeviceInformation args) => Changed?.Invoke();
    private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args) => Changed?.Invoke();
    private void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate args) => Changed?.Invoke();
    private void OnEnumerationCompleted(DeviceWatcher sender, object args) => Changed?.Invoke();
    private static string ShortError(Exception ex) => ex.Message.Length > 90 ? ex.Message[..90] : ex.Message;

    public void Dispose()
    {
        if (_watcher?.Status == DeviceWatcherStatus.Started) _watcher.Stop();
        if (_radio is not null) _radio.StateChanged -= OnRadioStateChanged;
        foreach (BluetoothLEDevice connection in _ownedLeConnections.Values) connection.Dispose();
        _ownedLeConnections.Clear();
    }
}
