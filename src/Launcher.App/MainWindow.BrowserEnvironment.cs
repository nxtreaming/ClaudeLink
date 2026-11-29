using System.Windows;
using Launcher.App.Services;

namespace Launcher.App;

public partial class MainWindow
{
    private bool browserEnvironmentBusy;

    private void RefreshBrowserEnvironment()
    {
        BrowserEnvironment.Identity? identity = null;
        try
        {
            identity = BrowserEnvironment.Load();
            BrowserEnvironmentStatus.Text = identity?.Id is null ? "尚未创建" : BrowserEnvironment.Describe(identity);
            OpenBrowserEnvironmentButton.IsEnabled = !browserEnvironmentBusy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BrowserEnvironmentStatus.Text = "无法读取环境，请检查数据文件夹权限。";
            OpenBrowserEnvironmentButton.IsEnabled = false;
        }
        DeleteBrowserEnvironmentButton.IsEnabled = !browserEnvironmentBusy && identity?.Id is not null;
    }

    private async void OpenBrowserEnvironment_Click(object sender, RoutedEventArgs e)
    {
        if (browserEnvironmentBusy) return;
        await RunBrowserEnvironmentAsync(async () =>
        {
            await BrowserEnvironment.OpenAsync(BrowserCombo.SelectedValue as string ?? "auto",
                LanguageCombo.SelectedItem as string ?? settings.ProcessLanguage, session.Connected ? session.Port : null);
            Log("已打开可复用的独立浏览器环境。", LogKind.Success);
        });
    }

    private async void DeleteBrowserEnvironment_Click(object sender, RoutedEventArgs e)
    {
        if (browserEnvironmentBusy || !AppDialog.Confirm(this, "删除独立环境",
            "删除后，该环境的登录状态、书签和网站数据将清除。再次打开会创建新环境。", "删除环境")) return;
        await RunBrowserEnvironmentAsync(async () =>
        {
            await BrowserEnvironment.DeleteAsync();
            Log("独立浏览器环境已删除。", LogKind.Success);
        });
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
