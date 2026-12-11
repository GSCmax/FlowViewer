using System.Windows;

namespace FlowViewer;

public partial class PasswordDialog : Window
{
    public PasswordDialog(string archiveName, string message)
    {
        InitializeComponent();
        ArchiveName.Text = archiveName;
        ArchiveName.ToolTip = archiveName;
        Prompt.Text = message;
        SourceInitialized += (_, _) => MainWindow.UseDarkTitleBar(this);
        Loaded += (_, _) => Password.Focus();
    }

    public string EnteredPassword { get; private set; } = "";

    private void Accept(object sender, RoutedEventArgs e)
    {
        EnteredPassword = Password.Password;
        Password.Clear();
        DialogResult = true;
    }
}
