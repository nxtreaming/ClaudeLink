using System.Windows;
using Launcher.App.Services;
using Launcher.Core;

namespace Launcher.App;

public partial class MainWindow
{
    private bool browserEnvironmentBusy;
    private CancellationTokenSource? kernelDownload;

    private void DashboardActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= 780;
        ActionsGap.Width = new GridLength(wide ? 16 : 0);
        BrowserColumn.Width = wide ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        ActionsRowGap.Height = new GridLength(wide ? 0 : 14);
        System.Windows.Controls.Grid.SetColumn(BrowserEnvironmentCard, wide ? 2 : 0);
        System.Windows.Controls.Grid.SetRow(SessionCard, wide ? 0 : 2);
    }

    private void RefreshBrowserEnvironment()
    {
        var fingerprint = settings.FingerprintBrowserEnabled;
        FingerprintModeCheck.IsChecked = fingerprint;
        FingerprintModeCheck.IsEnabled = !browserEnvironmentBusy;
        var hasEnvironment = false;
        try
        {
            var kernel = BrowserKernel.GetStatus(AppPaths.Root);
            if (fingerprint)
            {
                hasEnvironment = FingerprintEnvironment.Load(AppPaths.Root)?.Id is not null;
                BrowserEnvironmentStatus.Text = hasEnvironment ? "指纹环境 · 已保存" : "指纹环境 · 尚未创建";
            }
            else
            {
                var identity = BrowserEnvironment.Load();
                hasEnvironment = identity?.Id is not null;
                BrowserEnvironmentStatus.Text = hasEnvironment ? BrowserEnvironment.Describe(identity!) : "标准环境 · 尚未创建";
            }
            if (kernelDownload is null)
                FingerprintKernelStatus.Text = !kernel.Supported ? "当前系统不支持此内核" : kernel.Installed ? "指纹内核已就绪" :
                    $"{(fingerprint ? "指纹内核尚未下载" : "指纹内核按需下载")} · 约 {kernel.Bytes / 1_000_000_000.0:0.00} GB";
            OpenBrowserEnvironmentButton.Content = fingerprint && !kernel.Installed ? "下载并打开" : "打开浏览器";
            OpenBrowserEnvironmentButton.IsEnabled = !browserEnvironmentBusy && (!fingerprint || kernel.Supported);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            BrowserEnvironmentStatus.Text = "无法读取环境，请检查数据文件夹权限。";
            OpenBrowserEnvironmentButton.IsEnabled = false;
        }
        DeleteBrowserEnvironmentButton.IsEnabled = !browserEnvironmentBusy && hasEnvironment;
    }

    private void FingerprintMode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            settings.FingerprintBrowserEnabled = FingerprintModeCheck.IsChecked == true;
            store.Save(settings);
        }
        catch (Exception ex) { AppDialog.Notify(this, SafeError(ex), "浏览器模式未保存"); }
        RefreshBrowserEnvironment();
    }

    private async void OpenBrowserEnvironment_Click(object sender, RoutedEventArgs e)
    {
        if (browserEnvironmentBusy) return;
        await RunBrowserEnvironmentAsync(async () =>
        {
            var language = LanguageCombo.SelectedItem as string ?? settings.ProcessLanguage;
            if (settings.FingerprintBrowserEnabled) await OpenFingerprintAsync(language);
            else await BrowserEnvironment.OpenAsync(BrowserCombo.SelectedValue as string ?? "auto", language, session.Connected ? session.Port : null);
            Log("已打开可复用的独立浏览器环境。", LogKind.Success);
        });
    }

    private async void DeleteBrowserEnvironment_Click(object sender, RoutedEventArgs e)
    {
        if (browserEnvironmentBusy || !AppDialog.Confirm(this, "删除独立环境",
            "删除后，该环境的登录状态、书签和网站数据将清除。再次打开会创建新环境。", "删除环境")) return;
        await RunBrowserEnvironmentAsync(async () =>
        {
            if (settings.FingerprintBrowserEnabled)
            {
                var profile = FingerprintEnvironment.ProfilePath(AppPaths.Root);
                if (profile is not null)
                {
                    await RequireFingerprintIdleAsync(profile);
                    if (!TemporaryData.TryRemoveTree(Path.GetDirectoryName(profile)!, Path.GetFileName(profile)))
                        throw new IOException("指纹环境仍被占用，请关闭浏览器后重试。");
                    FingerprintEnvironment.Forget(AppPaths.Root);
                }
            }
            else await BrowserEnvironment.DeleteAsync();
            Log("独立浏览器环境已删除。", LogKind.Success);
        });
    }

    private async Task OpenFingerprintAsync(string language)
    {
        var profile = FingerprintEnvironment.ProfilePath(AppPaths.Root);
        if (profile is not null) await RequireFingerprintIdleAsync(profile);
        if (!BrowserKernel.GetStatus(AppPaths.Root).Installed)
        {
            using var download = new CancellationTokenSource();
            kernelDownload = download;
            FingerprintProgress.Visibility = Visibility.Visible;
            FingerprintProgress.IsIndeterminate = true;
            CancelKernelDownloadButton.Visibility = Visibility.Visible;
            CancelKernelDownloadButton.IsEnabled = true;
            OpenBrowserEnvironmentButton.Visibility = Visibility.Collapsed;
            DeleteBrowserEnvironmentButton.Visibility = Visibility.Collapsed;
            FingerprintKernelStatus.Text = "正在连接下载服务…";
            var progress = new Progress<BrowserKernel.Progress>(value =>
            {
                if (kernelDownload != download) return;
                FingerprintProgress.IsIndeterminate = value.Stage == "extract";
                FingerprintProgress.Value = 100.0 * value.Bytes / value.Total;
                FingerprintKernelStatus.Text = value.Stage == "extract" ? "正在解包内核…" : $"已下载 {FingerprintProgress.Value:0}%";
            });
            try
            {
                var port = session.Connected ? session.Port : (int?)null;
                await Task.Run(() => BrowserKernel.InstallAsync(AppPaths.Root, port, ((IProgress<BrowserKernel.Progress>)progress).Report, download.Token));
            }
            catch (OperationCanceledException) when (download.IsCancellationRequested)
            {
                throw new IOException("下载已取消，可以稍后重新打开。");
            }
            catch (OperationCanceledException) { throw new IOException("下载连接超时，请检查网络后重试。"); }
            catch (HttpRequestException) { throw new IOException("无法下载指纹内核，请检查网络后重试。"); }
            finally
            {
                kernelDownload = null;
                FingerprintProgress.Visibility = Visibility.Collapsed;
                CancelKernelDownloadButton.Visibility = Visibility.Collapsed;
                OpenBrowserEnvironmentButton.Visibility = Visibility.Visible;
                DeleteBrowserEnvironmentButton.Visibility = Visibility.Visible;
            }
        }
        var plan = FingerprintEnvironment.PrepareLaunch(AppPaths.Root, language, session.Connected ? session.Port : null);
        var start = ProcessTools.Hidden(plan.Executable, plan.Arguments);
        start.CreateNoWindow = false;
        start.WindowStyle = ProcessWindowStyle.Normal;
        start.WorkingDirectory = Path.GetDirectoryName(plan.Executable)!;
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("CAMOU_CONFIG", StringComparison.Ordinal) ||
                     key.StartsWith("CAMOU_PREFS", StringComparison.Ordinal)).ToArray()) start.Environment.Remove(key);
        start.Environment["CAMOU_CONFIG_1"] = plan.Configuration;
        using var process = Process.Start(start) ?? throw new IOException("无法打开指纹浏览器。");
    }

    private static async Task RequireFingerprintIdleAsync(string profile)
    {
        var commands = await TemporaryData.RunningCommandsAsync();
        if (commands is null) throw new IOException("暂时无法确认浏览器状态，请稍后重试。");
        if (commands.Any(command => command.Contains(profile, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("指纹环境仍在使用，请先关闭对应的浏览器窗口。");
    }

    private void CancelKernelDownload_Click(object sender, RoutedEventArgs e)
    {
        kernelDownload?.Cancel();
        CancelKernelDownloadButton.IsEnabled = false;
        FingerprintKernelStatus.Text = "正在清理下载…";
    }

    private async Task RunBrowserEnvironmentAsync(Func<Task> operation)
    {
        browserEnvironmentBusy = true;
        RefreshBrowserEnvironment();
        try { await operation(); }
        catch (Exception ex) { AppDialog.Notify(this, SafeError(ex), "独立浏览器环境"); }
        finally
        {
            browserEnvironmentBusy = false;
            RefreshBrowserEnvironment();
        }
    }
}
