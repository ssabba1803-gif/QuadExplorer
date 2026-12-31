using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace QuadExplorer.Services;

/// <summary>
/// 작업·설정 저장 중 만들었다가 앱이 강제 종료되면 남을 수 있는 <b>앱이 만든</b> 임시 파일의 이름 규칙과 정리.
/// 정리 대상은 <see cref="NewTempPath"/>가 만드는 현재 형식(<c>.quad-&lt;pid&gt;-&lt;guid32&gt;.tmp</c>,
/// <c>.quad-settings-&lt;pid&gt;-&lt;guid32&gt;.tmp</c>)과 실제로 만들었던 레거시 형식(<c>.quad-&lt;guid16&gt;.tmp</c>)뿐이며,
/// 앱 데이터 폴더에서는 레거시 고정 이름 <c>settings.json.tmp</c>도 명시적으로 함께 지운다.
/// 이름만 비슷한 사용자 파일(<c>.quad-important.tmp</c>, <c>.quad-notes.tmp</c>, <c>.quad-backup-2026.tmp</c> 등)은 지우지 않는다.
/// 임시 파일은 모두 프로세스 ID와 GUID를 포함한 고유 이름을 쓰므로, 다른 실행 중인 인스턴스의 파일과 겹치지 않는다.
/// </summary>
public static class TempFileCleanup
{
    public const string Prefix = ".quad-";
    public const string Suffix = ".tmp";

    /// <summary>설정 저장 임시 파일 태그. 새 태그를 쓰려면 <see cref="KnownTags"/>에 등록해야 생성 형식과 정리 정규식이 함께 맞는다.</summary>
    public const string SettingsTag = "settings";

    /// <summary><see cref="NewTempPath"/>가 만들 수 있는 태그 목록. 정리 정규식도 이 목록 하나로 만든다.</summary>
    private static readonly string[] KnownTags = { SettingsTag };

    /// <summary>이보다 오래된 임시 파일만 정리한다.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromHours(24);

    /// <summary>레거시 고정 설정 임시 파일 이름(f84d1a9 이전 <see cref="SettingsService"/>가 사용).</summary>
    public const string LegacySettingsTempName = "settings.json.tmp";

    // 현재 형식: .quad-[<tag>-]<pid>-<guid32>.tmp  (guid32 = Guid.ToString("N"), 32자리 16진수)
    private static readonly Regex CurrentNameRegex = new(
        "^" + Regex.Escape(Prefix) +
        "(?:(?:" + string.Join("|", KnownTags.Select(Regex.Escape)) + ")-)?" +
        "[0-9]+-[0-9a-f]{32}" + Regex.Escape(Suffix) + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 레거시(QUAD-001, f84d1a9 이전) 복사·덮어쓰기 임시 파일: .quad-<guid16>.tmp (Guid.ToString("N") 앞 16자리)
    private static readonly Regex LegacyCopyNameRegex = new(
        "^" + Regex.Escape(Prefix) + "[0-9a-f]{16}" + Regex.Escape(Suffix) + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 앱이 만든 임시 파일(현재 형식 또는 레거시 복사 형식) 이름인지 판단한다.
    /// <c>.quad-important.tmp</c>처럼 접두·접미만 같은 사용자 파일은 false다.
    /// </summary>
    public static bool IsQuadTempName(string name) =>
        !string.IsNullOrEmpty(name) && (CurrentNameRegex.IsMatch(name) || LegacyCopyNameRegex.IsMatch(name));

    /// <summary>
    /// 같은 폴더 안에서 겹치지 않는 임시 파일 경로(예: <c>.quad-1234-&lt;guid32&gt;.tmp</c>).
    /// <paramref name="tag"/>는 <see cref="SettingsTag"/>처럼 <see cref="KnownTags"/>에 등록된 태그만 허용한다(정리 정규식과 같은 목록).
    /// </summary>
    public static string NewTempPath(string directory, string? tag = null)
    {
        bool hasTag = !string.IsNullOrEmpty(tag);
        if (hasTag && Array.IndexOf(KnownTags, tag) < 0)
            throw new ArgumentException($"등록되지 않은 임시 파일 태그입니다: {tag}", nameof(tag));
        string name = Prefix + (hasTag ? tag + "-" : string.Empty) + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N") + Suffix;
        return Path.Combine(directory, name);
    }

    /// <summary>
    /// 폴더의 최상위에서 <paramref name="maxAge"/>보다 오래된 앱 소유 임시 파일(<see cref="IsQuadTempName"/>)만 지운다.
    /// <paramref name="includeLegacySettingsTemp"/>가 true면 레거시 <c>settings.json.tmp</c>도 지운다.
    /// 앱 데이터 폴더 전용이며 기본은 false다(사용자 폴더에 같은 이름의 파일이 있을 수 있으므로).
    /// 하위 폴더와 다른 이름의 파일은 건드리지 않으며, 개별 실패·열거 실패는 무시한다. 지운 파일 수를 돌려준다.
    /// </summary>
    public static int CleanupStale(string directory, TimeSpan maxAge, DateTime? nowUtc = null, bool includeLegacySettingsTemp = false)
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
                    bool owned = IsQuadTempName(file.Name) ||
                                 (includeLegacySettingsTemp && string.Equals(file.Name, LegacySettingsTempName, StringComparison.OrdinalIgnoreCase));
                    if (!owned) continue;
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
