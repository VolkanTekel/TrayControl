using System.Threading;
using System.Windows;
using TrayControl.Services;

namespace TrayControl;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private TrayHost? _tray;
    private MainWindow? _window;
    private EventWaitHandle? _showSignal;
    private EventWaitHandle? _shutdownSignal;
    private string MutexName => $"Local\\TrayControl-{Environment.UserName}";

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceSignalNames.ShowEvent(Environment.UserName));
        _shutdownSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceSignalNames.ShutdownEvent(Environment.UserName));
        _mutex = new Mutex(true, MutexName, out bool created);
        if (!created)
        {
            try { _showSignal.Set(); } catch (ObjectDisposedException) { }
            Shutdown();
            return;
        }

        base.OnStartup(e);
        _window = new MainWindow();
        _tray = new TrayHost(_window, () => _window.RefreshAllAsync());
        _window.AttachTray(_tray);
        StartSignalWaiter(_showSignal, () => _window?.ShowFlyout());
        StartSignalWaiter(_shutdownSignal, Shutdown);
        if (!Arguments.StartMinimized(e.Args)) _window.ShowFlyout();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _showSignal?.Dispose();
        _shutdownSignal?.Dispose();
        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
            _mutex.Dispose();
        }
        base.OnExit(e);
    }

    private void StartSignalWaiter(EventWaitHandle signal, Action action)
    {
        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    signal.WaitOne();
                    Dispatcher.BeginInvoke(action);
                }
            }
            catch (ObjectDisposedException) { }
        });
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLogger.Write("WPF Dispatcher", e.Exception);
        e.Handled = true;
        try { System.Windows.MessageBox.Show("TrayControl beklenmeyen bir hatayla karşılaştı. Ayrıntılar crash.log dosyasına yazıldı.", "TrayControl", MessageBoxButton.OK, MessageBoxImage.Error); }
        catch { }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Exception exception = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Bilinmeyen uygulama hatası.");
        CrashLogger.Write("AppDomain UnhandledException (terminating=" + e.IsTerminating + ")", exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLogger.Write("TaskScheduler UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}

