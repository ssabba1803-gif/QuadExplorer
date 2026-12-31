using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using QuadExplorer.Services;
using QuadExplorer.ViewModels;

namespace QuadExplorer.Views;

/// <summary>왼쪽 공통 폴더 트리. 모든 드라이브를 표시하고 하위 폴더는 펼칠 때 불러온다.</summary>
public partial class FolderTreeView : UserControl
{
    private readonly ObservableCollection<TreeNode> _roots = new();
    private const string DesktopGlyph = "\uE7F4";
    private const string DownloadsGlyph = "\uE896";

    public FolderTreeView()
    {
        InitializeComponent();
        Tree.ItemsSource = _roots;
        TreeNode.ExpandRequested += OnExpandRequested;
    }

    /// <summary>폴더를 클릭(또는 Enter)하면 활성 패널에서 연다.</summary>
    public event Action<string>? FolderInvoked;

    /// <summary>트리 접기 버튼.</summary>
    public event Action? CollapseRequested;

    public async void LoadDrives()
    {
        // 빠른 접근(바탕 화면·다운로드)과 드라이브 목록은 레지스트리·디스크를 읽으므로 백그라운드에서 구한다.
        (IReadOnlyList<QuickFolder> quick, List<DriveEntry> drives) = await Task.Run(() =>
        {
            IReadOnlyList<QuickFolder> q = ShellFolders.GetQuickFolders();
            List<DriveEntry> d = FileSystemService.GetDrives();
            return (q, d);
        });
        var expanded = _roots.Where(r => r.IsExpanded).Select(r => r.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _roots.Clear();
        foreach (QuickFolder q in quick)
        {
            var node = new TreeNode(q.Label, q.Path, 0, false, q.Label == ShellFolders.DesktopLabel ? DesktopGlyph : DownloadsGlyph);
            _roots.Add(node);
            if (expanded.Contains(q.Path)) node.IsExpanded = true;
        }
        foreach (DriveEntry d in drives)
        {
            var node = new TreeNode(d.Label, d.Root, 0, true);
            _roots.Add(node);
            if (expanded.Contains(d.Root) && d.IsReady) node.IsExpanded = true;
        }
    }

    private async void OnExpandRequested(TreeNode node)
    {
        if (!_roots.Contains(node) && !IsDescendantOfRoots(node)) return;
        try
        {
            await EnsureLoadedAsync(node, quiet: false);
        }
        catch (Exception)
        {
            // EnsureLoadedAsync가 상태를 정리하고 안내한다.
        }
    }

    private Task EnsureLoadedAsync(TreeNode node, bool quiet)
    {
        if (node.IsLoaded) return Task.CompletedTask;
        if (node.LoadTask != null) return node.LoadTask;
        node.LoadTask = LoadChildrenAsync(node, quiet);
        return node.LoadTask;
    }

    private async Task LoadChildrenAsync(TreeNode node, bool quiet)
    {
        node.IsLoading = true;
        try
        {
            FileSystemService fs = AppServices.Current.FileSystem;
            List<string> subdirs = await Task.Run(() => fs.GetSubdirectories(node.FullPath, CancellationToken.None));
            node.Children.Clear();
            foreach (string s in subdirs)
            {
                node.Children.Add(new TreeNode(PathUtil.GetDisplayName(s), s, node.Depth + 1, false));
            }
            node.IsLoaded = true;
        }
        catch (Exception ex)
        {
            // 드라이브 준비 안 됨·권한 없음: 접고 다시 펼치면 재시도
            node.ResetToUnloaded();
            node.IsExpanded = false;
            if (!quiet) AppStatus.Show($"폴더를 열 수 없습니다: {node.FullPath} ({PathUtil.DescribeError(ex)})");
        }
        finally
        {
            node.IsLoading = false;
            node.LoadTask = null;
        }
    }

    private int _revealVersion;

    /// <summary>
    /// 활성 패널의 경로를 트리에서 펼쳐 선택한다(트리가 활성 패널을 따라감). 실패해도 조용히 멈춘다.
    /// 새 요청이 오면 이전 요청은 중단한다.
    /// </summary>
    public async void RevealPath(string? path)
    {
        int version = ++_revealVersion;
        if (string.IsNullOrEmpty(path) || !IsVisible) return;
        try
        {
            string target = PathUtil.Normalize(path);
            TreeNode? node = _roots.FirstOrDefault(r => PathUtil.IsSameOrDescendant(target, r.FullPath));
            if (node == null) return;
            while (!PathUtil.PathEquals(node.FullPath, target))
            {
                await EnsureLoadedAsync(node, quiet: true);
                if (version != _revealVersion || !node.IsLoaded) return;
                node.IsExpanded = true;
                TreeNode? next = node.Children.FirstOrDefault(c => !c.IsDummy && PathUtil.IsSameOrDescendant(target, c.FullPath));
                if (next == null) break; // 숨김 폴더 등 트리에 없는 경로: 가장 가까운 상위까지만
                node = next;
            }
            if (version != _revealVersion) return;
            node.IsSelected = true;
            await Dispatcher.InvokeAsync(() => BringNodeIntoView(node), System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception)
        {
        }
    }

    private void BringNodeIntoView(TreeNode node)
    {
        // 가상화된 트리에서 컨테이너가 이미 만들어진 경우에만 스크롤한다(깊은 경로 강제 실현은 비용이 크다).
        ItemsControl parent = Tree;
        foreach (TreeNode step in PathFromRoot(node))
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(step) is not TreeViewItem tvi) return;
            if (ReferenceEquals(step, node))
            {
                tvi.BringIntoView();
                return;
            }
            parent = tvi;
        }
    }

    private IEnumerable<TreeNode> PathFromRoot(TreeNode node)
    {
        var chain = new List<TreeNode>();
        TreeNode? root = _roots.FirstOrDefault(r => PathUtil.IsSameOrDescendant(node.FullPath, r.FullPath));
        TreeNode? cur = root;
        while (cur != null)
        {
            chain.Add(cur);
            if (ReferenceEquals(cur, node)) break;
            cur = cur.Children.FirstOrDefault(c => !c.IsDummy && PathUtil.IsSameOrDescendant(node.FullPath, c.FullPath));
        }
        return chain;
    }

    private bool IsDescendantOfRoots(TreeNode node)
    {
        return _roots.Any(r => PathUtil.IsSameOrDescendant(node.FullPath, r.FullPath));
    }

    private void OnTreeClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject d) return;
        if (VisualTreeUtil.FindAncestor<ToggleButton>(d) != null) return; // 펼치기 버튼
        TreeViewItem? tvi = VisualTreeUtil.FindAncestor<TreeViewItem>(d);
        if (tvi?.DataContext is TreeNode node && !node.IsDummy && node.FullPath.Length > 0)
        {
            tvi.IsSelected = true;
            FolderInvoked?.Invoke(node.FullPath);
            e.Handled = true;
        }
    }

    private void OnTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Tree.SelectedItem is TreeNode node && node.FullPath.Length > 0)
        {
            FolderInvoked?.Invoke(node.FullPath);
            e.Handled = true;
        }
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => LoadDrives();

    private void OnCollapse(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke();
}
