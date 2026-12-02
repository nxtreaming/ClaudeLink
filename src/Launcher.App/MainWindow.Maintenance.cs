using System.Windows;
using Launcher.App.Services;

namespace Launcher.App;

public partial class MainWindow
{
    private bool connectionStartFailed;

    internal void PreviewDiagnosis()
    {
        if (!smoke) throw new InvalidOperationException("Preview requires isolated UI smoke mode.");
        report = new NetworkReport { ApiCode = 401, ApiReachable = true, WebCode = 403, SignInCode = 200, OAuthCode = 200 };
        UpdateDiagnosis();
    }

    private ConnectionDiagnosis.Facts DiagnosisFacts() => new(
        ApiCode: report?.ApiCode ?? 0, WebCode: report?.WebCode ?? 0,
        SignInCode: report?.SignInCode ?? 0, OAuthCode: report?.OAuthCode ?? 0,
        ApiFailure: report?.ApiFailure ?? "", Connected: session.Connected, HasReport: report is not null,
        StartFailed: connectionStartFailed, RecoveryPending: RecoveryBanner.Visibility == Visibility.Visible,
        StrictPending: report is not null && settings.StrictChecks && !report.StrictReady,
        HasNodes: settings.Nodes.Count > 0, ApiReachable: report?.ApiReachable,
        ExitVerified: report is null ? null : IPAddress.TryParse(report.GeneralIP, out _));

    private void UpdateDiagnosis()
    {
        var facts = DiagnosisFacts();
        var advice = ConnectionDiagnosis.Suggest(facts);
        DiagnosisPanel.Visibility = facts.HasReport || facts.StartFailed || facts.RecoveryPending ? Visibility.Visible : Visibility.Collapsed;
        DiagnosisTitle.Text = advice.Title;
        DiagnosisDetail.Text = advice.Detail;
        DiagnosisAction.Tag = advice.Action;
        DiagnosisAction.Content = advice.Button;
        DiagnosisAction.Visibility = advice.Action.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiagnosisAction.IsEnabled = !busy && !nodeTesting && !ClaudeRunning;
    }

    private void CopyDiagnosis_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(ConnectionDiagnosis.Summary(DiagnosisFacts(), ReleaseSettings.CurrentVersion.ToString()));
            StatusText.Text = "诊断摘要已复制";
        }
        catch (ExternalException) { StatusText.Text = "剪贴板暂时不可用，请重试。"; }
    }

    private async void DiagnosisAction_Click(object sender, RoutedEventArgs e)
    {
        switch (DiagnosisAction.Tag as string)
        {
            case "restore": Restore_Click(sender, e); break;
            case "add": ShowImport(); break;
            case "retry": Connect_Click(sender, e); break;
            case "nodes":
                Navigate("Nodes");
                if (session.Connected) StatusText.Text = "断开当前会话后，可对比常用节点的 Claude 连通性。";
                break;
            case "browser":
                if (!session.Connected || session.DirectoryPath is not { } directory) return;
                try
                {
                    await CheckBrowser.OpenAsync(directory, session.Port, settings.ProcessLanguage, settings.CheckBrowser, login: true);
                    StatusText.Text = "已通过本次代理打开 Claude 登录页。";
                }
                catch (Exception ex) { AppDialog.Notify(this, SafeError(ex), "登录页核对"); }
                break;
            case "status": OpenUrl("https://status.claude.com/"); break;
            case "help": OpenUrl("https://code.claude.com/docs/en/troubleshooting"); break;
        }
    }

    private static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private void ClaudeProbe_Click(object sender, RoutedEventArgs e)
    {
        if (busy || nodeTesting || session.Connected || ClaudeRunning || settings.Nodes.Count == 0) return;
        var window = new ClaudeProbeWindow(settings.Nodes.ToArray(), settings.ClaudeProbeNodeIds ?? [], settings.SelectedNodeId) { Owner = this };
        window.ShowDialog();
        settings.ClaudeProbeNodeIds = window.PickedIds;
        if (window.SelectedNode is { } node)
        {
            settings.SelectedNodeId = node.Id;
            connectionStartFailed = false;
            report = null;
            CheckList.ItemsSource = null;
            CheckSummary.Text = "连接后显示检测结果。";
            RefreshLists();
            Navigate("Dashboard");
            UpdateState();
            StatusText.Text = "已选择节点，可连接并检测。";
        }
        try { store.Save(settings); }
        catch (Exception ex) { AppDialog.Notify(this, SafeError(ex), "设置未保存"); }
    }

    private void Storage_Click(object sender, RoutedEventArgs e)
    {
        if (browserEnvironmentBusy) { StatusText.Text = "请等待浏览器操作完成。"; return; }
        var window = new StorageWindow(AppPaths.Root) { Owner = this };
        window.ShowDialog();
        RefreshBrowserEnvironment();
    }
}
