using TrayControl;
using TrayControl.Services;

if (args.Contains("--diagnose-bluetooth", StringComparer.OrdinalIgnoreCase))
{
    await RunBluetoothDiagnosticsAsync();
    return;
}

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception($"FAIL: {name}");
    Console.WriteLine($"PASS: {name}");
}

Check(BrightnessService.Clamp(-10, 0, 100) == 0 && BrightnessService.Clamp(140, 0, 100) == 100 && BrightnessService.Clamp(37, 10, 50) == 37, "brightness clamp");
Check(StartupRegistration.BuildCommand(@"%LocalAppData%\TrayControl\TrayControl.exe") == "\"%LocalAppData%\\TrayControl\\TrayControl.exe\" --minimized", "startup command format");
Check(Arguments.StartMinimized(new[] { "--MINIMIZED" }) && !Arguments.StartMinimized(new[] { "--other" }), "argument parsing");
var leftMonitor = FlyoutPlacement.Calculate(new PhysicalWorkArea(-2560, 40, 0, 1400), 144, 144, 360, 520, 8);
Check(leftMonitor.Left < 0 && Math.Abs((leftMonitor.Left + 360) * 1.5) <= 8.01 && Math.Abs((leftMonitor.Top + 520) * 1.5 - 1400) <= 8.01, "flyout placement on negative-coordinate 150% monitor");
var rightMonitor = FlyoutPlacement.Calculate(new PhysicalWorkArea(1920, 0, 3840, 1080), 120, 120, 360, 520, 8);
Check(Math.Abs((rightMonitor.Left + 360) * 1.25 - 3840) <= 8.01 && Math.Abs((rightMonitor.Top + 520) * 1.25 - 1080) <= 8.01, "flyout placement on 125% monitor");
Check(BrightnessFallbackPolicy.Choose(true, false, false, false) == BrightnessControlMode.Hardware, "SetMonitorBrightness has priority");
Check(BrightnessFallbackPolicy.Choose(false, true, false, false) == BrightnessControlMode.Hardware, "VCP luminance fallback");
Check(BrightnessFallbackPolicy.Choose(false, false, true, true) == BrightnessControlMode.Wmi, "WMI precedes software fallback");
Check(BrightnessFallbackPolicy.Choose(false, false, false, true) == BrightnessControlMode.Software &&
      BrightnessFallbackPolicy.Choose(false, false, false, false) == BrightnessControlMode.Failed, "software gamma fallback and terminal failure");
Check(BrightnessFallbackPolicy.VcpAttempts == 2 && BrightnessFallbackPolicy.VcpRetryDelay == TimeSpan.FromMilliseconds(30), "VCP retry policy");
var containerId = "6a376060-18d2-4f3d-bbb5-4f26b3a43cd9";
var pairedIdentity = new BluetoothEndpointIdentity(containerId, "A1:B2:C3:D4:E5:F6", @"BTHENUM\DEV_A1B2C3D4E5F6\7&12345", null, null, null);
var endpointByContainer = new BluetoothEndpointIdentity(containerId, null, @"SWD\MMDEVAPI\{endpoint-guid}", "{endpoint-guid}", null, "Headphones (Stereo)");
var endpointByAddress = new BluetoothEndpointIdentity(null, null, null, @"BTHENUM\A1B2C3D4E5F6", null, "Headphones");
var unrelatedEndpoint = new BluetoothEndpointIdentity("3b6ec9f3-0fba-45de-bffa-73fe41b99a39", null, @"BTHENUM\DEV_001122334455", @"BTHENUM\001122334455", null, "Other");
Check(BluetoothEndpointMatcher.IsMatch(pairedIdentity, endpointByContainer), "Bluetooth ContainerId matches audio endpoint");
Check(BluetoothEndpointMatcher.IsMatch(pairedIdentity, endpointByAddress), "Bluetooth address matches audio endpoint");
Check(!BluetoothEndpointMatcher.IsMatch(pairedIdentity, unrelatedEndpoint), "unrelated audio endpoint is rejected");
var moondrop = new BluetoothEndpointIdentity(null, "02:00:00:00:00:01", null, @"Bluetooth#...-02:00:00:00:00:01", null, "Moondrop Space Travel");
var moondropStereo = new BluetoothEndpointIdentity("11111111-2222-4333-8444-555555555555", null, null,
    "{0.0.0.00000000}.{12345678}", @"BTHENUM#{0000110b-0000-1000-8000-00805f9b34fb}#020000000001_c00000000",
    "Kulaklıklar (Moondrop Space Travel Stereo)");
var moondropHandsFree = moondropStereo with
{
    EndpointInstanceId = @"BTHHFENUM#bthhfpaudio#020000000001",
    FriendlyName = "Moondrop Space Travel Hands-Free AG Audio"
};
Check(BluetoothEndpointMatcher.IsMatch(moondrop, moondropStereo), "Bluetooth address in connected PnP instance matches A2DP endpoint");
Check(BluetoothEndpointMatcher.IsMatch(moondrop, moondropHandsFree), "normalized model name matches Hands-Free AG Audio endpoint");
var reconnect = BluetoothAudioCommands.Select(connect: true);
var disconnect = BluetoothAudioCommands.Select(connect: false);
Check(reconnect.Set == new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D") &&
      reconnect.Id == 0 && reconnect.Flags == BluetoothAudioCommands.PropertyTypeGet, "A2DP/HFP reconnect selects GET property id 0");
Check(disconnect.Set == reconnect.Set && disconnect.Id == 1 && disconnect.Flags == BluetoothAudioCommands.PropertyTypeGet, "A2DP/HFP disconnect selects GET property id 1");
Check(BluetoothProfileServices.TryParseAddress("02:00:00:00:00:01", out ulong parsedBluetoothAddress) && parsedBluetoothAddress == 0x020000000001UL,
    "BluetoothAPIs fallback parses the paired-device address");
Check(BluetoothProfileServices.NativeDeviceInfoSize == 560, "BluetoothAPIs BLUETOOTH_DEVICE_INFO x64 layout");
var audioUnavailable = new BluetoothAudioCommandResult(true, 0, 1, unchecked((int)0x80004002), "IKsControl activation");
var accessDeniedProfiles = new BluetoothProfileServiceResult(new[] { new BluetoothProfileServiceAttempt(BluetoothProfileServices.A2dpSink, 5) });
var timeoutProfiles = new BluetoothProfileServiceResult(new[] { new BluetoothProfileServiceAttempt(BluetoothProfileServices.A2dpSink, 1460) });
var unsupportedProfiles = new BluetoothProfileServiceResult(new[] { new BluetoothProfileServiceAttempt(BluetoothProfileServices.A2dpSink, 1060) });
Check(BluetoothConnectionFailureMessages.Describe(audioUnavailable, accessDeniedProfiles, false, true).Contains("erişim reddedildi", StringComparison.OrdinalIgnoreCase),
    "access-denied failure is reported distinctly");
Check(BluetoothConnectionFailureMessages.Describe(audioUnavailable, timeoutProfiles, false, true).Contains("zaman aşımına", StringComparison.OrdinalIgnoreCase),
    "timeout failure is reported distinctly");
Check(BluetoothConnectionFailureMessages.Describe(new BluetoothAudioCommandResult(false, 0, 0, 0, "no endpoint"), unsupportedProfiles, false, true)
      .Contains("hata 1060", StringComparison.OrdinalIgnoreCase), "unsupported audio-profile failure is not reported as generic success");
var radioOff = BluetoothPresentationPolicy.Create(radioEnabled: false, connected: true);
var radioOnConnected = BluetoothPresentationPolicy.Create(radioEnabled: true, connected: true);
var radioOnDisconnected = BluetoothPresentationPolicy.Create(radioEnabled: true, connected: false);
Check(radioOff.Status == "Bluetooth Kapalı / Bağlı Değil" && !radioOff.Connected && !radioOff.ButtonEnabled && radioOff.ButtonText == "Bluetooth Kapalı", "radio-off state forcibly disconnects and locks device actions");
Check(radioOnConnected.Connected && radioOnConnected.ButtonEnabled && radioOnConnected.ButtonText == "Bağlantıyı Kes" &&
      !radioOnDisconnected.Connected && radioOnDisconnected.ButtonEnabled && radioOnDisconnected.ButtonText == "Bağlan", "radio-on actions follow actual device state");
Check(!FlyoutDeactivationPolicy.ShouldHide(TimeSpan.FromMilliseconds(249)) &&
      FlyoutDeactivationPolicy.ShouldHide(TimeSpan.FromMilliseconds(250)), "deactivation is ignored during the 250ms show grace period");
string showEventName = InstanceSignalNames.ShowEvent("Test-" + Guid.NewGuid().ToString("N"));
using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName, out bool created))
{
    Check(created && InstanceSignalNames.SignalExisting(showEventName) && showEvent.WaitOne(0), "second instance signals the running instance to show its flyout");
}
Check(BluetoothAudioEndpointController.HasSafePropVariantLayout, "Core Audio PROPVARIANT uses the native x64 size");
Check(!ComCallGuard.TryInvoke(() => throw new System.Runtime.InteropServices.COMException("simulated COM failure")), "COM failures degrade to a safe feature failure");
var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
using (var debounce = new DebouncedAction(TimeSpan.FromMilliseconds(40)))
{
    debounce.Schedule(() => completed.TrySetResult(1));
    debounce.Schedule(() => completed.TrySetResult(2));
    Check(await completed.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 2, "debounce keeps latest action");
}

Check(AudioMixerService.HasSafePropVariantLayout, "AudioMixer PROPVARIANT uses the native x64 size");
Check(AudioVolumeMath.ScalarToPercent(-0.25f) == 0 &&
      AudioVolumeMath.ScalarToPercent(0f) == 0 &&
      AudioVolumeMath.ScalarToPercent(0.546f) == 55 &&
      AudioVolumeMath.ScalarToPercent(1.4f) == 100 &&
      AudioVolumeMath.ScalarToPercent(float.NaN) == 0,
    "audio scalar-to-percent conversion and clamping");
Check(Math.Abs(AudioVolumeMath.PercentToScalar(-10) - 0f) < 0.0001f &&
      Math.Abs(AudioVolumeMath.PercentToScalar(75) - 0.75f) < 0.0001f &&
      Math.Abs(AudioVolumeMath.PercentToScalar(150) - 1f) < 0.0001f,
    "audio percent-to-scalar conversion and clamping");

var rawSessions = new RawAudioSession[]
{
    new(1200, false, "Google Chrome", @"C:\Program Files\Chrome\chrome.exe", 60, true, AudioSessionActivityState.Inactive),
    new(1200, false, "Google Chrome", @"C:\Program Files\Chrome\chrome.exe", 80, false, AudioSessionActivityState.Active),
    new(2400, false, "Spotify", @"C:\Spotify\Spotify.exe", 45, true, AudioSessionActivityState.Expired),
    new(0, true, "@%SystemRoot%\\System32\\AudioSrv.Dll,-202", null, 70, false, AudioSessionActivityState.Inactive),
    new(3500, false, "Discord", null, 90, true, AudioSessionActivityState.Inactive)
};
IReadOnlyList<AudioAppEntry> groupedApps = AudioSessionGrouper.Group(rawSessions);
Check(groupedApps.Count == 3 &&
      groupedApps[0].ProcessId == 1200 && groupedApps[0].SessionCount == 2 && groupedApps[0].IsActive && groupedApps[0].VolumePercent == 80 && !groupedApps[0].IsMuted &&
      groupedApps[1].IsSystemSounds && groupedApps[1].DisplayName == "Sistem Sesleri" &&
      groupedApps[2].ProcessId == 3500 && groupedApps[2].IsMuted,
    "PID-based audio session grouping merges duplicates, excludes expired, and labels system sounds");

var tabState = new FlyoutTabState();
Check(tabState.ActiveTab == FlyoutTab.Audio &&
      !tabState.Select(FlyoutTab.Audio) &&
      tabState.Select(FlyoutTab.Brightness) && tabState.ActiveTab == FlyoutTab.Brightness &&
      tabState.Select(FlyoutTab.Bluetooth) && tabState.ActiveTab == FlyoutTab.Bluetooth,
    "default tab is Audio and tab switching updates state");
tabState.ResetToDefault();
Check(tabState.ActiveTab == FlyoutTab.Audio, "flyout reopen resets active tab to Audio");

Check(AudioMixerService.HasValidPolicyConfigContract(), "IPolicyConfig COM CLSID, IID, and 11th-slot SetDefaultEndpoint contract");

var sortedOutputs = AudioOutputDeviceSorter.SortAndMarkDefault(
    new (string Id, string Name)[]
    {
        ("dev-3", "Speakers (Realtek)"),
        ("dev-2", "Headphones (Moondrop)"),
        ("dev-1", "DELL Monitor Audio"),
        ("dev-2", "Duplicate Headphones")
    },
    defaultDeviceId: "dev-3");
Check(sortedOutputs.Count == 3 &&
      sortedOutputs[0].Id == "dev-3" && sortedOutputs[0].IsDefault &&
      sortedOutputs[1].Id == "dev-1" && !sortedOutputs[1].IsDefault &&
      sortedOutputs[2].Id == "dev-2" && !sortedOutputs[2].IsDefault,
    "active audio output list marks default device and places it first");

string? icoPath = new[]
{
    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Assets", "TrayControl.ico")),
    Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "Assets", "TrayControl.ico"))
}.FirstOrDefault(File.Exists);
Check(icoPath is not null && VerifyMultiSizePngIco(icoPath, new[] { 16, 24, 32, 48, 256 }),
    "TrayControl.ico contains valid PNG-encoded 16/24/32/48/256 icon frames");

static bool VerifyMultiSizePngIco(string path, int[] expectedSizes)
{
    byte[] bytes = File.ReadAllBytes(path);
    if (bytes.Length < 6) return false;
    ushort reserved = BitConverter.ToUInt16(bytes, 0);
    ushort type = BitConverter.ToUInt16(bytes, 2);
    ushort count = BitConverter.ToUInt16(bytes, 4);
    if (reserved != 0 || type != 1 || count != expectedSizes.Length) return false;
    var foundSizes = new List<int>(count);
    for (int i = 0; i < count; i++)
    {
        int dirOffset = 6 + (i * 16);
        if (dirOffset + 16 > bytes.Length) return false;
        int w = bytes[dirOffset] == 0 ? 256 : bytes[dirOffset];
        int h = bytes[dirOffset + 1] == 0 ? 256 : bytes[dirOffset + 1];
        uint size = BitConverter.ToUInt32(bytes, dirOffset + 8);
        uint offset = BitConverter.ToUInt32(bytes, dirOffset + 12);
        if (w != h || offset + size > bytes.Length || size < 8) return false;
        bool isPng = bytes[offset] == 0x89 && bytes[offset + 1] == 0x50 && bytes[offset + 2] == 0x4E && bytes[offset + 3] == 0x47;
        if (!isPng) return false;
        foundSizes.Add(w);
    }
    return expectedSizes.All(foundSizes.Contains);
}

static async Task RunBluetoothDiagnosticsAsync()
{
    using var bluetooth = new BluetoothService();
    await bluetooth.InitializeAsync();
    IReadOnlyList<BluetoothDeviceEntry> devices = await bluetooth.GetPairedDevicesAsync();

    Console.WriteLine($"WINRT PAIRED DEVICES: {devices.Count}");
    foreach (BluetoothDeviceEntry device in devices)
    {
        Console.WriteLine($"BT Name={device.Name}; Address={device.Identity.BluetoothAddress ?? "<null>"}; " +
                          $"ContainerId={device.Identity.ContainerId ?? "<null>"}; " +
                          $"DeviceInstanceId={device.Identity.DeviceInstanceId ?? "<null>"}; " +
                          $"DeviceId={device.Id}; Status={device.Status}");
    }

    var controller = new BluetoothAudioEndpointController();
    IReadOnlyList<BluetoothAudioEndpointDiagnostic> endpoints =
        controller.DiagnoseEndpoints(devices.Select(device => device.Identity).ToArray());
    Console.WriteLine($"CORE AUDIO ENDPOINTS (eAll, state mask 0xF): {endpoints.Count}");
    foreach (BluetoothAudioEndpointDiagnostic endpoint in endpoints)
    {
        Console.WriteLine(
            $"AUDIO Id={endpoint.EndpointId}; State=0x{endpoint.State:X}; FriendlyName={endpoint.FriendlyName ?? "<null>"}; " +
            $"PKEY_DeviceInterface_FriendlyName={endpoint.InterfaceFriendlyName ?? "<null>"}; " +
            $"ContainerId={endpoint.ContainerId ?? "<null>"}; DeviceInstanceId={endpoint.DeviceInstanceId ?? "<null>"}; " +
            $"Matches=[{endpoint.Matches}]");
        Console.WriteLine(
            $"  HRESULT topology={endpoint.TopologyHr}; GetConnector(0)={endpoint.ConnectorHr}; " +
            $"GetConnectedTo={endpoint.ConnectedToHr}; QI(IPart)={endpoint.PartQueryHr}; " +
            $"IPart.GetTopologyObject={endpoint.PartTopologyHr}; PartTopology.GetDeviceId={endpoint.PartTopologyDeviceIdHr}; " +
            $"Connector.GetDeviceIdConnectedTo={endpoint.ConnectorDeviceIdHr}; ConnectedDeviceId={endpoint.ConnectedDeviceId}; " +
            $"Enumerator.GetDevice={endpoint.GetDeviceHr}; IPart.Activate(IKsControl)={endpoint.PartKsActivateHr}; " +
            $"Connected IMMDevice.Activate(IKsControl)={endpoint.AdapterKsActivateHr}");
    }
}

