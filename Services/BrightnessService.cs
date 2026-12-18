using System.Management;
using System.Runtime.InteropServices;

namespace TrayControl.Services;

public sealed record MonitorBrightness(string Id, string Name, int Minimum, int Current, int Maximum, bool IsWmiFallback = false, bool IsSoftwareFallback = false);

public sealed class BrightnessService : IDisposable
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const uint MonitorDefaultToPrimary = 1;
    private const byte VcpLuminance = 0x10;
    private readonly Dictionary<string, ushort[]> _originalGamma = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gammaApplied = new(StringComparer.OrdinalIgnoreCase);

    public static int Clamp(int value, int minimum, int maximum) => Math.Clamp(value, minimum, maximum);

    public IReadOnlyList<MonitorBrightness> GetMonitors()
    {
        var result = new List<MonitorBrightness>();
        var friendlyNames = GetDisplayFriendlyNames();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfoW(monitor, ref info)) return true;
                string display = info.Device.TrimEnd('\0');
                string displayLabel = friendlyNames.TryGetValue(display, out string? friendly) && !string.IsNullOrWhiteSpace(friendly)
                    ? friendly.Trim()
                    : display;

                try
                {
                    if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out uint count) || count == 0)
                    {
                        result.Add(new MonitorBrightness("GAMMA:" + display, displayLabel, 0, 100, 100, IsSoftwareFallback: true));
                        return true;
                    }

                    var physical = new PhysicalMonitor[count];
                    if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, physical))
                    {
                        result.Add(new MonitorBrightness("GAMMA:" + display, displayLabel, 0, 100, 100, IsSoftwareFallback: true));
                        return true;
                    }
                    try
                    {
                        for (int i = 0; i < physical.Length; i++)
                        {
                            var item = physical[i];
                            string description = string.IsNullOrWhiteSpace(item.Description) ? string.Empty : item.Description.TrimEnd('\0').Trim();
                            string name = string.IsNullOrWhiteSpace(displayLabel) || displayLabel == display
                                ? (string.IsNullOrWhiteSpace(description) ? display : $"{display} — {description}")
                                : displayLabel;
                            if (GetMonitorBrightness(item.Handle, out uint min, out uint current, out uint max) && max > min)
                            {
                                result.Add(new MonitorBrightness($"{display}#{i}", name, (int)min, (int)current, (int)max));
                            }
                            else
                            {
                                result.Add(new MonitorBrightness($"{display}#{i}", name, 0, 100, 100, IsSoftwareFallback: true));
                            }
                        }
                    }
                    finally { DestroyPhysicalMonitors(count, physical); }
                }
                catch
                {
                    result.Add(new MonitorBrightness("GAMMA:" + display, displayLabel, 0, 100, 100, IsSoftwareFallback: true));
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { /* Continue with WMI-only displays if dxva2/display enumeration is unavailable. */ }

        if (result.Count == 0) result.AddRange(GetWmiMonitors());
        return result;
    }

    public BrightnessSetResult SetBrightness(MonitorBrightness monitor, int value)
    {
        int clamped = Clamp(value, monitor.Minimum, monitor.Maximum);
        int percent = monitor.Maximum == monitor.Minimum
            ? 50
            : (int)Math.Round((clamped - monitor.Minimum) * 100d / (monitor.Maximum - monitor.Minimum));

        if (monitor.Id.StartsWith("WMI:", StringComparison.Ordinal))
        {
            bool wmi = SetWmiBrightness(monitor.Id[4..], percent);
            if (wmi) return new(BrightnessControlMode.Wmi, "WMI parlaklığı ayarlandı.");
            bool gamma = SetSoftwareGamma(GetDisplayForWmiInstance(monitor.Id[4..]), percent);
            return FinishResult(false, false, false, gamma);
        }

        string display;
        int physicalIndex = -1;
        if (monitor.Id.StartsWith("GAMMA:", StringComparison.Ordinal))
        {
            display = monitor.Id[6..];
        }
        else
        {
            int split = monitor.Id.LastIndexOf('#');
            if (split < 0 || !int.TryParse(monitor.Id[(split + 1)..], out physicalIndex))
                return new(BrightnessControlMode.Failed, "Monitör kimliği okunamadı.");
            display = monitor.Id[..split];
        }

        bool setMonitor = false;
        bool setVcp = false;
        bool wmiSucceeded = false;
        bool foundPhysical = false;
        try
        {
            if (physicalIndex >= 0)
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
                {
                    var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                    if (!GetMonitorInfoW(hMonitor, ref info) || !string.Equals(info.Device.TrimEnd('\0'), display, StringComparison.OrdinalIgnoreCase)) return true;
                    if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0) return false;
                    var physical = new PhysicalMonitor[count];
                    if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physical)) return false;
                    try
                    {
                        if (physicalIndex >= physical.Length) return false;
                        foundPhysical = true;
                        IntPtr handle = physical[physicalIndex].Handle;
                        if (GetMonitorBrightness(handle, out uint min, out _, out uint max) && max > min)
                            setMonitor = SetMonitorBrightness(handle, (uint)Clamp(clamped, (int)min, (int)max));
                        if (!setMonitor)
                        {
                            setVcp = SetVcpWithRetry(handle, (uint)percent);
                        }
                    }
                    finally { DestroyPhysicalMonitors(count, physical); }
                    return false;
                }, IntPtr.Zero);
            }
        }
        catch { /* Try WMI/gamma fallback below. */ }

        if (setMonitor || setVcp)
        {
            RestoreSoftwareGamma(display);
            return new(BrightnessControlMode.Hardware, setMonitor ? "DDC/CI parlaklığı ayarlandı." : "VCP parlaklık yedeği kullanıldı.");
        }

        wmiSucceeded = SetWmiBrightnessForDisplay(display, percent);
        if (wmiSucceeded)
        {
            RestoreSoftwareGamma(display);
            return new(BrightnessControlMode.Wmi, "WMI parlaklık yedeği kullanıldı.");
        }

        bool gammaSucceeded = SetSoftwareGamma(display, percent);
        BrightnessSetResult result = FinishResult(setMonitor, setVcp, wmiSucceeded, gammaSucceeded);
        if (!foundPhysical && result.Succeeded && result.Mode == BrightnessControlMode.Software)
            return result with { Message = "Yazılımsal parlaklık (Gamma Ramp) kullanılıyor." };
        return result;
    }

    private static bool SetVcpWithRetry(IntPtr handle, uint value)
    {
        if (SetVCPFeature(handle, VcpLuminance, value)) return true;
        Thread.Sleep(BrightnessFallbackPolicy.VcpRetryDelay);
        return SetVCPFeature(handle, VcpLuminance, value);
    }

    private static BrightnessSetResult FinishResult(bool setMonitor, bool setVcp, bool wmi, bool gamma)
    {
        BrightnessControlMode mode = BrightnessFallbackPolicy.Choose(setMonitor, setVcp, wmi, gamma);
        string message = mode switch
        {
            BrightnessControlMode.Hardware => "Donanım parlaklığı ayarlandı.",
            BrightnessControlMode.Wmi => "WMI parlaklık yedeği kullanıldı.",
            BrightnessControlMode.Software => "Yazılımsal parlaklık (Gamma Ramp) kullanılıyor.",
            _ => "DDC/CI, VCP, WMI ve yazılımsal parlaklık ayarlanamadı."
        };
        return new BrightnessSetResult(mode, message);
    }

    private bool SetSoftwareGamma(string display, int percent)
    {
        if (string.IsNullOrWhiteSpace(display)) return false;
        IntPtr dc = CreateDCW("DISPLAY", display, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        try
        {
            if (!_originalGamma.TryGetValue(display, out ushort[]? original))
            {
                var ramp = CreateEmptyRamp();
                if (!GetDeviceGammaRamp(dc, ref ramp)) return false;
                original = FlattenRamp(ramp);
                _originalGamma[display] = original;
            }

            var scaled = CreateRampFromOriginal(original, Math.Clamp(percent, 0, 100) / 100d);
            if (!SetDeviceGammaRamp(dc, ref scaled)) return false;
            _gammaApplied.Add(display);
            return true;
        }
        finally { DeleteDC(dc); }
    }

    private void RestoreSoftwareGamma(string display)
    {
        if (!_gammaApplied.Contains(display) || !_originalGamma.TryGetValue(display, out ushort[]? original)) return;
        IntPtr dc = CreateDCW("DISPLAY", display, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return;
        try
        {
            var ramp = CreateRampFromOriginal(original, 1d);
            if (SetDeviceGammaRamp(dc, ref ramp)) _gammaApplied.Remove(display);
        }
        finally { DeleteDC(dc); }
    }

    private static GammaRamp CreateEmptyRamp() => new() { Red = new ushort[256], Green = new ushort[256], Blue = new ushort[256] };
    private static ushort[] FlattenRamp(GammaRamp ramp) => ramp.Red.Concat(ramp.Green).Concat(ramp.Blue).ToArray();
    private static GammaRamp CreateRampFromOriginal(ushort[] original, double factor)
    {
        var ramp = CreateEmptyRamp();
        for (int i = 0; i < 256; i++)
        {
            ramp.Red[i] = (ushort)Math.Clamp(Math.Round(original[i] * factor), 0, ushort.MaxValue);
            ramp.Green[i] = (ushort)Math.Clamp(Math.Round(original[i + 256] * factor), 0, ushort.MaxValue);
            ramp.Blue[i] = (ushort)Math.Clamp(Math.Round(original[i + 512] * factor), 0, ushort.MaxValue);
        }
        return ramp;
    }

    private static IReadOnlyList<MonitorBrightness> GetWmiMonitors()
    {
        var result = new List<MonitorBrightness>();
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\wmi", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject item in searcher.Get())
            {
                string instance = item["InstanceName"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(instance)) continue;
                int current = Convert.ToInt32(item["CurrentBrightness"] ?? 50);
                result.Add(new MonitorBrightness("WMI:" + instance, "Dizüstü ekranı (WMI)", 0, current, 100, IsWmiFallback: true));
            }
        }
        catch { }
        return result;
    }

    private static bool SetWmiBrightness(string instance, int value)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject item in searcher.Get())
            {
                if (!string.Equals(item["InstanceName"]?.ToString(), instance, StringComparison.OrdinalIgnoreCase)) continue;
                item.InvokeMethod("WmiSetBrightness", new object[] { uint.MaxValue, (byte)Math.Clamp(value, 0, 100) });
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool SetWmiBrightnessForDisplay(string display, int value)
    {
        string token = GetDisplayHardwareToken(display);
        if (string.IsNullOrWhiteSpace(token)) return false;
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject item in searcher.Get())
            {
                string instance = item["InstanceName"]?.ToString() ?? string.Empty;
                if (!instance.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
                item.InvokeMethod("WmiSetBrightness", new object[] { uint.MaxValue, (byte)Math.Clamp(value, 0, 100) });
                return true;
            }
        }
        catch { }
        return false;
    }

    private static string GetDisplayHardwareToken(string display)
    {
        var device = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>() };
        if (!EnumDisplayDevicesW(display, 0, ref device, 0)) return string.Empty;
        string[] pieces = device.DeviceId.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return pieces.Length > 1 ? pieces[1].Split('&')[0] : string.Empty;
    }

    private static string GetDisplayForWmiInstance(string instance)
    {
        string token = instance.Split('\\', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault()?.Split('&')[0] ?? string.Empty;
        if (string.IsNullOrEmpty(token)) return string.Empty;
        foreach (string display in GetActiveDisplayDevices())
            if (GetDisplayHardwareToken(display).Contains(token, StringComparison.OrdinalIgnoreCase)) return display;
        return string.Empty;
    }

    private static IEnumerable<string> GetActiveDisplayDevices()
    {
        for (uint index = 0; index < 32; index++)
        {
            var device = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevicesW(null, index, ref device, 0)) yield break;
            if (!string.IsNullOrWhiteSpace(device.DeviceName)) yield return device.DeviceName;
        }
    }

    private static Dictionary<string, string> GetDisplayFriendlyNames()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount) != 0) return names;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var paths = new DisplayConfigPathInfo[pathCount];
                var modes = Enumerable.Range(0, checked((int)modeCount))
                    .Select(_ => new DisplayConfigModeInfo { Union = new byte[48] })
                    .ToArray();
                uint actualPaths = pathCount;
                uint actualModes = modeCount;
                int status = QueryDisplayConfig(QdcOnlyActivePaths, ref actualPaths, paths, ref actualModes, modes, IntPtr.Zero);
                if (status == 122 && GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out pathCount, out modeCount) == 0) continue;
                if (status != 0) return names;

                for (int i = 0; i < actualPaths; i++)
                {
                    var source = new DisplayConfigSourceName
                    {
                        Header = new DisplayConfigDeviceInfoHeader { Type = 1, Size = (uint)Marshal.SizeOf<DisplayConfigSourceName>(), AdapterId = paths[i].Source.AdapterId, Id = paths[i].Source.Id }
                    };
                    var target = new DisplayConfigTargetName
                    {
                        Header = new DisplayConfigDeviceInfoHeader { Type = 2, Size = (uint)Marshal.SizeOf<DisplayConfigTargetName>(), AdapterId = paths[i].Target.AdapterId, Id = paths[i].Target.Id }
                    };
                    if (DisplayConfigGetDeviceInfo(ref source) == 0 && DisplayConfigGetDeviceInfo(ref target) == 0 &&
                        !string.IsNullOrWhiteSpace(source.ViewGdiDeviceName) && !string.IsNullOrWhiteSpace(target.MonitorFriendlyDeviceName))
                        names[source.ViewGdiDeviceName] = target.MonitorFriendlyDeviceName;
                }
                break;
            }
        }
        catch { }
        return names;
    }

    public void Dispose()
    {
        foreach (string display in _gammaApplied.ToArray()) RestoreSoftwareGamma(display);
        _gammaApplied.Clear();
        _originalGamma.Clear();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct PhysicalMonitor { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct DisplayDevice { public int Cb; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString; public uint StateFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey; }
    [StructLayout(LayoutKind.Sequential)] private struct GammaRamp { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ushort[] Red; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ushort[] Green; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ushort[] Blue; }
    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigDeviceInfoHeader { public uint Type, Size; public Luid AdapterId; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigSourceName { public DisplayConfigDeviceInfoHeader Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigTargetName { public DisplayConfigDeviceInfoHeader Header; public uint Flags; public int OutputTechnology; public ushort EdidManufactureId, EdidProductCodeId; public uint ConnectorInstance; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string MonitorFriendlyDeviceName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigRational { public uint Numerator, Denominator; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigPathSourceInfo { public Luid AdapterId; public uint Id, ModeInfoIdx, StatusFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigPathTargetInfo { public Luid AdapterId; public uint Id, ModeInfoIdx; public int OutputTechnology, Rotation, Scaling; public DisplayConfigRational RefreshRate; public int ScanLineOrdering; [MarshalAs(UnmanagedType.Bool)] public bool TargetAvailable; public uint StatusFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigPathInfo { public DisplayConfigPathSourceInfo Source; public DisplayConfigPathTargetInfo Target; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayConfigModeInfo { public uint InfoType, Id; public Luid AdapterId; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)] public byte[] Union; }
    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool EnumDisplayDevicesW(string? device, uint deviceNumber, ref DisplayDevice displayDevice, uint flags);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitor[] monitors);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool GetMonitorBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);
    [DllImport("dxva2.dll", SetLastError = true)] private static extern bool DestroyPhysicalMonitors(uint count, [In] PhysicalMonitor[] monitors);
    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDCW(string driver, string device, string? output, IntPtr initData);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool GetDeviceGammaRamp(IntPtr dc, ref GammaRamp ramp);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool SetDeviceGammaRamp(IntPtr dc, ref GammaRamp ramp);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);
    [DllImport("user32.dll", SetLastError = true)] private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DisplayConfigPathInfo[] pathInfoArray, ref uint numModeInfoArrayElements, [Out] DisplayConfigModeInfo[] modeInfoArray, IntPtr currentTopologyId);
    [DllImport("user32.dll", SetLastError = true)] private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceName requestPacket);
    [DllImport("user32.dll", SetLastError = true)] private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetName requestPacket);
}
