using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuadExplorer.Dialogs;
using QuadExplorer.Interop;
using QuadExplorer.Models;
using QuadExplorer.Services;
using QuadExplorer.ViewModels;
using QuadExplorer.Views;

namespace QuadExplorer;

/// <summary>
/// 메인 창: 즐겨찾기 바, 제목 줄(검색·상태·창 버튼), 폴더 트리, 4분할 패널.
/// 프레임리스(WindowStyle=None + WindowChrome)이며 Win+방향키 스냅, 스냅 레이아웃(최대화 버튼), 크기 조절을 유지한다.
/// </summary>
public partial class MainWindow : Window
{
    private const int HotkeyId = 0xB001;
    private const int SysCmdHide = 0x1F10;
    private const int SysCmdExit = 0x1F20;

    private readonly AppServices _s;
    private readonly ExplorerPanel[] _panels;
    private readonly DispatcherTimer _searchDebounce;
    private readonly DispatcherTimer _statusRevert;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _deviceDebounce;
    private readonly DispatcherTimer _treeFollow;
    private readonly CompareController _compare;
    private ExplorerPanel _active;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private TrayIcon? _tray;
    private bool _hotkeyRegistered;
    private bool _suppressSearchText;
    private bool _maxButtonNcHover;
    private string? _transientMessage;

    public MainWindow(AppServices services)
    {
        _s = services;
        InitializeComponent();
        _panels = new[] { Panel1, Panel2, Panel3, Panel4 };
        _active = Panel1;
        for (int i = 0; i < _panels.Length; i++)
        {
            ExplorerPanel p = _panels[i];
            p.SetIndex(i);
            System.Windows.Automation.AutomationProperties.SetAutomationId(p, "Panel" + (i + 1));
            p.ActivatedByUser += (_, _) => SetActive(p);
            p.OpenLocationRequested += OpenLocationInActivePanel;
            p.Navigated += (panel, _, _) =>
            {
                if (ReferenceEquals(panel, _active)) ScheduleTreeFollow();
            };
        }
        Panel1.SearchExited += _ =>
        {
            _suppressSearchText = true;
            SearchBox.Text = string.Empty;
            _suppressSearchText = false;
            UpdateSearchPlaceholder();
        };

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            RunSearchNow();
        };
        _statusRevert = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _statusRevert.Tick += (_, _) =>
        {
            _statusRevert.Stop();
            _transientMessage = null;
            UpdateIndexStatus(_s.Indexing.Status, _s.Indexing.StatusDetail);
        };
        // 작업 완료 요약 토스트는 3초 뒤 사라진다.
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            OperationToast.Visibility = Visibility.Collapsed;
        };
        _deviceDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _deviceDebounce.Tick += (_, _) =>
        {
            _deviceDebounce.Stop();
            FolderTree.LoadDrives();
            _s.Indexing.NotifyDeviceChange();
            foreach (ExplorerPanel p in _panels) _ = RefreshIfGoneAsync(p);
        };

        _treeFollow = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _treeFollow.Tick += (_, _) =>
        {
            _treeFollow.Stop();
            if (!_active.IsSearchMode && FolderTree.Visibility == Visibility.Visible) FolderTree.RevealPath(_active.CurrentFolder);
        };

        _compare = new CompareController(Panel1, Panel2, () => this);
        _compare.StatusChanged += t => CompareStatusText.Text = t;
        _compare.IsOnChanged += on =>
        {
            CompareToggle.IsChecked = on;
            CompareBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        };
        _compare.Method = _s.Settings.Current.CompareByContent ? CompareMethod.Content : CompareMethod.SizeAndDate;
        CompareByContent.IsChecked = _compare.Method == CompareMethod.Content;
        CompareBySize.IsChecked = _compare.Method == CompareMethod.SizeAndDate;

        FavoritesList.ItemsSource = _s.Favorites.Items;
        SearchScopeText.Text = _s.SearchRootDisplay;
        SearchScopeBorder.ToolTip = "검색 범위: " + _s.SearchRoot;
        SearchPlaceholder.Text = (_s.SearchRoot.Length <= 3 ? _s.SearchRoot.TrimEnd('\\') + " 드라이브" : _s.SearchRootDisplay) + "에서 파일·폴더 이름 검색 (Ctrl+F)";
        FolderTree.FolderInvoked += async path => await _active.NavigateAsync(path);
        FolderTree.CollapseRequested += () => SetTreeVisible(false);

        _s.Indexing.StatusChanged += (st, detail) => Dispatcher.BeginInvoke(() => UpdateIndexStatus(st, detail));
        _s.Runner.Completed += OnOperationCompleted;
        AppStatus.MessagePosted += msg => Dispatcher.BeginInvoke(() => ShowTransientMessage(msg));

        StateChanged += (_, _) => UpdateMaxGlyph();
        PreviewKeyDown += OnWindowKeyDown;
        SourceInitialized += OnSourceInitialized;

        ApplySettingsToLayout(_s.Settings.Current, restoreWindow: true);
        FolderTree.LoadDrives();
        InitializePanels();
        UpdateIndexStatus(_s.Indexing.Status, _s.Indexing.StatusDetail);
    }

    // ---------------- 초기화 / 설정 ----------------

    private void ApplySettingsToLayout(AppSettings s, bool restoreWindow)
    {
        if (restoreWindow)
        {
            Width = s.WindowWidth;
            Height = s.WindowHeight;
            if (s.WindowLeft.HasValue && s.WindowTop.HasValue && IsOnScreen(s.WindowLeft.Value, s.WindowTop.Value, s.WindowWidth, s.WindowHeight))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = s.WindowLeft.Value;
                Top = s.WindowTop.Value;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            if (s.IsMaximized) WindowState = WindowState.Maximized;
        }
        TreeColumn.Width = new GridLength(s.TreeWidth);
        SetTreeVisible(s.TreeVisible, save: false);
        ApplyQuadRatios(s.ColumnRatio, s.RowRatio);
        for (int i = 0; i < 4; i++) _panels[i].ApplySort(s.Panels[i].SortField, s.Panels[i].SortDescending);
    }

    private static bool IsOnScreen(double left, double top, double width, double height)
    {
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        return left + 100 < vr && left + width - 100 > vl && top >= vt - 10 && top + 40 < vb;
    }

    /// <summary>
    /// 패널 시작 경로: 저장된 경로 → (없거나 사라졌으면) 즐겨찾기 순서대로(패널 1 = 즐겨찾기 1 …) → D:\ → 사용자 폴더.
    /// </summary>
    private Task<string> ResolveInitialPathAsync(int index)
    {
        // 후보는 UI 스레드에서 모으고, 존재 확인(끊긴 네트워크 경로면 수십 초 걸릴 수 있음)은 백그라운드에서 한다.
        string? saved = _s.Settings.Current.Panels[index].Path;
        IReadOnlyList<string> favs = _s.Favorites.Paths;
        string? fav = index < favs.Count ? favs[index] : null;
        return Task.Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(saved) && SafeExists(saved)) return saved;
            if (fav != null && SafeExists(fav)) return fav;
            return ExplorerPanel.DefaultFolder();
        });
    }

    /// <summary>패널이 보던 폴더가 사라졌으면 시작 경로로 바꾼다. 확인은 백그라운드, 그 사이 사용자가 이동했으면 건드리지 않는다.</summary>
    private async Task RevalidatePanelAsync(int index)
    {
        ExplorerPanel p = _panels[index];
        if (p.IsSearchMode) return;
        string? folder = p.CurrentFolder;
        bool ok = folder != null && await Task.Run(() => SafeExists(folder)).ConfigureAwait(true);
        if (ok || p.IsSearchMode || !string.Equals(p.CurrentFolder, folder, StringComparison.Ordinal)) return;
        string target = await ResolveInitialPathAsync(index).ConfigureAwait(true);
        if (p.IsSearchMode || !string.Equals(p.CurrentFolder, folder, StringComparison.Ordinal)) return;
        await p.NavigateAsync(target);
    }

    private static async Task RefreshIfGoneAsync(ExplorerPanel p)
    {
        string? folder = p.CurrentFolder;
        if (folder == null) return;
        bool exists = await Task.Run(() => SafeExists(folder)).ConfigureAwait(true);
        if (!exists && string.Equals(p.CurrentFolder, folder, StringComparison.Ordinal)) p.Refresh();
    }

    private static bool SafeExists(string path)
    {
        try { return PathUtil.DirExists(path); } catch (Exception) { return false; }
    }

    private async void InitializePanels()
    {
        int active = _s.Settings.Current.ActivePanel;
        SetActive(_panels[Math.Clamp(active, 0, 3)]);
        var resolve = new Task<string>[4];
        for (int i = 0; i < 4; i++) resolve[i] = ResolveInitialPathAsync(i);
        string[] targets = await Task.WhenAll(resolve);
        var tasks = new List<Task>();
        for (int i = 0; i < 4; i++) tasks.Add(_panels[i].NavigateAsync(targets[i]));
        await Task.WhenAll(tasks);
    }

    private void CaptureSettings()
    {
        AppSettings s = _s.Settings.Current;
        Rect bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (!bounds.IsEmpty && bounds.Width > 0)
        {
            s.WindowLeft = bounds.Left;
            s.WindowTop = bounds.Top;
            s.WindowWidth = bounds.Width;
            s.WindowHeight = bounds.Height;
        }
        s.IsMaximized = WindowState == WindowState.Maximized;
        if (TreeColumn.Width.IsAbsolute && TreeColumn.Width.Value > 0) s.TreeWidth = TreeColumn.Width.Value;
        s.ActivePanel = Array.IndexOf(_panels, _active);
        for (int i = 0; i < 4; i++)
        {
            ExplorerPanel p = _panels[i];
            if (p.CurrentFolder != null) s.Panels[i].Path = p.CurrentFolder;
            s.Panels[i].SortField = p.SortField;
            s.Panels[i].SortDescending = p.SortDescending;
        }
        s.CompareByContent = _compare.Method == CompareMethod.Content;
    }

    public void SaveSettings()
    {
        try
        {
            CaptureSettings();
            _s.Settings.Save();
        }
        catch (Exception)
        {
        }
    }

    // ---------------- 활성 패널 ----------------

    private void SetActive(ExplorerPanel panel)
    {
        if (ReferenceEquals(_active, panel) && panel.IsActive) return;
        _active = panel;
        foreach (ExplorerPanel p in _panels) p.IsActive = ReferenceEquals(p, panel);
        ScheduleTreeFollow();
    }

    /// <summary>폴더 트리가 활성 패널의 경로를 따라가도록(짧게 묶어서) 예약한다.</summary>
    private void ScheduleTreeFollow()
    {
        if (_treeFollow == null) return;
        _treeFollow.Stop();
        _treeFollow.Start();
    }

    private void ActivateAndFocus(ExplorerPanel panel)
    {
        SetActive(panel);
        panel.FocusList();
    }

    private async void OpenLocationInActivePanel(string fullPath)
    {
        ExplorerPanel target = _active;
        string? parent = Path.GetDirectoryName(fullPath);
        if (parent == null) return;
        if (await target.NavigateAsync(parent, Path.GetFileName(fullPath)))
        {
            ActivateAndFocus(target);
        }
    }

    // ---------------- 키보드 ----------------

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys mods = Keyboard.Modifiers;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool inText = Keyboard.FocusedElement is TextBox;

        if (ctrl && key == Key.F)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (ctrl && key == Key.D)
        {
            ToggleCompare();
            e.Handled = true;
            return;
        }
        if (ctrl && key == Key.H && !inText)
        {
            ToggleHidden();
            e.Handled = true;
            return;
        }
        if (ctrl && key is >= Key.D1 and <= Key.D4)
        {
            ActivateAndFocus(_panels[key - Key.D1]);
            e.Handled = true;
            return;
        }
        if (ctrl && key is >= Key.NumPad1 and <= Key.NumPad4)
        {
            ActivateAndFocus(_panels[key - Key.NumPad1]);
            e.Handled = true;
            return;
        }
        if (key == Key.Tab && !inText && (mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
        {
            int i = Array.IndexOf(_panels, _active);
            int next = (mods & ModifierKeys.Shift) != 0 ? (i + 3) % 4 : (i + 1) % 4;
            ActivateAndFocus(_panels[next]);
            e.Handled = true;
            return;
        }
        if (key == Key.Escape && !inText && Panel1.IsSearchMode && ReferenceEquals(_active, Panel1))
        {
            Panel1.SearchEscape();
            e.Handled = true;
        }
    }

    // ---------------- 검색 ----------------

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchPlaceholder();
        if (_suppressSearchText) return;
        _searchDebounce.Stop();
        if (SearchBox.Text.Trim().Length == 0)
        {
            if (Panel1.IsSearchMode) Panel1.ExitSearch();
            return;
        }
        _searchDebounce.Start();
    }

    private void UpdateSearchPlaceholder()
    {
        bool empty = SearchBox.Text.Length == 0;
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RunSearchNow()
    {
        string q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        if (_compare.IsOn) _compare.Stop(); // 검색 결과는 항상 패널 1에 표시되므로 비교는 끈다.
        Panel1.ShowSearch(q);
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                _searchDebounce.Stop();
                RunSearchNow();
                e.Handled = true;
                break;
            case Key.Escape:
                _searchDebounce.Stop();
                if (Panel1.IsSearchMode && Panel1.IsSearchRunning) Panel1.CancelSearch();
                else
                {
                    if (Panel1.IsSearchMode) Panel1.ExitSearch();
                    _suppressSearchText = true;
                    SearchBox.Text = string.Empty;
                    _suppressSearchText = false;
                    UpdateSearchPlaceholder();
                    _active.FocusList();
                }
                e.Handled = true;
                break;
            case Key.Down:
                if (Panel1.IsSearchMode)
                {
                    ActivateAndFocus(Panel1);
                    e.Handled = true;
                }
                break;
        }
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        _searchDebounce.Stop();
        if (Panel1.IsSearchMode) Panel1.ExitSearch();
        _suppressSearchText = true;
        SearchBox.Text = string.Empty;
        _suppressSearchText = false;
        UpdateSearchPlaceholder();
    }

    // ---------------- 색인 상태 ----------------

    private void UpdateIndexStatus(IndexStatus status, string detail)
    {
        string brushKey = status switch
        {
            IndexStatus.Ready => "StatusGreenBrush",
            IndexStatus.DriveNotConnected => "StatusGrayBrush",
            IndexStatus.Error => "StatusRedBrush",
            _ => "StatusAmberBrush",
        };
        StatusDot.Fill = (Brush)FindResource(brushKey);
        if (_transientMessage == null) StatusText.Text = detail;
        IndexingService ix = _s.Indexing;
        string tip = $"{IndexStatusText.ToKorean(status)}\n색인 항목: {ix.IndexedCount:N0}개\n변경 감지: {ix.TrackingMode}";
        if (!string.IsNullOrEmpty(ix.LastError)) tip += $"\n최근 안내: {ix.LastError}";
        tip += "\n(클릭: 색인 상태 자세히)";
        StatusPanel.ToolTip = tip;
    }

    private void ShowTransientMessage(string message)
    {
        _transientMessage = message;
        StatusText.Text = message;
        _statusRevert.Stop();
        _statusRevert.Start();
    }

    private void OnStatusClick(object sender, MouseButtonEventArgs e) => ShowIndexInfo();

    private void ShowIndexInfo()
    {
        IndexingService ix = _s.Indexing;
        long skipped = 0;
        try { skipped = _s.Database.CountSkipped(); } catch (Exception) { }
        string detail =
            $"상태: {ix.StatusDetail}\n" +
            $"색인 대상: {ix.Root}\n" +
            $"색인 항목: {ix.IndexedCount:N0}개\n" +
            $"접근 권한 없이 건너뛴 폴더: {skipped:N0}개\n" +
            $"변경 감지 방식: {ix.TrackingMode}\n" +
            $"부분 문자열 검색(FTS5 trigram): {(_s.Database.FtsAvailable ? "사용" : "사용 불가 — LIKE 대체 검색")}\n" +
            $"DB 위치: {_s.Database.DbPath}" +
            (string.IsNullOrEmpty(ix.LastError) ? string.Empty : $"\n최근 안내: {ix.LastError}");
        MessageDialog.Info(this, "색인 상태", "D 드라이브 검색 색인", detail);
    }

    // ---------------- 즐겨찾기 ----------------

    private void OnAddFavorite(object sender, RoutedEventArgs e)
    {
        string? path = _active.CurrentFolder;
        if (path == null || _active.IsSearchMode) return;
        if (!_s.Favorites.Add(path)) ShowTransientMessage("이미 즐겨찾기에 있습니다.");
        else ShowTransientMessage("즐겨찾기에 추가했습니다: " + PathUtil.GetDisplayName(path));
    }

    private async void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is FavoriteItem fav)
        {
            string favPath = fav.Path;
            if (!await Task.Run(() => SafeExists(favPath)))
            {
                if (MessageDialog.Confirm(this, "즐겨찾기", "폴더를 찾을 수 없습니다. 즐겨찾기에서 제거할까요?", "제거", fav.Path))
                    _s.Favorites.Remove(fav.Path);
                return;
            }
            await _active.NavigateAsync(fav.Path);
            _active.FocusList();
        }
    }

    /// <summary>즐겨찾기 옆의 1·2·3·4 버튼: 그 번호의 패널을 활성화하고 즐겨찾기 폴더를 연다.</summary>
    private async void OnFavoritePanelClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FavoriteItem fav) return;
        if (!int.TryParse(fe.Tag as string, out int number) || number < 1 || number > 4) return;
        await OpenFavoriteInPanelAsync(fav, number);
    }

    /// <summary>즐겨찾기 폴더를 지정한 패널(1~4)에서 연다. 폴더가 사라졌으면 즐겨찾기에서 지울지 묻는다.</summary>
    private async Task OpenFavoriteInPanelAsync(FavoriteItem fav, int panelNumber)
    {
        string favPath = fav.Path;
        if (!await Task.Run(() => SafeExists(favPath)))
        {
            if (MessageDialog.Confirm(this, "즐겨찾기", "폴더를 찾을 수 없습니다. 즐겨찾기에서 제거할까요?", "제거", fav.Path))
                _s.Favorites.Remove(fav.Path);
            return;
        }
        ExplorerPanel target = _panels[panelNumber - 1];
        ActivateAndFocus(target);
        await target.NavigateAsync(fav.Path);
        target.FocusList();
    }

    private void OnFavoriteRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not FavoriteItem fav) return;
        e.Handled = true;
        int index = _s.Favorites.Items.IndexOf(fav);
        var menu = new ContextMenu();
        void Add(string header, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        Add("활성 패널에서 열기", async () => await _active.NavigateAsync(fav.Path));
        for (int i = 0; i < 4; i++)
        {
            int number = i + 1;
            Add($"패널 {number}에서 열기", async () => await OpenFavoriteInPanelAsync(fav, number));
        }
        menu.Items.Add(new Separator());
        Add("왼쪽으로 이동", () => _s.Favorites.Move(index, index - 1), index > 0);
        Add("오른쪽으로 이동", () => _s.Favorites.Move(index, index + 1), index < _s.Favorites.Items.Count - 1);
        Add("경로 복사", () => ClipboardHelper.TrySetText(fav.Path));
        menu.Items.Add(new Separator());
        Add("즐겨찾기에서 제거", () => _s.Favorites.Remove(fav.Path));
        menu.PlacementTarget = fe;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnFavoritesWheel(object sender, MouseWheelEventArgs e)
    {
        FavoritesScroller.ScrollToHorizontalOffset(FavoritesScroller.HorizontalOffset - e.Delta / 2.0);
        e.Handled = true;
    }

    // ---------------- 트리 / 분할선 ----------------

    private void OnToggleTree(object sender, RoutedEventArgs e) => SetTreeVisible(FolderTree.Visibility != Visibility.Visible);

    private void SetTreeVisible(bool visible, bool save = true)
    {
        if (!visible && TreeColumn.Width.Value > 0) _s.Settings.Current.TreeWidth = TreeColumn.Width.Value;
        FolderTree.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TreeSplitter.Visibility = FolderTree.Visibility;
        TreeColumn.Width = visible ? new GridLength(_s.Settings.Current.TreeWidth) : new GridLength(0);
        TreeSplitterColumn.Width = visible ? new GridLength(5) : new GridLength(0);
        _s.Settings.Current.TreeVisible = visible;
        if (save) _s.Settings.Save();
    }

    private void OnTreeSplitterDrag(object sender, DragDeltaEventArgs e)
    {
        double w = Math.Clamp(TreeColumn.ActualWidth + e.HorizontalChange, 120, Math.Max(160, ContentGrid.ActualWidth - 300));
        TreeColumn.Width = new GridLength(w);
        _s.Settings.Current.TreeWidth = w;
    }

    private void OnTreeSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        TreeColumn.Width = new GridLength(AppSettings.DefaultTreeWidth);
        _s.Settings.Current.TreeWidth = AppSettings.DefaultTreeWidth;
        _s.Settings.Save();
        e.Handled = true;
    }

    private void ApplyQuadRatios(double col, double row)
    {
        col = Math.Clamp(col, 0.1, 0.9);
        row = Math.Clamp(row, 0.1, 0.9);
        QuadGrid.ColumnDefinitions[0].Width = new GridLength(col, GridUnitType.Star);
        QuadGrid.ColumnDefinitions[2].Width = new GridLength(1 - col, GridUnitType.Star);
        QuadGrid.RowDefinitions[0].Height = new GridLength(row, GridUnitType.Star);
        QuadGrid.RowDefinitions[2].Height = new GridLength(1 - row, GridUnitType.Star);
        _s.Settings.Current.ColumnRatio = col;
        _s.Settings.Current.RowRatio = row;
    }

    private void DragColumns(double dx)
    {
        double total = QuadGrid.ActualWidth - 5;
        if (total <= 0) return;
        double left = QuadGrid.ColumnDefinitions[0].ActualWidth + dx;
        ApplyQuadRatios(left / total, _s.Settings.Current.RowRatio);
    }

    private void DragRows(double dy)
    {
        double total = QuadGrid.ActualHeight - 5;
        if (total <= 0) return;
        double top = QuadGrid.RowDefinitions[0].ActualHeight + dy;
        ApplyQuadRatios(_s.Settings.Current.ColumnRatio, top / total);
    }

    private void OnVerticalSplitterDrag(object sender, DragDeltaEventArgs e) => DragColumns(e.HorizontalChange);
    private void OnHorizontalSplitterDrag(object sender, DragDeltaEventArgs e) => DragRows(e.VerticalChange);

    private void OnCenterSplitterDrag(object sender, DragDeltaEventArgs e)
    {
        DragColumns(e.HorizontalChange);
        DragRows(e.VerticalChange);
    }

    private void OnSplitterDragCompleted(object sender, DragCompletedEventArgs e) => _s.Settings.Save();

    private void OnVerticalSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ApplyQuadRatios(0.5, _s.Settings.Current.RowRatio);
        _s.Settings.Save();
        e.Handled = true;
    }

    private void OnHorizontalSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ApplyQuadRatios(_s.Settings.Current.ColumnRatio, 0.5);
        _s.Settings.Save();
        e.Handled = true;
    }

    private void OnCenterSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ApplyQuadRatios(0.5, 0.5);
        _s.Settings.Save();
        e.Handled = true;
    }

    // ---------------- 비교 ----------------

    private void OnCompareToggle(object sender, RoutedEventArgs e)
    {
        // 토글 상태는 컨트롤러가 정한다.
        bool want = CompareToggle.IsChecked == true;
        CompareToggle.IsChecked = _compare.IsOn;
        if (want != _compare.IsOn) ToggleCompare();
    }

    private void ToggleCompare()
    {
        if (_compare.IsOn) _compare.Stop();
        else _compare.Start();
        CompareToggle.IsChecked = _compare.IsOn;
    }

    private void OnCompareOff(object sender, RoutedEventArgs e) => _compare.Stop();

    private void OnCompareMethodChanged(object sender, RoutedEventArgs e)
    {
        if (_compare == null) return;
        _compare.Method = CompareByContent.IsChecked == true ? CompareMethod.Content : CompareMethod.SizeAndDate;
        _s.Settings.Current.CompareByContent = _compare.Method == CompareMethod.Content;
        _compare.Rerun();
    }

    private void OnDiffOnlyChanged(object sender, RoutedEventArgs e)
    {
        _compare.DiffOnly = DiffOnlyBox.IsChecked == true;
        _compare.Rerun();
    }

    private void OnCopyRight(object sender, RoutedEventArgs e) => _compare.CopySelected(true);
    private void OnCopyLeft(object sender, RoutedEventArgs e) => _compare.CopySelected(false);
    private void OnRecompare(object sender, RoutedEventArgs e) => _compare.Rerun();

    // ---------------- 파일 작업 후 갱신 ----------------

    private void OnOperationCompleted(OperationRequest req, OperationResult result)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (req.Destination != null) dirs.Add(PathUtil.Normalize(req.Destination));
        foreach (string s in req.Sources)
        {
            string? p = Path.GetDirectoryName(s);
            if (p != null) dirs.Add(PathUtil.Normalize(p));
        }
        foreach (ExplorerPanel panel in _panels)
        {
            if (panel.CurrentFolder != null && !panel.IsSearchMode && dirs.Contains(PathUtil.Normalize(panel.CurrentFolder)))
                _ = panel.ReloadFolderAsync(true);
        }
        ShowOperationToast(CompletionSummary.Format(req, result, result.Elapsed));
    }

    /// <summary>작업 완료 요약(예: "복사 12개 · 실패 0 · 3.2초")을 화면 아래 가운데에 3초 동안 보여 준다.</summary>
    private void ShowOperationToast(string message)
    {
        OperationToastText.Text = message;
        OperationToast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---------------- 설정 메뉴 ----------------

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        MenuItem Add(string header, Action a, bool? isChecked = null, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? string.Empty };
            if (isChecked.HasValue)
            {
                mi.IsCheckable = true;
                mi.IsChecked = isChecked.Value;
            }
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
            return mi;
        }
        Add("숨김 파일 표시", ToggleHidden, _s.Settings.Current.ShowHidden, "Ctrl+H");
        Add("Windows 시작 시 실행 (F8로 열기)", () =>
        {
            if (AppOptions.Current.IsTestProfile)
            {
                MessageDialog.Info(this, "시작 프로그램", "테스트 프로필에서는 시작 프로그램 등록을 바꾸지 않습니다.");
                return;
            }
            bool now = StartupRegistration.IsEnabled();
            string exe = Environment.ProcessPath ?? string.Empty;
            if (!StartupRegistration.SetEnabled(!now, exe))
                MessageDialog.Info(this, "시작 프로그램", "설정을 바꿀 수 없습니다.");
        }, StartupRegistration.IsEnabled());
        menu.Items.Add(new Separator());
        Add("색인 상태 자세히", ShowIndexInfo);
        Add("색인 정합성 검사 지금 실행", () =>
        {
            _s.Indexing.RequestVerify();
            ShowTransientMessage("색인 검증을 시작합니다.");
        });
        Add("색인 다시 만들기", () =>
        {
            if (MessageDialog.Confirm(this, "색인 다시 만들기", "D 드라이브 색인을 지우고 처음부터 다시 만드시겠습니까?", "다시 만들기", "색인하는 동안에도 탐색은 계속 사용할 수 있습니다."))
                _s.Indexing.RequestRebuild();
        });
        menu.Items.Add(new Separator());
        Add("설정 초기화", ResetSettings);
        menu.Items.Add(new Separator());
        Add("백그라운드로 숨기기", HideToBackground, null, "F8");
        Add("완전 종료", ExitApplication, null, "Alt+F4");
        menu.PlacementTarget = SettingsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ToggleHidden()
    {
        _s.Settings.Current.ShowHidden = !_s.Settings.Current.ShowHidden;
        _s.FileSystem.ShowHidden = _s.Settings.Current.ShowHidden;
        _s.Settings.Save();
        foreach (ExplorerPanel p in _panels) p.Refresh();
        FolderTree.LoadDrives();
        ShowTransientMessage(_s.Settings.Current.ShowHidden ? "숨김 파일을 표시합니다." : "숨김 파일을 숨깁니다.");
    }

    private async void ResetSettings()
    {
        if (!MessageDialog.Confirm(this, "설정 초기화", "창 배치, 패널 경로, 정렬, 분할 크기, 즐겨찾기를 기본값으로 되돌리시겠습니까?", "초기화",
                "색인 데이터와 'Windows 시작 시 실행' 설정은 유지됩니다.", defaultCancel: true)) return;
        _compare.Stop();
        AppSettings s = _s.Settings.Reset();
        _s.Favorites.Reload();
        _s.FileSystem.ShowHidden = s.ShowHidden;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        ApplySettingsToLayout(s, restoreWindow: false);
        Width = s.WindowWidth;
        Height = s.WindowHeight;
        SetActive(Panel1);
        for (int i = 0; i < 4; i++)
        {
            if (i == 0 && Panel1.IsSearchMode) Panel1.ExitSearch();
            await _panels[i].NavigateAsync(await ResolveInitialPathAsync(i));
        }
        _s.Settings.Save();
    }

    // ---------------- 창 버튼 ----------------

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaxGlyph()
    {
        bool max = WindowState == WindowState.Maximized;
        MaxGlyph.Text = max ? "\uE923" : "\uE922";
        MaxButton.ToolTip = max ? "이전 크기로 복원" : "최대화";
        RootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
    }

    /// <summary>X 버튼: 종료하지 않고 숨긴다(F8 또는 트레이로 다시 열기).</summary>
    private void OnCloseButton(object sender, RoutedEventArgs e) => HideToBackground();

    public void HideToBackground()
    {
        SaveSettings();
        Hide();
    }

    /// <summary>F8 / 두 번째 실행 / 트레이 "열기": 창을 보이고 활성화한다.</summary>
    public void ShowAndActivate()
    {
        bool wasHidden = !IsVisible;
        if (wasHidden)
        {
            Show();
            if (_s.Settings.Current.IsMaximized) WindowState = WindowState.Maximized;
        }
        if (WindowState == WindowState.Minimized) WindowState = _s.Settings.Current.IsMaximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
        if (_hwnd != IntPtr.Zero) NativeMethods.SetForegroundWindow(_hwnd);
        if (wasHidden)
        {
            // 사라진 경로는 즐겨찾기 → D:\ → 사용자 폴더 순으로 대체
            for (int i = 0; i < 4; i++) _ = RevalidatePanelAsync(i);
            int active = Math.Clamp(_s.Settings.Current.ActivePanel, 0, 3);
            SetActive(_panels[active]);
        }
        _active.FocusList();
    }

    private void ToggleVisibility()
    {
        AppDebug.Log($"toggle visibility: visible={IsVisible} active={IsActive} state={WindowState}");
        if (IsVisible && IsActive && WindowState != WindowState.Minimized) HideToBackground();
        else ShowAndActivate();
    }

    public void ExitApplication()
    {
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Alt+F4, 작업 표시줄 "창 닫기", 시스템 메뉴 "닫기", 트레이 "종료", 설정의 "완전 종료"는 모두 실제 종료다.
        SaveSettings();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Cleanup();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }

    private bool _cleanedUp;

    public void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        try
        {
            _compare.Stop();
            _toastTimer.Stop();
            foreach (ExplorerPanel p in _panels) p.Shutdown();
            if (_hotkeyRegistered) NativeMethods.UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
            _tray?.Dispose();
            _tray = null;
            _source?.RemoveHook(WndProc);
        }
        catch (Exception)
        {
        }
    }

    // ---------------- Win32 훅: 최대화 크기, 스냅 레이아웃, 단축키, 트레이, 장치 변경, 셸 메뉴 ----------------

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        // 시스템 메뉴·최소/최대화 상자·크기 조절 테두리 스타일 유지(Win+방향키 스냅, Alt+Space 메뉴)
        long style = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style |= NativeMethods.WS_SYSMENU | NativeMethods.WS_MINIMIZEBOX | NativeMethods.WS_MAXIMIZEBOX | NativeMethods.WS_THICKFRAME;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

        IntPtr sysMenu = NativeMethods.GetSystemMenu(_hwnd, false);
        if (sysMenu != IntPtr.Zero)
        {
            NativeMethods.AppendMenu(sysMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeMethods.AppendMenu(sysMenu, NativeMethods.MF_STRING, (UIntPtr)SysCmdHide, "백그라운드로 숨기기\tF8");
            NativeMethods.AppendMenu(sysMenu, NativeMethods.MF_STRING, (UIntPtr)SysCmdExit, "완전 종료\tAlt+F4");
        }

        _hotkeyRegistered = !AppOptions.Current.NoHotkey && NativeMethods.RegisterHotKey(_hwnd, HotkeyId, NativeMethods.MOD_NOREPEAT, NativeMethods.VK_F8);
        if (!_hotkeyRegistered && !AppOptions.Current.NoHotkey)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                ShowTransientMessage("F8 단축키를 등록하지 못했습니다(다른 프로그램이 사용 중). 트레이 아이콘으로 열 수 있습니다."));
        }

        if (!AppOptions.Current.NoTray)
        {
            _tray = new TrayIcon(_hwnd);
            _tray.OpenRequested += ShowAndActivate;
            _tray.ExitRequested += ExitApplication;
            _tray.Show();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            if (ShellContextMenu.HandleMenuMessage(msg, wParam, lParam, out IntPtr menuResult))
            {
                handled = true;
                return menuResult;
            }
            if (_tray != null && _tray.HandleMessage(msg, wParam, lParam))
            {
                handled = true;
                return IntPtr.Zero;
            }
            switch (msg)
            {
                case NativeMethods.WM_GETMINMAXINFO:
                    // WPF가 이어서 MinWidth/MinHeight(최소 추적 크기)를 채우도록 handled는 false로 둔다.
                    ApplyMinMaxInfo(hwnd, lParam);
                    break;
                case NativeMethods.WM_NCHITTEST:
                    if (IsOverMaxButton(lParam))
                    {
                        SetMaxButtonNcHover(true);
                        handled = true;
                        return new IntPtr(NativeMethods.HTMAXBUTTON); // Windows 11 스냅 레이아웃
                    }
                    SetMaxButtonNcHover(false);
                    break;
                case NativeMethods.WM_NCLBUTTONDOWN:
                    if (wParam.ToInt32() == NativeMethods.HTMAXBUTTON)
                    {
                        handled = true;
                        return IntPtr.Zero;
                    }
                    break;
                case NativeMethods.WM_NCLBUTTONUP:
                    if (wParam.ToInt32() == NativeMethods.HTMAXBUTTON)
                    {
                        ToggleMaximize();
                        handled = true;
                        return IntPtr.Zero;
                    }
                    break;
                case NativeMethods.WM_NCMOUSELEAVE:
                    SetMaxButtonNcHover(false);
                    break;
                case NativeMethods.WM_HOTKEY:
                    if (wParam.ToInt32() == HotkeyId)
                    {
                        AppDebug.Log("WM_HOTKEY");
                        ToggleVisibility();
                        ArmHotkeyReset();
                        handled = true;
                    }
                    break;
                case NativeMethods.WM_DEVICECHANGE:
                    _deviceDebounce.Stop();
                    _deviceDebounce.Start();
                    break;
                case NativeMethods.WM_SYSCOMMAND:
                    int cmd = wParam.ToInt32() & 0xFFF0;
                    if (cmd == SysCmdHide)
                    {
                        HideToBackground();
                        handled = true;
                    }
                    else if (cmd == SysCmdExit)
                    {
                        ExitApplication();
                        handled = true;
                    }
                    break;
            }
        }
        catch (Exception)
        {
            // 창 프로시저에서 예외가 나가면 프로세스가 종료될 수 있으므로 삼킨다.
        }
        return IntPtr.Zero;
    }

    private DispatcherTimer? _hotkeyReset;
    private DateTime _hotkeyResetStarted;

    /// <summary>
    /// F8을 뗀 뒤 단축키를 다시 등록한다. 창을 숨기는 사이에 키 떼기가 단축키 상태에 반영되지 않으면
    /// MOD_NOREPEAT 때문에 다음 F8이 무시되는 경우가 있어(Windows CI에서 재현), 키가 올라간 것을 확인하고 상태를 초기화한다.
    /// </summary>
    private void ArmHotkeyReset()
    {
        if (!_hotkeyRegistered || _hwnd == IntPtr.Zero) return;
        if (_hotkeyReset == null)
        {
            _hotkeyReset = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
            _hotkeyReset.Tick += (_, _) =>
            {
                bool down = (NativeMethods.GetAsyncKeyState((int)NativeMethods.VK_F8) & 0x8000) != 0;
                // 키를 떼면 바로, 떼어진 것이 확인되지 않아도 1.5초 뒤에는 다시 등록한다.
                if (down && DateTime.UtcNow - _hotkeyResetStarted < TimeSpan.FromSeconds(1.5)) return;
                _hotkeyReset.Stop();
                if (!_hotkeyRegistered) return;
                NativeMethods.UnregisterHotKey(_hwnd, HotkeyId);
                _hotkeyRegistered = NativeMethods.RegisterHotKey(_hwnd, HotkeyId, NativeMethods.MOD_NOREPEAT, NativeMethods.VK_F8);
                AppDebug.Log("hotkey re-registered: " + _hotkeyRegistered);
            };
        }
        _hotkeyResetStarted = DateTime.UtcNow;
        _hotkeyReset.Stop();
        _hotkeyReset.Start();
    }

    private bool IsOverMaxButton(IntPtr lParam)
    {
        if (!MaxButton.IsVisible) return false;
        try
        {
            var screen = new Point(NativeMethods.LoWord(lParam), NativeMethods.HiWord(lParam));
            Point local = MaxButton.PointFromScreen(screen);
            return local.X >= 0 && local.Y >= 0 && local.X < MaxButton.ActualWidth && local.Y < MaxButton.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void SetMaxButtonNcHover(bool hover)
    {
        if (_maxButtonNcHover == hover) return;
        _maxButtonNcHover = hover;
        MaxButton.Tag = hover ? "hover" : null;
    }

    /// <summary>최대화 시 작업 영역(작업 표시줄 제외)에 정확히 맞춘다(프레임리스 창의 화면 밖 넘침 방지).</summary>
    private static void ApplyMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                NativeMethods.RECT work = info.rcWork;
                NativeMethods.RECT mon = info.rcMonitor;
                mmi.ptMaxPosition.X = work.Left - mon.Left;
                mmi.ptMaxPosition.Y = work.Top - mon.Top;
                mmi.ptMaxSize.X = work.Right - work.Left;
                mmi.ptMaxSize.Y = work.Bottom - work.Top;
                mmi.ptMaxTrackSize.X = Math.Max(mmi.ptMaxTrackSize.X, mmi.ptMaxSize.X);
                mmi.ptMaxTrackSize.Y = Math.Max(mmi.ptMaxTrackSize.Y, mmi.ptMaxSize.Y);
            }
        }
        Marshal.StructureToPtr(mmi, lParam, true);
    }
}
