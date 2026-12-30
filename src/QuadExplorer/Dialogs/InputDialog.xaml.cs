using System;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace QuadExplorer.Dialogs;

/// <summary>이름 입력(이름 바꾸기, 새 폴더).</summary>
public partial class InputDialog : Window
{
    private readonly Func<string, string?>? _validate;

    public InputDialog(string title, string prompt, string initial, Func<string, string?>? validate, bool selectStemOnly)
    {
        InitializeComponent();
        _validate = validate;
        TitleText.Text = title;
        Title = title;
        PromptText.Text = prompt;
        PromptText.Visibility = string.IsNullOrEmpty(prompt) ? Visibility.Collapsed : Visibility.Visible;
        InputBox.Text = initial;
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            int stem = selectStemOnly ? Path.GetFileNameWithoutExtension(initial).Length : initial.Length;
            if (stem <= 0) stem = initial.Length;
            InputBox.Select(0, stem);
        };
    }

    public string Value => InputBox.Text.Trim();

    public static string? Ask(Window? owner, string title, string prompt, string initial, Func<string, string?>? validate = null, bool selectStemOnly = false)
    {
        var dlg = new InputDialog(title, prompt, initial, validate, selectStemOnly) { Owner = owner };
        if (owner == null || !owner.IsVisible) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true ? dlg.Value : null;
    }

    private void OnTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        string? err = _validate?.Invoke(InputBox.Text.Trim());
        ErrorText.Text = err ?? string.Empty;
        ErrorText.Visibility = err == null ? Visibility.Collapsed : Visibility.Visible;
        OkButton.IsEnabled = err == null;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        string? err = _validate?.Invoke(Value);
        if (err != null)
        {
            ErrorText.Text = err;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.TextBox) DragMove();
    }
}
