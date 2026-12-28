using System.Diagnostics;
using VrcTranslator;

namespace VrcTranslator.Desktop;

internal sealed class UpdateDialog : Form
{
    private readonly GitHubReleaseUpdater updater;
    private readonly UpdateCheckResult result;
    private readonly string updatesDirectory;
    private readonly SettingsSwitch autoCheckSwitch = new("启动时自动检查更新");
    private readonly ProgressBar progressBar = new() { Minimum = 0, Maximum = 1000, Visible = false };
    private readonly Label statusLabel;
    private readonly SettingsButton installButton = new("下载并安装", SettingsButtonStyle.Primary);
    private readonly SettingsButton openPageButton = new("打开发布页", SettingsButtonStyle.Outline);
    private readonly SettingsButton closeButton = new("关闭");
    private CancellationTokenSource? downloadCts;
    private bool downloading;

    public string? DownloadedInstallerPath { get; private set; }

    public UpdateDialog(Font font, GitHubReleaseUpdater updater, UpdateCheckResult result,
        string updatesDirectory, bool autoCheckUpdates, Action<bool> onAutoCheckChanged)
    {
        this.updater = updater;
        this.result = result;
        this.updatesDirectory = updatesDirectory;

        Font = font;
        Text = "检查更新";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 390);
        MinimumSize = new Size(460, 340);
        Padding = new Padding(16, 12, 16, 12);
        DoubleBuffered = true;

        var header = new SettingsPage(488) { Dock = DockStyle.Top, Height = 58 };
        string headline = result.HasUpdate
            ? $"发现新版本：v{result.CurrentVersion} → v{result.LatestVersion}"
            : $"当前已是最新版本（v{result.CurrentVersion}）";
        string subline = result.HasUpdate
            ? (result.Installer is { } asset
                ? $"{result.Title} · 安装包 {FormatMegabytes(asset.Size)}"
                : $"{result.Title} · 未找到自动安装包，请前往发布页下载")
            : $"GitHub 最新版本：v{result.LatestVersion}";
        var titleLabel = Label(headline, LabelTone.Strong);
        titleLabel.Font = new Font(font.FontFamily, font.Size + 1.5f, FontStyle.Bold);
        header.Place(titleLabel, 0, 2, 488, 28);
        header.Place(Label(subline, LabelTone.Muted), 0, 30, 488, 22);

        var notes = new TextBox
        {
            AccessibleName = "更新说明",
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            Text = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                ? "此版本未附带更新说明。"
                : result.ReleaseNotes.ReplaceLineEndings(Environment.NewLine)
        };
        var notesFrame = new TextFrame(notes) { Dock = DockStyle.Fill };

        var footer = new SettingsPage(488) { Dock = DockStyle.Bottom, Height = 104 };
        statusLabel = Label("", LabelTone.Muted);
        footer.Place(progressBar, 0, 8, 488, 12);
        footer.Place(statusLabel, 0, 24, 488, 22);

        autoCheckSwitch.Checked = autoCheckUpdates;
        autoCheckSwitch.CheckedChanged += (_, _) => onAutoCheckChanged(autoCheckSwitch.Checked);
        footer.Place(Label("启动时自动检查更新"), 0, 56, 134, 32);
        footer.Place(autoCheckSwitch, 136, 56, 52, 32);

        bool canInstall = result.HasUpdate && result.Installer is not null;
        installButton.Visible = canInstall;
        installButton.Enabled = canInstall;
        installButton.Click += StartDownload;
        openPageButton.Click += (_, _) => OpenReleasePage(this, result.HtmlUrl);
        closeButton.Click += (_, _) =>
        {
            if (downloading) downloadCts?.Cancel();
            else Close();
        };

        if (canInstall)
        {
            footer.Place(openPageButton, 198, 56, 98, 32);
            footer.Place(closeButton, 304, 56, 72, 32);
            footer.Place(installButton, 384, 56, 104, 32);
            AcceptButton = installButton;
        }
        else
        {
            footer.Place(openPageButton, 294, 56, 104, 32);
            footer.Place(closeButton, 406, 56, 82, 32);
            AcceptButton = closeButton;
        }
        CancelButton = closeButton;

        var body = new BufferedPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 0) };
        body.Controls.Add(notesFrame);
        Controls.Add(body);
        Controls.Add(header);
        Controls.Add(footer);

        FormClosing += (_, e) =>
        {
            if (downloading)
            {
                downloadCts?.Cancel();
                e.Cancel = true;
            }
        };
        ApplyTheme();
    }

    private async void StartDownload(object? sender, EventArgs e)
    {
        if (downloading || result.Installer is not { } asset) return;
        downloading = true;
        installButton.Enabled = false;
        closeButton.Text = "取消";
        progressBar.Style = ProgressBarStyle.Continuous;
        progressBar.Value = 0;
        progressBar.Visible = true;
        statusLabel.ForeColor = UiTheme.Muted;
        statusLabel.Text = "正在连接 GitHub 下载安装包…";

        downloadCts?.Dispose();
        downloadCts = new CancellationTokenSource();
        var progress = new Progress<UpdateDownloadProgress>(update =>
        {
            if (IsDisposed) return;
            if (update.TotalBytes is > 0)
            {
                int permille = (int)Math.Clamp(update.BytesReceived * 1000 / update.TotalBytes.Value, 0, 1000);
                progressBar.Value = permille;
                int percent = permille / 10;
                statusLabel.Text = update.BytesReceived >= update.TotalBytes.Value
                    ? "正在校验安装包…"
                    : $"正在下载… {FormatMegabytes(update.BytesReceived)} / {FormatMegabytes(update.TotalBytes.Value)}（{percent}%）";
            }
            else
            {
                statusLabel.Text = $"正在下载… {FormatMegabytes(update.BytesReceived)}";
            }
        });

        try
        {
            string path = await updater.DownloadInstallerAsync(asset, updatesDirectory, progress, downloadCts.Token);
            if (IsDisposed) return;
            DownloadedInstallerPath = path;
            GitHubReleaseUpdater.CleanOldInstallers(updatesDirectory, keepFilePath: path);
            downloading = false;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (OperationCanceledException)
        {
            if (IsDisposed) return;
            downloading = false;
            progressBar.Visible = false;
            statusLabel.Text = "已取消下载。";
            installButton.Enabled = true;
            closeButton.Text = "关闭";
        }
        catch (Exception error)
        {
            if (IsDisposed) return;
            downloading = false;
            progressBar.Visible = false;
            statusLabel.ForeColor = UiTheme.Amber;
            string reason = error is ServiceException ? error.Message : $"下载失败（0x{error.HResult:X8}）。";
            statusLabel.Text = reason;
            installButton.Enabled = true;
            closeButton.Text = "关闭";
        }
        finally
        {
            downloadCts?.Dispose();
            downloadCts = null;
        }
    }

    internal static void OpenReleasePage(IWin32Window owner, string url)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            MessageBox.Show(owner, $"无法打开浏览器（0x{error.HResult:X8}）。", "检查更新",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void ApplyTheme()
    {
        BackColor = UiTheme.Canvas;
        ForeColor = UiTheme.Ink;
        UiTheme.ApplyToChildren(this);
        if (IsHandleCreated) UiTheme.ApplyCaption(Handle);
        Invalidate(invalidateChildren: true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyCaption(Handle);
    }

    private static string FormatMegabytes(long bytes) =>
        bytes <= 0 ? "未知大小" : $"{bytes / (1024d * 1024d):F1} MB";

    private static Label Label(string text, LabelTone tone = LabelTone.Normal) => new ThemeLabel(tone)
    {
        Text = text, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
    };
}
