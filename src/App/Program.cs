using System.Diagnostics;
using VrcTranslator;

namespace VrcTranslator.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        string? pendingInstaller = null;
        ActivityLog? log = null;
        using (var mutex = new Mutex(true, @"Local\VRCVoiceTranslator", out bool firstInstance))
        {
            if (!firstInstance)
            {
                MessageBox.Show("程序已运行。请从系统托盘打开设置。", "VRChat 语音翻译", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string directory = Path.Combine(localAppData, "VRCVoiceTranslator");
            var store = new SettingsStore(Path.Combine(directory, "config.json"));
            log = new ActivityLog(Path.Combine(directory, "activity.log"));
            Settings settings;
            string? configError = null;
            try { settings = store.Load(); }
            catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException)
            {
                settings = new();
                configError = error is FormatException ? error.Message : $"{store.Path}{Environment.NewLine}读取配置失败（0x{error.HResult:X8}）。";
                log.Write($"配置读取失败，已使用内存默认值。{configError.ReplaceLineEndings(" ")}");
            }

            UiTheme.Select(settings.Appearance);
            if (configError is not null)
                MessageBox.Show(configError, "VRChat 语音翻译 · 读取配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            using var iconData = typeof(Program).Assembly.GetManifestResourceStream("VRCVoiceTranslator.AppIcon.ico")!;
            using var icon = new Icon(iconData);
            using var runtime = new DesktopRuntime(settings, log);
            using var tray = new TranslatorTray(store, runtime, log, icon, path => pendingInstaller = path);
            Application.Run(tray);
        }

        if (pendingInstaller is not null && File.Exists(pendingInstaller))
        {
            try
            {
                using var _ = Process.Start(new ProcessStartInfo(pendingInstaller) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                log?.Write($"无法启动更新安装包（0x{error.HResult:X8}）。");
                MessageBox.Show($"无法启动更新安装包（0x{error.HResult:X8}）。{Environment.NewLine}{pendingInstaller}",
                    "VRChat 语音翻译 · 更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}

internal sealed class TranslatorTray : ApplicationContext
{
    private readonly DesktopRuntime runtime;
    private readonly SettingsWindow settings;
    private readonly DesktopSubtitleWindow desktopSubtitle;
    private readonly NotifyIcon tray;
    private readonly Icon trayIcon;
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem toggleDesktopItem;
    private readonly ToolStripMenuItem toggleClickThroughItem;
    private readonly ToolStripMenuItem checkUpdateItem;
    private bool disposed;

    public TranslatorTray(SettingsStore store, DesktopRuntime runtime, ActivityLog log, Icon icon, Action<string> onLaunchInstaller)
    {
        this.runtime = runtime;
        settings = new(store, runtime, log, icon, path =>
        {
            onLaunchInstaller(path);
            ExitThread();
        });
        desktopSubtitle = new(
            onMoved: (x, y) => settings.SaveDesktopSubtitlePosition(x, y),
            onLockRequested: () => { if (!runtime.Current.DesktopSubtitles.ClickThrough) settings.ToggleDesktopSubtitleClickThrough(); },
            onResetPositionRequested: () => settings.ResetDesktopSubtitlePosition(),
            onDisableRequested: () => { if (runtime.Current.DesktopSubtitles.Enabled) settings.ToggleDesktopSubtitles(); });
        trayIcon = new Icon(icon, SystemInformation.SmallIconSize);
        menu = new ContextMenuStrip();
        menu.Items.Add("打开设置", null, (_, _) => ShowSettings());
        menu.Items.Add(new ToolStripSeparator());
        toggleDesktopItem = new ToolStripMenuItem("桌面悬浮字幕", null, (_, _) => settings.ToggleDesktopSubtitles());
        toggleClickThroughItem = new ToolStripMenuItem("桌面字幕鼠标穿透", null, (_, _) => settings.ToggleDesktopSubtitleClickThrough());
        checkUpdateItem = new ToolStripMenuItem("检查更新", null, (_, _) => settings.CheckForUpdatesInteractive());
        menu.Items.Add(toggleDesktopItem);
        menu.Items.Add(toggleClickThroughItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(checkUpdateItem);
        menu.Items.Add("退出", null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            var desktop = runtime.Current.DesktopSubtitles;
            toggleDesktopItem.Checked = desktop.Enabled;
            toggleClickThroughItem.Checked = desktop.ClickThrough;
            toggleClickThroughItem.Enabled = desktop.Enabled;
            checkUpdateItem.Text = settings.AvailableUpdate is { HasUpdate: true } update
                ? $"发现新版本（v{update.LatestVersion}）…"
                : "检查更新";
        };
        tray = new NotifyIcon
        {
            Icon = trayIcon,
            Text = "VRChat 语音翻译",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => ShowSettings();
        runtime.DesktopSubtitleChanged += OnDesktopSubtitleChanged;
        desktopSubtitle.Apply(runtime.Current.DesktopSubtitles, runtime.DesktopDisplay);
        ShowSettings();
        settings.StartBackgroundUpdateCheck();
    }

    private void OnDesktopSubtitleChanged()
    {
        if (disposed || settings.IsDisposed) return;
        try
        {
            if (settings.IsHandleCreated)
                settings.BeginInvoke(RefreshDesktopSubtitle);
            else if (desktopSubtitle.IsHandleCreated && !desktopSubtitle.IsDisposed)
                desktopSubtitle.BeginInvoke(RefreshDesktopSubtitle);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void RefreshDesktopSubtitle()
    {
        if (disposed || desktopSubtitle.IsDisposed) return;
        desktopSubtitle.Apply(runtime.Current.DesktopSubtitles, runtime.DesktopDisplay);
    }

    private void ShowSettings()
    {
        settings.Show();
        settings.RestoreFromMinimized();
        settings.Activate();
    }

    protected override void ExitThreadCore()
    {
        runtime.DesktopSubtitleChanged -= OnDesktopSubtitleChanged;
        tray.Visible = false;
        desktopSubtitle.Hide();
        settings.CloseForExit();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            disposed = true;
            runtime.DesktopSubtitleChanged -= OnDesktopSubtitleChanged;
            tray.Dispose();
            trayIcon.Dispose();
            menu.Dispose();
            desktopSubtitle.Dispose();
            settings.Dispose();
        }
        base.Dispose(disposing);
    }
}
