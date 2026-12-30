using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using QuadExplorer.Models;
using QuadExplorer.Services;

namespace QuadExplorer.Dialogs;

/// <summary>덮어쓰기 확인: 덮어쓰기 / 건너뛰기 / 둘 다 유지 / 취소.</summary>
public partial class ConflictDialog : Window
{
    private ConflictAction _action = ConflictAction.Cancel;

    public ConflictDialog(ConflictInfo info)
    {
        InitializeComponent();
        NameText.Text = Path.GetFileName(info.DestinationPath);
        SourceText.Text = Describe(info.SourcePath, info.SourceSize, info.SourceModified);
        TargetText.Text = Describe(info.DestinationPath, info.DestinationSize, info.DestinationModified);
    }

    private static string Describe(string path, long? size, DateTime? time)
    {
        string s = size.HasValue ? FileItem.FormatSizeHuman(size.Value) : "크기 알 수 없음";
        string t = time.HasValue ? time.Value.ToString("yyyy-MM-dd HH:mm:ss") : "날짜 알 수 없음";
        return $"{path}\n{s} · {t}";
    }

    public static ConflictDecision Ask(Window? owner, ConflictInfo info)
    {
        var dlg = new ConflictDialog(info) { Owner = owner != null && owner.IsVisible ? owner : null };
        if (dlg.Owner == null) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        return new ConflictDecision(dlg._action, dlg.ApplyAllBox.IsChecked == true);
    }

    private void Close(ConflictAction a)
    {
        _action = a;
        DialogResult = true;
    }

    private void OnOverwrite(object sender, RoutedEventArgs e) => Close(ConflictAction.Overwrite);
    private void OnSkip(object sender, RoutedEventArgs e) => Close(ConflictAction.Skip);
    private void OnKeepBoth(object sender, RoutedEventArgs e) => Close(ConflictAction.KeepBoth);
    private void OnCancel(object sender, RoutedEventArgs e) => Close(ConflictAction.Cancel);

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.CheckBox) DragMove();
    }
}
