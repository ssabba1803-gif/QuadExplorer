using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

/// <summary>설정 JSON을 %LOCALAPPDATA%\QuadExplorer\settings.json에 저장한다(원자적 쓰기).</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly object _gate = new();

    public SettingsService(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(AppDataDirectory, "settings.json");
    }

    /// <summary>테스트 프로필(--test-profile)이 지정되면 설정·DB·로그를 이 폴더에 둔다.</summary>
    public static string? AppDataDirectoryOverride { get; set; }

    public static string AppDataDirectory =>
        AppDataDirectoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuadExplorer");

    public string FilePath { get; }

    public AppSettings Current { get; private set; } = new();

    /// <summary>설정 로드. 파일이 없거나 손상되면 기본값을 쓰고 손상 파일은 .bad로 보관한다.</summary>
    public AppSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    AppSettings? s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    Current = Sanitize(s ?? new AppSettings());
                    return Current;
                }
            }
            catch (Exception)
            {
                try
                {
                    File.Copy(FilePath, FilePath + ".bad", true);
                }
                catch (Exception)
                {
                    // 백업 실패는 무시
                }
            }
            Current = Sanitize(new AppSettings());
            return Current;
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception)
            {
                // 설정 저장 실패로 앱이 종료되면 안 된다.
            }
        }
    }

    /// <summary>모든 설정을 기본값으로 되돌리고 저장한다.</summary>
    public AppSettings Reset()
    {
        lock (_gate)
        {
            Current = Sanitize(new AppSettings());
        }
        Save();
        return Current;
    }

    public static AppSettings Sanitize(AppSettings s)
    {
        s.Panels ??= new();
        while (s.Panels.Count < 4) s.Panels.Add(new PanelSettings());
        if (s.Panels.Count > 4) s.Panels.RemoveRange(4, s.Panels.Count - 4);
        for (int i = 0; i < s.Panels.Count; i++)
        {
            s.Panels[i] ??= new PanelSettings();
            if (!Enum.IsDefined(typeof(SortField), s.Panels[i].SortField) || s.Panels[i].SortField == SortField.Path)
                s.Panels[i].SortField = SortField.Name;
        }
        s.Favorites ??= new();
        s.Favorites.RemoveAll(f => f == null || string.IsNullOrWhiteSpace(f.Path));
        s.ColumnRatio = Clamp(s.ColumnRatio, 0.1, 0.9, 0.5);
        s.RowRatio = Clamp(s.RowRatio, 0.1, 0.9, 0.5);
        s.TreeWidth = Clamp(s.TreeWidth, 120, 800, AppSettings.DefaultTreeWidth);
        s.WindowWidth = Clamp(s.WindowWidth, 480, 20000, 1280);
        s.WindowHeight = Clamp(s.WindowHeight, 320, 20000, 800);
        if (s.ActivePanel < 0 || s.ActivePanel > 3) s.ActivePanel = 0;
        return s;
    }

    private static double Clamp(double v, double min, double max, double fallback)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
        return Math.Min(max, Math.Max(min, v));
    }
}
