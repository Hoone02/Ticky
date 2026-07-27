using Microsoft.Win32;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TickySetup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new InstallerForm());
    }
}

internal sealed class InstallerForm : Form
{
    private const string AppName = "Ticky";
    private const string StartupValueName = "Ticky";
    private const string LegacyStartupValueName = "TodoListLight";
    private const string PayloadResourceName = "Ticky-win-x64.zip";

    private readonly TextBox _installPathTextBox = new();
    private readonly Button _browseButton = new();
    private readonly Button _installButton = new();
    private readonly Button _cancelButton = new();
    private readonly ProgressBar _progressBar = new();
    private readonly Label _statusLabel = new();
    private readonly CheckBox _startupCheckBox = new();
    private readonly CheckBox _launchCheckBox = new();

    private bool _isInstalling;

    public InstallerForm()
    {
        Text = "Ticky Setup";
        Width = 560;
        Height = 330;
        MinimumSize = new Size(520, 320);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Font = new Font("Malgun Gothic", 9F);

        BuildLayout();
    }

    private void BuildLayout()
    {
        var titleLabel = new Label
        {
            Text = "Ticky 설치",
            Font = new Font(Font.FontFamily, 16F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(24, 22)
        };

        var descriptionLabel = new Label
        {
            Text = "설치 위치를 선택한 뒤 설치를 시작하세요.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Location = new Point(27, 58)
        };

        var pathLabel = new Label
        {
            Text = "설치 위치",
            AutoSize = true,
            Location = new Point(27, 96)
        };

        _installPathTextBox.Location = new Point(30, 119);
        _installPathTextBox.Width = 390;
        _installPathTextBox.Text = GetDefaultInstallDirectory();
        _installPathTextBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _browseButton.Text = "찾아보기...";
        _browseButton.Location = new Point(430, 117);
        _browseButton.Size = new Size(90, 28);
        _browseButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _browseButton.Click += BrowseButton_Click;

        _startupCheckBox.Text = "Windows 시작 시 Ticky 자동 실행";
        _startupCheckBox.Checked = true;
        _startupCheckBox.AutoSize = true;
        _startupCheckBox.Location = new Point(30, 158);

        _launchCheckBox.Text = "설치 완료 후 Ticky 실행";
        _launchCheckBox.Checked = true;
        _launchCheckBox.AutoSize = true;
        _launchCheckBox.Location = new Point(30, 184);

        _progressBar.Location = new Point(30, 218);
        _progressBar.Size = new Size(490, 18);
        _progressBar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _statusLabel.Text = "설치 준비 완료";
        _statusLabel.AutoEllipsis = true;
        _statusLabel.Location = new Point(30, 243);
        _statusLabel.Size = new Size(490, 20);
        _statusLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _installButton.Text = "설치";
        _installButton.Location = new Point(344, 265);
        _installButton.Size = new Size(84, 30);
        _installButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _installButton.Click += InstallButton_Click;

        _cancelButton.Text = "취소";
        _cancelButton.Location = new Point(436, 265);
        _cancelButton.Size = new Size(84, 30);
        _cancelButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _cancelButton.Click += (_, _) => Close();

        Controls.AddRange([
            titleLabel,
            descriptionLabel,
            pathLabel,
            _installPathTextBox,
            _browseButton,
            _startupCheckBox,
            _launchCheckBox,
            _progressBar,
            _statusLabel,
            _installButton,
            _cancelButton
        ]);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_isInstalling)
        {
            e.Cancel = true;
            return;
        }

        base.OnFormClosing(e);
    }

    private void BrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Ticky를 설치할 폴더를 선택하세요.",
            SelectedPath = _installPathTextBox.Text,
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _installPathTextBox.Text = dialog.SelectedPath;
        }
    }

    private async void InstallButton_Click(object? sender, EventArgs e)
    {
        var installDirectory = _installPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            MessageBox.Show(this, "설치 위치를 입력하세요.", "Ticky Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            installDirectory = Path.GetFullPath(Environment.ExpandEnvironmentVariables(installDirectory));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"설치 위치가 올바르지 않습니다.\n{ex.Message}", "Ticky Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SetInstallingState(true);

        var options = new InstallOptions(
            installDirectory,
            _startupCheckBox.Checked,
            _launchCheckBox.Checked);

        var progress = new Progress<InstallProgress>(UpdateProgress);

        try
        {
            await Task.Run(() => Install(options, progress));
            UpdateProgress(new InstallProgress("설치 완료", 100));
            MessageBox.Show(this, "Ticky 설치가 완료되었습니다.", "Ticky Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            SetInstallingState(false);
            Close();
        }
        catch (Exception ex)
        {
            UpdateProgress(new InstallProgress("설치 실패", 0));
            MessageBox.Show(this, $"설치 중 오류가 발생했습니다.\n{ex.Message}", "Ticky Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetInstallingState(false);
        }
    }

    private void SetInstallingState(bool isInstalling)
    {
        _isInstalling = isInstalling;
        _installPathTextBox.Enabled = !isInstalling;
        _browseButton.Enabled = !isInstalling;
        _startupCheckBox.Enabled = !isInstalling;
        _launchCheckBox.Enabled = !isInstalling;
        _installButton.Enabled = !isInstalling;
        _cancelButton.Enabled = !isInstalling;
        UseWaitCursor = isInstalling;
    }

    private void UpdateProgress(InstallProgress progress)
    {
        _statusLabel.Text = progress.Status;
        _progressBar.Value = Math.Clamp(progress.Percent, _progressBar.Minimum, _progressBar.Maximum);
    }

    private static void Install(InstallOptions options, IProgress<InstallProgress> progress)
    {
        progress.Report(new InstallProgress("설치 파일 준비 중...", 5));

        var tempDirectory = Path.Combine(Path.GetTempPath(), "TickySetup", Guid.NewGuid().ToString("N"));
        var zipPath = Path.Combine(tempDirectory, "Ticky-win-x64.zip");
        var extractDirectory = Path.Combine(tempDirectory, "extract");

        Directory.CreateDirectory(tempDirectory);
        Directory.CreateDirectory(options.InstallDirectory);

        progress.Report(new InstallProgress("내장 설치 파일 추출 중...", 15));
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName))
        {
            if (payload is null)
            {
                throw new InvalidOperationException("설치 payload를 찾을 수 없습니다.");
            }

            using var file = File.Create(zipPath);
            payload.CopyTo(file);
        }

        progress.Report(new InstallProgress("압축 해제 중...", 35));
        ZipFile.ExtractToDirectory(zipPath, extractDirectory);

        progress.Report(new InstallProgress("실행 중인 Ticky 종료 중...", 50));
        StopRunningApp();

        progress.Report(new InstallProgress("파일 복사 중...", 65));
        CopyDirectory(extractDirectory, options.InstallDirectory);

        progress.Report(new InstallProgress("바로가기 생성 중...", 82));
        CreateStartMenuShortcut(options.InstallDirectory);

        progress.Report(new InstallProgress("자동 실행 설정 중...", 90));
        ConfigureStartup(options.InstallDirectory, options.RegisterStartup);

        if (options.LaunchAfterInstall)
        {
            progress.Report(new InstallProgress("Ticky 실행 중...", 96));
            LaunchApp(options.InstallDirectory);
        }

        TryDeleteDirectory(tempDirectory);
    }

    private static string GetDefaultInstallDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppName);
    }

    private static void StopRunningApp()
    {
        foreach (var process in Process.GetProcessesByName(AppName))
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            catch
            {
                // Best effort: install may still succeed if files are not locked.
            }
        }
    }

    private static void CopyDirectory(string sourceDirectory, string targetDirectory)
    {
        foreach (var directory in Directory.GetDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(directory.Replace(sourceDirectory, targetDirectory));
        }

        foreach (var file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var target = file.Replace(sourceDirectory, targetDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void ConfigureStartup(string installDirectory, bool registerStartup)
    {
        var exePath = Path.Combine(installDirectory, "Ticky.exe");
        using var runKey = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Run",
            writable: true);

        if (runKey is null)
        {
            return;
        }

        runKey.DeleteValue(LegacyStartupValueName, throwOnMissingValue: false);

        if (registerStartup)
        {
            runKey.SetValue(StartupValueName, $"\"{exePath}\"");
        }
        else
        {
            runKey.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
    }

    private static void CreateStartMenuShortcut(string installDirectory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var exePath = Path.Combine(installDirectory, "Ticky.exe");
        var shortcutPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            "Programs",
            "Ticky.lnk");

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return;
        }

        dynamic? shell = null;
        dynamic? shortcut = null;

        try
        {
            shell = Activator.CreateInstance(shellType)!;
            shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = exePath;
            shortcut.WorkingDirectory = installDirectory;
            shortcut.IconLocation = exePath;
            shortcut.Save();
        }
        finally
        {
            if (shortcut is not null)
            {
                Marshal.FinalReleaseComObject(shortcut);
            }

            if (shell is not null)
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    private static void LaunchApp(string installDirectory)
    {
        var exePath = Path.Combine(installDirectory, "Ticky.exe");
        Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true
        });
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temporary files can be cleaned by Windows later.
        }
    }
}

internal sealed record InstallOptions(
    string InstallDirectory,
    bool RegisterStartup,
    bool LaunchAfterInstall);

internal sealed record InstallProgress(string Status, int Percent);
