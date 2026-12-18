using System.IO;

namespace TrayControl.Services;

public static class FlyoutDeactivationPolicy
{
    public static readonly TimeSpan ActivationGracePeriod = TimeSpan.FromMilliseconds(250);

    public static bool ShouldHide(TimeSpan timeSinceShown) =>
        timeSinceShown >= ActivationGracePeriod;
}

public static class InstanceSignalNames
{
    public static string ShowEvent(string userName) => $"Local\\TrayControl-{userName}-Show";
    public static string ShutdownEvent(string userName) => $"Local\\TrayControl-{userName}-Shutdown";

    public static bool SignalExisting(string eventName)
    {
        try
        {
            using EventWaitHandle signal = EventWaitHandle.OpenExisting(eventName);
            return signal.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

public static class ComCallGuard
{
    public static bool TryInvoke(Func<bool> call)
    {
        try { return call(); }
        catch (Exception) { return false; }
    }
}

public static class CrashLogger
{
    private static readonly object Sync = new();
    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TrayControl",
        "crash.log");

    public static void Write(string source, Exception exception)
    {
        try
        {
            string path = LogPath;
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string entry = $"[{DateTimeOffset.Now:O}] [{source}]{Environment.NewLine}{exception}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}";
            lock (Sync) File.AppendAllText(path, entry);
        }
        catch { }
    }
}
