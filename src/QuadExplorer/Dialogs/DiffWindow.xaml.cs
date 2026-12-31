using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using QuadExplorer.Services;

namespace QuadExplorer.Dialogs;

/// <summary>나란히 보기 텍스트 비교(읽기 전용). F7 / Shift+F7로 차이 이동.</summary>
public partial class DiffWindow : Window
{
    private readonly CancellationTokenSource _cts = new();
    private readonly List<int> _blockStarts = new();
    private int _currentBlock = -1;

    public DiffWindow(string leftPath, string rightPath)
    {
        InitializeComponent();
        LeftHeader.Text = leftPath;
        RightHeader.Text = rightPath;
        Loaded += async (_, _) => await LoadAsync(leftPath, rightPath);
        PreviewKeyDown += OnKey;
    }

    public static void Open(Window? owner, string left, string right)
    {
        var w = new DiffWindow(left, right) { Owner = owner != null && owner.IsVisible ? owner : null };
        if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Show();
    }

    private async Task LoadAsync(string left, string right)
    {
        FileDiffDocument doc;
        try
        {
            doc = await Task.Run(() => FileDiffService.Load(left, right, _cts.Token), _cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ShowMessage("파일을 비교할 수 없습니다: " + PathUtil.DescribeError(ex));
            return;
        }
        if (doc.IsBinary || doc.TooManyLines)
        {
            SummaryText.Text = doc.Message;
            ShowMessage(doc.Message ?? string.Empty);
            return;
        }
        LeftHeader.Text = $"{doc.LeftPath}  ·  {doc.LeftEncoding}";
        RightHeader.Text = $"{doc.RightPath}  ·  {doc.RightEncoding}";
        var rows = new List<DiffLineView>(doc.Lines.Count);
        bool inDiff = false;
        for (int i = 0; i < doc.Lines.Count; i++)
        {
            DiffLine l = doc.Lines[i];
            bool d = l.Kind != DiffLineKind.Same;
            if (d && !inDiff) _blockStarts.Add(i);
            inDiff = d;
            rows.Add(new DiffLineView(l));
        }
        Lines.ItemsSource = rows;
        SummaryText.Text = doc.DifferenceCount == 0
            ? (doc.Message ?? "차이 없음")
            : $"차이 {doc.DifferenceCount:N0}곳 · 왼쪽 {CountLines(doc, true):N0}줄 / 오른쪽 {CountLines(doc, false):N0}줄 — F7 다음 차이, Shift+F7 이전 차이";
        if (_blockStarts.Count > 0) GoToBlock(0);
    }

    private static int CountLines(FileDiffDocument doc, bool left)
    {
        int n = 0;
        foreach (DiffLine l in doc.Lines) if ((left ? l.LeftNo : l.RightNo) != null) n++;
        return n;
    }

    private void ShowMessage(string text)
    {
        MessageText.Text = text;
        MessageText.Visibility = Visibility.Visible;
        Lines.Visibility = Visibility.Collapsed;
    }

    private void GoToBlock(int index)
    {
        if (_blockStarts.Count == 0) return;
        index = Math.Max(0, Math.Min(_blockStarts.Count - 1, index));
        _currentBlock = index;
        int row = _blockStarts[index];
        Lines.SelectedIndex = row;
        Lines.ScrollIntoView(Lines.Items[Math.Min(Lines.Items.Count - 1, row + 10)]);
        Lines.ScrollIntoView(Lines.Items[Math.Max(0, row - 3)]);
    }

    private void OnNext(object sender, RoutedEventArgs e) => GoToBlock(_currentBlock + 1);
    private void OnPrev(object sender, RoutedEventArgs e) => GoToBlock(_currentBlock - 1);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F7)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) GoToBlock(_currentBlock - 1);
            else GoToBlock(_currentBlock + 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _cts.Cancel();
        base.OnClosing(e);
    }
}

/// <summary>차이 한 행의 표시용 래퍼(줄 안 변경 구간 분리).</summary>
public sealed class DiffLineView
{
    private static Brush? s_changed, s_leftOnly, s_rightOnly, s_empty;

    public DiffLineView(DiffLine line)
    {
        s_changed ??= (Brush)Application.Current.FindResource("DiffChangedBrush");
        s_leftOnly ??= (Brush)Application.Current.FindResource("DiffLeftOnlyBrush");
        s_rightOnly ??= (Brush)Application.Current.FindResource("DiffRightOnlyBrush");
        s_empty ??= (Brush)Application.Current.FindResource("DiffEmptyBrush");
        LeftNo = line.LeftNo?.ToString() ?? string.Empty;
        RightNo = line.RightNo?.ToString() ?? string.Empty;
        string l = Expand(line.LeftText);
        string r = Expand(line.RightText);
        if (line.Kind == DiffLineKind.Changed)
        {
            var (ls, ll, rs, rl) = TextDiff.IntralineRange(l, r);
            LeftPre = l.Substring(0, ls);
            LeftMid = l.Substring(ls, ll);
            LeftPost = l.Substring(ls + ll);
            RightPre = r.Substring(0, rs);
            RightMid = r.Substring(rs, rl);
            RightPost = r.Substring(rs + rl);
            LeftBackground = RightBackground = s_changed;
        }
        else
        {
            LeftPre = l;
            RightPre = r;
            LeftBackground = line.Kind switch
            {
                DiffLineKind.LeftOnly => s_leftOnly,
                DiffLineKind.RightOnly => s_empty,
                _ => Brushes.Transparent,
            };
            RightBackground = line.Kind switch
            {
                DiffLineKind.RightOnly => s_rightOnly,
                DiffLineKind.LeftOnly => s_empty,
                _ => Brushes.Transparent,
            };
        }
        LeftToolTip = l.Length > 120 ? l : null;
        RightToolTip = r.Length > 120 ? r : null;
    }

    private static string Expand(string? s) => s == null ? string.Empty : s.Replace("\t", "    ");

    public string LeftNo { get; }
    public string RightNo { get; }
    public string LeftPre { get; } = string.Empty;
    public string LeftMid { get; } = string.Empty;
    public string LeftPost { get; } = string.Empty;
    public string RightPre { get; } = string.Empty;
    public string RightMid { get; } = string.Empty;
    public string RightPost { get; } = string.Empty;
    public Brush LeftBackground { get; }
    public Brush RightBackground { get; }
    public string? LeftToolTip { get; }
    public string? RightToolTip { get; }
}
