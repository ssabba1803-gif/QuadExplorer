using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Services.Interop;

namespace QuadExplorer.Services;

public enum OperationKind
{
    Copy,
    Move,
    Recycle,
    DeletePermanent,
}

public enum ConflictAction
{
    Overwrite,
    Skip,
    KeepBoth,
    Cancel,
}

public sealed record ConflictInfo(string SourcePath, string DestinationPath, long? SourceSize, DateTime? SourceModified, long? DestinationSize, DateTime? DestinationModified);

public sealed record ConflictDecision(ConflictAction Action, bool ApplyToAll);

public sealed record OperationProgress(int ProcessedItems, int TotalItems, long ProcessedBytes, long TotalBytes, string CurrentItem);

public sealed record OperationError(string Path, string Message);

public sealed class OperationRequest
{
    public OperationRequest(OperationKind kind, IEnumerable<string> sources, string? destination = null)
    {
        Kind = kind;
        Sources = sources.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Destination = destination;
    }

    public OperationKind Kind { get; }
    public IReadOnlyList<string> Sources { get; }
    public string? Destination { get; }

    public string Title => Kind switch
    {
        OperationKind.Copy => "복사",
        OperationKind.Move => "이동",
        OperationKind.Recycle => "휴지통으로 이동",
        _ => "영구 삭제",
    };
}

public sealed class OperationResult
{
    public List<OperationError> Errors { get; } = new();
    public bool Cancelled { get; internal set; }
    public int CompletedItems { get; internal set; }
    public int SkippedItems { get; internal set; }
    /// <summary>작업 실행에 걸린 시간(OperationRunner가 측정). 완료 토스트 요약에 쓴다.</summary>
    public TimeSpan Elapsed { get; internal set; }
    /// <summary>새로 만들어진 최상위 대상 경로(붙여넣은 항목 선택용).</summary>
    public List<string> CreatedPaths { get; } = new();
}

public interface IRecycleBin
{
    void Recycle(string path);
}

public sealed class WindowsRecycleBin : IRecycleBin
{
    public void Recycle(string path) => ShellNative.MoveToRecycleBin(path);
}

/// <summary>
/// 복사·이동·삭제. 백그라운드에서 실행되며 진행률/취소/충돌 질문/파일별 오류 수집을 지원한다.
/// 한 파일의 오류가 전체 작업을 중단시키지 않는다.
/// </summary>
public sealed class OperationService
{
    private const string ReparseRootCopyMessage = "링크(재분석 지점) 폴더는 복사하거나 이동할 수 없습니다. 링크 안의 원본 파일을 보호하기 위해 작업하지 않았습니다.";
    private const string ReparseRootMergeMessage = "링크(재분석 지점) 폴더는 다른 폴더에 병합할 수 없습니다. 링크 안의 원본 파일을 보호하기 위해 작업하지 않았습니다.";
    private const string DestReparseMessage = "대상에 같은 이름의 링크(재분석 지점) 폴더가 있어 작업하지 않았습니다. 링크 안의 파일을 보호하기 위해 원본은 그대로 두었습니다.";
    private const string FileLinkCopyMessage = "링크(재분석 지점) 파일은 복사하지 않았습니다.";

    /// <summary>진행률 보고 최소 간격(ms). 테스트에서 0으로 낮춰 취소 시점을 결정적으로 만든다.</summary>
    internal static int ReportIntervalMs = 100;

    /// <summary>테스트용 훅: 임시 파일에 청크를 쓴 직후 기록된 누적 바이트 수와 함께 호출된다(쓰기 실패·취소 시점 재현용).</summary>
    internal static Action<long>? CopyWriteHookForTest;
    private const int BufferSize = 1024 * 1024;

    private readonly IRecycleBin _recycleBin;

    public OperationService(IRecycleBin? recycleBin = null)
    {
        _recycleBin = recycleBin ?? new WindowsRecycleBin();
    }

    public Task<OperationResult> RunAsync(OperationRequest request,
        Func<ConflictInfo, Task<ConflictDecision>> resolveConflict,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() => Run(request, resolveConflict, progress, ct));
    }

    private sealed class State
    {
        public OperationRequest Request = null!;
        public Func<ConflictInfo, Task<ConflictDecision>> Resolve = null!;
        public IProgress<OperationProgress>? Progress;
        public CancellationToken Ct;
        public OperationResult Result = new();
        public ConflictDecision? ApplyAll;
        public int TotalItems;
        public long TotalBytes;
        public int DoneItems;
        public long DoneBytes;
        public DateTime LastReport = DateTime.MinValue;

        public void Report(string current, bool force = false)
        {
            if (Progress == null) return;
            DateTime now = DateTime.UtcNow;
            if (!force && (now - LastReport).TotalMilliseconds < ReportIntervalMs) return;
            LastReport = now;
            Progress.Report(new OperationProgress(DoneItems, TotalItems, DoneBytes, TotalBytes, PathUtil.FromIo(current)));
        }

        public void Error(string path, Exception ex) => Result.Errors.Add(new OperationError(PathUtil.FromIo(path), PathUtil.DescribeError(ex)));
        public void Error(string path, string message) => Result.Errors.Add(new OperationError(PathUtil.FromIo(path), message));
    }

    public OperationResult Run(OperationRequest request,
        Func<ConflictInfo, Task<ConflictDecision>> resolveConflict,
        IProgress<OperationProgress>? progress,
        CancellationToken ct)
    {
        // 끝이 마침표·공백인 이름과 긴 경로도 다룰 수 있도록 실제 I/O는 \\?\ 경로로 한다(화면 표시는 원래 경로).
        request = new OperationRequest(request.Kind, request.Sources.Select(PathUtil.ToIo), request.Destination == null ? null : PathUtil.ToIo(request.Destination));
        Func<ConflictInfo, Task<ConflictDecision>> resolve = resolveConflict;
        resolveConflict = info => resolve(info with { SourcePath = PathUtil.FromIo(info.SourcePath), DestinationPath = PathUtil.FromIo(info.DestinationPath) });
        var st = new State { Request = request, Resolve = resolveConflict, Progress = progress, Ct = ct };
        try
        {
            switch (request.Kind)
            {
                case OperationKind.Copy:
                case OperationKind.Move:
                    RunCopyMove(st);
                    break;
                case OperationKind.Recycle:
                    RunRecycle(st);
                    break;
                case OperationKind.DeletePermanent:
                    RunDeletePermanent(st);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            st.Result.Cancelled = true;
        }
        catch (Exception ex)
        {
            st.Error(request.Destination ?? string.Empty, ex);
        }
        st.Report(string.Empty, true);
        for (int i = 0; i < st.Result.CreatedPaths.Count; i++) st.Result.CreatedPaths[i] = PathUtil.FromIo(st.Result.CreatedPaths[i]);
        return st.Result;
    }

    // ---------------- 복사 / 이동 ----------------

    private void RunCopyMove(State st)
    {
        string? dest = st.Request.Destination;
        if (string.IsNullOrEmpty(dest) || !Directory.Exists(dest))
        {
            st.Error(dest ?? string.Empty, "대상 폴더를 찾을 수 없습니다.");
            return;
        }
        bool isMove = st.Request.Kind == OperationKind.Move;
        // 이전에 강제 종료되며 대상 폴더에 남은 24시간 이상 된 앱 임시 파일(.quad-<pid>-<guid>.tmp, 레거시 .quad-<guid16>.tmp)을 먼저 정리한다(비동기 작업 안, 오류 무시).
        TempFileCleanup.CleanupStale(dest, TempFileCleanup.DefaultMaxAge);

        // 진행률 계산용 사전 집계(같은 볼륨 이동은 이름 변경만 하므로 항목 수만 센다)
        foreach (string src in st.Request.Sources)
        {
            st.Ct.ThrowIfCancellationRequested();
            bool fastMove = isMove && PathUtil.IsSameVolume(src, dest);
            if (fastMove || File.Exists(src))
            {
                st.TotalItems++;
                if (!fastMove) st.TotalBytes += SafeLength(src);
            }
            else if (Directory.Exists(src))
            {
                CountTree(src, st);
            }
        }
        st.Report(string.Empty, true);

        foreach (string src in st.Request.Sources)
        {
            st.Ct.ThrowIfCancellationRequested();
            try
            {
                ProcessTopLevel(st, src, dest, isMove);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                st.Error(src, ex);
            }
        }
    }

    /// <summary>폴더 자체가 재분석 지점(심볼릭 링크·정션)인지. 링크 안으로 들어가면 대상 파일을 건드릴 수 있으므로 루트 판별에 쓴다.</summary>
    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 경로가 재분석 지점(심볼릭 링크·정션, 끊어진 링크 포함)인지 판별한다.
    /// 대부분 대상에 없는 경로라 예외 비용을 피하려고 존재 여부를 먼저 보고, 없을 때만 링크 문자열을 확인한다.
    /// </summary>
    private static bool IsReparseEntry(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (Exception) { return TryGetLinkAttributes(path, out _); }
        }
        try { if (new FileInfo(path).LinkTarget != null) return true; } catch (Exception) { }
        try { return new DirectoryInfo(path).LinkTarget != null; } catch (Exception) { return false; }
    }

    private static void CountTree(string root, State st)
    {
        if (IsReparsePoint(root))
        {
            // 링크 루트는 내부를 따라 세지 않는다(실제 처리 단계에서 거부된다).
            st.TotalItems++;
            return;
        }
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            st.Ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            st.TotalItems++;
            try
            {
                foreach (FileSystemInfo fsi in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", AllOptions))
                {
                    if ((fsi.Attributes & FileAttributes.Directory) != 0)
                    {
                        if ((fsi.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(fsi.FullName);
                        else st.TotalItems++;
                    }
                    else
                    {
                        st.TotalItems++;
                        try { st.TotalBytes += ((FileInfo)fsi).Length; } catch (Exception) { }
                    }
                }
            }
            catch (Exception)
            {
                // 집계 실패는 실제 처리 단계에서 오류로 보고된다.
            }
        }
    }

    private static readonly EnumerationOptions AllOptions = new()
    {
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0,
    };

    private void ProcessTopLevel(State st, string src, string destDir, bool isMove)
    {
        bool srcIsDir = Directory.Exists(src);
        bool srcIsFile = !srcIsDir && File.Exists(src);
        if (!srcIsDir && !srcIsFile)
        {
            st.Error(src, "원본 항목을 찾을 수 없습니다.");
            return;
        }
        string name = Path.GetFileName(src.TrimEnd(PathUtil.Sep));
        if (string.IsNullOrEmpty(name))
        {
            st.Error(src, "드라이브 전체는 복사하거나 이동할 수 없습니다.");
            return;
        }
        string srcParent = Path.GetDirectoryName(src.TrimEnd(PathUtil.Sep)) ?? string.Empty;
        bool sameFolder = PathUtil.PathEquals(srcParent, destDir);

        if (srcIsDir && PathUtil.IsSameOrDescendant(destDir, src))
        {
            st.Error(src, "대상 폴더가 원본 폴더의 하위 폴더입니다.");
            return;
        }

        string target;
        if (sameFolder)
        {
            if (isMove)
            {
                st.Result.SkippedItems++;
                st.DoneItems++;
                return;
            }
            target = PathUtil.ToIo(PathUtil.MakeCopyPath(destDir, name, srcIsDir));
        }
        else
        {
            target = PathUtil.ToIo(Path.Combine(destDir, name));
        }

        if (srcIsDir && IsReparseEntry(target))
        {
            // 대상에 같은 이름의 심볼릭 링크·정션 폴더가 있으면 그 안으로 복사·이동하지 않는다(원본 폴더도 그대로 둔다).
            st.Error(target, DestReparseMessage);
            st.DoneItems++;
            st.Report(src);
            return;
        }

        if (isMove && PathUtil.IsSameVolume(src, destDir))
        {
            MoveSameVolume(st, src, target, srcIsDir);
            return;
        }

        if (srcIsDir)
        {
            bool ok = CopyDirectoryTree(st, src, target, isMove);
            if (ok) st.Result.CreatedPaths.Add(target);
        }
        else
        {
            string? written = CopyOneFile(st, src, target, isMove);
            if (written != null) st.Result.CreatedPaths.Add(written);
        }
    }

    private void MoveSameVolume(State st, string src, string target, bool srcIsDir)
    {
        st.Report(src);
        if (srcIsDir)
        {
            if (IsReparseEntry(target))
            {
                // 대상의 링크(재분석 지점) 폴더로 병합하면 링크 대상 안의 파일을 옮기고 원본 폴더까지 지우게 된다.
                st.Error(target, DestReparseMessage);
            }
            else if (Directory.Exists(target))
            {
                if (IsReparsePoint(src))
                {
                    // 링크 루트를 기존 폴더에 병합하면 링크 대상을 따라가 안의 파일을 옮겨버린다.
                    st.Error(src, ReparseRootMergeMessage);
                }
                else
                {
                    // 같은 이름 폴더가 있으면 병합(하위 파일별로 충돌 확인)
                    MergeMoveDirectory(st, src, target);
                    st.Result.CreatedPaths.Add(target);
                }
            }
            else if (File.Exists(target))
            {
                st.Error(src, "같은 이름의 파일이 대상에 있어 폴더를 옮길 수 없습니다.");
            }
            else
            {
                Directory.Move(src, target);
                st.Result.CompletedItems++;
                st.Result.CreatedPaths.Add(target);
            }
        }
        else
        {
            string? final = ResolveFileTarget(st, src, target);
            if (final == null) { st.DoneItems++; return; }
            bool overwrite = File.Exists(final);
            if (overwrite) ClearReadOnly(final);
            File.Move(src, final, overwrite);
            st.Result.CompletedItems++;
            st.Result.CreatedPaths.Add(final);
        }
        st.DoneItems++;
        st.Report(src);
    }

    private void MergeMoveDirectory(State st, string srcRoot, string destRoot)
    {
        if (IsReparsePoint(srcRoot))
        {
            st.Error(srcRoot, ReparseRootMergeMessage);
            return;
        }
        if (IsReparseEntry(destRoot))
        {
            st.Error(destRoot, DestReparseMessage);
            return;
        }
        var stack = new Stack<(string src, string dst)>();
        stack.Push((srcRoot, destRoot));
        var emptied = new List<string>();
        while (stack.Count > 0)
        {
            st.Ct.ThrowIfCancellationRequested();
            var (srcDir, dstDir) = stack.Pop();
            emptied.Add(srcDir);
            List<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(srcDir).EnumerateFileSystemInfos("*", AllOptions).ToList();
            }
            catch (Exception ex)
            {
                st.Error(srcDir, ex);
                continue;
            }
            foreach (FileSystemInfo fsi in children)
            {
                st.Ct.ThrowIfCancellationRequested();
                string dst = PathUtil.ToIo(Path.Combine(dstDir, fsi.Name));
                try
                {
                    if ((fsi.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (IsReparseEntry(dst))
                            st.Error(dst, DestReparseMessage);
                        else if (Directory.Exists(dst) && (fsi.Attributes & FileAttributes.ReparsePoint) == 0)
                            stack.Push((fsi.FullName, dst));
                        else if (!Directory.Exists(dst) && !File.Exists(dst))
                            Directory.Move(fsi.FullName, dst);
                        else
                            st.Error(fsi.FullName, "같은 이름의 항목이 대상에 있습니다.");
                    }
                    else
                    {
                        string? final = ResolveFileTarget(st, fsi.FullName, dst);
                        if (final != null)
                        {
                            bool overwrite = File.Exists(final);
                            if (overwrite) ClearReadOnly(final);
                            File.Move(fsi.FullName, final, overwrite);
                            st.Result.CompletedItems++;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    st.Error(fsi.FullName, ex);
                }
            }
        }
        // 비워진 원본 폴더 정리(하위부터)
        for (int i = emptied.Count - 1; i >= 0; i--)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(emptied[i]).Any()) Directory.Delete(emptied[i]);
            }
            catch (Exception)
            {
                // 남은 파일이 있으면 원본 폴더를 유지한다.
            }
        }
    }

    /// <summary>충돌 시 사용자 결정에 따라 실제 대상 경로를 돌려준다. 건너뛰면 null.</summary>
    private string? ResolveFileTarget(State st, string src, string target)
    {
        if (Directory.Exists(target))
        {
            st.Error(src, "같은 이름의 폴더가 대상에 있습니다.");
            return null;
        }
        if (!File.Exists(target)) return target;
        if (PathUtil.PathEquals(src, target))
        {
            st.Result.SkippedItems++;
            return null;
        }
        ConflictDecision decision = st.ApplyAll ?? AskConflict(st, src, target);
        if (decision.ApplyToAll) st.ApplyAll = decision;
        switch (decision.Action)
        {
            case ConflictAction.Overwrite:
                return target;
            case ConflictAction.KeepBoth:
                return PathUtil.ToIo(PathUtil.MakeUniquePath(Path.GetDirectoryName(target)!, Path.GetFileName(target), false));
            case ConflictAction.Skip:
                st.Result.SkippedItems++;
                return null;
            default:
                throw new OperationCanceledException();
        }
    }

    private static ConflictDecision AskConflict(State st, string src, string target)
    {
        // 대화상자를 기다리기 전에 취소됐으면 묻지 않고, 기다리는 동안 취소됐으면 선택을 버리고 취소로 끝낸다.
        st.Ct.ThrowIfCancellationRequested();
        var s = new FileInfo(src);
        var d = new FileInfo(target);
        var info = new ConflictInfo(src, target, SafeLen(s), SafeTime(s), SafeLen(d), SafeTime(d));
        ConflictDecision decision = st.Resolve(info).GetAwaiter().GetResult();
        st.Ct.ThrowIfCancellationRequested();
        return decision;
    }

    private static long? SafeLen(FileInfo f)
    {
        try { return f.Length; } catch (Exception) { return null; }
    }

    private static DateTime? SafeTime(FileInfo f)
    {
        try { return f.LastWriteTime; } catch (Exception) { return null; }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch (Exception) { return 0; }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            FileAttributes a = File.GetAttributes(path);
            if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>파일 하나 복사(이동이면 성공 후 원본 삭제). 기록된 대상 경로 또는 null.</summary>
    private string? CopyOneFile(State st, string src, string target, bool deleteSource)
    {
        st.Report(src);
        string? final;
        try
        {
            final = ResolveFileTarget(st, src, target);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            st.Error(src, ex);
            final = null;
        }
        long len = SafeLength(src);
        if (final == null)
        {
            st.DoneItems++;
            st.DoneBytes += len;
            return null;
        }
        try
        {
            CopyFileContents(st, src, final);
            st.Result.CompletedItems++;
            if (deleteSource)
            {
                try
                {
                    ClearReadOnly(src);
                    File.Delete(src);
                }
                catch (Exception ex)
                {
                    st.Error(src, "복사는 완료했지만 원본을 삭제하지 못했습니다: " + PathUtil.DescribeError(ex));
                }
            }
            return final;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            st.Error(src, ex);
            return null;
        }
        finally
        {
            st.DoneItems++;
            st.Report(src);
        }
    }

    private void CopyFileContents(State st, string src, string dst)
    {
        // 기존 대상을 직접 열어 덮어쓰면 취소·쓰기 실패 시 기존 내용이 잘리거나 사라진다.
        // 대상과 같은 폴더의 임시 파일에 끝까지 쓰고 flush·길이 검증까지 마친 뒤에만
        // 원자적 이름 바꾸기로 대상을 교체한다. 실패·취소 시에는 임시 파일만 지우고 기존 대상은 그대로 둔다.
        string temp = TempFileCleanup.NewTempPath(Path.GetDirectoryName(dst) ?? string.Empty);
        bool committed = false;
        try
        {
            long written = 0;
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[BufferSize];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    st.Ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    written += read;
                    st.DoneBytes += read;
                    st.Report(src);
                    CopyWriteHookForTest?.Invoke(written);
                }
                output.Flush(flushToDisk: true);
            }
            // flush 뒤 임시 파일에 기록된 길이가 실제로 읽어 쓴 바이트 수와 같은지 검증한다.
            long tempLength = new FileInfo(temp).Length;
            if (tempLength != written)
                throw new IOException($"임시 파일 크기가 기록한 바이트 수와 다릅니다({tempLength} != {written}).");
            try
            {
                var srcInfo = new FileInfo(src);
                File.SetLastWriteTimeUtc(temp, srcInfo.LastWriteTimeUtc);
                File.SetAttributes(temp, srcInfo.Attributes);
            }
            catch (Exception)
            {
                // 속성 복사 실패는 치명적이지 않다.
            }
            // 교체 직전에만 기존 대상의 읽기 전용 속성을 푼다(그 전에 실패하면 대상 속성도 그대로).
            if (File.Exists(dst)) ClearReadOnly(dst);
            File.Move(temp, dst, overwrite: true);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try
                {
                    if (File.Exists(temp)) ClearReadOnly(temp);
                    File.Delete(temp);
                }
                catch (Exception)
                {
                    // 임시 파일 정리 실패가 원래 오류를 가리지 않게 한다.
                }
            }
        }
    }

    /// <summary>폴더 트리 복사(반복 순회). isMove면 성공한 파일만 원본에서 삭제하고 빈 폴더를 정리한다.</summary>
    private bool CopyDirectoryTree(State st, string srcRoot, string dstRoot, bool isMove)
    {
        if (IsReparsePoint(srcRoot))
        {
            // 링크 루트의 내부를 열거하면 링크 대상 안의 파일을 복사·삭제하게 된다. 링크 자체는 건드리지 않고 거부한다.
            st.Error(srcRoot, ReparseRootCopyMessage);
            return false;
        }
        if (IsReparseEntry(dstRoot))
        {
            // 대상에 같은 이름의 링크(재분석 지점) 폴더가 있으면 그 안으로 들어가 복사·이동하지 않는다.
            st.Error(dstRoot, DestReparseMessage);
            return false;
        }
        if (File.Exists(dstRoot))
        {
            st.Error(srcRoot, "같은 이름의 파일이 대상에 있어 폴더를 만들 수 없습니다.");
            return false;
        }
        var stack = new Stack<(string src, string dst)>();
        stack.Push((srcRoot, dstRoot));
        var visited = new List<string>();
        bool any = false;
        while (stack.Count > 0)
        {
            st.Ct.ThrowIfCancellationRequested();
            var (srcDir, dstDir) = stack.Pop();
            visited.Add(srcDir);
            try
            {
                Directory.CreateDirectory(dstDir);
                any = true;
                try
                {
                    var di = new DirectoryInfo(srcDir);
                    new DirectoryInfo(dstDir).Attributes = di.Attributes & ~FileAttributes.ReadOnly;
                }
                catch (Exception)
                {
                }
            }
            catch (Exception ex)
            {
                st.Error(dstDir, ex);
                continue;
            }
            st.DoneItems++;
            List<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(srcDir).EnumerateFileSystemInfos("*", AllOptions).ToList();
            }
            catch (Exception ex)
            {
                st.Error(srcDir, ex);
                continue;
            }
            foreach (FileSystemInfo fsi in children)
            {
                st.Ct.ThrowIfCancellationRequested();
                string dst = PathUtil.ToIo(Path.Combine(dstDir, fsi.Name));
                if ((fsi.Attributes & FileAttributes.Directory) != 0)
                {
                    if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        st.Error(fsi.FullName, "링크(재분석 지점) 폴더는 복사하지 않았습니다.");
                        st.DoneItems++;
                        continue;
                    }
                    if (IsReparseEntry(dst))
                    {
                        // 대상 쪽 같은 이름의 링크(재분석 지점) 폴더 안으로 들어가지 않는다.
                        st.Error(dst, DestReparseMessage);
                        st.DoneItems++;
                        continue;
                    }
                    if (File.Exists(dst))
                    {
                        st.Error(fsi.FullName, "같은 이름의 파일이 대상에 있습니다.");
                        continue;
                    }
                    stack.Push((fsi.FullName, dst));
                }
                else
                {
                    if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // 파일 심볼릭 링크를 따라 읽어 링크 대상 내용을 일반 파일로 복제하지 않는다.
                        st.Error(fsi.FullName, FileLinkCopyMessage);
                        st.DoneItems++;
                        continue;
                    }
                    CopyOneFile(st, fsi.FullName, dst, isMove);
                }
            }
        }
        if (isMove)
        {
            for (int i = visited.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(visited[i]).Any()) Directory.Delete(visited[i]);
                }
                catch (Exception)
                {
                }
            }
        }
        return any;
    }

    /// <summary>
    /// 테스트용 진입점: 실제 볼륨이 하나뿐인 환경에서도 다른 볼륨 이동과 같은 폴더 트리 복사/이동 경로를 직접 실행한다.
    /// 재분석 지점 루트 보호 회귀 테스트에 쓴다.
    /// </summary>
    internal OperationResult RunDirectoryTreeForTest(string srcRoot, string dstRoot, bool isMove,
        Func<ConflictInfo, Task<ConflictDecision>> resolveConflict, CancellationToken ct = default)
    {
        var st = new State
        {
            Request = new OperationRequest(isMove ? OperationKind.Move : OperationKind.Copy, new[] { srcRoot }, Path.GetDirectoryName(dstRoot) ?? string.Empty),
            Resolve = resolveConflict,
            Ct = ct,
        };
        try
        {
            if (CopyDirectoryTree(st, PathUtil.ToIo(srcRoot), PathUtil.ToIo(dstRoot), isMove)) st.Result.CreatedPaths.Add(dstRoot);
        }
        catch (OperationCanceledException)
        {
            st.Result.Cancelled = true;
        }
        catch (Exception ex)
        {
            st.Error(dstRoot, ex);
        }
        for (int i = 0; i < st.Result.CreatedPaths.Count; i++) st.Result.CreatedPaths[i] = PathUtil.FromIo(st.Result.CreatedPaths[i]);
        return st.Result;
    }

    // ---------------- 삭제 ----------------

    private void RunRecycle(State st)
    {
        st.TotalItems = st.Request.Sources.Count;
        foreach (string path in st.Request.Sources)
        {
            st.Ct.ThrowIfCancellationRequested();
            st.Report(path, true);
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path) && !TryGetLinkAttributes(path, out _))
                {
                    st.Error(path, "항목을 찾을 수 없습니다.");
                }
                else
                {
                    _recycleBin.Recycle(PathUtil.FromIo(path)); // 셸 API는 \\?\ 경로를 받지 않는다.
                    st.Result.CompletedItems++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                st.Error(path, ex);
            }
            st.DoneItems++;
        }
    }

    private void RunDeletePermanent(State st)
    {
        foreach (string src in st.Request.Sources)
        {
            if (Directory.Exists(src) && (File.GetAttributes(src) & FileAttributes.ReparsePoint) == 0) CountTree(src, st);
            else st.TotalItems++;
        }
        foreach (string src in st.Request.Sources)
        {
            st.Ct.ThrowIfCancellationRequested();
            try
            {
                // 링크(재분석 지점)는 정상·끊어진 것 모두 링크 자체만 지운다. 링크 대상 안에는 들어가지 않는다.
                // 대상이 사라진 끊어진 링크는 File.Exists·Directory.Exists가 모두 false라 따로 찾아야 한다.
                if (TryGetLinkAttributes(src, out FileAttributes linkAttrs))
                {
                    st.Report(src);
                    DeleteLinkItself(src, linkAttrs);
                    st.Result.CompletedItems++;
                    st.DoneItems++;
                    continue;
                }
                if (File.Exists(src))
                {
                    st.Report(src);
                    ClearReadOnly(src);
                    File.Delete(src);
                    st.Result.CompletedItems++;
                    st.DoneItems++;
                }
                else if (Directory.Exists(src))
                {
                    DeleteTree(st, src);
                }
                else
                {
                    st.Error(src, "항목을 찾을 수 없습니다.");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                st.Error(src, ex);
            }
        }
    }

    /// <summary>
    /// 링크(재분석 지점) 여부와 속성을 돌려준다. 대상이 없는 끊어진 심볼릭 링크도 찾는다.
    /// File.GetAttributes가 실패하면 LinkTarget(링크 문자열)으로 판별한다.
    /// </summary>
    private static bool TryGetLinkAttributes(string path, out FileAttributes attrs)
    {
        attrs = default;
        bool gotAttributes = false;
        try
        {
            attrs = File.GetAttributes(path);
            gotAttributes = true;
            if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
        }
        catch (Exception) { }
        if (gotAttributes) return false;
        bool isLink = false;
        try { isLink = new FileInfo(path).LinkTarget != null; }
        catch (Exception) { }
        if (!isLink)
        {
            try { isLink = new DirectoryInfo(path).LinkTarget != null; }
            catch (Exception) { }
        }
        if (!isLink) return false;
        attrs |= FileAttributes.ReparsePoint;
        try
        {
            if ((attrs & FileAttributes.Directory) == 0 && Directory.Exists(path)) attrs |= FileAttributes.Directory;
        }
        catch (Exception) { }
        return true;
    }

    /// <summary>링크 자체만 제거한다(비재귀). 대상 폴더의 파일은 절대 따라가 지우지 않는다.</summary>
    private static void DeleteLinkItself(string path, FileAttributes attrs)
    {
        if ((attrs & FileAttributes.Directory) != 0)
        {
            // Directory.Delete(nonRecursive)는 링크가 가리키는 폴더가 아니라 링크 항목만 제거한다.
            Directory.Delete(path, false);
            return;
        }
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            // 디렉터리 링크를 파일 삭제 API가 거부하면 링크 자체를 비재귀 삭제한다.
            if (!TryGetLinkAttributes(path, out _)) throw;
            Directory.Delete(path, false);
        }
    }

    private static bool EntryExists(string path) =>
        Directory.Exists(path) || File.Exists(path) || TryGetLinkAttributes(path, out _);

    /// <summary>반복 순회로 폴더 삭제. 재분석 지점(링크) 안으로는 들어가지 않고 링크 자체만 지운다.</summary>
    private static void DeleteTree(State st, string root)
    {
        var order = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            st.Ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            order.Add(dir);
            bool isLink;
            try
            {
                isLink = TryGetLinkAttributes(dir, out _);
            }
            catch (Exception ex)
            {
                st.Error(dir, ex);
                continue;
            }
            if (isLink) continue;
            List<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", AllOptions).ToList();
            }
            catch (Exception ex)
            {
                st.Error(dir, ex);
                continue;
            }
            foreach (FileSystemInfo fsi in children)
            {
                st.Ct.ThrowIfCancellationRequested();
                if ((fsi.Attributes & FileAttributes.Directory) != 0)
                {
                    stack.Push(fsi.FullName);
                }
                else
                {
                    st.Report(fsi.FullName);
                    try
                    {
                        if ((fsi.Attributes & FileAttributes.ReadOnly) != 0) fsi.Attributes &= ~FileAttributes.ReadOnly;
                        fsi.Delete();
                        st.Result.CompletedItems++;
                    }
                    catch (Exception ex)
                    {
                        st.Error(fsi.FullName, ex);
                    }
                    st.DoneItems++;
                }
            }
        }
        for (int i = order.Count - 1; i >= 0; i--)
        {
            string p = order[i];
            try
            {
                if (TryGetLinkAttributes(p, out FileAttributes linkAttrs))
                {
                    // 링크(정상·끊어진 것 모두)는 링크 자체만 제거한다.
                    DeleteLinkItself(p, linkAttrs);
                    st.Result.CompletedItems++;
                }
                else
                {
                    var di = new DirectoryInfo(p);
                    if ((di.Attributes & FileAttributes.ReadOnly) != 0) di.Attributes &= ~FileAttributes.ReadOnly;
                    di.Delete(false);
                    st.Result.CompletedItems++;
                }
            }
            catch (Exception ex)
            {
                if (EntryExists(p)) st.Error(p, ex);
            }
            st.DoneItems++;
        }
    }
}
