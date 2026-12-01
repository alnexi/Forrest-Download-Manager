using System.Windows;
using Forrest.Installer.Core;

namespace Forrest.Installer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isUninstall = InstallerModeDetector.IsUninstallMode(Environment.ProcessPath, e.Args);
        var window = new MainWindow(isUninstall);
        MainWindow = window;
        window.Show();
    }
}
