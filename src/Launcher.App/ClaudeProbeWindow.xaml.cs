using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Launcher.App.Services;

namespace Launcher.App;

public partial class ClaudeProbeWindow : Window
{
    private readonly IReadOnlyList<ProxyNode> available;
    private readonly ProbeRow[] rows;
    private readonly ICollectionView view;
    private CancellationTokenSource? cancellation;
    private bool closeAfterRun;
    private int finished;
    public ProxyNode? SelectedNode { get; private set; }
    public List<string> PickedIds => rows.Where(row => row.Picked).Select(row => row.Node.Id).ToList();

    public ClaudeProbeWindow(IReadOnlyList<ProxyNode> available, IEnumerable<string> picked, string? currentId)
    {
        this.available = available;
        InitializeComponent();
        var saved = picked.ToHashSet();
        if (!available.Any(node => saved.Contains(node.Id)) && currentId is not null) saved.Add(currentId);
        rows = available.Select(node => new ProbeRow(node, saved.Contains(node.Id), this)).ToArray();
        view = CollectionViewSource.GetDefaultView(rows);
        Rows.ItemsSource = view;
        FilterChanged(this, new RoutedEventArgs());
        Render();
        Closing += (_, e) =>
        {
            if (cancellation is null) return;
            e.Cancel = true;
            closeAfterRun = true;
            cancellation.Cancel();
        };
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (view is null) return;
        view.Filter = item => item is ProbeRow row && (OnlySelected.IsChecked != true || row.Picked) &&
            row.Node.Name.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase);
        EmptyResults.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Render(string? message = null)
    {
        var count = rows.Count(row => row.Picked);
        StartButton.IsEnabled = cancellation is not null || count is > 0 and <= ClaudeConnectivity.MaxNodes;
        StartButton.Content = cancellation is null ? "开始检测" : "取消检测";
        CloseButton.IsEnabled = cancellation is null;
        Progress.Text = message ?? (count == 0 ? "请勾选需要检测的节点" : $"已选 {count} / {ClaudeConnectivity.MaxNodes} 个节点");
        AuthHint.Visibility = rows.Any(row => row.Result?.Code == 401) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in rows) row.Changed();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null)
        {
            StartButton.IsEnabled = false;
            Progress.Text = "正在取消检测…";
            cancellation.Cancel();
            return;
        }
        var selected = rows.Where(row => row.Picked).ToDictionary(row => row.Node.Id);
        if (selected.Count is 0 or > ClaudeConnectivity.MaxNodes) return;
        using var token = new CancellationTokenSource();
        cancellation = token;
        finished = 0;
        Search.Clear();
        OnlySelected.IsChecked = true;
        foreach (var row in rows) row.Result = selected.ContainsKey(row.Node.Id) ? new("pending") : null;
        Render($"已完成 0 / {selected.Count}");
        string message;
        try
        {
            await NodeLatencyProbe.RunClaudeAsync(selected.Values.Select(row => row.Node).ToArray(), available, (id, result) =>
            {
                Dispatcher.Invoke(() =>
                {
                    selected[id].Result = result;
                    if (result.State != "running") finished++;
                    if (!token.IsCancellationRequested) Progress.Text = $"已完成 {finished} / {selected.Count}";
                });
            }, token.Token);
            message = $"检测完成 · {selected.Values.Count(row => row.Result?.Reachable == true)} 个节点 API 可达";
        }
        catch (OperationCanceledException) { message = $"检测已取消 · 已完成 {finished} / {selected.Count}"; }
        catch (Exception) { message = "专项检测未完成 · 请检查本地代理内核后重试"; }
        cancellation = null;
        foreach (var row in selected.Values)
            if (row.Result?.State is "pending" or "running") row.Result = new(token.IsCancellationRequested ? "cancelled" : "failed");
        Render(message);
        if (closeAfterRun) Close();
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || (sender as System.Windows.Controls.Button)?.Tag is not ProbeRow { Result.Reachable: true } row) return;
        SelectedNode = row.Node;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        OnlySelected.IsChecked = false;
        Search.Focus();
    }

    internal void PreviewResults()
    {
        if (!Environment.GetCommandLineArgs().Contains("--smoke-test")) throw new InvalidOperationException("Isolated UI fixture required.");
        var sample = rows.Where(row => row.Picked).Take(3).ToArray();
        sample[0].Result = new("reachable",401,282);
        sample[1].Result = new("timeout");
        sample[2].Result = new("tls");
        OnlySelected.IsChecked = true;
        Render("界面示例 · 1 个节点 API 可达");
    }

    private sealed class ProbeRow(ProxyNode node, bool picked, ClaudeProbeWindow window) : INotifyPropertyChanged
    {
        private bool isPicked = picked;
        private ClaudeConnectivity.Result? result;
        public ProxyNode Node => node;
        public bool Picked
        {
            get => isPicked;
            set
            {
                if (isPicked == value || !CanPick) return;
                isPicked = value;
                window.FilterChanged(window, new RoutedEventArgs());
                window.Render();
            }
        }
        public ClaudeConnectivity.Result? Result { get => result; set { result = value; Changed(); } }
        public bool CanPick => window.cancellation is null &&
            (isPicked || window.rows.Count(row => row.Picked) < ClaudeConnectivity.MaxNodes);
        public bool CanUse => window.cancellation is null && isPicked && result?.Reachable == true;
        public string ResultText => result?.Text ?? "";
        public bool HasResult => result is not null;
        public Brush ResultBrush => (Brush)window.FindResource(result?.State switch
        {
            "reachable" => "Success", "timeout" or "response" => "Warning",
            "failed" or "tls" or "invalid" => "Error", _ => "Muted"
        });
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Changed() => PropertyChanged?.Invoke(this, new(null));
    }
}
