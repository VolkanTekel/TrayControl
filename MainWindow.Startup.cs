namespace TrayControl;

public partial class MainWindow
{
    public void SetStartupChecked(bool enabled)
    {
        _initializingStartup = true;
        StartupCheck.IsChecked = enabled;
        _initializingStartup = false;
    }
}
