using System.Windows;

namespace TrayControl;

public static class Arguments
{
    public static bool StartMinimized(IEnumerable<string> args) => args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
}
