using Microsoft.Win32;
using System.IO;

namespace TrayControl.Services;

public static class StartupRegistration
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static string BuildCommand(string executablePath) => $"\"{executablePath}\" --minimized";
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunPath, writable: false);
        return key?.GetValue("TrayControl") is string;
    }
    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunPath, writable: true) ?? throw new InvalidOperationException("Kullanıcı başlangıç kaydı açılamadı.");
        if (enabled) key.SetValue("TrayControl", BuildCommand("%LocalAppData%\\TrayControl\\TrayControl.exe"), RegistryValueKind.ExpandString);
        else key.DeleteValue("TrayControl", throwOnMissingValue: false);
    }
}

public sealed class DebouncedAction : IDisposable
{
    private readonly TimeSpan _delay;
    private CancellationTokenSource? _pending;
    public DebouncedAction(TimeSpan? delay = null) => _delay = delay ?? TimeSpan.FromMilliseconds(40);
    public void Schedule(Action action)
    {
        _pending?.Cancel();
        _pending?.Dispose();
        var cts = _pending = new CancellationTokenSource();
        _ = RunAsync(action, cts);
    }
    private async Task RunAsync(Action action, CancellationTokenSource cts)
    {
        try { await Task.Delay(_delay, cts.Token).ConfigureAwait(false); action(); }
        catch (OperationCanceledException) { }
    }
    public void Dispose() { _pending?.Cancel(); _pending?.Dispose(); _pending = null; }
}



