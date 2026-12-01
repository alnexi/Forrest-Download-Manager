using System.IO;
using System.Windows;
using System.Windows.Input;
using Forrest.Installer.Services;
using Microsoft.Win32;

namespace Forrest.Installer;

public partial class MainWindow : Window
{
    private enum WizardState
    {
        InstallWelcome,
        InstallRunning,
        InstallFailed,
        InstallDone,
        UninstallConfirm,
        UninstallRunning,
        UninstallDone
    }

    private readonly bool _isUninstallMode;
    private readonly CancellationTokenSource _cts = new();
    private WizardState _state;
    private string _activeInstallDir;
    private bool _scheduleUninstallSelfDelete;

    public MainWindow(bool isUninstallMode)
    {
        _isUninstallMode = isUninstallMode;
        InitializeComponent();

        if (_isUninstallMode)
        {
            _activeInstallDir = WindowsSetupOperations.ResolveExistingInstallDirectory();
            ModeBadgeText.Text = "Uninstaller";
            UninstallTargetText.Text = $"Installed location: {_activeInstallDir}";
            SetState(WizardState.UninstallConfirm);
        }
        else
        {
            _activeInstallDir = WindowsSetupOperations.GetDefaultInstallDirectory();
            InstallPathBox.Text = _activeInstallDir;
            SetState(WizardState.InstallWelcome);
        }

        Closed += (_, _) =>
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
            _cts.Dispose();

            if (_scheduleUninstallSelfDelete)
            {
                WindowsSetupOperations.ScheduleSelfCleanup(_activeInstallDir);
            }
        };
    }

    private void SetState(WizardState state)
    {
        _state = state;

        InstallStep1Panel.Visibility = state == WizardState.InstallWelcome ? Visibility.Visible : Visibility.Collapsed;
        InstallStep2Panel.Visibility = state is WizardState.InstallRunning or WizardState.InstallFailed ? Visibility.Visible : Visibility.Collapsed;
        InstallStep3Panel.Visibility = state == WizardState.InstallDone ? Visibility.Visible : Visibility.Collapsed;

        UninstallConfirmPanel.Visibility = state == WizardState.UninstallConfirm ? Visibility.Visible : Visibility.Collapsed;
        UninstallProgressPanel.Visibility = state == WizardState.UninstallRunning ? Visibility.Visible : Visibility.Collapsed;
        UninstallDonePanel.Visibility = state == WizardState.UninstallDone ? Visibility.Visible : Visibility.Collapsed;

        FooterPrimaryButton.Style = state == WizardState.UninstallConfirm
            ? (Style)FindResource("DangerPillButtonStyle")
            : (Style)FindResource("PrimaryPillButtonStyle");

        switch (state)
        {
            case WizardState.InstallWelcome:
                FooterSecondaryButton.Content = "Cancel";
                FooterSecondaryButton.Visibility = Visibility.Visible;
                FooterSecondaryButton.IsEnabled = true;
                FooterPrimaryButton.Content = "Install Now";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = true;
                break;

            case WizardState.InstallRunning:
                FooterSecondaryButton.Visibility = Visibility.Collapsed;
                FooterPrimaryButton.Content = "Installing...";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = false;
                ChromeCloseButton.IsEnabled = false;
                break;

            case WizardState.InstallFailed:
                FooterSecondaryButton.Visibility = Visibility.Collapsed;
                FooterPrimaryButton.Content = "Close";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = true;
                ChromeCloseButton.IsEnabled = true;
                break;

            case WizardState.InstallDone:
                FooterSecondaryButton.Visibility = Visibility.Collapsed;
                FooterPrimaryButton.Content = "Finish";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = true;
                ChromeCloseButton.IsEnabled = true;
                break;

            case WizardState.UninstallConfirm:
                FooterSecondaryButton.Content = "Cancel";
                FooterSecondaryButton.Visibility = Visibility.Visible;
                FooterSecondaryButton.IsEnabled = true;
                FooterPrimaryButton.Content = "Uninstall Forrest";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = true;
                break;

            case WizardState.UninstallRunning:
                FooterSecondaryButton.Visibility = Visibility.Collapsed;
                FooterPrimaryButton.Content = "Uninstalling...";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = false;
                ChromeCloseButton.IsEnabled = false;
                break;

            case WizardState.UninstallDone:
                FooterSecondaryButton.Visibility = Visibility.Collapsed;
                FooterPrimaryButton.Content = "Close";
                FooterPrimaryButton.Visibility = Visibility.Visible;
                FooterPrimaryButton.IsEnabled = true;
                ChromeCloseButton.IsEnabled = true;
                break;
        }
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void OnMinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        if (_state is WizardState.InstallRunning or WizardState.UninstallRunning)
        {
            return;
        }

        Close();
    }

    private void OnInstallLocationModeChanged(object sender, RoutedEventArgs e)
    {
        if (InstallPathBox is null || BrowseFolderButton is null) return;

        bool custom = CustomRadio.IsChecked == true;
        BrowseFolderButton.IsEnabled = custom;
        if (!custom)
        {
            _activeInstallDir = WindowsSetupOperations.GetDefaultInstallDirectory();
            InstallPathBox.Text = _activeInstallDir;
        }
    }

    private void OnBrowseInstallFolderClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose Forrest Download Manager Install Folder",
            InitialDirectory = _activeInstallDir
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _activeInstallDir = dialog.FolderName;
            InstallPathBox.Text = _activeInstallDir;
        }
    }

    private void OnSecondaryActionClicked(object sender, RoutedEventArgs e) => Close();

    private async void OnPrimaryActionClicked(object sender, RoutedEventArgs e)
    {
        switch (_state)
        {
            case WizardState.InstallWelcome:
                await RunInstallWorkflowAsync();
                break;

            case WizardState.InstallFailed:
                Close();
                break;

            case WizardState.InstallDone:
                if (LaunchAfterInstallCheck.IsChecked == true)
                {
                    string appExe = Path.Combine(_activeInstallDir, "Forrest.App.exe");
                    WindowsSetupOperations.LaunchApplicationDeElevated(appExe);
                }
                Close();
                break;

            case WizardState.UninstallConfirm:
                await RunUninstallWorkflowAsync();
                break;

            case WizardState.UninstallDone:
                Close();
                break;
        }
    }

    private async Task RunInstallWorkflowAsync()
    {
        _activeInstallDir = InstallPathBox.Text.Trim();
        var options = new InstallOptions(
            _activeInstallDir,
            DesktopShortcutCheck.IsChecked == true,
            StartMenuShortcutCheck.IsChecked == true,
            RegisterBrowserHostCheck.IsChecked == true,
            LaunchAfterInstallCheck.IsChecked == true);

        InstallErrorCard.Visibility = Visibility.Collapsed;
        SetState(WizardState.InstallRunning);
        UpdateInstallBar(4, "Initializing installation...", string.Empty);

        var progress = new Progress<InstallStepProgress>(p =>
            UpdateInstallBar(p.Percent, p.StatusText, p.DetailText));

        try
        {
            await Task.Run(() => WindowsSetupOperations.Install(options, progress, _cts.Token), _cts.Token);

            InstalledSummaryText.Text = $"Forrest Download Manager has been installed to:\n{_activeInstallDir}";
            string extFolder = Path.Combine(_activeInstallDir, "Extension");
            ExtensionNoteText.Text =
                $"To load the browser extension in Chrome, Edge, or Brave, enable Developer mode on chrome://extensions, click Load unpacked, and choose:\n{extFolder}\n(For Firefox, select manifest.firefox.json on about:debugging.)";
            SetState(WizardState.InstallDone);
        }
        catch (Exception ex)
        {
            InstallStepStatusText.Text = "Installation failed.";
            InstallErrorText.Text = ex.Message;
            InstallErrorCard.Visibility = Visibility.Visible;
            SetState(WizardState.InstallFailed);
        }
    }

    private async Task RunUninstallWorkflowAsync()
    {
        SetState(WizardState.UninstallRunning);
        UpdateUninstallBar(8, "Preparing uninstall...");

        var progress = new Progress<InstallStepProgress>(p =>
            UpdateUninstallBar(p.Percent, p.StatusText));

        try
        {
            await Task.Run(() => WindowsSetupOperations.Uninstall(_activeInstallDir, progress));
            _scheduleUninstallSelfDelete = true;
            SetState(WizardState.UninstallDone);
        }
        catch (Exception ex)
        {
            UninstallStatusText.Text = $"Uninstall encountered an error: {ex.Message}";
            SetState(WizardState.UninstallDone);
        }
    }

    private void UpdateInstallBar(int percent, string status, string detail)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        double trackWidth = InstallProgressTrack.ActualWidth > 0 ? InstallProgressTrack.ActualWidth : 608.0;
        InstallProgressFill.Width = trackWidth * (clamped / 100.0);
        InstallPercentText.Text = $"{clamped}%";
        InstallStepStatusText.Text = status;
        InstallStepDetailText.Text = detail;
    }

    private void UpdateUninstallBar(int percent, string status)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        double trackWidth = UninstallProgressTrack.ActualWidth > 0 ? UninstallProgressTrack.ActualWidth : 608.0;
        UninstallProgressFill.Width = trackWidth * (clamped / 100.0);
        UninstallStatusText.Text = status;
    }
}
