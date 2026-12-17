using System.Windows;

namespace DiskAssistant.App;

public partial class ActionDialog : Window
{
    private ActionDialog(Window owner, string title, string message, string action, bool confirmation)
    {
        InitializeComponent();
        Owner = owner;
        Title = title;
        Heading.Text = title;
        Body.Text = message;
        ConfirmAction.Content = action;
        CancelAction.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
    }
    public static bool Confirm(Window owner, string title, string message, string action) => new ActionDialog(owner, title, message, action, true).ShowDialog() == true;
    public static void Info(Window owner, string title, string message) => new ActionDialog(owner, title, message, "知道了", false).ShowDialog();
    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
