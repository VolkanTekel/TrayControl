namespace TrayControl.Services;

public enum BrightnessControlMode
{
    Failed,
    Hardware,
    Wmi,
    Software
}

public sealed record BrightnessSetResult(BrightnessControlMode Mode, string Message)
{
    public bool Succeeded => Mode != BrightnessControlMode.Failed;
    public bool IsSoftwareFallback => Mode == BrightnessControlMode.Software;
}

public static class BrightnessFallbackPolicy
{
    public const int VcpAttempts = 2;
    public static readonly TimeSpan VcpRetryDelay = TimeSpan.FromMilliseconds(30);

    public static BrightnessControlMode Choose(bool setMonitorSucceeded, bool setVcpSucceeded, bool wmiSucceeded, bool gammaSucceeded)
    {
        if (setMonitorSucceeded || setVcpSucceeded) return BrightnessControlMode.Hardware;
        if (wmiSucceeded) return BrightnessControlMode.Wmi;
        return gammaSucceeded ? BrightnessControlMode.Software : BrightnessControlMode.Failed;
    }
}
