using System.Collections.Generic;

namespace QuadExplorer.Models;

public sealed class AppSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;
    public bool IsMaximized { get; set; }

    public double TreeWidth { get; set; } = DefaultTreeWidth;
    public bool TreeVisible { get; set; } = true;

    /// <summary>왼쪽 패널 열 비율(0.1 ~ 0.9).</summary>
    public double ColumnRatio { get; set; } = 0.5;

    /// <summary>위쪽 패널 행 비율(0.1 ~ 0.9).</summary>
    public double RowRatio { get; set; } = 0.5;

    public int ActivePanel { get; set; }

    public List<PanelSettings> Panels { get; set; } = new();

    public List<FavoriteItem> Favorites { get; set; } = new();

    public bool ShowHidden { get; set; }

    public SortField SearchSortField { get; set; } = SortField.Name;
    public bool SearchSortDescending { get; set; }

    /// <summary>비교 방식: false = 크기+날짜, true = 내용. 비교 켜짐 상태 자체는 저장하지 않는다.</summary>
    public bool CompareByContent { get; set; }

    public const double DefaultTreeWidth = 240;
}

public sealed class PanelSettings
{
    public string? Path { get; set; }
    public SortField SortField { get; set; } = SortField.Name;
    public bool SortDescending { get; set; }
}

public sealed class FavoriteItem
{
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}
