using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Xunit.Abstractions;

namespace QuadExplorer.UITests;

/// <summary>
/// 테스트 하나가 쓰는 앱 실행 한 번. 임시 프로필(설정·DB)과 임시 데이터 폴더를 만들고,
/// 게시된 exe를 --test-profile 로 띄운 뒤 창·패널·대화상자를 찾는 도우미를 제공한다.
/// </summary>
public sealed class AppSession : IDisposable
{
    public static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Short = TimeSpan.FromSeconds(10);

    private readonly ITestOutputHelper? _out;
    private readonly string _name;
    private int _shot;

    public string Profile { get; }
    public string Data { get; }
    public string[] Args { get; }
    public Application App { get; private set; } = null!;
    public UIA3Automation Automation { get; } = new();
    public Window Main { get; private set; } = null!;
    public IntPtr Hwnd { get; private set; }
    public ConditionFactory Cf => Automation.ConditionFactory;
    /// <summary>설정 파일에 미리 넣어 둘 즐겨찾기(경로, 이름). Launch 전에 Start가 채운다.</summary>
    public (string Path, string Name)[]? Favorites { get; private set; }

    /// <summary>미리 넣은 즐겨찾기와 함께 저장할 FavoritesInitialized 값(기본 true = 기본 즐겨찾기를 이미 채운 것으로 간주).</summary>
    private bool _favoritesInitialized = true;

    private AppSession(string name, ITestOutputHelper? output, string? searchRoot, bool useSearchRoot, Action<string>? prepareData, string[]? panelPaths, bool noHotkey)
    {
        _name = name;
        _out = output;
        string baseDir = Path.Combine(Path.GetTempPath(), "qe_ui", name + "_" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Profile = Path.Combine(baseDir, "profile");
        Data = Path.Combine(baseDir, "data");
        Directory.CreateDirectory(Profile);
        Directory.CreateDirectory(Data);
        prepareData?.Invoke(Data);

        string[] paths = panelPaths ?? new[] { Data, Data, Data, Data };
        WriteSettings(paths);

        var args = new List<string> { "--test-profile", Profile, "--no-tray" };
        if (noHotkey) args.Add("--no-hotkey");
        args.Add("--search-root");
        args.Add(useSearchRoot ? (searchRoot ?? Data) : Path.Combine(baseDir, "empty-search-root"));
        if (!useSearchRoot) Directory.CreateDirectory(Path.Combine(baseDir, "empty-search-root"));
        Args = args.ToArray();
    }

    public static string ExePath
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("QE_EXE");
            if (!string.IsNullOrEmpty(env)) return env;
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && dir != null; i++)
            {
                string candidate = Path.Combine(dir, "publish", "QuadExplorer.exe");
                if (File.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir)!;
            }
            throw new FileNotFoundException("QuadExplorer.exe를 찾을 수 없습니다. QE_EXE 환경 변수를 지정하세요.");
        }
    }

    public static string ArtifactDir
    {
        get
        {
            string dir = Environment.GetEnvironmentVariable("QE_ARTIFACTS") ?? Path.Combine(AppContext.BaseDirectory, "ui-artifacts");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static AppSession Start(string name, ITestOutputHelper? output = null, Action<string>? prepareData = null,
        string[]? panelPaths = null, bool useSearchRoot = false, string? searchRoot = null, bool noHotkey = true, Func<string, string[]>? panelPathsFromData = null,
        Func<string, (string Path, string Name)[]>? favoritesFromData = null, bool favoritesInitialized = true)
    {
        AppSession? s = null;
        Exception? last = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                s = new AppSession(name, output, searchRoot, useSearchRoot, prepareData, null, noHotkey);
                string[] paths = panelPathsFromData?.Invoke(s.Data) ?? panelPaths ?? new[] { s.Data, s.Data, s.Data, s.Data };
                s.Favorites = favoritesFromData?.Invoke(s.Data);
                s._favoritesInitialized = favoritesInitialized;
                s.WriteSettings(paths);
                s.Launch();
                return s;
            }
            catch (Exception ex)
            {
                last = ex;
                output?.WriteLine($"launch attempt {attempt + 1} failed: {ex.Message}");
                s?.Dispose();
                s = null;
                Thread.Sleep(2000);
            }
        }
        throw new InvalidOperationException("앱을 시작하지 못했습니다: " + last?.Message, last);
    }

    private void WriteSettings(string[] panelPaths)
    {
        var settings = new Dictionary<string, object?>
        {
            ["Version"] = 1,
            ["WindowLeft"] = 0.0,
            ["WindowTop"] = 0.0,
            ["WindowWidth"] = 1000.0,
            ["WindowHeight"] = 700.0,
            ["IsMaximized"] = false,
            ["TreeWidth"] = 150.0,
            ["TreeVisible"] = true,
            ["ColumnRatio"] = 0.5,
            ["RowRatio"] = 0.5,
            ["ActivePanel"] = 0,
            ["Panels"] = panelPaths.Select(p => new Dictionary<string, object?> { ["Path"] = p }).ToList(),
        };
        if (Favorites != null)
        {
            settings["Favorites"] = Favorites.Select(f => new Dictionary<string, object?> { ["Path"] = f.Path, ["Name"] = f.Name }).ToList();
            settings["FavoritesInitialized"] = _favoritesInitialized;
        }
        File.WriteAllText(Path.Combine(Profile, "settings.json"), JsonSerializer.Serialize(settings));
    }

    /// <summary>앱만 종료한다(프로필·데이터는 유지).</summary>
    public void CloseApp()
    {
        try
        {
            if (App != null && !App.HasExited)
            {
                DismissDialogs();
                try { App.Close(); } catch (Exception) { }
                for (int i = 0; i < 50 && !App.HasExited; i++) Thread.Sleep(100);
                if (!App.HasExited) App.Kill();
            }
        }
        catch (Exception ex)
        {
            Log("close failed: " + ex.Message);
        }
        try { App?.Dispose(); } catch (Exception) { }
        App = null!;
    }

    /// <summary>같은 프로필로 다시 시작한다.</summary>
    public void Relaunch(bool waitPanels = true)
    {
        var psi = new ProcessStartInfo(ExePath, string.Join(" ", Args.Select(Quote))) { UseShellExecute = false };
        Log("relaunch: " + psi.Arguments);
        App = Application.Launch(psi);
        Main = App.GetMainWindow(Automation, TimeSpan.FromSeconds(90)) ?? throw new InvalidOperationException("메인 창이 나타나지 않았습니다.");
        Hwnd = Main.Properties.NativeWindowHandle.ValueOrDefault;
        if (waitPanels) Poll.Until(() => Enumerable.Range(1, 4).All(i => !string.IsNullOrEmpty(Location(i))), Long, "패널 초기화");
        Foreground();
    }

    private void Launch()
    {
        var psi = new ProcessStartInfo(ExePath, string.Join(" ", Args.Select(Quote))) { UseShellExecute = false };
        Log("launch: " + psi.FileName + " " + psi.Arguments);
        App = Application.Launch(psi);
        Main = App.GetMainWindow(Automation, TimeSpan.FromSeconds(90)) ?? throw new InvalidOperationException("메인 창이 나타나지 않았습니다.");
        Hwnd = Main.Properties.NativeWindowHandle.ValueOrDefault;
        // 네 패널이 첫 폴더를 다 읽을 때까지
        Poll.Until(() => Enumerable.Range(1, 4).All(i => !string.IsNullOrEmpty(Location(i))), Long, "패널 초기화");
        Foreground();
    }

    public static string Quote(string a) => a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a;

    public void Log(string msg) => _out?.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");

    // ---------------- 창 / 패널 ----------------

    public void Foreground()
    {
        try
        {
            Main.SetForeground();
            Main.Focus();
        }
        catch (Exception ex)
        {
            Log("foreground failed: " + ex.Message);
        }
        Thread.Sleep(150);
    }

    public AutomationElement Panel(int n)
    {
        AutomationElement? p = Poll.Value(() => Main.FindFirstDescendant(Cf.ByAutomationId("Panel" + n)), Short);
        if (p != null) return p;
        // 대체: 목록 4개를 화면 위치 순서로
        AutomationElement[] lists = Main.FindAllDescendants(Cf.ByAutomationId("List"))
            .OrderBy(l => l.BoundingRectangle.Top / 50).ThenBy(l => l.BoundingRectangle.Left).ToArray();
        if (lists.Length >= n) return lists[n - 1].Parent;
        throw new InvalidOperationException("패널 " + n + "을(를) 찾을 수 없습니다.");
    }

    public AutomationElement List(int n)
    {
        AutomationElement panel = Panel(n);
        return Poll.Value(() => panel.FindFirstDescendant(Cf.ByAutomationId("List")), Short) ?? throw new InvalidOperationException("목록 없음");
    }

    public string Location(int n)
    {
        try
        {
            AutomationElement? panel = Main.FindFirstDescendant(Cf.ByAutomationId("Panel" + n));
            string? h = panel?.Properties.HelpText.ValueOrDefault;
            if (string.IsNullOrEmpty(h))
            {
                AutomationElement? list = panel?.FindFirstDescendant(Cf.ByAutomationId("List"));
                h = list?.Properties.HelpText.ValueOrDefault;
            }
            return h ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public string Footer(int n)
    {
        AutomationElement? t = Panel(n).FindFirstDescendant(Cf.ByAutomationId("FooterText"));
        return t?.Name ?? string.Empty;
    }

    public string IndexStatus() => Main.FindFirstDescendant(Cf.ByAutomationId("IndexStatusText"))?.Name ?? string.Empty;

    public AutomationElement[] Rows(int n)
    {
        AutomationElement list = List(n);
        return list.FindAllChildren(Cf.ByControlType(ControlType.DataItem).Or(Cf.ByControlType(ControlType.ListItem)));
    }

    public List<string> Names(int n) => Rows(n).Select(r => r.Name).ToList();

    public AutomationElement Row(int n, string name) =>
        Poll.Value(() => Rows(n).FirstOrDefault(r => r.Name == name), Long) ?? throw new InvalidOperationException($"패널 {n}에 '{name}' 행이 없습니다. 현재: {string.Join(", ", Names(n))}");

    public void WaitRow(int n, string name, bool present = true, TimeSpan? timeout = null) =>
        Poll.Until(() => Names(n).Contains(name) == present, timeout ?? Long, $"패널 {n}에서 '{name}' {(present ? "표시" : "사라짐")}");

    public static bool PathEq(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    public void FocusList(int n)
    {
        Foreground();
        AutomationElement list = List(n);
        Rows(n); // 실현
        list.Focus();
        Thread.Sleep(150);
    }

    /// <summary>경로 표시줄(Ctrl+L)에 경로를 넣고 Enter로 이동한다.</summary>
    public void Navigate(int n, string path)
    {
        Poll.Retry(() =>
        {
            FocusList(n);
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_L);
            AutomationElement box = Poll.Value(() =>
            {
                AutomationElement? b = Panel(n).FindFirstDescendant(Cf.ByAutomationId("PathBox"));
                return b != null && !b.IsOffscreen ? b : null;
            }, Short) ?? throw new InvalidOperationException("경로 입력 상자가 열리지 않았습니다.");
            box.AsTextBox().Text = path;
            box.Focus();
            Keyboard.Type(VirtualKeyShort.RETURN);
            Poll.Until(() => PathEq(Location(n), path), Long, $"패널 {n} → {path}");
        }, 3, Log);
    }

    public void Select(int n, string name)
    {
        Poll.Retry(() =>
        {
            AutomationElement row = Row(n, name);
            row.AsListBoxItem().Select();
            Thread.Sleep(100);
            row.Focus();
            Thread.Sleep(150);
            Poll.Until(() => Row(n, name).AsListBoxItem().IsSelected, Short, "선택 " + name);
        }, 3, Log);
    }

    public void Press(params VirtualKeyShort[] keys)
    {
        if (keys.Length == 1) Keyboard.Type(keys[0]); // 누르고 뗀다(Press만 하면 키가 눌린 채로 남음)
        else Keyboard.TypeSimultaneously(keys);
        Thread.Sleep(200);
    }

    public void Click(AutomationElement e)
    {
        var r = e.BoundingRectangle;
        Mouse.MoveTo(new System.Drawing.Point(r.Left + r.Width / 2, r.Top + r.Height / 2));
        Thread.Sleep(80);
        Mouse.Click(MouseButton.Left);
        Thread.Sleep(150);
    }

    public void Invoke(string automationId)
    {
        AutomationElement b = Poll.Value(() => Main.FindFirstDescendant(Cf.ByAutomationId(automationId)), Short) ?? throw new InvalidOperationException(automationId + " 없음");
        b.AsButton().Invoke();
        Thread.Sleep(200);
    }

    // ---------------- 대화상자 ----------------

    /// <summary>이 프로세스의 다른 최상위 창(대화상자)을 찾는다.</summary>
    public Window? FindDialog(Func<AutomationElement, bool>? match = null)
    {
        int pid = App.ProcessId;
        IEnumerable<AutomationElement> candidates = Main.FindAllChildren(Cf.ByControlType(ControlType.Window))
            .Concat(Automation.GetDesktop().FindAllChildren(Cf.ByProcessId(pid).And(Cf.ByControlType(ControlType.Window))));
        foreach (AutomationElement w in candidates)
        {
            try
            {
                if (w.Properties.NativeWindowHandle.ValueOrDefault == Hwnd) continue;
                if (match == null || match(w)) return w.AsWindow();
            }
            catch (Exception)
            {
            }
        }
        return null;
    }

    public Window WaitDialog(Func<AutomationElement, bool>? match = null, TimeSpan? timeout = null, string what = "대화상자") =>
        Poll.Value(() => FindDialog(match), timeout ?? Long) ?? throw new TimeoutException(what + "가 나타나지 않았습니다.");

    public Window WaitDialogWith(string automationId, TimeSpan? timeout = null) =>
        WaitDialog(w => w.FindFirstDescendant(Cf.ByAutomationId(automationId)) != null, timeout, automationId + " 대화상자");

    /// <summary>InputDialog(새 폴더/이름 바꾸기)에 값을 넣고 확인.</summary>
    public void AnswerInput(string value)
    {
        Window dlg = WaitDialogWith("InputBox");
        AutomationElement box = dlg.FindFirstDescendant(Cf.ByAutomationId("InputBox"));
        box.AsTextBox().Text = value;
        Thread.Sleep(150);
        AutomationElement ok = dlg.FindFirstDescendant(Cf.ByAutomationId("OkButton"));
        Poll.Until(() => ok.IsEnabled, Short, "확인 버튼 활성화");
        ok.AsButton().Invoke();
        Poll.Until(() => FindDialog(w => w.FindFirstDescendant(Cf.ByAutomationId("InputBox")) != null) == null, Short, "입력 대화상자 닫힘");
    }

    /// <summary>MessageDialog의 n번째 버튼을 누른다(0 = 확인/기본).</summary>
    public string AnswerMessage(int buttonIndex)
    {
        Window dlg = WaitDialogWith("DialogButton" + buttonIndex);
        string title = dlg.Title;
        dlg.FindFirstDescendant(Cf.ByAutomationId("DialogButton" + buttonIndex)).AsButton().Invoke();
        Poll.Until(() => FindDialog(w => w.FindFirstDescendant(Cf.ByAutomationId("DialogButton" + buttonIndex)) != null) == null, Short, "메시지 대화상자 닫힘");
        return title;
    }

    /// <summary>열린 대화상자를 모두 닫는다(테스트 정리용).</summary>
    public void DismissDialogs()
    {
        for (int i = 0; i < 5; i++)
        {
            Window? d = FindDialog();
            if (d == null) return;
            try { d.Close(); } catch (Exception) { }
            Thread.Sleep(300);
        }
    }

    /// <summary>앱이 삼킨 예외(error.log)가 없어야 한다. 처리되지 않은 UI 예외는 앱을 죽이지 않고 기록만 되므로 테스트가 직접 확인한다.</summary>
    public void AssertNoAppErrors()
    {
        string err = Path.Combine(Profile, "error.log");
        if (File.Exists(err))
        {
            string text = File.ReadAllText(err);
            if (!string.IsNullOrWhiteSpace(text)) throw new Xunit.Sdk.XunitException("앱 error.log에 예외가 기록됨:\n" + text);
        }
    }

    // ---------------- 창 상태 ----------------

    public bool IsWindowVisible => NativeMethods.IsWindowVisible(Hwnd);
    public bool IsMaximized => NativeMethods.IsZoomed(Hwnd);

    public void PostHotkey() => NativeMethods.PostMessage(Hwnd, NativeMethods.WM_HOTKEY, new IntPtr(0xB001), new IntPtr(NativeMethods.VK_F8 << 16));

    // ---------------- 스크린샷 / 정리 ----------------

    public void Screenshot(string label)
    {
        try
        {
            string file = Path.Combine(ArtifactDir, $"{_name}_{++_shot:00}_{label}.png");
            Capture.Screen().ToFile(file);
            Log("screenshot: " + file);
        }
        catch (Exception ex)
        {
            Log("screenshot failed: " + ex.Message);
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseApp();
        try
        {
            string dbg = Path.Combine(Profile, "debug.log");
            if (File.Exists(dbg)) Log("app debug.log:\n" + File.ReadAllText(dbg));
        }
        catch (Exception)
        {
        }
        try
        {
            string err = Path.Combine(Profile, "error.log");
            if (File.Exists(err))
            {
                string text = File.ReadAllText(err);
                Log("app error.log:\n" + text);
                File.Copy(err, Path.Combine(ArtifactDir, _name + "_error.log"), true);
            }
        }
        catch (Exception)
        {
        }
        Automation.Dispose();
        try { Directory.Delete(Path.GetDirectoryName(Profile)!, true); } catch (Exception) { }
    }
}

public static class Poll
{
    public static void Until(Func<bool> condition, TimeSpan timeout, string what)
    {
        var sw = Stopwatch.StartNew();
        Exception? last = null;
        while (sw.Elapsed < timeout)
        {
            try
            {
                if (condition()) return;
            }
            catch (Exception ex)
            {
                last = ex;
            }
            Thread.Sleep(200);
        }
        throw new TimeoutException($"시간 초과({timeout.TotalSeconds:0}s): {what}" + (last != null ? " / 마지막 오류: " + last.Message : string.Empty));
    }

    public static T? Value<T>(Func<T?> get, TimeSpan timeout) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                T? v = get();
                if (v != null) return v;
            }
            catch (Exception)
            {
            }
            if (sw.Elapsed > timeout) return null;
            Thread.Sleep(200);
        }
    }

    public static void Retry(Action action, int attempts, Action<string>? log = null)
    {
        for (int i = 1; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (i < attempts)
            {
                log?.Invoke($"retry {i}/{attempts}: {ex.Message}");
                Thread.Sleep(500);
            }
        }
    }
}

/// <summary>
/// SendInput으로만 마우스를 움직인다. FlaUI의 Mouse.MoveTo는 SetCursorPos로 커서를 옮기는데,
/// 그 이동은 OLE 드래그 루프(DoDragDrop)가 "버튼이 떼어짐"으로 판단해 바로 끝나 버린다.
/// </summary>
public static class RealMouse
{
    private const uint INPUT_MOUSE = 0;
    private const uint MOVE = 0x0001, LEFTDOWN = 0x0002, LEFTUP = 0x0004, ABSOLUTE = 0x8000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static void Send(uint flags, int x = 0, int y = 0)
    {
        int w = Math.Max(2, GetSystemMetrics(0)), h = Math.Max(2, GetSystemMetrics(1));
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            mi = new MOUSEINPUT
            {
                dx = (int)Math.Round(x * 65535.0 / (w - 1)),
                dy = (int)Math.Round(y * 65535.0 / (h - 1)),
                dwFlags = flags | ABSOLUTE | MOVE,
            },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    public static void Move(System.Drawing.Point p) => Send(0, p.X, p.Y);

    public static void Drag(System.Drawing.Point from, System.Drawing.Point to, int stepPx = 6, int stepMs = 15)
    {
        Move(from);
        Thread.Sleep(250);
        Send(LEFTDOWN, from.X, from.Y);
        Thread.Sleep(200);
        // 드래그 시작 임계값(4px)을 넘기도록 천천히
        for (int i = 1; i <= 5; i++)
        {
            Move(new System.Drawing.Point(from.X + i * 2, from.Y + i));
            Thread.Sleep(40);
        }
        double dx = to.X - from.X, dy = to.Y - from.Y;
        int steps = Math.Max(10, (int)(Math.Sqrt(dx * dx + dy * dy) / stepPx));
        for (int i = 1; i <= steps; i++)
        {
            Move(new System.Drawing.Point(from.X + (int)(dx * i / steps), from.Y + (int)(dy * i / steps)));
            Thread.Sleep(stepMs);
        }
        for (int i = 0; i < 5; i++)
        {
            Move(new System.Drawing.Point(to.X + (i % 2), to.Y));
            Thread.Sleep(60);
        }
        Send(LEFTUP, to.X, to.Y);
        Thread.Sleep(400);
    }
}

internal static class NativeMethods
{
    public const int SW_SHOW = 5;
    public const int WM_HOTKEY = 0x0312;
    public const int VK_F8 = 0x77;

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
