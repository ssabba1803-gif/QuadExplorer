using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using QuadExplorer.Dialogs;
using QuadExplorer.Services;

namespace QuadExplorer.Views;

/// <summary>
/// 파일 작업 UI 연결: 백그라운드 실행 + 진행률 창(짧은 작업은 표시 안 함) + 충돌 질문 + 오류 목록.
/// </summary>
public sealed class OperationRunner
{
    private readonly OperationService _service;

    public OperationRunner(OperationService service)
    {
        _service = service;
    }

    /// <summary>작업 완료(오류 포함) 후 발생. 패널 새로고침용.</summary>
    public event Action<OperationRequest, OperationResult>? Completed;

    public async Task<OperationResult?> RunAsync(OperationRequest request, Window owner)
    {
        if (request.Sources.Count == 0) return null;
        var cts = new CancellationTokenSource();
        ProgressWindow? progressWindow = null;
        OperationProgress? last = null;
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            progressWindow = new ProgressWindow(request.Title, cts) { Owner = owner.IsVisible ? owner : null };
            if (progressWindow.Owner == null) progressWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (last != null) progressWindow.Update(last);
            progressWindow.Show();
        };
        timer.Start();

        var progress = new Progress<OperationProgress>(p =>
        {
            last = p;
            progressWindow?.Update(p);
        });

        Task<ConflictDecision> Resolve(ConflictInfo info)
        {
            return owner.Dispatcher.InvokeAsync(() =>
            {
                Window dialogOwner = progressWindow != null && progressWindow.IsVisible ? progressWindow : owner;
                return ConflictDialog.Ask(dialogOwner, info);
            }).Task;
        }

        OperationResult result;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            result = await _service.RunAsync(request, Resolve, progress, cts.Token);
        }
        catch (Exception ex)
        {
            result = new OperationResult();
            result.Errors.Add(new OperationError(request.Destination ?? string.Empty, PathUtil.DescribeError(ex)));
        }
        finally
        {
            timer.Stop();
            progressWindow?.Finish();
            cts.Dispose();
        }
        stopwatch.Stop();
        result.Elapsed = stopwatch.Elapsed;

        if (result.Errors.Count > 0)
        {
            var w = new ErrorListWindow(request.Title, result.Errors) { Owner = owner.IsVisible ? owner : null };
            if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.Show();
        }
        try
        {
            Completed?.Invoke(request, result);
        }
        catch (Exception)
        {
        }
        return result;
    }

    /// <summary>삭제 확인 후 실행. permanent=true면 영구 삭제.</summary>
    public async Task<OperationResult?> DeleteAsync(IReadOnlyList<string> paths, bool permanent, Window owner)
    {
        if (paths.Count == 0) return null;
        bool network = false;
        foreach (string p in paths)
        {
            if (p.StartsWith(@"\\", StringComparison.Ordinal)) network = true;
            else
            {
                try
                {
                    string? root = System.IO.Path.GetPathRoot(p);
                    if (root != null && new System.IO.DriveInfo(root).DriveType is System.IO.DriveType.Network or System.IO.DriveType.Removable) network = true;
                }
                catch (Exception)
                {
                }
            }
        }
        string what = paths.Count == 1 ? $"'{System.IO.Path.GetFileName(paths[0])}'" : $"선택한 {paths.Count:N0}개 항목";
        bool ok;
        if (permanent)
        {
            ok = MessageDialog.Confirm(owner, "영구 삭제", $"{what}을(를) 영구 삭제하시겠습니까?", "영구 삭제",
                "휴지통을 거치지 않으며 되돌릴 수 없습니다.", defaultCancel: true);
        }
        else
        {
            ok = MessageDialog.Confirm(owner, "삭제", $"{what}을(를) 휴지통으로 이동하시겠습니까?", "삭제",
                network ? "이 위치(네트워크/이동식 드라이브)는 휴지통을 지원하지 않을 수 있어 영구 삭제될 수 있습니다." : null);
        }
        if (!ok) return null;
        return await RunAsync(new OperationRequest(permanent ? OperationKind.DeletePermanent : OperationKind.Recycle, paths), owner);
    }
}
