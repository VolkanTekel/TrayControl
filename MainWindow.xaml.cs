using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using TrayControl.Services;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using MessageBox = System.Windows.MessageBox;
using ShapePath = System.Windows.Shapes.Path;

namespace TrayControl;

public partial class MainWindow : Window
{
    private const int WmDisplayChange = 0x007E;
    private const int WmDeviceChange = 0x0219;
    private const uint MonitorDefaultToPrimary = 1;
    private const int MdtEffectiveDpi = 0;

    private readonly BrightnessService _brightness = new();
    private readonly BluetoothService _bluetooth = new();
    private readonly AudioMixerService _audioMixer = new();
    private readonly FlyoutTabState _tabState = new();
    private readonly Dictionary<string, DebouncedAction> _debouncers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _audioRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _monitorRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _bluetoothRefreshLock = new(1, 1);
    private readonly Dictionary<string, (TextBlock Status, Button Action, Border AccentBar)> _bluetoothRows = new(StringComparer.Ordinal);
    private TrayHost? _tray;
    private Storyboard? _openStoryboard;
    private long _shownAtTimestamp;
    private bool _initializingStartup;
    private bool _bluetoothInitializing;
    private bool _updatingAudioUi;
    private bool _updatingTabs;
    private bool _outputPickerOpen;

    public MainWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            long shownAt = Interlocked.Read(ref _shownAtTimestamp);
            TimeSpan elapsed = shownAt == 0 ? FlyoutDeactivationPolicy.ActivationGracePeriod : Stopwatch.GetElapsedTime(shownAt);
            if (FlyoutDeactivationPolicy.ShouldHide(elapsed)) HideFlyout();
        };
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessageHook);
        _bluetooth.Changed += OnBluetoothChanged;
        _bluetooth.Notification += message => Dispatcher.BeginInvoke(() => SetBluetoothMessage(message));
        _ = _bluetooth.InitializeAsync();
        _initializingStartup = true;
        StartupCheck.IsChecked = StartupRegistration.IsEnabled();
        _initializingStartup = false;
        Loaded += async (_, _) => await RefreshActiveTabAsync();
    }

    public void AttachTray(TrayHost tray) => _tray = tray;

    public void ShowFlyout()
    {
        SelectTab(FlyoutTabState.DefaultTab, refresh: false);
        PositionOnTrayMonitor();
        Interlocked.Exchange(ref _shownAtTimestamp, Stopwatch.GetTimestamp());
        if (!IsVisible) Show();
        PlayOpenAnimation();
        Activate();
        _ = RefreshActiveTabAsync();
    }

    public Task RefreshAllAsync() => RefreshActiveTabAsync();

    public async Task RefreshActiveTabAsync()
    {
        switch (_tabState.ActiveTab)
        {
            case FlyoutTab.Audio:
                await RefreshAudioAsync();
                break;
            case FlyoutTab.Brightness:
                await RefreshMonitorsAsync();
                break;
            case FlyoutTab.Bluetooth:
                await RefreshBluetoothAsync();
                break;
        }
    }

    private void SelectTab(FlyoutTab tab, bool refresh)
    {
        _tabState.Select(tab);
        _updatingTabs = true;
        AudioTabButton.IsChecked = tab == FlyoutTab.Audio;
        BrightnessTabButton.IsChecked = tab == FlyoutTab.Brightness;
        BluetoothTabButton.IsChecked = tab == FlyoutTab.Bluetooth;
        _updatingTabs = false;

        AudioTabPanel.Visibility = tab == FlyoutTab.Audio ? Visibility.Visible : Visibility.Collapsed;
        BrightnessTabPanel.Visibility = tab == FlyoutTab.Brightness ? Visibility.Visible : Visibility.Collapsed;
        BluetoothTabPanel.Visibility = tab == FlyoutTab.Bluetooth ? Visibility.Visible : Visibility.Collapsed;

        if (refresh && IsVisible) _ = RefreshActiveTabAsync();
    }

    private void PlayOpenAnimation()
    {
        if (_openStoryboard is not null)
        {
            _openStoryboard.Stop(FlyoutRoot);
            _openStoryboard = null;
        }

        FlyoutRoot.Opacity = 0;
        FlyoutSlideTransform.Y = 14;

        var duration = new Duration(TimeSpan.FromMilliseconds(170));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fadeIn = new DoubleAnimation(0, 1, duration) { EasingFunction = ease };
        Storyboard.SetTarget(fadeIn, FlyoutRoot);
        Storyboard.SetTargetProperty(fadeIn, new PropertyPath(OpacityProperty));

        var slideUp = new DoubleAnimation(14, 0, duration) { EasingFunction = ease };
        Storyboard.SetTarget(slideUp, FlyoutRoot);
        Storyboard.SetTargetProperty(slideUp, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

        var storyboard = new Storyboard();
        storyboard.Children.Add(fadeIn);
        storyboard.Children.Add(slideUp);
        _openStoryboard = storyboard;
        storyboard.Begin(FlyoutRoot, isControllable: true);
    }

    private async Task RefreshAudioAsync()
    {
        if (!await _audioRefreshLock.WaitAsync(0)) return;
        try
        {
            AudioMixerSnapshot snapshot = await Task.Run(_audioMixer.GetSnapshot);

            _updatingAudioUi = true;
            MasterDeviceName.Text = snapshot.DeviceName;
            MasterDeviceName.ToolTip = snapshot.DeviceName;
            MasterVolumeSlider.IsEnabled = snapshot.Available;
            MasterMuteButton.IsEnabled = snapshot.Available;
            MasterVolumeSlider.Value = snapshot.MasterVolumePercent;
            MasterVolumeValue.Text = $"%{snapshot.MasterVolumePercent}";
            MasterMuteButton.IsChecked = snapshot.MasterMuted;
            _updatingAudioUi = false;

            SetAudioMessage(snapshot.StatusMessage);
            if (_outputPickerOpen) await LoadOutputDevicesAsync();

            AudioAppList.Children.Clear();
            ClearDebouncersWithPrefix("AUDIO:");

            if (!snapshot.Available || snapshot.Apps.Count == 0)
            {
                AudioEmptyMessage.Visibility = snapshot.Available ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            AudioEmptyMessage.Visibility = Visibility.Collapsed;

            var cardBg = (Brush)FindResource("CardBgBrush");
            var cardBorder = (Brush)FindResource("CardBorderBrush");
            var textPrimary = (Brush)FindResource("TextPrimaryBrush");
            var textSecondary = (Brush)FindResource("TextSecondaryBrush");
            var accentBrush = (Brush)FindResource("AccentBrush");
            var sliderStyle = (Style)FindResource("ModernSliderStyle");
            var muteBtnStyle = (Style)FindResource("MuteIconButtonStyle");
            var systemAudioIcon = (Geometry)FindResource("IconSystemAudio");
            var fallbackAudioIcon = (Geometry)FindResource("IconVolumeHigh");

            foreach (AudioAppEntry app in snapshot.Apps)
            {
                var card = new Border
                {
                    Background = cardBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 7)
                };

                var stack = new StackPanel();

                var headerRow = new Grid();
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                UIElement iconElement = CreateAudioAppIcon(app, systemAudioIcon, fallbackAudioIcon, accentBrush, textSecondary);
                var iconBox = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 30, 36)),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = iconElement
                };
                Grid.SetColumn(iconBox, 0);

                var title = new TextBlock
                {
                    Text = app.DisplayName,
                    Foreground = textPrimary,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = app.DisplayName
                };
                Grid.SetColumn(title, 1);

                headerRow.Children.Add(iconBox);
                headerRow.Children.Add(title);

                var controlRow = new Grid { Margin = new Thickness(0, 7, 0, 0) };
                controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                controlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

                var muteBtn = new ToggleButton
                {
                    Style = muteBtnStyle,
                    IsChecked = app.IsMuted,
                    ToolTip = "Sessize Al / Aç",
                    Margin = new Thickness(0, 0, 6, 0)
                };
                Grid.SetColumn(muteBtn, 0);

                var slider = new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = app.VolumePercent,
                    Style = sliderStyle
                };
                Grid.SetColumn(slider, 1);

                var percentLabel = new TextBlock
                {
                    Text = $"%{app.VolumePercent}",
                    Foreground = textPrimary,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                Grid.SetColumn(percentLabel, 2);

                string groupKey = app.GroupKey;
                muteBtn.Checked += (_, _) => ApplyAppMute(groupKey, true);
                muteBtn.Unchecked += (_, _) => ApplyAppMute(groupKey, false);

                slider.ValueChanged += (_, args) =>
                {
                    int target = (int)Math.Round(args.NewValue);
                    percentLabel.Text = $"%{target}";
                    if (Math.Abs(args.NewValue - args.OldValue) < 0.001) return;
                    string debounceKey = "AUDIO:" + groupKey;
                    if (!_debouncers.TryGetValue(debounceKey, out DebouncedAction? debounce))
                        _debouncers[debounceKey] = debounce = new DebouncedAction(TimeSpan.FromMilliseconds(30));
                    debounce.Schedule(() =>
                    {
                        AudioControlResult result = _audioMixer.SetAppVolume(groupKey, target);
                        if (!result.Succeeded) Dispatcher.BeginInvoke(() => SetAudioMessage(result.Message));
                    });
                };

                controlRow.Children.Add(muteBtn);
                controlRow.Children.Add(slider);
                controlRow.Children.Add(percentLabel);

                stack.Children.Add(headerRow);
                stack.Children.Add(controlRow);
                card.Child = stack;
                AudioAppList.Children.Add(card);
            }
        }
        catch (Exception ex)
        {
            _updatingAudioUi = false;
            SetAudioMessage($"Ses mikseri yüklenemedi: {ex.Message}");
        }
        finally
        {
            _audioRefreshLock.Release();
        }
    }

    private void ApplyAppMute(string groupKey, bool muted)
    {
        _ = Task.Run(() =>
        {
            AudioControlResult result = _audioMixer.SetAppMute(groupKey, muted);
            if (!result.Succeeded) Dispatcher.BeginInvoke(() => SetAudioMessage(result.Message));
        });
    }

    private static UIElement CreateAudioAppIcon(
        AudioAppEntry app,
        Geometry systemIcon,
        Geometry fallbackIcon,
        Brush accentBrush,
        Brush secondaryBrush)
    {
        if (!app.IsSystemSounds && TryExtractAppIcon(app.ExecutablePath) is BitmapSource bitmap)
        {
            return new Image
            {
                Source = bitmap,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        return new ShapePath
        {
            Data = app.IsSystemSounds ? systemIcon : fallbackIcon,
            Fill = app.IsSystemSounds ? accentBrush : secondaryBrush,
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static BitmapSource? TryExtractAppIcon(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        try
        {
            if (!File.Exists(exePath)) return null;
            using Icon? icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon is null) return null;
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(16, 16));
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    private async Task RefreshMonitorsAsync()
    {
        if (!await _monitorRefreshLock.WaitAsync(0)) return;
        try
        {
            SetMonitorMessage("Monitörler sorgulanıyor…");
            IReadOnlyList<MonitorBrightness> monitors = await Task.Run(_brightness.GetMonitors);
            MonitorList.Children.Clear();
            ClearDebouncersWithPrefix("MON:");
            if (monitors.Count == 0)
            {
                SetMonitorMessage("Parlaklık denetimi bulunamadı. DDC/CI'yi etkinleştirin veya bu ekran parlaklık ayarını desteklemiyor olabilir.");
                return;
            }

            SetMonitorMessage(monitors.Any(m => m.IsWmiFallback)
                ? "DDC/CI bulunamadı; dahili ekran için WMI yedeği kullanılıyor."
                : null);

            var cardBg = (Brush)FindResource("CardBgBrush");
            var cardBorder = (Brush)FindResource("CardBorderBrush");
            var textPrimary = (Brush)FindResource("TextPrimaryBrush");
            var textSecondary = (Brush)FindResource("TextSecondaryBrush");
            var badgeBg = (Brush)FindResource("SoftwareBadgeBgBrush");
            var badgeBorder = (Brush)FindResource("SoftwareBadgeBorderBrush");
            var badgeText = (Brush)FindResource("SoftwareBadgeTextBrush");
            var monitorIcon = (Geometry)FindResource("IconMonitor");
            var sunIcon = (Geometry)FindResource("IconSun");
            var sliderStyle = (Style)FindResource("ModernSliderStyle");

            foreach (MonitorBrightness monitor in monitors)
            {
                var panel = new Border
                {
                    Background = cardBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 8)
                };

                var stack = new StackPanel();
                var heading = new Grid();
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var monitorGlyph = new ShapePath
                {
                    Data = monitorIcon,
                    Fill = textSecondary,
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(monitorGlyph, 0);

                var title = new TextBlock
                {
                    Text = monitor.Name,
                    Foreground = textPrimary,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = monitor.Name
                };
                Grid.SetColumn(title, 1);

                var softwareBadge = new Border
                {
                    Background = badgeBg,
                    BorderBrush = badgeBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = monitor.IsSoftwareFallback ? Visibility.Visible : Visibility.Collapsed,
                    Child = new TextBlock
                    {
                        Text = "Yazılımsal",
                        Foreground = badgeText,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold
                    }
                };
                Grid.SetColumn(softwareBadge, 2);

                heading.Children.Add(monitorGlyph);
                heading.Children.Add(title);
                heading.Children.Add(softwareBadge);

                var controlsRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
                controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

                var sunGlyph = new ShapePath
                {
                    Data = sunIcon,
                    Fill = textSecondary,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(sunGlyph, 0);

                var slider = new Slider
                {
                    Minimum = monitor.Minimum,
                    Maximum = monitor.Maximum,
                    Value = BrightnessService.Clamp(monitor.Current, monitor.Minimum, monitor.Maximum),
                    Style = sliderStyle,
                    Tag = monitor
                };
                Grid.SetColumn(slider, 1);

                var value = new TextBlock
                {
                    Text = $"%{slider.Value:0}",
                    Foreground = textPrimary,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                Grid.SetColumn(value, 2);

                slider.ValueChanged += (_, args) =>
                {
                    value.Text = $"%{args.NewValue:0}";
                    if (args.NewValue == args.OldValue) return;
                    string key = "MON:" + monitor.Id;
                    if (!_debouncers.TryGetValue(key, out var debounce))
                        _debouncers[key] = debounce = new DebouncedAction(TimeSpan.FromMilliseconds(40));
                    int target = (int)Math.Round(args.NewValue);
                    debounce.Schedule(() =>
                    {
                        BrightnessSetResult result = _brightness.SetBrightness(monitor, target);
                        Dispatcher.BeginInvoke(() =>
                        {
                            softwareBadge.Visibility = result.IsSoftwareFallback ? Visibility.Visible : Visibility.Collapsed;
                            if (!result.Succeeded) SetMonitorMessage($"{monitor.Name}: {result.Message}");
                            else if (result.IsSoftwareFallback) SetMonitorMessage($"{monitor.Name}: {result.Message}");
                        });
                    });
                };

                controlsRow.Children.Add(sunGlyph);
                controlsRow.Children.Add(slider);
                controlsRow.Children.Add(value);

                stack.Children.Add(heading);
                stack.Children.Add(controlsRow);
                panel.Child = stack;
                MonitorList.Children.Add(panel);
            }
        }
        finally
        {
            _monitorRefreshLock.Release();
        }
    }

    private async Task RefreshBluetoothAsync()
    {
        if (!await _bluetoothRefreshLock.WaitAsync(0)) return;
        try
        {
            _bluetoothInitializing = true;
            bool? enabled = await _bluetooth.GetRadioEnabledAsync();
            BluetoothToggle.IsEnabled = enabled.HasValue;
            BluetoothToggle.IsChecked = enabled;
            UpdateBluetoothHeaderState(enabled);
            _bluetoothInitializing = false;
            var devices = await _bluetooth.GetPairedDevicesAsync();
            DeviceList.Children.Clear();
            _bluetoothRows.Clear();

            if (devices.Count == 0) SetBluetoothMessage(enabled == false ? "Bluetooth kapalı." : "Eşleşmiş cihaz bulunamadı.");
            else if (enabled == false) SetBluetoothMessage("Bluetooth kapalı; cihaz bağlantıları devre dışı.");
            else SetBluetoothMessage(null);

            var cardStyle = (Style)FindResource("DeviceCardStyle");
            var connectBtnStyle = (Style)FindResource("BluetoothConnectButtonStyle");
            var disconnectBtnStyle = (Style)FindResource("BluetoothDisconnectButtonStyle");
            var accentBrush = (Brush)FindResource("AccentBrush");
            var textPrimary = (Brush)FindResource("TextPrimaryBrush");
            var textSecondary = (Brush)FindResource("TextSecondaryBrush");

            foreach (BluetoothDeviceEntry device in devices)
            {
                var card = new Border { Style = cardStyle };
                var grid = new Grid { Margin = new Thickness(0, 9, 10, 9) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var accentBar = new Border
                {
                    Width = 3,
                    CornerRadius = new CornerRadius(1.5),
                    Background = accentBrush,
                    Margin = new Thickness(4, 1, 0, 1),
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Visibility = device.Connected ? Visibility.Visible : Visibility.Collapsed
                };
                Grid.SetColumn(accentBar, 0);

                var iconContainer = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(7),
                    Background = device.Connected
                        ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 46, 64))
                        : new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 30, 36)),
                    Margin = new Thickness(10, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new ShapePath
                    {
                        Data = (Geometry)FindResource(GetBluetoothDeviceIconKey(device.Name)),
                        Fill = device.Connected ? accentBrush : textSecondary,
                        Width = 15,
                        Height = 15,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Grid.SetColumn(iconContainer, 1);

                var labels = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                labels.Children.Add(new TextBlock
                {
                    Text = device.Name,
                    Foreground = textPrimary,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = device.Name
                });

                var statusLabel = new TextBlock
                {
                    Text = device.Battery is null ? device.Status : $"{device.Status} • {device.Battery}",
                    Foreground = textSecondary,
                    FontSize = 11,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                labels.Children.Add(statusLabel);
                Grid.SetColumn(labels, 2);

                BluetoothDevicePresentation presentation = BluetoothPresentationPolicy.Create(device.RadioEnabled, device.Connected);
                var action = new Button
                {
                    Content = presentation.ButtonText,
                    Style = presentation.Connected ? disconnectBtnStyle : connectBtnStyle,
                    Tag = device,
                    IsEnabled = presentation.ButtonEnabled,
                    VerticalAlignment = VerticalAlignment.Center
                };
                action.Click += async (_, _) =>
                {
                    bool connect = !device.Connected;
                    action.IsEnabled = false;
                    action.Content = connect ? "Bağlanıyor..." : "Kesiliyor...";
                    statusLabel.Text = connect ? "Windows bağlantı isteği işleniyor…" : "Windows bağlantı kesme isteği işleniyor…";
                    BluetoothConnectionResult result = await _bluetooth.SetConnectionAsync(device, connect);
                    await RefreshBluetoothAsync();
                    SetBluetoothMessage(result.Message);
                };
                Grid.SetColumn(action, 3);

                _bluetoothRows[device.Id] = (statusLabel, action, accentBar);
                grid.Children.Add(accentBar);
                grid.Children.Add(iconContainer);
                grid.Children.Add(labels);
                grid.Children.Add(action);
                card.Child = grid;
                DeviceList.Children.Add(card);
            }
        }
        catch (Exception ex) { _bluetoothInitializing = false; SetBluetoothMessage($"Bluetooth bilgisi alınamadı: {ex.Message}"); }
        finally { _bluetoothRefreshLock.Release(); }
    }

    private void OnBluetoothChanged()
    {
        bool? radioEnabled = _bluetooth.RadioEnabled;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (radioEnabled == false) SetBluetoothOffImmediately();
            if (IsVisible && _tabState.ActiveTab == FlyoutTab.Bluetooth) _ = RefreshBluetoothAsync();
        });
    }

    private void SetBluetoothOffImmediately()
    {
        UpdateBluetoothHeaderState(false);
        SetBluetoothMessage("Bluetooth kapalı; cihaz bağlantıları devre dışı.");
        foreach (var row in _bluetoothRows.Values)
        {
            row.Status.Text = "Bluetooth Kapalı / Bağlı Değil";
            row.Action.Content = "Bluetooth Kapalı";
            row.Action.IsEnabled = false;
            row.AccentBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateBluetoothHeaderState(bool? enabled)
    {
        BluetoothStateText.Text = enabled == true ? "Açık" : enabled == false ? "Kapalı" : "Yok";
        BluetoothHeaderIcon.Fill = (Brush)FindResource(enabled == true ? "AccentBrush" : "TextMutedBrush");
    }

    private static string GetBluetoothDeviceIconKey(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return "IconBluetooth";
        string n = deviceName.ToLowerInvariant();
        if (n.Contains("headphone") || n.Contains("headset") || n.Contains("kulaklık") || n.Contains("kulaklik") ||
            n.Contains("airpods") || n.Contains("buds") || n.Contains("pods") || n.Contains("ear") ||
            n.Contains("wh-") || n.Contains("wf-") || n.Contains("qc") || n.Contains("jabra") ||
            n.Contains("beats") || n.Contains("soundcore") || n.Contains("sennheiser") || n.Contains("hyperx") ||
            n.Contains("steelseries") || n.Contains("jbl tune") || n.Contains("freebuds"))
            return "IconHeadphones";

        if (n.Contains("speaker") || n.Contains("hoparlör") || n.Contains("hoparlor") || n.Contains("soundbar") ||
            n.Contains("flip") || n.Contains("charge") || n.Contains("boom") || n.Contains("marshall") ||
            n.Contains("echo") || n.Contains("homepod") || n.Contains("sonos") || n.Contains("jbl"))
            return "IconSpeaker";

        if (n.Contains("mouse") || n.Contains("fare") || n.Contains("keyboard") || n.Contains("klavye") ||
            n.Contains("mx master") || n.Contains("mx anywhere") || n.Contains("mx keys") || n.Contains("keychron") ||
            n.Contains("trackpad") || n.Contains("controller") || n.Contains("gamepad") || n.Contains("xbox") ||
            n.Contains("dualsense"))
            return "IconInputDevice";

        return "IconBluetooth";
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is WmDisplayChange or WmDeviceChange)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible && _tabState.ActiveTab == FlyoutTab.Brightness) _ = RefreshMonitorsAsync();
            });
        }
        return IntPtr.Zero;
    }

    private void PositionOnTrayMonitor()
    {
        NativePoint point = GetCursorPos(out NativePoint cursor) ? cursor : default;
        IntPtr monitor = MonitorFromPoint(point, MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero) monitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
        if (monitor == IntPtr.Zero) return;

        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfoW(monitor, ref info)) return;

        uint dpiX = 96, dpiY = 96;
        int dpiResult = GetDpiForMonitor(monitor, MdtEffectiveDpi, out dpiX, out dpiY);
        if (dpiResult != 0 || dpiX == 0 || dpiY == 0)
        {
            DpiScale visualDpi = VisualTreeHelper.GetDpi(this);
            dpiX = (uint)Math.Max(96, Math.Round(visualDpi.DpiScaleX * 96));
            dpiY = (uint)Math.Max(96, Math.Round(visualDpi.DpiScaleY * 96));
        }

        double windowWidth = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 412 : Width);
        double windowHeight = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 476 : Height);
        var work = info.Work;
        DipPosition position = FlyoutPlacement.Calculate(
            new PhysicalWorkArea(work.Left, work.Top, work.Right, work.Bottom),
            dpiX, dpiY, windowWidth, windowHeight, marginPhysicalPixels: 2);
        Left = position.Left;
        Top = position.Top;
    }

    private void HideFlyout()
    {
        if (_openStoryboard is not null)
        {
            _openStoryboard.Stop(FlyoutRoot);
            _openStoryboard = null;
        }
        CloseOutputDevicePicker();
        if (IsVisible) Hide();
        AudioAppList.Children.Clear();
        MonitorList.Children.Clear();
        DeviceList.Children.Clear();
        _bluetoothRows.Clear();
        foreach (DebouncedAction debounce in _debouncers.Values) debounce.Dispose();
        _debouncers.Clear();
        _audioMixer.ReleaseSessions();
    }

    private void CloseOutputDevicePicker()
    {
        _outputPickerOpen = false;
        OutputDevicePickerPanel.Visibility = Visibility.Collapsed;
        OutputDeviceList.Children.Clear();
        OutputDeviceChevronRotate.Angle = 0;
    }

    private async void OutputDeviceSelector_Click(object sender, RoutedEventArgs e)
    {
        if (_outputPickerOpen)
        {
            CloseOutputDevicePicker();
            return;
        }

        _outputPickerOpen = true;
        OutputDeviceChevronRotate.Angle = 180;
        OutputDevicePickerPanel.Visibility = Visibility.Visible;
        await LoadOutputDevicesAsync();
    }

    private async Task LoadOutputDevicesAsync()
    {
        OutputDeviceList.Children.Clear();
        IReadOnlyList<AudioOutputDevice> devices = await Task.Run(_audioMixer.GetOutputDevices);
        if (!_outputPickerOpen) return;

        var textPrimary = (Brush)FindResource("TextPrimaryBrush");
        var textSecondary = (Brush)FindResource("TextSecondaryBrush");
        var accentBrush = (Brush)FindResource("AccentBrush");
        var itemStyle = (Style)FindResource("OutputDeviceItemButtonStyle");
        var checkIcon = (Geometry)FindResource("IconCheck");

        if (devices.Count == 0)
        {
            OutputDeviceList.Children.Add(new TextBlock
            {
                Text = "Aktif ses çıkış aygıtı bulunamadı.",
                Foreground = textSecondary,
                FontSize = 11.5,
                Margin = new Thickness(6, 4, 6, 4)
            });
            return;
        }

        foreach (AudioOutputDevice device in devices)
        {
            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var accentBar = new Border
            {
                Width = 3,
                Height = 14,
                CornerRadius = new CornerRadius(1.5),
                Background = accentBrush,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = device.IsDefault ? Visibility.Visible : Visibility.Hidden
            };
            Grid.SetColumn(accentBar, 0);

            var label = new TextBlock
            {
                Text = device.Name,
                Foreground = device.IsDefault ? textPrimary : textSecondary,
                FontSize = 12,
                FontWeight = device.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = device.Name
            };
            Grid.SetColumn(label, 1);

            var checkGlyph = new ShapePath
            {
                Data = checkIcon,
                Fill = accentBrush,
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0),
                Visibility = device.IsDefault ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetColumn(checkGlyph, 2);

            rowGrid.Children.Add(accentBar);
            rowGrid.Children.Add(label);
            rowGrid.Children.Add(checkGlyph);

            var itemButton = new Button
            {
                Style = itemStyle,
                Content = rowGrid
            };
            string targetId = device.Id;
            bool isDefault = device.IsDefault;
            itemButton.Click += async (_, _) =>
            {
                CloseOutputDevicePicker();
                if (isDefault) return;
                AudioControlResult result = await Task.Run(() => _audioMixer.SetDefaultOutputDevice(targetId));
                if (!result.Succeeded) SetAudioMessage(result.Message);
                await RefreshAudioAsync();
            };

            OutputDeviceList.Children.Add(itemButton);
        }
    }

    private void ClearDebouncersWithPrefix(string prefix)
    {
        var keys = _debouncers.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (string key in keys)
        {
            _debouncers[key].Dispose();
            _debouncers.Remove(key);
        }
    }

    private void TabButton_Checked(object sender, RoutedEventArgs e)
    {
        if (_updatingTabs || !IsLoaded) return;
        if (ReferenceEquals(sender, AudioTabButton)) SelectTab(FlyoutTab.Audio, refresh: true);
        else if (ReferenceEquals(sender, BrightnessTabButton)) SelectTab(FlyoutTab.Brightness, refresh: true);
        else if (ReferenceEquals(sender, BluetoothTabButton)) SelectTab(FlyoutTab.Bluetooth, refresh: true);
    }

    private void MasterVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MasterVolumeValue is null) return;
        int target = (int)Math.Round(e.NewValue);
        MasterVolumeValue.Text = $"%{target}";
        if (_updatingAudioUi || Math.Abs(e.NewValue - e.OldValue) < 0.001) return;

        const string key = "AUDIO:MASTER";
        if (!_debouncers.TryGetValue(key, out DebouncedAction? debounce))
            _debouncers[key] = debounce = new DebouncedAction(TimeSpan.FromMilliseconds(25));
        debounce.Schedule(() =>
        {
            AudioControlResult result = _audioMixer.SetMasterVolume(target);
            if (!result.Succeeded) Dispatcher.BeginInvoke(() => SetAudioMessage(result.Message));
        });
    }

    private void MasterMuteButton_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingAudioUi || MasterMuteButton.IsChecked is not bool muted) return;
        _ = Task.Run(() =>
        {
            AudioControlResult result = _audioMixer.SetMasterMute(muted);
            if (!result.Succeeded) Dispatcher.BeginInvoke(() => SetAudioMessage(result.Message));
        });
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshActiveTabAsync();
    private void RefreshMonitors_Click(object sender, RoutedEventArgs e) => _ = RefreshMonitorsAsync();
    private void Close_Click(object sender, RoutedEventArgs e) => HideFlyout();
    private void StartupCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingStartup || StartupCheck.IsChecked is not bool enabled) return;
        try { StartupRegistration.SetEnabled(enabled); _tray?.SyncStartupCheck(enabled); }
        catch (Exception ex) { MessageBox.Show($"Başlangıç ayarı kaydedilemedi: {ex.Message}", "TrayControl", MessageBoxButton.OK, MessageBoxImage.Warning); StartupCheck.IsChecked = StartupRegistration.IsEnabled(); }
    }
    private async void BluetoothToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_bluetoothInitializing || BluetoothToggle.IsChecked is not bool enabled) return;
        BluetoothToggle.IsEnabled = false;
        UpdateBluetoothHeaderState(enabled);
        await _bluetooth.SetRadioEnabledAsync(enabled);
        await RefreshBluetoothAsync();
    }
    private void Pair_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (Exception ex) { SetBluetoothMessage($"Bluetooth ayarları açılamadı: {ex.Message}"); }
    }
    private void SetAudioMessage(string? message)
    {
        AudioMessage.Text = message ?? string.Empty;
        AudioMessageBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }
    private void SetMonitorMessage(string? message)
    {
        MonitorMessage.Text = message ?? string.Empty;
        MonitorMessageBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }
    private void SetBluetoothMessage(string? message)
    {
        BluetoothMessage.Text = message ?? string.Empty;
        BluetoothMessageBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var debounce in _debouncers.Values) debounce.Dispose();
        _debouncers.Clear();
        _audioMixer.Dispose();
        _brightness.Dispose();
        _bluetooth.Dispose();
        _audioRefreshLock.Dispose();
        _monitorRefreshLock.Dispose();
        _bluetoothRefreshLock.Dispose();
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("shcore.dll", SetLastError = true)] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
