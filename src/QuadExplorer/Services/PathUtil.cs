using System;
using System.IO;

namespace QuadExplorer.Services;

/// <summary>경로 비교·정규화 도우미(Windows 대소문자 무시 규칙).</summary>
public static class PathUtil
{
    public static readonly char Sep = Path.DirectorySeparatorChar;

    /// <summary>범위 검색용: 구분자 다음 문자. 'a\' ~ 'a]' 범위가 a의 모든 하위 경로다.</summary>
    public static readonly char SepNext = (char)(Path.DirectorySeparatorChar + 1);

    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    public static string ToLowerKey(string path) => path.ToLowerInvariant();

    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    /// <summary>
    /// 실제 파일 시스템 호출용 경로. Win32 경로 정규화는 이름 끝의 마침표·공백을 지우므로("a." → "a")
    /// 그런 이름이나 긴 경로는 \\?\ 접두사를 붙여 그대로 전달한다. Windows가 아니면 그대로 돌려준다.
    /// </summary>
    public static string ToIo(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        if (!NeedsExtended(path)) return path;
        string p = path.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(p)) return path;
        if (p.StartsWith(@"\\", StringComparison.Ordinal)) return ExtendedUncPrefix + p.Substring(2);
        return ExtendedPrefix + p;
    }

    /// <summary>ToIo의 반대: \\?\ 접두사를 떼어 화면·비교용 경로로 만든다.</summary>
    public static string FromIo(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase)) return @"\\" + path.Substring(ExtendedUncPrefix.Length);
        if (path.StartsWith(ExtendedPrefix, StringComparison.Ordinal)) return path.Substring(ExtendedPrefix.Length);
        return path;
    }

    private static bool NeedsExtended(string path)
    {
        if (path.Length >= 240) return true;
        int start = 0;
        for (int i = 0; i <= path.Length; i++)
        {
            if (i == path.Length || path[i] == '\\' || path[i] == '/')
            {
                int len = i - start;
                if (len > 0)
                {
                    char last = path[i - 1];
                    bool dotSegment = (len == 1 && path[start] == '.') || (len == 2 && path[start] == '.' && path[start + 1] == '.');
                    if (!dotSegment && (last == '.' || last == ' ')) return true;
                }
                start = i + 1;
            }
        }
        return false;
    }

    public static bool DirExists(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return Directory.Exists(ToIo(path)); } catch (Exception) { return false; }
    }

    public static bool FileExists(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return File.Exists(ToIo(path)); } catch (Exception) { return false; }
    }

    /// <summary>"."/".." 구간이나 겹친 구분자가 없는 완전한 경로인지(이때는 GetFullPath를 거치지 않아 끝 마침표·공백이 보존된다).</summary>
    private static bool IsCleanFullPath(string p)
    {
        if (!Path.IsPathFullyQualified(p)) return false;
        int from = p.StartsWith(@"\\", StringComparison.Ordinal) ? 2 : 0;
        if (p.IndexOf(@"\\", from, StringComparison.Ordinal) >= 0) return false;
        foreach (string seg in p.Split('\\'))
        {
            if (seg == "." || seg == "..") return false;
        }
        return true;
    }

    /// <summary>끝의 구분자를 제거한다(루트 "D:\"는 유지).</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        string p = FromIo(path.Trim().Trim('"'));
        if (p.Length == 2 && p[1] == ':') p += Sep;
        if (OperatingSystem.IsWindows()) p = p.Replace('/', '\\');
        try
        {
            if (!(OperatingSystem.IsWindows() && IsCleanFullPath(p))) p = Path.GetFullPath(p);
        }
        catch (Exception)
        {
            // 잘못된 경로는 그대로 두고 호출자가 존재 여부로 판단한다.
        }
        string? root = SafeGetRoot(p);
        while (p.Length > 1 && (p.EndsWith(Sep) || p.EndsWith(Path.AltDirectorySeparatorChar)) &&
               !string.Equals(p, root, StringComparison.OrdinalIgnoreCase))
        {
            p = p.Substring(0, p.Length - 1);
        }
        return p;
    }

    public static string? SafeGetRoot(string path)
    {
        try
        {
            return Path.GetPathRoot(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool IsRoot(string path)
    {
        string? root = SafeGetRoot(path);
        return root != null && string.Equals(root.TrimEnd(Sep), path.TrimEnd(Sep), StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetParent(string path)
    {
        try
        {
            return Path.GetDirectoryName(Normalize(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool PathEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;
        return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>child가 parent와 같거나 그 하위 경로인지.</summary>
    public static bool IsSameOrDescendant(string child, string parent)
    {
        string c = Normalize(child);
        string p = Normalize(parent);
        if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = p.EndsWith(Sep) ? p : p + Sep;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>소문자 경로 키에 대한 하위 항목 범위 [lo, hi).</summary>
    public static (string lo, string hi) DescendantRange(string pathLower)
    {
        string prefix = pathLower.EndsWith(Sep) ? pathLower : pathLower + Sep;
        string hi = prefix.Substring(0, prefix.Length - 1) + SepNext;
        return (prefix, hi);
    }

    public static bool IsSameVolume(string a, string b)
    {
        string? ra = SafeGetRoot(a);
        string? rb = SafeGetRoot(b);
        return ra != null && rb != null && string.Equals(ra, rb, StringComparison.OrdinalIgnoreCase);
    }

    public static string GetDisplayName(string path)
    {
        string n = Normalize(path);
        if (IsRoot(n)) return n.TrimEnd(Sep);
        string name = Path.GetFileName(n);
        return string.IsNullOrEmpty(name) ? n : name;
    }

    /// <summary>"이름 (2).확장자" 식으로 겹치지 않는 경로를 만든다.</summary>
    public static string MakeUniquePath(string directory, string name, bool isDirectory, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        string candidate = Path.Combine(directory, name);
        if (!exists(candidate)) return candidate;
        string stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        string ext = isDirectory ? string.Empty : Path.GetExtension(name);
        for (int i = 2; i < 100000; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!exists(candidate)) return candidate;
        }
        return Path.Combine(directory, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    /// <summary>탐색기처럼 같은 폴더에 복사할 때 "이름 - 복사본" 경로를 만든다.</summary>
    public static string MakeCopyPath(string directory, string name, bool isDirectory, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        string stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        string ext = isDirectory ? string.Empty : Path.GetExtension(name);
        string first = Path.Combine(directory, $"{stem} - 복사본{ext}");
        if (!exists(first)) return first;
        for (int i = 2; i < 100000; i++)
        {
            string c = Path.Combine(directory, $"{stem} - 복사본 ({i}){ext}");
            if (!exists(c)) return c;
        }
        return Path.Combine(directory, $"{stem} - 복사본 ({Guid.NewGuid():N}){ext}");
    }

    private static readonly char[] InvalidNameChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>파일/폴더 이름 유효성 검사. 오류면 한국어 메시지, 정상이면 null.</summary>
    public static string? ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "이름을 입력하세요.";
        if (name.IndexOfAny(InvalidNameChars) >= 0) return "파일 이름에는 \\ / : * ? \" < > | 문자를 사용할 수 없습니다.";
        foreach (char c in name)
        {
            if (c < 32) return "이름에 제어 문자를 사용할 수 없습니다.";
        }
        if (name.EndsWith('.') || name.EndsWith(' ')) return "이름은 마침표나 공백으로 끝날 수 없습니다.";
        string stem = name.Split('.')[0].ToUpperInvariant();
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (Array.IndexOf(reserved, stem) >= 0) return "시스템에서 예약된 이름입니다.";
        if (name.Length > 255) return "이름이 너무 깁니다.";
        return null;
    }

    /// <summary>예외를 사용자에게 보여줄 한국어 설명으로 바꾼다.</summary>
    public static string DescribeError(Exception ex)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation = unchecked((int)0x80070021);
        const int diskFull = unchecked((int)0x80070070);
        const int notReady = unchecked((int)0x80070015);
        return ex switch
        {
            UnauthorizedAccessException => "접근 권한이 없습니다.",
            PathTooLongException => "경로가 너무 깁니다.",
            FileNotFoundException => "항목을 찾을 수 없습니다.",
            DirectoryNotFoundException => "폴더를 찾을 수 없습니다.",
            DriveNotFoundException => "드라이브를 찾을 수 없습니다.",
            OperationCanceledException => "취소되었습니다.",
            IOException io when io.HResult == sharingViolation || io.HResult == lockViolation => "다른 프로그램에서 사용 중입니다.",
            IOException io when io.HResult == diskFull => "디스크 공간이 부족합니다.",
            IOException io when io.HResult == notReady => "장치가 준비되지 않았습니다.",
            ArgumentException => "잘못된 경로 또는 이름입니다.",
            NotSupportedException => "지원하지 않는 경로 형식입니다.",
            _ => string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message,
        };
    }
}
