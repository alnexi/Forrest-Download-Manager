using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Forrest.Core.Ipc;
using Forrest.Installer.Core;
using Microsoft.Win32;

namespace Forrest.Installer.Services;

public sealed record InstallOptions(
    string InstallDirectory,
    bool CreateDesktopShortcut,
    bool CreateStartMenuShortcut,
    bool RegisterBrowserHost,
    bool LaunchAfterInstall);

public sealed record InstallStepProgress(int Percent, string StatusText, string DetailText = "");

public static class WindowsSetupOperations
{
    private const string UninstallRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ForrestDownloadManager";
    private const string EmbeddedZipResourceName = "Forrest.Installer.Payload.payload.zip";
    private const string EmbeddedHashResourceName = "Forrest.Installer.Payload.payload.sha256";

    public static string GetDefaultInstallDirectory()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return Path.Combine(programFiles, "Forrest");
    }

    public static string GetDesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Forrest Download Manager.lnk");

    public static string GetStartMenuShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Forrest Download Manager.lnk");

    public static string ResolveExistingInstallDirectory()
    {
        using RegistryKey? hklm = Registry.LocalMachine.OpenSubKey(UninstallRegistryKeyPath, writable: false);
        if (hklm?.GetValue("InstallLocation") is string regLoc && !string.IsNullOrWhiteSpace(regLoc))
        {
            return regLoc;
        }

        string? procDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(procDir))
        {
            return procDir;
        }

        return GetDefaultInstallDirectory();
    }

    public static void Install(
        InstallOptions options,
        IProgress<InstallStepProgress> progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.InstallDirectory);

        string installDir = Path.GetFullPath(options.InstallDirectory.Trim());
        if (!UninstallSafetyGuard.IsSafeInstallDirectory(installDir))
        {
            throw new InvalidOperationException($"Cannot install into protected system or user data directory '{installDir}'.");
        }

        progress.Report(new InstallStepProgress(8, "Stopping running Forrest processes..."));
        StopRunningForrestProcesses();
        ct.ThrowIfCancellationRequested();

        progress.Report(new InstallStepProgress(18, "Verifying offline payload integrity (SHA-256)..."));
        (Stream zipStream, string expectedSha256) = OpenOfflinePayload();
        long extractedBytes = 0;

        using (zipStream)
        {
            PayloadVerifier.EnsureValidSha256(zipStream, expectedSha256);
            ct.ThrowIfCancellationRequested();

            progress.Report(new InstallStepProgress(28, "Extracting Forrest Download Manager files..."));
            var extractProgress = new Progress<ExtractionProgress>(ep =>
            {
                if (ep.TotalEntries <= 0) return;
                int pct = 28 + (int)Math.Round(ep.CompletedEntries * 46.0 / ep.TotalEntries);
                progress.Report(new InstallStepProgress(
                    Math.Clamp(pct, 28, 74),
                    $"Extracting files ({ep.CompletedEntries}/{ep.TotalEntries})...",
                    ep.CurrentEntry));
            });

            SafeArchiveExtractor.ExtractZipSafely(zipStream, installDir, extractProgress, ct);
        }

        extractedBytes = ComputeDirectorySizeBytes(installDir);

        progress.Report(new InstallStepProgress(78, "Installing uninstaller (Uninstall.exe)..."));
        string uninstallExePath = Path.Combine(installDir, "Uninstall.exe");
        CopySelfAsUninstaller(uninstallExePath);

        string appExePath = Path.Combine(installDir, "Forrest.App.exe");
        string iconPath = Path.Combine(installDir, "Assets", "Forrest.ico");
        if (!File.Exists(iconPath) && File.Exists(appExePath))
        {
            iconPath = appExePath;
        }

        if (options.CreateDesktopShortcut || options.CreateStartMenuShortcut)
        {
            progress.Report(new InstallStepProgress(84, "Creating Windows shortcuts..."));
            if (options.CreateDesktopShortcut && File.Exists(appExePath))
            {
                CreateShortcut(GetDesktopShortcutPath(), appExePath, iconPath, "Forrest Download Manager");
            }

            if (options.CreateStartMenuShortcut && File.Exists(appExePath))
            {
                CreateShortcut(GetStartMenuShortcutPath(), appExePath, iconPath, "Forrest Download Manager");
            }

            RefreshShellIcons();
        }

        progress.Report(new InstallStepProgress(90, "Registering Forrest Download Manager in Windows Installed Apps..."));
        int estimatedKb = (int)Math.Clamp(extractedBytes / 1024L, 1024, int.MaxValue);
        WriteInstalledAppsRegistryEntry(installDir, uninstallExePath, iconPath, estimatedKb);

        if (options.RegisterBrowserHost)
        {
            progress.Report(new InstallStepProgress(95, "Registering Native Messaging Host for Chrome, Edge, Brave & Firefox..."));
            string nativeHostExePath = Path.Combine(installDir, "Forrest.NativeHost.exe");
            if (File.Exists(nativeHostExePath))
            {
                var regService = new BrowserHostRegistrationService();
                regService.Register(nativeHostExePath, [BrowserHostRegistrationService.DefaultChromiumExtensionId]);
            }
        }

        progress.Report(new InstallStepProgress(100, "Installation complete.", installDir));
    }

    public static void Uninstall(string installDir, IProgress<InstallStepProgress> progress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDir);
        string fullInstallDir = Path.GetFullPath(installDir.Trim());

        if (!UninstallSafetyGuard.IsSafeInstallDirectory(fullInstallDir))
        {
            throw new InvalidOperationException($"Refusing to uninstall from protected path '{fullInstallDir}'.");
        }

        progress.Report(new InstallStepProgress(15, "Stopping running Forrest processes..."));
        StopRunningForrestProcesses();

        progress.Report(new InstallStepProgress(35, "Removing Desktop and Start Menu shortcuts..."));
        TryDeleteFileIfExists(GetDesktopShortcutPath());
        TryDeleteFileIfExists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            "Forrest Download Manager.lnk"));
        TryDeleteFileIfExists(GetStartMenuShortcutPath());
        TryDeleteFileIfExists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "Forrest Download Manager.lnk"));
        RefreshShellIcons();

        progress.Report(new InstallStepProgress(55, "Unregistering Browser Native Messaging Host..."));
        try
        {
            new BrowserHostRegistrationService().Unregister();
        }
        catch
        {
            // Continue uninstallation cleanly
        }

        progress.Report(new InstallStepProgress(70, "Removing Windows Installed Apps entry..."));
        Registry.LocalMachine.DeleteSubKeyTree(UninstallRegistryKeyPath, throwOnMissingSubKey: false);

        progress.Report(new InstallStepProgress(85, "Removing installed application files (preserving user data)..."));
        string? selfExe = Environment.ProcessPath;
        if (Directory.Exists(fullInstallDir))
        {
            foreach (string file in Directory.GetFiles(fullInstallDir, "*", SearchOption.AllDirectories))
            {
                if (!string.IsNullOrWhiteSpace(selfExe) &&
                    string.Equals(Path.GetFullPath(file), Path.GetFullPath(selfExe), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                UninstallSafetyGuard.AssertSafeToDelete(fullInstallDir, file);
                TryDeleteFileIfExists(file);
            }

            foreach (string subDir in Directory.GetDirectories(fullInstallDir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                UninstallSafetyGuard.AssertSafeToDelete(fullInstallDir, subDir);
                TryDeleteEmptyOrCleanupDir(subDir);
            }
        }

        progress.Report(new InstallStepProgress(100, "Uninstall complete. Local database and downloads preserved.", fullInstallDir));
    }

    public static void ScheduleSelfCleanup(string installDir)
    {
        string? selfExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe))
        {
            return;
        }

        string fullInstallDir = Path.GetFullPath(installDir);
        string fullSelfExe = Path.GetFullPath(selfExe);
        if (!UninstallSafetyGuard.IsSafeInstallDirectory(fullInstallDir))
        {
            return;
        }

        UninstallSafetyGuard.AssertSafeToDelete(fullInstallDir, fullSelfExe);

        string cmdArgs = $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{fullSelfExe}\" & rmdir \"{fullInstallDir}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", cmdArgs)
        {
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = false
        });
    }

    public static void LaunchApplicationDeElevated(string exePath)
    {
        if (!File.Exists(exePath))
        {
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exePath}\"")
        {
            UseShellExecute = true
        });
    }

    private static (Stream ZipStream, string ExpectedSha256) OpenOfflinePayload()
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        Stream? zipStream = asm.GetManifestResourceStream(EmbeddedZipResourceName);
        Stream? hashStream = asm.GetManifestResourceStream(EmbeddedHashResourceName);

        if (zipStream is not null && hashStream is not null)
        {
            using var reader = new StreamReader(hashStream);
            return (zipStream, reader.ReadToEnd());
        }

        zipStream?.Dispose();
        hashStream?.Dispose();

        // Fallback for local side-by-side developer testing before single-file publish
        string baseDir = AppContext.BaseDirectory;
        string localZip = Path.Combine(baseDir, "Payload", "payload.zip");
        string localHash = Path.Combine(baseDir, "Payload", "payload.sha256");
        if (File.Exists(localZip) && File.Exists(localHash))
        {
            return (File.OpenRead(localZip), File.ReadAllText(localHash));
        }

        throw new FileNotFoundException(
            "Embedded offline payload was not found. Package the installer via build-installer.ps1 first.");
    }

    private static void StopRunningForrestProcesses()
    {
        int currentPid = Environment.ProcessId;
        foreach (string procName in new[] { "Forrest.App", "Forrest.NativeHost" })
        {
            foreach (Process proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if (proc.Id == currentPid) continue;
                    if (proc.MainWindowHandle != 0)
                    {
                        proc.CloseMainWindow();
                        proc.WaitForExit(1500);
                    }

                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Ignore inaccessible or already-exited processes
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
    }

    private static void CopySelfAsUninstaller(string destinationPath)
    {
        string? selfPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfPath) || !File.Exists(selfPath))
        {
            return;
        }

        if (string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(destinationPath), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        File.Copy(selfPath, destinationPath, overwrite: true);
    }

    private static void WriteInstalledAppsRegistryEntry(
        string installDir,
        string uninstallExePath,
        string iconPath,
        int estimatedSizeKb)
    {
        using RegistryKey? key = Registry.LocalMachine.CreateSubKey(UninstallRegistryKeyPath, writable: true);
        if (key is null)
        {
            throw new InvalidOperationException($"Failed to create HKLM\\{UninstallRegistryKeyPath}.");
        }

        key.SetValue("DisplayName", "Forrest Download Manager", RegistryValueKind.String);
        key.SetValue("DisplayVersion", "1.0.0", RegistryValueKind.String);
        key.SetValue("Publisher", "Ali Nematollahi", RegistryValueKind.String);
        key.SetValue("DisplayIcon", iconPath, RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninstallExePath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{uninstallExePath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", estimatedSizeKb, RegistryValueKind.DWord);
    }

    private static void CreateShortcut(string shortcutPath, string targetExePath, string iconPath, string description)
    {
        string? dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            throw new InvalidOperationException("WScript.Shell COM object is unavailable.");
        }

        object shell = Activator.CreateInstance(shellType)
            ?? throw new InvalidOperationException("Failed to instantiate WScript.Shell.");
        try
        {
            object shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                [shortcutPath])!;
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [targetExePath]);
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [Path.GetDirectoryName(targetExePath) ?? string.Empty]);
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [$"{iconPath},0"]);
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, [description]);
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);

            Marshal.FinalReleaseComObject(shortcut);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static long ComputeDirectorySizeBytes(string directory)
    {
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    private static void TryDeleteFileIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore locked cleanup errors
        }
    }

    private static void TryDeleteEmptyOrCleanupDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
            }
        }
        catch
        {
            // Ignore non-empty or locked dirs
        }
    }

    private static void RefreshShellIcons() =>
        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
