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
        List<DriveEntry> drives = await Task.Run(FileSystemService.GetDrives);
        var expanded = _roots.Where(r => r.IsExpanded).Select(r => r.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _roots.Clear();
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
        if (node.IsLoaded || node.IsLoading) return;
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
            AppStatus.Show($"폴더를 열 수 없습니다: {node.FullPath} ({PathUtil.DescribeError(ex)})");
        }
        finally
        {
            node.IsLoading = false;
        }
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
