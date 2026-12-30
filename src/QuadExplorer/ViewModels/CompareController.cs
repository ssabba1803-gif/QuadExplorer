using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using QuadExplorer.Dialogs;
using QuadExplorer.Interop;
using QuadExplorer.Models;
using QuadExplorer.Services;
using QuadExplorer.Views;

namespace QuadExplorer.ViewModels;

/// <summary>
/// 패널 1(왼쪽)과 패널 2(오른쪽)의 폴더 비교. 사용자가 비교를 켰을 때만 동작하며,
/// 끄면 표시를 모두 지우고 진행 중인 비교를 즉시 중단한다. 켜짐 상태는 저장하지 않는다.
/// </summary>
public sealed class CompareController
{
    private readonly ExplorerPanel _left;
    private readonly ExplorerPanel _right;
    private readonly Func<Window> _owner;
    private readonly DispatcherTimer _rerun;
    private CancellationTokenSource? _cts;
    private List<CompareRow> _rows = new();
    private List<CompareRow> _shown = new();
    private bool _syncingNav;
    private bool _syncingScroll;
    private bool _syncingSelection;

    public CompareController(ExplorerPanel left, ExplorerPanel right, Func<Window> owner)
    {
        _left = left;
        _right = right;
        _owner = owner;
        _rerun = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _rerun.Tick += (_, _) =>
        {
            _rerun.Stop();
            Run();
        };
        foreach (ExplorerPanel p in new[] { left, right })
        {
            p.ItemsReloaded += OnReloaded;
            p.Navigated += OnNavigated;
            p.VerticalScrolled += OnScrolled;
            p.UserSelectionChanged += OnSelection;
            p.CompareDiffRequested += (_, index) => OpenDiff(index);
            p.ExtraMenuItems = BuildMenuItems;
        }
    }

    public bool IsOn { get; private set; }
    public CompareMethod Method { get; set; } = CompareMethod.SizeAndDate;
    public bool DiffOnly { get; set; }

    public event Action<string>? StatusChanged;
    public event Action<bool>? IsOnChanged;

    private void SetStatus(string text) => StatusChanged?.Invoke(text);

    /// <summary>사용자가 비교를 켬. 시작하지 못하면 false.</summary>
    public bool Start()
    {
        if (_left.IsSearchMode)
        {
            MessageDialog.Info(_owner(), "폴더 비교", "패널 1이 검색 결과를 표시하고 있어 비교할 수 없습니다.", "검색을 닫은 뒤(Esc) 다시 시도하세요.");
            return false;
        }
        if (_left.CurrentFolder == null || _right.CurrentFolder == null) return false;
        IsOn = true;
        IsOnChanged?.Invoke(true);
        Run();
        return true;
    }

    public void Stop()
    {
        _rerun.Stop();
        _cts?.Cancel();
        _cts = null;
        if (!IsOn) return;
        IsOn = false;
        _rows = new();
        _shown = new();
        _left.EndCompare();
        _right.EndCompare();
        SetStatus(string.Empty);
        IsOnChanged?.Invoke(false);
    }

    public void Rerun()
    {
        if (IsOn) Run();
    }

    private void ScheduleRerun()
    {
        if (!IsOn) return;
        _rerun.Stop();
        _rerun.Start();
    }

    private void OnReloaded(ExplorerPanel p) => ScheduleRerun();

    private void Run()
    {
        if (!IsOn) return;
        if (_left.IsSearchMode || _left.CurrentFolder == null || _right.CurrentFolder == null || _right.IsSearchMode)
        {
            Stop();
            return;
        }
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;

        foreach (FileItem i in _left.FolderItems) i.CompareStatus = CompareStatus.None;
        foreach (FileItem i in _right.FolderItems) i.CompareStatus = CompareStatus.None;
        _rows = CompareService.Align(_left.FolderItems, _right.FolderItems);
        CompareMethod method = Method;
        foreach (CompareRow r in _rows)
        {
            CompareService.Classify(r, method);
            Apply(r);
        }
        ShowRows();

        var pending = _rows.Where(r => r.NeedsFolderCompare || r.NeedsContentCompare).ToList();
        if (pending.Count == 0)
        {
            Finish();
            return;
        }
        SetStatus($"비교 중… 0 / {pending.Count:N0}");
        _ = Task.Run(() =>
        {
            int done = 0;
            foreach (CompareRow row in pending)
            {
                if (cts.IsCancellationRequested) return;
                CompareStatus ls, rs;
                try
                {
                    if (row.NeedsFolderCompare)
                    {
                        CompareStatus st = CompareService.CompareFolderTrees(row.Left!.FullPath, row.Right!.FullPath, method, cts.Token);
                        ls = rs = st;
                    }
                    else
                    {
                        bool equal = CompareService.CompareContent(row.Left!.FullPath, row.Right!.FullPath, cts.Token).Equal;
                        (ls, rs) = CompareService.FromContent(equal, row.Left.Modified, row.Right.Modified, CompareService.DefaultLimits.TimeTolerance);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    ls = rs = CompareStatus.Unknown;
                }
                done++;
                int n = done;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (cts.IsCancellationRequested || !IsOn) return;
                    row.LeftStatus = ls;
                    row.RightStatus = rs;
                    row.NeedsContentCompare = false;
                    Apply(row);
                    if (n < pending.Count) SetStatus($"비교 중… {n:N0} / {pending.Count:N0}");
                    else Finish();
                });
            }
        }, cts.Token);
    }

    private static void Apply(CompareRow r)
    {
        if (r.Left != null) r.Left.CompareStatus = r.LeftStatus;
        if (r.Right != null) r.Right.CompareStatus = r.RightStatus;
    }

    private void ShowRows()
    {
        _shown = DiffOnly ? _rows.Where(r => r.IsDifferent).ToList() : _rows.ToList();
        var leftList = new List<FileItem>(_shown.Count);
        var rightList = new List<FileItem>(_shown.Count);
        foreach (CompareRow r in _shown)
        {
            leftList.Add(r.Left ?? FileItem.CreatePlaceholder(r.Name));
            rightList.Add(r.Right ?? FileItem.CreatePlaceholder(r.Name));
        }
        _left.ShowCompareList(leftList);
        _right.ShowCompareList(rightList);
    }

    private void Finish()
    {
        int leftOnly = _rows.Count(r => r.LeftStatus == CompareStatus.LeftOnly);
        int rightOnly = _rows.Count(r => r.RightStatus == CompareStatus.RightOnly);
        int diff = _rows.Count(r => r.IsPair && r.LeftStatus is CompareStatus.Different or CompareStatus.DifferentNewer or CompareStatus.DifferentOlder);
        int same = _rows.Count(r => r.IsPair && r.LeftStatus == CompareStatus.Same);
        int unknown = _rows.Count(r => r.LeftStatus == CompareStatus.Unknown);
        string text = $"왼쪽만 {leftOnly:N0} · 오른쪽만 {rightOnly:N0} · 다름 {diff:N0} · 같음 {same:N0}";
        if (unknown > 0) text += $" · 확인 불가 {unknown:N0}";
        SetStatus(text);
        if (DiffOnly) ShowRows();
    }

    // ---------------- 동기화 ----------------

    private ExplorerPanel Other(ExplorerPanel p) => ReferenceEquals(p, _left) ? _right : _left;

    private async void OnNavigated(ExplorerPanel panel, string? from, string to)
    {
        if (!IsOn || _syncingNav || from == null) return;
        ExplorerPanel other = Other(panel);
        string? otherFolder = other.CurrentFolder;
        if (otherFolder == null || other.IsSearchMode) return;
        string? target = null;
        if (PathUtil.PathEquals(PathUtil.GetParent(to), from))
        {
            string candidate = Path.Combine(otherFolder, Path.GetFileName(to));
            if (PathUtil.DirExists(candidate)) target = candidate;
        }
        else if (PathUtil.PathEquals(PathUtil.GetParent(from), to))
        {
            string? otherParent = PathUtil.GetParent(otherFolder);
            if (otherParent != null && string.Equals(Path.GetFileName(otherFolder), Path.GetFileName(from), StringComparison.OrdinalIgnoreCase))
                target = otherParent;
        }
        if (target == null) return;
        _syncingNav = true;
        try
        {
            await other.NavigateAsync(target);
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private void OnScrolled(ExplorerPanel panel, double offset)
    {
        if (!IsOn || _syncingScroll) return;
        _syncingScroll = true;
        try
        {
            Other(panel).SetVerticalOffset(offset);
        }
        finally
        {
            _syncingScroll = false;
        }
    }

    private void OnSelection(ExplorerPanel panel)
    {
        if (!IsOn || _syncingSelection) return;
        _syncingSelection = true;
        try
        {
            Other(panel).SelectIndexes(panel.GetSelectedIndexes());
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    // ---------------- 동작 ----------------

    /// <summary>선택한 다른 항목을 반대쪽 폴더로 복사.</summary>
    public async void CopySelected(bool leftToRight)
    {
        if (!IsOn) return;
        ExplorerPanel src = leftToRight ? _left : _right;
        ExplorerPanel dst = Other(src);
        if (dst.CurrentFolder == null) return;
        var paths = new List<string>();
        foreach (int i in src.GetSelectedIndexes())
        {
            if (i < 0 || i >= _shown.Count) continue;
            CompareRow r = _shown[i];
            FileItem? item = leftToRight ? r.Left : r.Right;
            if (item == null) continue;
            if (r.IsPair && r.LeftStatus == CompareStatus.Same) continue;
            paths.Add(item.FullPath);
        }
        if (paths.Count == 0)
        {
            MessageDialog.Info(_owner(), "비교 복사", "복사할 차이 항목을 선택하세요.", "같음으로 표시된 항목과 빈 행은 제외됩니다.");
            return;
        }
        string dir = leftToRight ? "오른쪽(패널 2)" : "왼쪽(패널 1)";
        if (!MessageDialog.Confirm(_owner(), "비교 복사", $"{paths.Count:N0}개 항목을 {dir} 폴더로 복사하시겠습니까?", "복사", dst.CurrentFolder)) return;
        await AppServices.Current.Runner.RunAsync(new OperationRequest(OperationKind.Copy, paths, dst.CurrentFolder), _owner());
        await dst.ReloadFolderAsync(true);
        Rerun();
    }

    public void OpenDiff(int index)
    {
        if (index < 0 || index >= _shown.Count) return;
        CompareRow r = _shown[index];
        if (!r.IsPair || r.IsDirectory)
        {
            MessageDialog.Info(_owner(), "파일 비교", "양쪽에 모두 있는 파일만 내용을 비교할 수 있습니다.");
            return;
        }
        DiffWindow.Open(_owner(), r.Left!.FullPath, r.Right!.FullPath);
    }

    private IReadOnlyList<CustomMenuItem> BuildMenuItems(ExplorerPanel panel)
    {
        if (!IsOn) return Array.Empty<CustomMenuItem>();
        var items = new List<CustomMenuItem>();
        List<int> idx = panel.GetSelectedIndexes();
        bool pairFile = idx.Count == 1 && idx[0] < _shown.Count && _shown[idx[0]].IsPair && !_shown[idx[0]].IsDirectory;
        if (pairFile)
        {
            int i = idx[0];
            items.Add(new CustomMenuItem("파일 내용 비교(차이 보기)", () => OpenDiff(i)));
        }
        items.Add(new CustomMenuItem("→ 오른쪽으로 복사", () => CopySelected(true), ReferenceEquals(panel, _left) && idx.Count > 0));
        items.Add(new CustomMenuItem("← 왼쪽으로 복사", () => CopySelected(false), ReferenceEquals(panel, _right) && idx.Count > 0));
        items.Add(new CustomMenuItem("다시 비교", Rerun));
        return items;
    }
}
