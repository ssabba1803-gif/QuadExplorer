using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace QuadExplorer;

/// <summary>
/// 명령줄 옵션. 일반 사용자는 --background 정도만 쓰고, 나머지는 자동화 테스트(UI 테스트)용이다.
/// <list type="bullet">
/// <item>--test-profile &lt;dir&gt;: 설정·색인 DB·오류 기록을 이 폴더에 둔다. 단일 인스턴스 이름도 프로필별로 분리하고, 시작 프로그램 등록을 막는다.</item>
/// <item>--search-root &lt;dir&gt;: 검색 색인 범위를 D:\ 대신 이 폴더로 바꾼다(D 드라이브가 없는 환경의 테스트용).</item>
/// <item>--no-hotkey: F8 전역 단축키를 등록하지 않는다. --no-tray: 트레이 아이콘을 만들지 않는다.</item>
/// </list>
/// </summary>
public sealed class AppOptions
{
    public static AppOptions Current { get; set; } = new();

    public bool Background { get; private set; }
    public string? TestProfile { get; private set; }
    public string? SearchRoot { get; private set; }
    public bool NoHotkey { get; private set; }
    public bool NoTray { get; private set; }

    public bool IsTestProfile => TestProfile != null;

    /// <summary>단일 인스턴스 Mutex/Event 이름 뒤에 붙는 접미사(테스트 프로필마다 다름).</summary>
    public string InstanceSuffix
    {
        get
        {
            if (TestProfile == null) return string.Empty;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(TestProfile.ToLowerInvariant()));
            return "." + Convert.ToHexString(hash, 0, 8);
        }
    }

    public static AppOptions Parse(string[] args)
    {
        var o = new AppOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a.ToLowerInvariant())
            {
                case "--background":
                    o.Background = true;
                    break;
                case "--test-profile":
                    o.TestProfile = FullOrNull(Next());
                    break;
                case "--search-root":
                    o.SearchRoot = FullOrNull(Next());
                    break;
                case "--no-hotkey":
                    o.NoHotkey = true;
                    break;
                case "--no-tray":
                    o.NoTray = true;
                    break;
            }
        }
        return o;
    }

    private static string? FullOrNull(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(p.Trim().Trim('"')));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
