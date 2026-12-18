namespace TrayControl.Services;

public readonly record struct PhysicalWorkArea(int Left, int Top, int Right, int Bottom);
public readonly record struct DipPosition(double Left, double Top);

public static class FlyoutPlacement
{
    public static DipPosition Calculate(
        PhysicalWorkArea workArea,
        double dpiX,
        double dpiY,
        double windowWidthDip,
        double windowHeightDip,
        double marginPhysicalPixels = 8)
    {
        double scaleX = Math.Max(1, dpiX) / 96d;
        double scaleY = Math.Max(1, dpiY) / 96d;
        double marginDipX = marginPhysicalPixels / scaleX;
        double marginDipY = marginPhysicalPixels / scaleY;

        double minLeft = workArea.Left / scaleX + marginDipX;
        double maxLeft = workArea.Right / scaleX - windowWidthDip - marginDipX;
        double minTop = workArea.Top / scaleY + marginDipY;
        double maxTop = workArea.Bottom / scaleY - windowHeightDip - marginDipY;

        return new DipPosition(
            Clamp(workArea.Right / scaleX - windowWidthDip - marginDipX, minLeft, maxLeft),
            Clamp(workArea.Bottom / scaleY - windowHeightDip - marginDipY, minTop, maxTop));
    }

    private static double Clamp(double value, double minimum, double maximum)
    {
        if (maximum < minimum) return minimum;
        return Math.Clamp(value, minimum, maximum);
    }
}
