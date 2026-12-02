using System.Windows;
using Launcher.App.Services;

namespace Launcher.App;

public partial class StorageWindow : Window
{
    private readonly string root;
    private readonly string? testParent;
    private bool busy;
    private StorageUsage.Snapshot? snapshot;

    public StorageWindow(string root, string? testParent = null)
    {
        this.root = root;
        this.testParent = testParent;
        InitializeComponent();
        Loaded += async (_, _) => await RunAsync("正在计算占用…");
        Closing += (_, e) => e.Cancel = busy;
    }

    private async Task RunAsync(string message, Func<Task<string>>? action = null)
    {
        if (busy) return;
        busy = true;
        Status.Text = message;
        CleanButton.IsEnabled = KernelButton.IsEnabled = RefreshButton.IsEnabled = false;
        try
        {
            var result = action is null ? "" : await action();
            snapshot = await Task.Run(() => StorageUsage.Read(root, TemporaryData.InspectBytes(root, testParent)));
            TemporarySize.Text = StorageUsage.Format(snapshot.Temporary);
            ProfileSize.Text = StorageUsage.Format(snapshot.BrowserProfiles);
            KernelSize.Text = snapshot.KernelPresent ? StorageUsage.Format(snapshot.Kernel) : "未安装";
            Status.Text = result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = ex is UnauthorizedAccessException ? "无法访问数据目录，请检查权限。" : ex.Message;
        }
        finally
        {
            busy = false;
            CleanButton.IsEnabled = snapshot?.Temporary > 0;
            KernelButton.IsEnabled = snapshot?.KernelPresent == true;
            RefreshButton.IsEnabled = true;
        }
    }

    private async void Clean_Click(object sender, RoutedEventArgs e) => await RunAsync("正在检查闲置文件…", async () =>
    {
        var removed = await TemporaryData.SweepAsync(root, testParent) + await Task.Run(() => BrowserKernel.CleanStaging(root));
        return removed == 0 ? "当前没有可清理的闲置文件。" : $"已清理 {removed} 个临时目录。";
    });

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (!AppDialog.Confirm(this, "卸载指纹内核", "下次使用指纹浏览器时需要重新下载内核。已保存的登录、书签和网站数据会保留。", "卸载内核")) return;
        await RunAsync("正在卸载指纹内核…", async () =>
        {
            if (BrowserKernel.InstalledDirectory(root) is not { } path) return "当前没有可卸载的内核。";
            var commands = await TemporaryData.RunningCommandsAsync();
            if (commands is null) throw new IOException("暂时无法确认浏览器状态，请稍后重试。");
            if (commands.Any(command => command.Contains(path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("请先关闭独立指纹浏览器的所有窗口，再卸载内核。");
            await Task.Run(() => BrowserKernel.Uninstall(root));
            return "指纹内核已卸载。";
        });
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync("正在计算占用…");
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
