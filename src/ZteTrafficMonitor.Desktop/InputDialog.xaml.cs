using System.Windows;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop;

/// <summary>Simple one-line text input dialog (rename device, set quota).</summary>
public partial class InputDialog : Window
{
    public InputDialog(string title, string prompt, string initial)
    {
        InitializeComponent();
        Title = title;
        FlowDirection = Loc.Flow;
        PromptText.Text = prompt;
        InputBox.Text = initial;
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    public string Value => InputBox.Text;

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    /// <summary>Shows the dialog; returns null when cancelled.</summary>
    public static string? Ask(string title, string prompt, string initial)
    {
        var dialog = new InputDialog(title, prompt, initial) { Owner = Application.Current.MainWindow is { IsVisible: true } w ? w : null };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }
}
