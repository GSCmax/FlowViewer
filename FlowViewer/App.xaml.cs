using System.Windows;
using Microsoft.Win32;

namespace FlowViewer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string path;
        if (e.Args.Length > 0)
        {
            path = e.Args[0];
        }
        else
        {
            var picker = new OpenFileDialog
            {
                Title = "选择图片压缩包",
                Filter = "压缩包 (*.zip;*.rar)|*.zip;*.rar|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (picker.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
            path = picker.FileName;
        }

        MainWindow = new MainWindow(path);
        MainWindow.Show();
    }
}
