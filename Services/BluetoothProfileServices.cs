using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayControl.Services;

public sealed record BluetoothProfileServiceAttempt(Guid Service, uint ErrorCode)
{
    public bool Succeeded => ErrorCode == 0;
}

public sealed record BluetoothProfileServiceResult(IReadOnlyList<BluetoothProfileServiceAttempt> Attempts)
{
    public bool AnySucceeded => Attempts.Any(attempt => attempt.Succeeded);
    public string Summary => Attempts.Count == 0
        ? "adres bulunamadı"
        : string.Join(", ", Attempts.Select(attempt => $"{attempt.Service:B}={(attempt.Succeeded ? "OK" : BluetoothProfileServices.DescribeError(attempt.ErrorCode))}"));
}

public static class BluetoothProfileServices
{
    public static readonly Guid A2dpSink = new("0000110B-0000-1000-8000-00805F9B34FB");
    public static readonly Guid HandsFree = new("0000111E-0000-1000-8000-00805F9B34FB");
    public const uint ServiceDisable = 0;
    public const uint ServiceEnable = 1;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorDeviceNotConnected = 1167;
    private const uint ErrorDeviceNotFound = 1168;
    private const uint ErrorServiceDoesNotExist = 1060;
    private const uint ErrorTimeout = 1460;

    public static int NativeDeviceInfoSize => Marshal.SizeOf<BluetoothDeviceInfo>();

    public static BluetoothProfileServiceResult SetServices(string? address, string name, bool enable)
    {
        if (!TryParseAddress(address, out ulong numericAddress))
            return new BluetoothProfileServiceResult(Array.Empty<BluetoothProfileServiceAttempt>());

        var device = new BluetoothDeviceInfo
        {
            Size = (uint)Marshal.SizeOf<BluetoothDeviceInfo>(),
            Address = numericAddress,
            Remembered = 1,
            Authenticated = 1,
            Name = name ?? string.Empty
        };
        uint flags = enable ? ServiceEnable : ServiceDisable;
        var attempts = new List<BluetoothProfileServiceAttempt>(2);
        foreach (Guid service in new[] { A2dpSink, HandsFree })
        {
            try
            {
                Guid serviceId = service;
                uint error = BluetoothSetServiceState(IntPtr.Zero, ref device, ref serviceId, flags);
                attempts.Add(new BluetoothProfileServiceAttempt(serviceId, error));
            }
            catch (Exception ex)
            {
                uint error = ex switch
                {
                    DllNotFoundException => 126,
                    EntryPointNotFoundException => 127,
                    _ => unchecked((uint)Marshal.GetLastWin32Error())
                };
                if (error == 0) error = 31;
                attempts.Add(new BluetoothProfileServiceAttempt(service, error));
                BluetoothDebugLog.Write($"BluetoothSetServiceState exception={ex.GetType().Name}: {ex.Message}");
            }
        }
        return new BluetoothProfileServiceResult(attempts);
    }

    public static bool TryParseAddress(string? address, out ulong numericAddress)
    {
        numericAddress = 0;
        if (string.IsNullOrWhiteSpace(address)) return false;
        string normalized = new(address.Where(Uri.IsHexDigit).ToArray());
        if (normalized.Length != 12) return false;
        return ulong.TryParse(normalized, System.Globalization.NumberStyles.HexNumber, null, out numericAddress);
    }

    public static string DescribeError(uint errorCode) => errorCode switch
    {
        0 => "başarılı",
        ErrorAccessDenied => "Windows erişimi reddetti (5)",
        ErrorDeviceNotConnected => "cihaz bağlı değil (1167)",
        ErrorDeviceNotFound => "cihaz bulunamadı (1168)",
        ErrorServiceDoesNotExist => "ses profili desteklenmiyor (1060)",
        ErrorTimeout => "Bluetooth işlemi zaman aşımına uğradı (1460)",
        _ => $"Windows Bluetooth API hatası ({errorCode})"
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BluetoothDeviceInfo
    {
        public uint Size;
        public ulong Address;
        public uint ClassOfDevice;
        public int Connected;
        public int Remembered;
        public int Authenticated;
        public SystemTime LastSeen;
        public SystemTime LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(
        IntPtr radio,
        ref BluetoothDeviceInfo deviceInfo,
        ref Guid service,
        uint flags);
}

public static class BluetoothConnectionFailureMessages
{
    public static string Describe(
        BluetoothAudioCommandResult audio,
        BluetoothProfileServiceResult profiles,
        bool? actualConnected,
        bool connect)
    {
        uint? apiError = profiles.Attempts
            .Where(attempt => !attempt.Succeeded)
            .Select(attempt => (uint?)attempt.ErrorCode)
            .FirstOrDefault();

        if (apiError == 1460) return "Bluetooth bağlantısı zaman aşımına uğradı; cihaz erişilebilir olmayabilir.";
        if (apiError == 5) return "Windows Bluetooth hizmeti bu kullanıcı isteğini reddetti (erişim reddedildi).";
        if (apiError == 1167) return "Bluetooth cihazı şu anda erişilebilir değil veya bağlı değil.";
        if (profiles.AnySucceeded)
            return "Windows ses profilini etkinleştirdi ancak cihaz bağlantısı doğrulanmadı.";
        if (apiError == 1060)
        {
            return audio.HasMatchedEndpoint
                ? "Windows bu cihazın Bluetooth ses profilini desteklemiyor (hata 1060)."
                : "Bu cihaz için Windows ses profili yok (hata 1060); Windows Bluetooth ayarlarından bağlayın.";
        }

        if (audio.HasMatchedEndpoint && audio.Succeeded == 0)
        {
            string hr = $"0x{unchecked((uint)audio.LastHResult):X8}";
            return $"Windows Bluetooth ses sürücüsü bağlantı isteğini reddetti ({hr}).";
        }
        if (audio.HasMatchedEndpoint && audio.Succeeded > 0)
            return "Windows ses komutunu kabul etti ancak bağlantı durumu değişmedi.";
        if (actualConnected.HasValue && actualConnected.Value != connect)
            return "Windows bağlantı durumunu değiştirmedi; cihazı Bluetooth ayarlarından kontrol edin.";
        return "Windows Bluetooth bağlantı durumu doğrulanamadı.";
    }
}

public static class BluetoothDebugLog
{
    private const int MaximumBytes = 50 * 1024;
    private static readonly object Sync = new();
    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TrayControl",
        "bt-debug.log");

    public static void Write(string message)
    {
        try
        {
            string path = LogPath;
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            byte[] line = Encoding.UTF8.GetBytes($"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
            lock (Sync)
            {
                byte[] old = File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();
                byte[] combined = new byte[old.Length + line.Length];
                Buffer.BlockCopy(old, 0, combined, 0, old.Length);
                Buffer.BlockCopy(line, 0, combined, old.Length, line.Length);
                if (combined.Length > MaximumBytes)
                {
                    int start = combined.Length - MaximumBytes;
                    while (start < combined.Length && (combined[start] & 0xC0) == 0x80) start++;
                    combined = combined[start..];
                }
                File.WriteAllBytes(path, combined);
            }
        }
        catch { }
    }
}
