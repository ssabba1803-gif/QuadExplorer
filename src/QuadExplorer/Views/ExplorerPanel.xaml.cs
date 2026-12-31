using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuadExplorer.Dialogs;
using QuadExplorer.Interop;
using QuadExplorer.Models;
using QuadExplorer.Services;

namespace QuadExplorer.Views;

public sealed class BreadcrumbSegment
{
    public BreadcrumbSegment(string name, string path, bool last)
    {
        Name = name;
        Path = path;
        SeparatorVisibility = last ? Visibility.Collapsed : Visibility.Visible;
    }

    public string Name { get; }
    public string Path { get; }
    public Visibility SeparatorVisibility { get; }
}

/// <summary>
/// 독립 파일 패널 하나. 경로·선택·정렬·탐색 기록을 패널마다 따로 가진다.
/// 패널 1은 검색 결과 모드도 지원한다.
/// </summary>
public partial class ExplorerPanel : UserControl
{
    public const int SearchPageSize = 200;
    public const int MaxStreamedResults = 10000;

    public static readonly DependencyProperty HighlightQueryProperty = DependencyProperty.Register(
        nameof(HighlightQuery), typeof(string), typeof(ExplorerPanel), new PropertyMetadata(null));

    private readonly NavigationHistory<PanelLocation> _history = new(100, PanelLocation.AreEqual);
    private List<FileItem> _items = new();
    private ObservableCollection<FileItem>? _searchItems;
    private List<FileItem>? _compareList;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _searchCts;
    private int _loadVersion;
    private int _searchVersion;
    private FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _refreshDebounce;
    private readonly DispatcherTimer _loadingIndicator;
    private GridViewColumn? _pathColumn;
    private bool _isActive;
    private string? _searchQuery;
    private int _searchCount = -1;
    private bool _searchRunning;
    private SortField _searchSort = SortField.Name;
    private bool _searchSortDesc;
    private ScrollViewer? _scrollViewer;
    private bool _suppressSelectionEvent;
    private long? _freeBytes;
    /// <summary>지금 목록을 읽고 있는 폴더(최신 로드). 감시 새로고침이 다른 폴더로의 이동을 끊지 않게 하는 데 쓴다.</summary>
    private string? _activeLoadPath;

    // 드래그 상태
    private Point _dragStart;
    private bool _dragCandidate;
    private FileItem? _pendingSingleSelect;
    private bool _isDraggingOut;
    private FileItem? _dropHighlight;

    public ExplorerPanel()
    {
        InitializeComponent();
        _refreshDebounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshDebounce.Tick += async (_, _) =>
        {
            _refreshDebounce.Stop();
            if (IsSearchMode) return;
            // 다른 폴더로 이동하는 중이면 감시 새로고침이 그 이동을 취소하지 않게 건너뛴다.
            if (_activeLoadPath != null && CurrentFolder != null && !PathUtil.PathEquals(_activeLoadPath, CurrentFolder)) return;
            await ReloadFolderAsync(silent: true);
        };
        _loadingIndicator = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _loadingIndicator.Tick += (_, _) =>
        {
            _loadingIndicator.Stop();
            LoadingText.Text = "불러오는 중…";
        };
        PreviewMouseDown += (_, _) => ActivatedByUser?.Invoke(this, EventArgs.Empty);
        IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if ((bool)e.NewValue) ActivatedByUser?.Invoke(this, EventArgs.Empty);
        };
        Loaded += (_, _) => _scrollViewer ??= VisualTreeUtil.FindDescendant<ScrollViewer>(List);
        UpdateHeaderArrows();
        UpdateNavButtons();
    }

    // ---------------- 공개 상태 ----------------

    public int Index { get; private set; }

    public void SetIndex(int index)
    {
        Index = index;
        BadgeText.Text = (index + 1).ToString();
    }

    public string? HighlightQuery
    {
        get => (string?)GetValue(HighlightQueryProperty);
        set => SetValue(HighlightQueryProperty, value);
    }

    public bool IsSearchMode => _history.Current?.IsSearch == true;
    public string? CurrentFolder { get; private set; }
    public SortField SortField { get; private set; } = SortField.Name;
    public bool SortDescending { get; private set; }
    public IReadOnlyList<FileItem> FolderItems => _items;
    public bool IsCompareMode => _compareList != null;
    public ListView ListControl => List;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            _isActive = value;
            Frame.BorderBrush = (Brush)FindResource(value ? "AccentBrush" : "LineBrush");
            Badge.Background = (Brush)FindResource(value ? "AccentBrush" : "LineBrush");
            BadgeText.Foreground = value ? Brushes.White : (Brush)FindResource("TextSecondaryBrush");
        }
    }

    // ---------------- 이벤트 ----------------

    public event EventHandler? ActivatedByUser;
    /// <summary>폴더 이동 완료(이전 폴더, 새 폴더, 사용자가 하위 폴더로 들어갔는지 여부).</summary>
    public event Action<ExplorerPanel, string?, string>? Navigated;
    public event Action<ExplorerPanel>? ItemsReloaded;
    public event Action<ExplorerPanel>? UserSelectionChanged;
    public event Action<ExplorerPanel, double>? VerticalScrolled;
    /// <summary>검색 결과의 "파일 위치 열기".</summary>
    public event Action<string>? OpenLocationRequested;
    /// <summary>비교 모드에서 파일 비교(텍스트 차이) 요청.</summary>
    public event Action<ExplorerPanel, int>? CompareDiffRequested;
    public event Action<ExplorerPanel>? SearchExited;

    /// <summary>비교 모드일 때 컨텍스트 메뉴 위에 붙일 항목(메인 창이 제공).</summary>
    public Func<ExplorerPanel, IReadOnlyList<CustomMenuItem>>? ExtraMenuItems { get; set; }

    private static AppServices S => AppServices.Current;
    private Window OwnerWindow => Window.GetWindow(this) ?? Application.Current.MainWindow;

    // ---------------- 탐색 ----------------

    public void ApplySort(SortField field, bool descending)
    {
        SortField = field == SortField.Path ? SortField.Name : field;
        SortDescending = descending;
        UpdateHeaderArrows();
    }

    public Task<bool> NavigateAsync(string path, string? selectName = null)
    {
        return NavigateFolderAsync(PathUtil.Normalize(path), HistoryMode.Push, selectName);
    }

    private enum HistoryMode
    {
        Push,
        Back,
        Forward,
        Replace,
        None,
    }

    private async Task<bool> NavigateFolderAsync(string path, HistoryMode mode, string? selectName, bool silent = false, IReadOnlyCollection<string>? keepSelection = null, double? keepOffset = null)
    {
        int version = ++_loadVersion;
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _activeLoadPath = path;
        if (!silent) _loadingIndicator.Start();
        DirectoryListing listing;
        try
        {
            listing = await S.FileSystem.ListDirectoryAsync(path, cts.Token).ConfigureAwait(true);
            if (listing.Error == null)
            {
                List<FileItem> items = listing.Items;
                SortField f = SortField;
                bool d = SortDescending;
                await Task.Run(() => FileItemComparer.Sort(items, f, d), cts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            listing = new DirectoryListing(path, new List<FileItem>(), PathUtil.DescribeError(ex));
        }
        finally
        {
            if (version == _loadVersion)
            {
                _loadingIndicator.Stop();
                LoadingText.Text = string.Empty;
                _freeBytes = null;
                _activeLoadPath = null;
            }
        }
        if (version != _loadVersion) return false;

        // 목록을 읽었으면 존재가 확인된 것. 실패했을 때만 백그라운드에서 존재 여부를 확인한다(끊긴 네트워크 경로에서 UI가 멈추지 않게).
        bool exists = listing.Error == null || await Task.Run(() => SafeDirectoryExists(path)).ConfigureAwait(true);
        if (version != _loadVersion) return false;
        if (listing.Error != null && !exists)
        {
            switch (mode)
            {
                case HistoryMode.Back:
                    _history.UndoBack();
                    break;
                case HistoryMode.Forward:
                    _history.UndoForward();
                    break;
            }
            if (mode == HistoryMode.None && CurrentFolder != null && PathUtil.PathEquals(CurrentFolder, path))
            {
                // 보고 있던 폴더가 사라짐(삭제·드라이브 분리) → 존재하는 상위 폴더로
                string? parent = FindExistingAncestor(path);
                if (parent != null)
                {
                    _history.ReplaceCurrent(PanelLocation.ForFolder(parent));
                    return await NavigateFolderAsync(parent, HistoryMode.None, null);
                }
                ShowError("폴더를 찾을 수 없습니다: " + path);
                return false;
            }
            StatusText.Text = $"{listing.Error} ({path})";
            UpdateNavButtons();
            return false;
        }

        string? from = CurrentFolder;
        bool wasSearch = IsSearchMode;
        switch (mode)
        {
            case HistoryMode.Push:
                _history.Navigate(PanelLocation.ForFolder(path));
                break;
            case HistoryMode.Replace:
                _history.ReplaceCurrent(PanelLocation.ForFolder(path));
                break;
        }
        if (wasSearch && !IsSearchMode) LeaveSearchUi();

        CurrentFolder = path;
        _freeBytes = listing.FreeBytes;
        UpdateAutomationLocation();
        _items = listing.Error == null ? listing.Items : new List<FileItem>();
        UpdateBreadcrumb(path);
        WatchFolder(path);
        if (_compareList != null && mode != HistoryMode.None)
        {
            // 비교 중 폴더가 바뀌면 메인 창의 비교 컨트롤러가 다시 정렬 목록을 넣는다.
            _compareList = null;
        }
        if (_compareList == null) ShowItems(_items);
        if (AppOptions.Current.IsTestProfile)
        {
            int shown = _items.Count;
            int panel = Index + 1;
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () => AppDebug.LogMemory($"listed panel{panel}: {shown} items"));
        }
        ShowOverlay(listing.Error != null ? "이 폴더에 접근할 수 없습니다.\n" + listing.Error : (_items.Count == 0 ? "빈 폴더입니다." : null));

        if (keepSelection != null && keepSelection.Count > 0) SelectByPaths(keepSelection);
        else if (selectName != null) SelectByName(selectName, true);
        if (keepOffset.HasValue) _scrollViewer?.ScrollToVerticalOffset(keepOffset.Value);
        else if (mode != HistoryMode.None) _scrollViewer?.ScrollToTop();

        UpdateNavButtons();
        UpdateFooter();
        if (mode != HistoryMode.None || !PathUtil.PathEquals(from, path)) Navigated?.Invoke(this, from, path);
        ItemsReloaded?.Invoke(this);
        return true;
    }

    private static bool SafeDirectoryExists(string path)
    {
        try { return PathUtil.DirExists(path); } catch (Exception) { return false; }
    }

    private static string? FindExistingAncestor(string path)
    {
        string? p = PathUtil.GetParent(path);
        while (p != null)
        {
            if (SafeDirectoryExists(p)) return p;
            p = PathUtil.GetParent(p);
        }
        return null;
    }

    private void ShowError(string message)
    {
        _items = new List<FileItem>();
        ShowItems(_items);
        ShowOverlay(message);
        UpdateFooter();
    }

    private void ShowItems(IList<FileItem> items)
    {
        _suppressSelectionEvent = true;
        if (ReferenceEquals(List.ItemsSource, items))
        {
            // 같은 목록을 제자리 정렬한 경우: ItemsSource를 다시 넣어도 WPF는 무시하므로 뷰를 새로 고친다
            // (열 머리글 정렬이 화면에 반영되지 않던 버그).
            List.Items.Refresh();
        }
        else
        {
            List.ItemsSource = items as System.Collections.IEnumerable;
        }
        _suppressSelectionEvent = false;
    }

    private void ShowOverlay(string? message)
    {
        OverlayText.Text = message ?? string.Empty;
        OverlayText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    public async Task ReloadFolderAsync(bool silent = false)
    {
        if (CurrentFolder == null || IsSearchMode) return;
        var keep = GetSelectedItems().Select(i => i.FullPath).ToList();
        double? offset = _scrollViewer?.VerticalOffset;
        await NavigateFolderAsync(CurrentFolder, HistoryMode.None, null, silent, keep, offset);
    }

    public async void Refresh()
    {
        if (IsSearchMode)
        {
            if (_searchQuery != null) RunSearch(_searchQuery);
            return;
        }
        await ReloadFolderAsync();
    }

    public async void GoBack()
    {
        if (!_history.CanGoBack) return;
        bool wasSearch = IsSearchMode;
        PanelLocation? loc = _history.GoBack();
        if (loc == null) return;
        if (loc.IsSearch)
        {
            EnterSearchUi(loc.SearchQuery!);
            RunSearch(loc.SearchQuery!);
            return;
        }
        if (wasSearch) CancelSearchInternal();
        await NavigateFolderAsync(loc.Folder!, HistoryMode.Back, null);
        if (wasSearch) SearchExited?.Invoke(this);
    }

    public async void GoForward()
    {
        if (!_history.CanGoForward) return;
        PanelLocation? loc = _history.GoForward();
        if (loc == null) return;
        if (loc.IsSearch)
        {
            EnterSearchUi(loc.SearchQuery!);
            RunSearch(loc.SearchQuery!);
            return;
        }
        await NavigateFolderAsync(loc.Folder!, HistoryMode.Forward, null);
    }

    public async void GoUp()
    {
        if (IsSearchMode)
        {
            ExitSearch();
            return;
        }
        if (CurrentFolder == null) return;
        string? parent = PathUtil.GetParent(CurrentFolder);
        if (parent == null) return;
        string child = PathUtil.GetDisplayName(CurrentFolder);
        await NavigateAsync(parent, child);
    }

    private void UpdateNavButtons()
    {
        BackButton.IsEnabled = _history.CanGoBack;
        ForwardButton.IsEnabled = _history.CanGoForward;
        UpButton.IsEnabled = IsSearchMode || (CurrentFolder != null && PathUtil.GetParent(CurrentFolder) != null);
    }

    private void OnBack(object sender, RoutedEventArgs e) => GoBack();
    private void OnForward(object sender, RoutedEventArgs e) => GoForward();
    private void OnUp(object sender, RoutedEventArgs e) => GoUp();
    private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();

    // ---------------- 폴더 감시(현재 폴더만, 비재귀) ----------------

    private void WatchFolder(string path)
    {
        if (_watcher != null && PathUtil.PathEquals(_watcher.Path, path)) return;
        StopWatching();
        try
        {
            var w = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = 16 * 1024,
            };
            FileSystemEventHandler h = (_, _) => ScheduleRefresh();
            w.Created += h;
            w.Deleted += h;
            w.Changed += h;
            w.Renamed += (_, _) => ScheduleRefresh();
            w.Error += (_, _) => ScheduleRefresh();
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch (Exception)
        {
            // 네트워크 경로 등 감시 불가: F5로 수동 새로고침
        }
    }

    private int _refreshQueued;

    private void ScheduleRefresh()
    {
        // 감시 이벤트는 파일 하나마다 여러 번 온다(수천 개 복사 시 수만 번). 이미 UI 스레드에 예약돼 있으면 더 쌓지 않는다.
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(() =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            _refreshDebounce.Stop();
            _refreshDebounce.Start();
        });
    }

    private void StopWatching()
    {
        if (_watcher == null) return;
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        catch (Exception)
        {
        }
        _watcher = null;
    }

    public void Shutdown()
    {
        StopWatching();
        _loadCts?.Cancel();
        _searchCts?.Cancel();
    }

    // ---------------- 경로 표시줄 ----------------

    private void UpdateBreadcrumb(string path)
    {
        var segments = new List<string>();
        string? p = path;
        while (p != null)
        {
            segments.Add(p);
            p = PathUtil.GetParent(p);
        }
        segments.Reverse();
        var items = new List<BreadcrumbSegment>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
            items.Add(new BreadcrumbSegment(PathUtil.GetDisplayName(segments[i]), segments[i], i == segments.Count - 1));
        Breadcrumb.ItemsSource = items;
        PathArea.ToolTip = path;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => BreadcrumbScroller.ScrollToRightEnd());
    }

    private async void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is string path)
        {
            string? select = null;
            if (CurrentFolder != null && PathUtil.IsSameOrDescendant(CurrentFolder, path) && !PathUtil.PathEquals(CurrentFolder, path))
            {
                string rest = CurrentFolder.Substring(path.TrimEnd(PathUtil.Sep).Length).TrimStart(PathUtil.Sep);
                int sep = rest.IndexOf(PathUtil.Sep);
                select = sep < 0 ? rest : rest.Substring(0, sep);
            }
            await NavigateAsync(path, select);
        }
    }

    private void OnPathAreaClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && VisualTreeUtil.FindAncestor<Button>(d) != null) return;
        BeginEditPath();
    }

    public void BeginEditPath()
    {
        if (IsSearchMode) return;
        PathBox.Text = CurrentFolder ?? string.Empty;
        PathBox.Visibility = Visibility.Visible;
        BreadcrumbScroller.Visibility = Visibility.Collapsed;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    private void EndEditPath()
    {
        PathBox.Visibility = Visibility.Collapsed;
        if (!IsSearchMode) BreadcrumbScroller.Visibility = Visibility.Visible;
    }

    private async void OnPathBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string input = Environment.ExpandEnvironmentVariables(PathBox.Text.Trim().Trim('"'));
            EndEditPath();
            List.Focus();
            if (input.Length == 0) return;
            string target = PathUtil.Normalize(input);
            if (await Task.Run(() => PathUtil.FileExists(target)).ConfigureAwait(true))
            {
                string? parent = Path.GetDirectoryName(target);
                if (parent != null) await NavigateAsync(parent, Path.GetFileName(target));
                return;
            }
            int versionBefore = _loadVersion;
            if (!await NavigateAsync(target))
            {
                // 그 사이 다른 이동(다음 입력·자동 새로고침)이 시작되어 취소된 것이면 오류 창을 띄우지 않는다.
                if (_loadVersion == versionBefore + 1)
                    MessageDialog.Info(OwnerWindow, "경로 이동", "폴더를 찾을 수 없거나 열 수 없습니다.", target);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndEditPath();
            FocusList();
        }
    }

    private void OnPathBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndEditPath();

    // ---------------- 정렬 ----------------

    private void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader h || h.Tag is not string tag) return;
        if (!Enum.TryParse(tag, out SortField field)) return;
        if (IsCompareMode) return; // 비교 중에는 이름순으로 정렬된 행 맞춤을 유지한다.
        if (IsSearchMode)
        {
            _searchSortDesc = _searchSort == field ? !_searchSortDesc : field is SortField.Modified or SortField.Size;
            _searchSort = field;
            UpdateHeaderArrows();
            S.Settings.Current.SearchSortField = _searchSort;
            S.Settings.Current.SearchSortDescending = _searchSortDesc;
            if (_searchQuery != null) RunSearch(_searchQuery);
            return;
        }
        if (field == SortField.Path) return;
        SortDescending = SortField == field ? !SortDescending : field is SortField.Modified or SortField.Size;
        SortField = field;
        UpdateHeaderArrows();
        var keep = GetSelectedItems().Select(i => i.FullPath).ToList();
        FileItemComparer.Sort(_items, SortField, SortDescending);
        ShowItems(_items);
        SelectByPaths(keep);
    }

    private void UpdateHeaderArrows()
    {
        SortField field = IsSearchMode ? _searchSort : SortField;
        bool desc = IsSearchMode ? _searchSortDesc : SortDescending;
        foreach (GridViewColumn c in Columns.Columns)
        {
            if (c.Header is not GridViewColumnHeader h || h.Tag is not string tag) continue;
            string baseText = tag switch
            {
                "Name" => "이름",
                "Path" => "경로",
                "Type" => "유형",
                "Size" => "크기",
                _ => "수정 날짜",
            };
            h.Content = tag == field.ToString() && !IsCompareMode ? baseText + (desc ? "  ▼" : "  ▲") : baseText;
        }
    }

    // ---------------- 선택 ----------------

    public List<FileItem> GetSelectedItems() =>
        List.SelectedItems.Cast<FileItem>().Where(i => !i.IsPlaceholder).ToList();

    public List<string> GetSelectedPaths() => GetSelectedItems().Select(i => i.FullPath).ToList();

    public List<int> GetSelectedIndexes()
    {
        var result = new List<int>();
        if (List.ItemsSource is not System.Collections.IList list) return result;
        if (List.SelectedItems.Count > 64)
        {
            var index = new Dictionary<object, int>(list.Count, ReferenceEqualityComparer.Instance);
            for (int k = 0; k < list.Count; k++) index.TryAdd(list[k]!, k);
            foreach (object o in List.SelectedItems)
                if (index.TryGetValue(o, out int i)) result.Add(i);
            return result;
        }
        foreach (object o in List.SelectedItems)
        {
            int i = list.IndexOf(o);
            if (i >= 0) result.Add(i);
        }
        return result;
    }

    public void SelectIndexes(IReadOnlyCollection<int> indexes)
    {
        if (List.ItemsSource is not System.Collections.IList list) return;
        _suppressSelectionEvent = true;
        List.SelectedItems.Clear();
        foreach (int i in indexes)
        {
            if (i >= 0 && i < list.Count) List.SelectedItems.Add(list[i]);
        }
        _suppressSelectionEvent = false;
        UpdateFooter();
    }

    private void SelectByName(string name, bool focus)
    {
        if (List.ItemsSource is not System.Collections.IEnumerable source) return;
        FileItem? item = source.Cast<FileItem>().FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;
        List.SelectedItem = item;
        List.ScrollIntoView(item);
        if (focus) FocusItem(item);
    }

    private void SelectByPaths(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0 || List.ItemsSource is not System.Collections.IEnumerable source) return;
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        _suppressSelectionEvent = true;
        List.SelectedItems.Clear();
        FileItem? first = null;
        foreach (FileItem i in source)
        {
            if (set.Contains(i.FullPath))
            {
                List.SelectedItems.Add(i);
                first ??= i;
            }
        }
        _suppressSelectionEvent = false;
        if (first != null) List.ScrollIntoView(first);
    }

    /// <summary>경로의 항목을 선택하고 보이게 한다(파일 위치 열기용).</summary>
    public void SelectPath(string fullPath)
    {
        SelectByName(Path.GetFileName(fullPath), true);
    }

    private void FocusItem(FileItem item)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (List.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem lvi) lvi.Focus();
        });
    }

    public void FocusList()
    {
        if (List.SelectedItem != null && List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) is ListViewItem lvi) lvi.Focus();
        else List.Focus();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateFooter();
        if (!_suppressSelectionEvent) UserSelectionChanged?.Invoke(this);
    }

    private void UpdateFooter()
    {
        if (IsSearchMode)
        {
            int loaded = _searchItems?.Count ?? 0;
            string count = _searchCount < 0 ? $"{loaded:N0}개 표시" : (_searchCount >= SearchService.CountCap ? $"{SearchService.CountCap:N0}개 이상 중 {loaded:N0}개 표시" : $"{_searchCount:N0}개 중 {loaded:N0}개 표시");
            var sel = GetSelectedItems();
            string suffix = sel.Count > 0 ? $" · {sel.Count:N0}개 선택" : string.Empty;
            string note = loaded >= MaxStreamedResults ? " · 검색어를 더 구체적으로 입력하세요" : string.Empty;
            StatusText.Text = count + suffix + note + IndexNote();
            return;
        }
        int total = IsCompareMode ? _compareList!.Count(i => !i.IsPlaceholder) : _items.Count;
        List<FileItem> selected = GetSelectedItems();
        string text = $"{total:N0}개 항목";
        if (selected.Count > 0)
        {
            long bytes = selected.Where(i => !i.IsDirectory).Sum(i => i.Size ?? 0);
            text += $" · {selected.Count:N0}개 선택";
            if (selected.Any(i => !i.IsDirectory)) text += $" ({FileItem.FormatSizeHuman(bytes)})";
        }
        StatusText.Text = text;
        LoadingText.Text = _freeBytes.HasValue && !_loadingIndicator.IsEnabled ? $"여유 공간 {FileItem.FormatSizeHuman(_freeBytes.Value)}" : LoadingText.Text;
    }

    private static string IndexNote()
    {
        IndexStatus st = S.Indexing.Status;
        return st switch
        {
            IndexStatus.InitialIndexing or IndexStatus.Preparing => " · 색인 진행 중(결과가 불완전할 수 있음)",
            IndexStatus.DriveNotConnected => " · D드라이브 연결 안 됨(저장된 색인으로 검색)",
            IndexStatus.Error => " · 색인 오류",
            _ => string.Empty,
        };
    }

    // ---------------- 검색 모드(패널 1) ----------------

    /// <summary>검색어로 검색 결과 모드를 시작/갱신한다. 빈 검색어면 검색 모드를 끝낸다.</summary>
    public void ShowSearch(string query)
    {
        string q = query.Trim();
        if (q.Length == 0)
        {
            ExitSearch();
            return;
        }
        if (IsSearchMode) _history.ReplaceCurrent(PanelLocation.ForSearch(q));
        else _history.Navigate(PanelLocation.ForSearch(q));
        EnterSearchUi(q);
        RunSearch(q);
    }

    private void EnterSearchUi(string q)
    {
        if (_compareList != null) _compareList = null;
        _searchQuery = q;
        UpdateAutomationLocation();
        _searchSort = S.Settings.Current.SearchSortField;
        _searchSortDesc = S.Settings.Current.SearchSortDescending;
        HighlightQuery = q;
        BreadcrumbScroller.Visibility = Visibility.Collapsed;
        PathBox.Visibility = Visibility.Collapsed;
        SearchHeader.Visibility = Visibility.Visible;
        CancelSearchButton.Visibility = Visibility.Visible;
        if (_pathColumn == null)
        {
            _pathColumn = new GridViewColumn { Width = 260 };
            _pathColumn.Header = new GridViewColumnHeader { Tag = "Path", Content = "경로" };
            var factory = new FrameworkElementFactory(typeof(TextBlock));
            factory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(FileItem.ParentPath)));
            factory.SetValue(TextBlock.ForegroundProperty, FindResource("TextSecondaryBrush"));
            factory.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            _pathColumn.CellTemplate = new DataTemplate { VisualTree = factory };
        }
        if (!Columns.Columns.Contains(_pathColumn)) Columns.Columns.Insert(1, _pathColumn);
        StopWatching();
        UpdateHeaderArrows();
        UpdateNavButtons();
    }

    /// <summary>UI 자동화(스크린 리더·UI 테스트)에 현재 위치를 알린다: 폴더 경로 또는 "search:검색어".</summary>
    private void UpdateAutomationLocation()
    {
        string loc = IsSearchMode && _searchQuery != null ? "search:" + _searchQuery : CurrentFolder ?? string.Empty;
        System.Windows.Automation.AutomationProperties.SetHelpText(this, loc);
        System.Windows.Automation.AutomationProperties.SetHelpText(List, loc);
    }

    private void LeaveSearchUi()
    {
        _searchQuery = null;
        HighlightQuery = null;
        SearchHeader.Visibility = Visibility.Collapsed;
        CancelSearchButton.Visibility = Visibility.Collapsed;
        BreadcrumbScroller.Visibility = Visibility.Visible;
        if (_pathColumn != null) Columns.Columns.Remove(_pathColumn);
        _searchItems = null;
        UpdateHeaderArrows();
    }

    private async void RunSearch(string q)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        int version = ++_searchVersion;
        _searchQuery = q;
        _searchCount = -1;
        _searchRunning = true;
        CancelSearchText.Text = " 취소 (Esc)";
        var items = new ObservableCollection<FileItem>();
        _searchItems = items;
        ShowItems(items);
        ShowOverlay(null);
        SetSearchHeader("검색 중…");
        UpdateFooter();
        UpdateNavButtons();

        Task<int> countTask = S.Search.CountAsync(q, cts.Token);
        try
        {
            // 한 번의 쿼리로 읽으면서 200개씩 UI에 넘긴다(Progress는 UI 스레드에 순서대로 전달).
            var progress = new Progress<IReadOnlyList<SearchResult>>(batch =>
            {
                if (version != _searchVersion) return;
                foreach (SearchResult r in batch) items.Add(new FileItem(r.Name, r.Path, r.IsDirectory, r.Size, r.Modified));
                UpdateFooter();
            });
            IProgress<IReadOnlyList<SearchResult>> report = progress;
            await S.Search.SearchStreamAsync(q, _searchSort, _searchSortDesc, MaxStreamedResults, SearchPageSize, b => report.Report(b), cts.Token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background); // 남은 배치 반영 대기
            if (version != _searchVersion) return;
            int count = await countTask;
            if (version != _searchVersion) return;
            _searchCount = count;
            _searchRunning = false;
            CancelSearchText.Text = " 닫기 (Esc)";
            SetSearchHeader(count >= SearchService.CountCap ? $"{SearchService.CountCap:N0}개 이상" : $"{count:N0}개");
            if (items.Count == 0)
            {
                string extra = S.Indexing.Status == IndexStatus.Ready ? string.Empty : "\n" + IndexNote().TrimStart(' ', '·').Trim();
                ShowOverlay($"“{q}”에 대한 검색 결과가 없습니다.{extra}");
            }
            UpdateFooter();
        }
        catch (OperationCanceledException)
        {
            if (version == _searchVersion)
            {
                _searchRunning = false;
                CancelSearchText.Text = " 닫기 (Esc)";
                SetSearchHeader($"{items.Count:N0}개 · 취소됨");
                UpdateFooter();
            }
        }
        catch (Exception ex)
        {
            if (version != _searchVersion) return;
            _searchRunning = false;
            CancelSearchText.Text = " 닫기 (Esc)";
            SetSearchHeader("오류");
            ShowOverlay("검색할 수 없습니다: " + PathUtil.DescribeError(ex) + (S.Indexing.Status == IndexStatus.Ready ? string.Empty : "\n색인이 아직 준비되지 않았을 수 있습니다."));
        }
        finally
        {
            ObserveTask(countTask);
        }
    }

    private static void ObserveTask(Task t)
    {
        t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private void SetSearchHeader(string state)
    {
        SearchHeader.Text = $"검색: “{_searchQuery}” ({S.SearchRootDisplay}) · {state}";
        SearchHeader.ToolTip = SearchHeader.Text;
    }

    public bool IsSearchRunning => _searchRunning;

    /// <summary>실행 중인 검색만 취소(결과는 유지).</summary>
    public void CancelSearch()
    {
        if (_searchRunning) _searchCts?.Cancel();
    }

    private void CancelSearchInternal()
    {
        _searchCts?.Cancel();
        _searchRunning = false;
    }

    /// <summary>검색 결과 모드를 끝내고 이전 폴더로 돌아간다.</summary>
    public async void ExitSearch()
    {
        if (!IsSearchMode) return;
        CancelSearchInternal();
        PanelLocation? back = _history.CanGoBack ? _history.GoBack() : null;
        while (back != null && back.IsSearch && _history.CanGoBack) back = _history.GoBack();
        string target = back?.Folder ?? CurrentFolder ?? DefaultFolder();
        if (back == null) _history.ReplaceCurrent(PanelLocation.ForFolder(target));
        LeaveSearchUi();
        await NavigateFolderAsync(target, HistoryMode.None, null);
        SearchExited?.Invoke(this);
    }

    /// <summary>Esc 동작: 실행 중이면 취소, 끝났으면 검색 모드 닫기.</summary>
    public void SearchEscape()
    {
        if (_searchRunning) CancelSearch();
        else ExitSearch();
    }

    private void OnCancelSearch(object sender, RoutedEventArgs e) => SearchEscape();

    public static string DefaultFolder()
    {
        if (SafeDirectoryExists(@"D:\")) return @"D:\";
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    // ---------------- 비교 모드 ----------------

    public void ShowCompareList(List<FileItem> aligned)
    {
        _compareList = aligned;
        var keepIdx = GetSelectedIndexes();
        ShowItems(aligned);
        ShowOverlay(null);
        UpdateHeaderArrows();
        UpdateFooter();
    }

    public void EndCompare()
    {
        if (_compareList == null) return;
        _compareList = null;
        foreach (FileItem i in _items) i.CompareStatus = CompareStatus.None;
        FileItemComparer.Sort(_items, SortField, SortDescending);
        ShowItems(_items);
        ShowOverlay(_items.Count == 0 ? "빈 폴더입니다." : null);
        UpdateHeaderArrows();
        UpdateFooter();
    }

    public void SetVerticalOffset(double offset) => _scrollViewer?.ScrollToVerticalOffset(offset);

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) VerticalScrolled?.Invoke(this, e.VerticalOffset);
    }

    // ---------------- 열기 ----------------

    private FileItem? ItemFromEvent(RoutedEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject d) return null;
        ListViewItem? lvi = VisualTreeUtil.FindAncestor<ListViewItem>(d);
        return lvi?.DataContext as FileItem;
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        FileItem? item = ItemFromEvent(e);
        if (item == null || item.IsPlaceholder) return;
        OpenItem(item);
    }

    public async void OpenItem(FileItem item)
    {
        if (item.IsDirectory)
        {
            await NavigateAsync(item.FullPath);
            return;
        }
        if (IsCompareMode && item.CompareStatus is CompareStatus.Different or CompareStatus.DifferentNewer or CompareStatus.DifferentOlder)
        {
            int idx = _compareList!.IndexOf(item);
            if (idx >= 0)
            {
                CompareDiffRequested?.Invoke(this, idx);
                return;
            }
        }
        OpenFile(item.FullPath);
    }

    private void OpenFile(string path)
    {
        try
        {
            FileSystemService.OpenWithShell(path);
        }
        catch (Exception ex)
        {
            MessageDialog.Info(OwnerWindow, "열기", "파일을 열 수 없습니다.", path + "\n" + PathUtil.DescribeError(ex));
        }
    }

    public void OpenSelected()
    {
        List<FileItem> sel = GetSelectedItems();
        if (sel.Count == 0) return;
        if (sel.Count == 1)
        {
            OpenItem(sel[0]);
            return;
        }
        List<FileItem> files = sel.Where(i => !i.IsDirectory).ToList();
        if (files.Count == 0)
        {
            OpenItem(sel[0]);
            return;
        }
        if (files.Count > 15 && !MessageDialog.Confirm(OwnerWindow, "열기", $"{files.Count:N0}개 파일을 한꺼번에 여시겠습니까?")) return;
        foreach (FileItem f in files) OpenFile(f.FullPath);
    }

    // ---------------- 파일 작업 ----------------

    private string? TargetFolderForPaste(FileItem? onItem)
    {
        if (onItem != null && onItem.IsDirectory && !onItem.IsPlaceholder) return onItem.FullPath;
        return IsSearchMode ? null : CurrentFolder;
    }

    public void CopySelection(bool cut)
    {
        List<string> paths = GetSelectedPaths();
        if (paths.Count == 0) return;
        if (!ClipboardHelper.SetFiles(paths, cut))
            MessageDialog.Info(OwnerWindow, "클립보드", "클립보드를 사용할 수 없습니다. 잠시 후 다시 시도하세요.");
        else
            StatusText.Text = cut ? $"{paths.Count:N0}개 항목 잘라냄" : $"{paths.Count:N0}개 항목 복사함";
    }

    public async void Paste(FileItem? onItem = null)
    {
        string? target = TargetFolderForPaste(onItem);
        if (target == null) return;
        if (!ClipboardHelper.TryGetFiles(out string[] files, out bool move)) return;
        OperationResult? r = await S.Runner.RunAsync(new OperationRequest(move ? OperationKind.Move : OperationKind.Copy, files, target), OwnerWindow);
        if (move && r != null && !r.Cancelled && r.Errors.Count == 0) ClipboardHelper.Clear();
        await ReloadAndSelect(r);
    }

    private async Task ReloadAndSelect(OperationResult? r)
    {
        if (IsSearchMode) return;
        await ReloadFolderAsync(true);
        if (r != null && r.CreatedPaths.Count > 0 && CurrentFolder != null)
        {
            var mine = r.CreatedPaths.Where(p => PathUtil.PathEquals(Path.GetDirectoryName(p), CurrentFolder)).ToList();
            if (mine.Count > 0) SelectByPaths(mine);
        }
    }

    public async void DeleteSelection(bool permanent)
    {
        List<string> paths = GetSelectedPaths();
        if (paths.Count == 0) return;
        OperationResult? r = await S.Runner.DeleteAsync(paths, permanent, OwnerWindow);
        if (r == null) return;
        if (IsSearchMode && _searchItems != null)
        {
            // 삭제된 항목만 결과에서 뺀다. 존재 확인은 백그라운드에서(수천 개·네트워크 경로에서도 UI가 멈추지 않게).
            ObservableCollection<FileItem> results = _searchItems;
            HashSet<string> gone = await Task.Run(() => new HashSet<string>(
                paths.Where(p => !PathUtil.FileExists(p) && !PathUtil.DirExists(p)), StringComparer.OrdinalIgnoreCase)).ConfigureAwait(true);
            if (gone.Count > 0 && ReferenceEquals(results, _searchItems))
            {
                for (int i = results.Count - 1; i >= 0; i--)
                    if (gone.Contains(results[i].FullPath)) results.RemoveAt(i);
            }
            UpdateFooter();
        }
        else
        {
            await ReloadFolderAsync(true);
        }
    }

    public async void RenameSelection()
    {
        List<FileItem> sel = GetSelectedItems();
        if (sel.Count != 1) return;
        FileItem item = sel[0];
        string? newName = InputDialog.Ask(OwnerWindow, "이름 바꾸기", item.FullPath, item.Name, n => n == item.Name ? null : PathUtil.ValidateName(n), selectStemOnly: !item.IsDirectory);
        if (newName == null || newName == item.Name) return;
        try
        {
            string target = await Task.Run(() => FileSystemService.Rename(item.FullPath, newName));
            if (IsSearchMode)
            {
                if (_searchItems != null)
                {
                    int i = _searchItems.IndexOf(item);
                    FileItem? updated = FileSystemService.GetItem(target);
                    if (i >= 0 && updated != null) _searchItems[i] = updated;
                }
            }
            else
            {
                await ReloadFolderAsync(true);
                SelectByName(Path.GetFileName(target), true);
            }
        }
        catch (Exception ex)
        {
            MessageDialog.Info(OwnerWindow, "이름 바꾸기", "이름을 바꿀 수 없습니다.", PathUtil.DescribeError(ex));
        }
    }

    public async void CreateNewFolder()
    {
        if (IsSearchMode || CurrentFolder == null) return;
        string folder = CurrentFolder;
        string initial = Path.GetFileName(PathUtil.MakeUniquePath(folder, "새 폴더", true));
        string? name = InputDialog.Ask(OwnerWindow, "새 폴더", folder, initial, n => PathUtil.ValidateName(n) ?? (PathUtil.DirExists(Path.Combine(folder, n)) || PathUtil.FileExists(Path.Combine(folder, n)) ? "같은 이름의 항목이 이미 있습니다." : null));
        if (name == null) return;
        try
        {
            string created = await Task.Run(() => FileSystemService.CreateFolder(folder, name));
            await ReloadFolderAsync(true);
            SelectByName(Path.GetFileName(created), true);
        }
        catch (Exception ex)
        {
            MessageDialog.Info(OwnerWindow, "새 폴더", "폴더를 만들 수 없습니다.", PathUtil.DescribeError(ex));
        }
    }

    public void ShowPropertiesOfSelection()
    {
        List<string> paths = GetSelectedPaths();
        string? target = paths.Count > 0 ? paths[0] : CurrentFolder;
        if (target == null) return;
        if (!FileSystemService.ShowProperties(target))
            MessageDialog.Info(OwnerWindow, "속성", "속성 창을 열 수 없습니다.", target);
    }

    public void CopyPathsToClipboard()
    {
        List<string> paths = GetSelectedPaths();
        if (paths.Count == 0 && CurrentFolder != null && !IsSearchMode) paths.Add(CurrentFolder);
        if (paths.Count > 0) ClipboardHelper.TrySetText(string.Join("\r\n", paths));
    }

    /// <summary>현재 폴더(또는 선택한 폴더)에서 터미널을 연다: Windows Terminal → PowerShell → cmd 순.</summary>
    public void OpenTerminalHere()
    {
        List<FileItem> sel = GetSelectedItems();
        string? folder = sel.Count == 1 && sel[0].IsDirectory ? sel[0].FullPath : (IsSearchMode ? (sel.Count > 0 ? Path.GetDirectoryName(sel[0].FullPath) : null) : CurrentFolder);
        if (folder == null || !PathUtil.DirExists(folder)) return;
        if (!FileSystemService.OpenTerminal(folder))
            MessageDialog.Info(OwnerWindow, "터미널", "터미널을 열 수 없습니다.", folder);
    }

    public void AddSelectionToFavorites()
    {
        List<FileItem> dirs = GetSelectedItems().Where(i => i.IsDirectory).ToList();
        if (dirs.Count > 0)
        {
            foreach (FileItem d in dirs) S.Favorites.Add(d.FullPath);
        }
        else if (CurrentFolder != null && !IsSearchMode)
        {
            S.Favorites.Add(CurrentFolder);
        }
    }

    public void SelectAll() => List.SelectAll();

    // ---------------- 키보드 ----------------

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys mods = Keyboard.Modifiers;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;
        bool handled = true;
        switch (key)
        {
            case Key.Enter when alt:
                ShowPropertiesOfSelection();
                break;
            case Key.Enter:
                OpenSelected();
                break;
            case Key.Back:
                GoUp();
                break;
            case Key.Left when alt:
                GoBack();
                break;
            case Key.Right when alt:
                GoForward();
                break;
            case Key.Up when alt:
                GoUp();
                break;
            case Key.F2:
                RenameSelection();
                break;
            case Key.Delete:
                DeleteSelection(shift);
                break;
            case Key.C when ctrl && !shift:
                CopySelection(false);
                break;
            case Key.C when ctrl && shift:
                CopyPathsToClipboard();
                StatusText.Text = "경로를 복사했습니다.";
                break;
            case Key.T when ctrl && shift:
                OpenTerminalHere();
                break;
            case Key.X when ctrl:
                CopySelection(true);
                break;
            case Key.V when ctrl:
                Paste();
                break;
            case Key.A when ctrl:
                SelectAll();
                break;
            case Key.N when ctrl && shift:
                CreateNewFolder();
                break;
            case Key.F5:
                Refresh();
                break;
            case Key.L when ctrl:
            case Key.F4:
                BeginEditPath();
                break;
            case Key.Apps:
            case Key.F10 when shift:
                ShowContextMenuForSelection(true);
                break;
            default:
                handled = false;
                break;
        }
        if (handled) e.Handled = true;
    }

    // ---------------- 마우스 / 드래그 ----------------

    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(List);
        _pendingSingleSelect = null;
        FileItem? item = ItemFromEvent(e);
        _dragCandidate = item != null && !item.IsPlaceholder;
        if (item == null)
        {
            // 빈 공간 클릭 → 선택 해제
            if (e.OriginalSource is DependencyObject d && VisualTreeUtil.FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(d) == null &&
                VisualTreeUtil.FindAncestor<GridViewColumnHeader>(d) == null && Keyboard.Modifiers == ModifierKeys.None)
            {
                List.SelectedItems.Clear();
                List.Focus();
            }
            return;
        }
        // 이미 선택된 항목을 누르면 다중 선택을 유지한 채 드래그할 수 있게 한다.
        if (List.SelectedItems.Contains(item) && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1)
        {
            _pendingSingleSelect = item;
            if (List.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem lvi) lvi.Focus();
            e.Handled = true;
        }
    }

    private void OnListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingSingleSelect != null)
        {
            FileItem item = _pendingSingleSelect;
            _pendingSingleSelect = null;
            List.SelectedItems.Clear();
            List.SelectedItem = item;
        }
        _dragCandidate = false;
    }

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragCandidate || e.LeftButton != MouseButtonState.Pressed || _isDraggingOut) return;
        Point p = e.GetPosition(List);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        List<string> paths = GetSelectedPaths();
        if (paths.Count == 0) return;
        _dragCandidate = false;
        _pendingSingleSelect = null;
        _isDraggingOut = true;
        AppDebug.Log($"drag start panel{Index + 1}: {string.Join(" | ", paths)}");
        try
        {
            var data = new DataObject();
            var list = new System.Collections.Specialized.StringCollection();
            list.AddRange(paths.ToArray());
            data.SetFileDropList(list);
            int qcd = 0;
            QueryContinueDragEventHandler? onQuery = null;
            if (AppOptions.Current.IsTestProfile)
            {
                // 테스트 프로필에서만: OLE 드래그 루프가 왜 끝나는지 기록(처음 3번과 마지막)
                onQuery = (_, qe) =>
                {
                    qcd++;
                    if (qcd <= 3 || qe.Action != DragAction.Continue)
                        AppDebug.Log($"drag query#{qcd} keys={qe.KeyStates} esc={qe.EscapePressed} action={qe.Action}");
                };
                List.QueryContinueDrag += onQuery;
            }
            try
            {
                DragDropEffects done = DragDrop.DoDragDrop(List, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
                AppDebug.Log($"drag end panel{Index + 1}: {done} (queries={qcd})");
            }
            finally
            {
                if (onQuery != null) List.QueryContinueDrag -= onQuery;
            }
        }
        catch (Exception ex)
        {
            AppDebug.Log($"drag failed panel{Index + 1}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _isDraggingOut = false;
            ClearDropHighlight();
        }
        // 탐색기로 이동된 경우 목록 갱신
        if (!IsSearchMode) ScheduleRefresh();
    }

    private (string? target, FileItem? onItem) DropTarget(DragEventArgs e)
    {
        FileItem? item = ItemFromEvent(e);
        if (item != null && item.IsDirectory && !item.IsPlaceholder) return (item.FullPath, item);
        return (IsSearchMode ? null : CurrentFolder, null);
    }

    private static DragDropEffects ChooseEffect(DragEventArgs e, string[] sources, string target)
    {
        DragDropKeyStates k = e.KeyStates;
        DragDropEffects want;
        if ((k & DragDropKeyStates.ControlKey) != 0) want = DragDropEffects.Copy;
        else if ((k & DragDropKeyStates.ShiftKey) != 0) want = DragDropEffects.Move;
        else want = sources.Length > 0 && PathUtil.IsSameVolume(sources[0], target) ? DragDropEffects.Move : DragDropEffects.Copy;
        if ((e.AllowedEffects & want) != 0) return want;
        if ((e.AllowedEffects & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
        if ((e.AllowedEffects & DragDropEffects.Move) != 0) return DragDropEffects.Move;
        return DragDropEffects.None;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var (target, onItem) = DropTarget(e);
        SetDropHighlight(onItem);
        if (target == null) return;
        string[] sources = ClipboardHelper.GetFileDrop(e.Data);
        if (sources.Length == 0) return;
        // 자기 자신 또는 하위로 드롭 금지, 같은 폴더로 이동 금지
        foreach (string s in sources)
        {
            if (PathUtil.PathEquals(s, target) || PathUtil.IsSameOrDescendant(target, s)) return;
        }
        DragDropEffects effect = ChooseEffect(e, sources, target);
        if (effect == DragDropEffects.Move && sources.All(s => PathUtil.PathEquals(Path.GetDirectoryName(s), target))) effect = DragDropEffects.None;
        e.Effects = effect;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => ClearDropHighlight();

    private void SetDropHighlight(FileItem? item)
    {
        if (ReferenceEquals(_dropHighlight, item)) return;
        if (_dropHighlight != null) _dropHighlight.IsDropTarget = false;
        _dropHighlight = item;
        if (item != null) item.IsDropTarget = true;
    }

    private void ClearDropHighlight() => SetDropHighlight(null);

    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearDropHighlight();
        AppDebug.Log($"drop on panel{Index + 1} keys={e.KeyStates} allowed={e.AllowedEffects}");
        string[] sources = ClipboardHelper.GetFileDrop(e.Data);
        if (sources.Length == 0) return;
        var (target, _) = DropTarget(e);
        if (target == null) return;
        foreach (string s in sources)
        {
            if (PathUtil.PathEquals(s, target) || PathUtil.IsSameOrDescendant(target, s)) return;
        }
        DragDropEffects effect = ChooseEffect(e, sources, target);
        if (effect == DragDropEffects.None) return;
        e.Effects = effect;
        ActivatedByUser?.Invoke(this, EventArgs.Empty);
        OperationKind kind = effect == DragDropEffects.Move ? OperationKind.Move : OperationKind.Copy;
        OperationResult? r = await S.Runner.RunAsync(new OperationRequest(kind, sources, target), OwnerWindow);
        if (PathUtil.PathEquals(target, CurrentFolder)) await ReloadAndSelect(r);
    }

    // ---------------- 컨텍스트 메뉴 ----------------

    private void OnListRightDown(object sender, MouseButtonEventArgs e)
    {
        FileItem? item = ItemFromEvent(e);
        if (item == null || item.IsPlaceholder)
        {
            List.SelectedItems.Clear();
            return;
        }
        if (!List.SelectedItems.Contains(item))
        {
            List.SelectedItems.Clear();
            List.SelectedItem = item;
        }
        if (List.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem lvi) lvi.Focus();
    }

    private void OnListRightUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && (VisualTreeUtil.FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(d) != null || VisualTreeUtil.FindAncestor<GridViewColumnHeader>(d) != null)) return;
        e.Handled = true;
        ShowContextMenuForSelection(false);
    }

    private (int x, int y) MenuPoint(bool fromKeyboard)
    {
        if (fromKeyboard && List.SelectedItem != null && List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) is ListViewItem lvi)
        {
            Point p = lvi.PointToScreen(new Point(24, lvi.ActualHeight));
            return ((int)p.X, (int)p.Y);
        }
        NativeMethods.GetCursorPos(out NativeMethods.POINT pt);
        return (pt.X, pt.Y);
    }

    public void ShowContextMenuForSelection(bool fromKeyboard)
    {
        List<FileItem> sel = GetSelectedItems();
        var (x, y) = MenuPoint(fromKeyboard);
        IntPtr hwnd = new WindowInteropHelper(OwnerWindow).Handle;
        bool extended = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var custom = BuildCustomItems(sel);
        bool shown = false;
        try
        {
            if (sel.Count > 0)
            {
                shown = ShellContextMenu.ShowForItems(hwnd, sel.Select(i => i.FullPath).ToList(), x, y, extended, custom,
                    RenameSelection, _ => AfterShellCommand());
            }
            else if (!IsSearchMode && CurrentFolder != null)
            {
                shown = ShellContextMenu.ShowForFolderBackground(hwnd, CurrentFolder, x, y, extended, custom, _ => AfterShellCommand());
            }
        }
        catch (Exception)
        {
            shown = false;
        }
        if (!shown) ShowFallbackMenu(sel);
    }

    private void AfterShellCommand()
    {
        if (IsSearchMode) return;
        ScheduleRefresh();
    }

    private List<CustomMenuItem> BuildCustomItems(List<FileItem> sel)
    {
        var items = new List<CustomMenuItem>();
        if (IsSearchMode && sel.Count > 0)
        {
            string first = sel[0].FullPath;
            items.Add(new CustomMenuItem("파일 위치 열기", () => OpenLocationRequested?.Invoke(first)));
        }
        items.Add(new CustomMenuItem("경로 복사\tCtrl+Shift+C", CopyPathsToClipboard));
        items.Add(new CustomMenuItem("여기서 터미널 열기\tCtrl+Shift+T", OpenTerminalHere));
        bool canFav = sel.Any(i => i.IsDirectory) || (sel.Count == 0 && CurrentFolder != null && !IsSearchMode);
        if (canFav) items.Add(new CustomMenuItem("즐겨찾기에 추가", AddSelectionToFavorites));
        if (ExtraMenuItems != null)
        {
            IReadOnlyList<CustomMenuItem> extra = ExtraMenuItems(this);
            if (extra.Count > 0)
            {
                items.Add(CustomMenuItem.Separator());
                items.AddRange(extra);
            }
        }
        return items;
    }

    /// <summary>셸 메뉴를 쓸 수 없을 때(서로 다른 폴더의 검색 결과 등) 앱 자체 메뉴.</summary>
    private void ShowFallbackMenu(List<FileItem> sel)
    {
        var menu = new ContextMenu();
        MenuItem Add(string header, Action action, bool enabled = true, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled, InputGestureText = gesture ?? string.Empty };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
            return mi;
        }
        bool any = sel.Count > 0;
        bool single = sel.Count == 1;
        FileItem? folderTarget = single && sel[0].IsDirectory ? sel[0] : null;
        if (IsSearchMode && any)
        {
            string first = sel[0].FullPath;
            Add("파일 위치 열기", () => OpenLocationRequested?.Invoke(first));
            menu.Items.Add(new Separator());
        }
        Add("열기", OpenSelected, any, "Enter");
        Add("연결 프로그램으로 열기", () =>
        {
            try { FileSystemService.OpenWithDialog(sel[0].FullPath); }
            catch (Exception ex) { MessageDialog.Info(OwnerWindow, "연결 프로그램", PathUtil.DescribeError(ex)); }
        }, single && !sel[0].IsDirectory);
        menu.Items.Add(new Separator());
        Add("잘라내기", () => CopySelection(true), any, "Ctrl+X");
        Add("복사", () => CopySelection(false), any, "Ctrl+C");
        Add("붙여넣기", () => Paste(folderTarget), TargetFolderForPaste(folderTarget) != null && ClipboardHelper.HasFiles(), "Ctrl+V");
        menu.Items.Add(new Separator());
        Add("이름 바꾸기", RenameSelection, single, "F2");
        Add("삭제", () => DeleteSelection(false), any, "Delete");
        menu.Items.Add(new Separator());
        Add("새 폴더", CreateNewFolder, !IsSearchMode && CurrentFolder != null, "Ctrl+Shift+N");
        Add("경로 복사", CopyPathsToClipboard, any || (!IsSearchMode && CurrentFolder != null), "Ctrl+Shift+C");
        Add("여기서 터미널 열기", OpenTerminalHere, CurrentFolder != null || any, "Ctrl+Shift+T");
        Add("즐겨찾기에 추가", AddSelectionToFavorites, sel.Any(i => i.IsDirectory) || (!any && !IsSearchMode && CurrentFolder != null));
        if (ExtraMenuItems != null)
        {
            IReadOnlyList<CustomMenuItem> extra = ExtraMenuItems(this);
            if (extra.Count > 0)
            {
                menu.Items.Add(new Separator());
                foreach (CustomMenuItem c in extra)
                {
                    if (c.IsSeparator) menu.Items.Add(new Separator());
                    else Add(c.Text, c.Action, c.Enabled);
                }
            }
        }
        menu.Items.Add(new Separator());
        Add("속성", ShowPropertiesOfSelection, any || CurrentFolder != null, "Alt+Enter");
        menu.PlacementTarget = List;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}
