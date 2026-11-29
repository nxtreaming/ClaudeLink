using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
try
{
    var input = await Console.In.ReadToEndAsync();
    if (Encoding.UTF8.GetByteCount(input) > 16 * 1024 * 1024) throw new FormatException("请求内容过大。");
    var request = JsonNode.Parse(input) ?? throw new FormatException("请求为空。");
    var operation = request["operation"]?.ToString();
    if (operation == "install-browser-kernel")
    {
        using var cancellation = new CancellationTokenSource();
        using var signal = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM,
            context => { context.Cancel = true; cancellation.Cancel(); });
        await BrowserKernel.InstallAsync(RequiredRoot(request), request["proxyPort"]?.GetValue<int>(),
            progress => Console.WriteLine(JsonSerializer.Serialize(progress)), cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(BrowserKernel.GetStatus(RequiredRoot(request))));
        return 0;
    }
    object result = operation switch
    {
        "parse" => Parse(request),
        "config" => Config(request),
        "merge" => Merge(request),
        "latency-config" => NodeLatency.Build(request["selected"]!.Deserialize<List<ProxyNode>>()!, request["nodes"]!.Deserialize<List<ProxyNode>>()!, request["port"]!.GetValue<int>(), request["secret"]!.ToString()),
        "browser-kernel-status" => new { Kernel = BrowserKernel.GetStatus(RequiredRoot(request)), Environment = FingerprintEnvironment.Load(RequiredRoot(request)), ProfilePath = FingerprintEnvironment.ProfilePath(RequiredRoot(request)) },
        "fingerprint-launch" => FingerprintEnvironment.PrepareLaunch(RequiredRoot(request), request["language"]?.ToString() ?? "en-US", request["proxyPort"]?.GetValue<int>()),
        "fingerprint-forget" => ForgetFingerprint(request),
        _ => throw new FormatException("不支持的操作。")
    };
    Console.Write(JsonSerializer.Serialize(result, JsonDefaults.Pretty));
    return 0;
}
catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or ArgumentException or IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
{
    Console.WriteLine(JsonSerializer.Serialize(new { Error = ex switch
    {
        FormatException or IOException => ex.Message,
        HttpRequestException => "无法下载内核，请检查网络后重试。",
        OperationCanceledException => "下载已取消或网络等待超时。",
        _ => "节点或配置无效，请检查格式。"
    } }));
    return 1;
}

static string RequiredRoot(JsonNode request) => request["root"]?.ToString() is { } value && Path.IsPathFullyQualified(value)
    ? value : throw new FormatException("数据目录无效。");

static object ForgetFingerprint(JsonNode request)
{
    FingerprintEnvironment.Forget(RequiredRoot(request));
    return new { Removed = true };
}

static object Parse(JsonNode request)
{
    var text = request["text"]?.ToString() ?? "";
    var result = request["subscription"]?.GetValue<bool>() == true ? NodeImporter.ParseSubscription(text) : NodeImporter.Parse(text);
    return new { Nodes = result.Nodes, Warnings = result.Warnings, Traffic = SubscriptionTraffic.Parse(request["usageHeader"]?.ToString()) };
}
static object Config(JsonNode request)
{
    var node = request["node"]?.Deserialize<ProxyNode>() ?? throw new FormatException("请选择节点。");
    var port = request["port"]?.GetValue<int>() ?? 17890;
    var tun = request["tun"]?.GetValue<bool>() ?? false;
    var config = CoreConfigBuilder.Build(node, port, tun, request["routeEnabled"]?.GetValue<bool>() ?? true, request["nodes"]?.Deserialize<List<ProxyNode>>());
    if (request["platform"]?.ToString() == "macos" && tun)
    {
        var inbound = config["inbounds"]!.AsArray().First(x => x?["type"]?.ToString() == "tun")!.AsObject();
        inbound.Remove("interface_name"); // Darwin allocates a free utun interface.
    }
    return new { Config = config };
}
static object Merge(JsonNode request)
{
    var settings = request["settings"]?.Deserialize<LauncherSettings>() ?? throw new FormatException("配置为空。");
    var subscription = request["subscription"]?.Deserialize<Subscription>() ?? throw new FormatException("订阅为空。");
    var parsed = new ImportResult();
    parsed.Nodes.AddRange(request["nodes"]?.Deserialize<List<ProxyNode>>() ?? []);
    SubscriptionMerge.Replace(settings, subscription, parsed);
    return new { Nodes = settings.Nodes, SelectedNodeId = settings.SelectedNodeId };
}
