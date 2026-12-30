using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace QuadExplorer.Views;

/// <summary>TextBlock에서 검색어와 일치하는 부분을 강조 표시하는 첨부 속성.</summary>
public static class Highlight
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Highlight), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty QueryProperty = DependencyProperty.RegisterAttached(
        "Query", typeof(string), typeof(Highlight), new PropertyMetadata(null, OnChanged));

    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? value) => d.SetValue(TextProperty, value);
    public static string? GetQuery(DependencyObject d) => (string?)d.GetValue(QueryProperty);
    public static void SetQuery(DependencyObject d, string? value) => d.SetValue(QueryProperty, value);

    private static Brush? s_brush;

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        string text = GetText(tb) ?? string.Empty;
        string? query = GetQuery(tb)?.Trim();
        tb.Inlines.Clear();
        if (string.IsNullOrEmpty(query))
        {
            tb.Inlines.Add(new Run(text));
            return;
        }
        s_brush ??= Application.Current?.TryFindResource("HighlightTextBrush") as Brush ?? Brushes.Gold;
        int pos = 0;
        while (pos < text.Length)
        {
            int idx = text.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                tb.Inlines.Add(new Run(text.Substring(pos)));
                break;
            }
            if (idx > pos) tb.Inlines.Add(new Run(text.Substring(pos, idx - pos)));
            tb.Inlines.Add(new Run(text.Substring(idx, query.Length)) { Foreground = s_brush, FontWeight = FontWeights.SemiBold });
            pos = idx + query.Length;
        }
    }
}
