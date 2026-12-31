using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuadExplorer.Dialogs;
using QuadExplorer.Interop;
using QuadExplorer.Services;

namespace QuadExplorer;

/// <summary>
/// 앱 시작/종료. 단일 인스턴스(두 번째 실행은 기존 창을 보여주고 끝남), 전역 예외 처리, 서비스 수명 관리.
/// </summary>
public partial class App : Application
{
    private static string MutexName => @"Local\QuadExplorer.SingleInstance" + AppOptions.Current.InstanceSuffix;
    private static string ShowEventName => @"Local\QuadExplorer.ShowWindow" + AppOptions.Current.InstanceSuffix;

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private AppServices? _services;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppOptions.Current = AppOptions.Parse(e.Args);
        if (AppOptions.Current.TestProfile != null)
        {
            SettingsService.AppDataDirectoryOverride = AppOptions.Current.TestProfile;
            try { System.IO.Directory.CreateDirectory(AppOptions.Current.TestProfile); } catch (Exception) { }
        }
        bool createdNew;
        try
        {
            _mutex = new Mutex(true, MutexName, out createdNew);
        }
        catch (Exception)
        {
            createdNew = true;
        }
        if (!createdNew)
        {
            // 이미 실행 중 → 기존 창 표시 요청 후 종료
            try
            {
                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch (Exception)
            {
            }
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log(args.Exception);
            args.SetObserved();
        };

        _services = new AppServices();
        AppServices.Current = _services;

        // 이전 실행이 강제 종료되며 남긴 24시간 이상 된 앱 임시 파일(복사 임시 파일·설정 임시 파일, 레거시 settings.json.tmp 포함)을
        // 앱 데이터 폴더에서 백그라운드로 정리한다. 실패해도 앱 시작을 막지 않는다.
        Task.Run(() =>
        {
            try { TempFileCleanup.CleanupStale(SettingsService.AppDataDirectory, TempFileCleanup.DefaultMaxAge, includeLegacySettingsTemp: true); }
            catch (Exception) { }
        });

        _window = new MainWindow(_services);
        MainWindow = _window;
        bool background = AppOptions.Current.Background;
        if (background)
        {
            // Windows 시작 시: 창 없이 대기(F8 또는 트레이로 열기). HWND는 단축키·트레이를 위해 만든다.
            new WindowInteropHelper(_window).EnsureHandle();
        }
        else
        {
            _window.Show();
        }

        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
                Dispatcher.BeginInvoke(() => _window?.ShowAndActivate()), null, Timeout.Infinite, false);
        }
        catch (Exception)
        {
        }

        // 색인은 창 표시 후 저우선순위 스레드에서 시작
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _services.Indexing.Start());
        SessionEnding += (_, _) => ShutdownServices();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log(e.Exception);
        e.Handled = true; // 예상하지 못한 오류로 앱이 종료되지 않게 한다.
        try
        {
            MessageDialog.Info(_window != null && _window.IsVisible ? _window : null, "오류", "작업 중 오류가 발생했습니다. 프로그램은 계속 실행됩니다.",
                PathUtil.DescribeError(e.Exception));
        }
        catch (Exception)
        {
        }
    }

    private static readonly object LogLock = new();

    public static void Log(Exception? ex)
    {
        if (ex == null) return;
        try
        {
            lock (LogLock)
            {
                string dir = SettingsService.AppDataDirectory;
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "error.log");
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 1024 * 1024) File.Delete(file);
                File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
            }
        }
        catch (Exception)
        {
        }
    }

    private bool _servicesShutDown;

    private void ShutdownServices()
    {
        if (_servicesShutDown) return;
        _servicesShutDown = true;
        try
        {
            _window?.SaveSettings();
            _window?.Cleanup();
            _showWait?.Unregister(null);
            _showEvent?.Dispose();
            _services?.Dispose();
        }
        catch (Exception ex)
        {
            Log(ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ShutdownServices();
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch (Exception)
        {
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
