namespace TrayControl.Services;

public enum FlyoutTab
{
    Audio = 0,
    Brightness = 1,
    Bluetooth = 2
}

public sealed class FlyoutTabState
{
    public const FlyoutTab DefaultTab = FlyoutTab.Audio;

    public FlyoutTab ActiveTab { get; private set; } = DefaultTab;

    public bool Select(FlyoutTab tab)
    {
        if (ActiveTab == tab) return false;
        ActiveTab = tab;
        return true;
    }

    public void ResetToDefault() => ActiveTab = DefaultTab;
}
