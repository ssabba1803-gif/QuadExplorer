using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using QuadExplorer.Models;
using QuadExplorer.Services;

namespace QuadExplorer.Dialogs;

/// <summary>파일 작업 진행률(모덜리스). 다른 패널은 계속 사용할 수 있다.</summary>
public partial class ProgressWindow : Window
{
    private readonly CancellationTokenSource _cts;
    private bool _finished;

    public ProgressWindow(string title, CancellationTokenSource cts)
    {
        InitializeComponent();
        _cts = cts;
        TitleText.Text = title + " 중…";
        Title = title;
        CountText.Text = "준비 중…";
    }

    public void Update(OperationProgress p)
    {
        CurrentText.Text = p.CurrentItem;
        double ratio;
        if (p.TotalBytes > 0) ratio = Math.Min(1.0, (double)p.ProcessedBytes / p.TotalBytes);
        else if (p.TotalItems > 0) ratio = Math.Min(1.0, (double)p.ProcessedItems / p.TotalItems);
        else ratio = 0;
        Bar.Value = ratio * 1000;
        string bytes = p.TotalBytes > 0 ? $" · {FileItem.FormatSizeHuman(p.ProcessedBytes)} / {FileItem.FormatSizeHuman(p.TotalBytes)}" : string.Empty;
        CountText.Text = $"{p.ProcessedItems:N0} / {p.TotalItems:N0}개{bytes}";
    }

    public void Finish()
    {
        _finished = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _cts.Cancel();
        CancelButton.IsEnabled = false;
        TitleText.Text = "취소하는 중…";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_finished)
        {
            // 창을 닫으면 작업을 취소한다(작업 완료 후 자동으로 닫힘).
            _cts.Cancel();
            e.Cancel = true;
            CancelButton.IsEnabled = false;
            TitleText.Text = "취소하는 중…";
        }
        base.OnClosing(e);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
