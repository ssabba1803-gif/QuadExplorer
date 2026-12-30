using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using QuadExplorer.Services;

namespace QuadExplorer.Dialogs;

/// <summary>실패한 파일과 오류 원인 목록.</summary>
public partial class ErrorListWindow : Window
{
    private readonly IReadOnlyList<OperationError> _errors;

    public ErrorListWindow(string title, IReadOnlyList<OperationError> errors)
    {
        InitializeComponent();
        _errors = errors;
        TitleText.Text = $"{title}: {errors.Count:N0}개 항목을 처리하지 못했습니다";
        List.ItemsSource = errors;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        string text = string.Join("\r\n", _errors.Select(x => $"{x.Path}\t{x.Message}"));
        Interop.ClipboardHelper.TrySetText(text);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
