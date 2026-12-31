using System;
using System.IO;

namespace QuadExplorer.Services;

/// <summary>
/// 작업·설정 저장 중 만들었다가 앱이 강제 종료되면 남을 수 있는 <c>.quad-*.tmp</c> 임시 파일의 이름 규칙과 정리.
/// 임시 파일은 모두 프로세스 ID와 GUID를 포함한 고유 이름을 쓰므로, 다른 실행 중인 인스턴스의 파일과 겹치지 않는다.
/// </summary>
public static class TempFileCleanup
{
    public const string Prefix = ".quad-";
    public const string Suffix = ".tmp";

    /// <summary>이보다 오래된 임시 파일만 정리한다.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromHours(24);

    public static bool IsQuadTempName(string name) =>
        name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>같은 폴더 안에서 겹치지 않는 임시 파일 경로(예: <c>.quad-1234-&lt;guid&gt;.tmp</c>).</summary>
    public static string NewTempPath(string directory, string? tag = null)
    {
        string name = Prefix + (string.IsNullOrEmpty(tag) ? string.Empty : tag + "-") + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N") + Suffix;
        return Path.Combine(directory, name);
    }

    /// <summary>
    /// 폴더의 최상위에서 <paramref name="maxAge"/>보다 오래된 <c>.quad-*.tmp</c> 파일만 지운다.
    /// 하위 폴더와 다른 이름의 파일은 건드리지 않으며, 개별 실패·열거 실패는 무시한다. 지운 파일 수를 돌려준다.
    /// </summary>
    public static int CleanupStale(string directory, TimeSpan maxAge, DateTime? nowUtc = null)
    {
        if (string.IsNullOrEmpty(directory)) return 0;
        DateTime now = nowUtc ?? DateTime.UtcNow;
        int removed = 0;
        try
        {
            var dir = new DirectoryInfo(directory);
            if (!dir.Exists) return 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
            };
            foreach (FileInfo file in dir.EnumerateFiles("*", options))
            {
                try
                {
                    if (!IsQuadTempName(file.Name)) continue;
                    if (now - file.LastWriteTimeUtc < maxAge) continue;
                    file.Delete();
                    removed++;
                }
                catch (Exception)
                {
                    // 다른 프로세스가 쓰는 중이거나 권한이 없으면 다음에 다시 시도한다.
                }
            }
        }
        catch (Exception)
        {
            // 폴더가 사라졌거나 접근할 수 없으면 정리하지 않고 넘어간다.
        }
        return removed;
    }
}
