using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace Launcher.Core;

public static class ClaudeConnectivity
{
    public const string ApiUrl = "https://api.anthropic.com/v1/models";
    public const string LoginUrl = "https://claude.ai/login";
    public const int MaxNodes = 12;
    public const int Parallelism = 4;

    public sealed record Result(string State, int Code = 0, int? Milliseconds = null)
    {
        public bool Reachable => State == "reachable";
        public string Text => State switch
        {
            "reachable" => $"API 可达 · HTTP {Code} · {Milliseconds} ms",
            "response" => $"API 返回 HTTP {Code} · {Milliseconds} ms",
            "timeout" => "连接超时",
            "tls" => "TLS 或证书校验失败",
            "invalid" => "节点或链路失效",
            "cancelled" => "已取消",
            "running" => "检测中",
            "pending" => "等待检测",
            _ => "API 连接失败"
        };
    }

    public static LatencyPlan Build(IReadOnlyList<ProxyNode> selected, IReadOnlyList<ProxyNode> nodes,
        int controlPort, int proxyPort, string secret)
    {
        if (selected.Count > MaxNodes || proxyPort is < 1024 or > 65535 || proxyPort == controlPort)
            throw new ArgumentException("专项检测节点或端口超出范围。");

        var plan = NodeLatency.Build(selected, nodes, controlPort, secret);
        var users = new JsonArray();
        var rules = new JsonArray();
        foreach (var tag in plan.Tags.Values.Distinct())
        {
            users.Add(new JsonObject { ["username"] = tag, ["password"] = secret });
            rules.Add(new JsonObject { ["inbound"] = "claude-probe", ["auth_user"] = tag, ["outbound"] = tag });
        }
        rules.Add(new JsonObject { ["inbound"] = "claude-probe", ["action"] = "reject" });
        plan.Config["inbounds"] = new JsonArray(new JsonObject
        {
            ["type"] = "socks", ["tag"] = "claude-probe", ["listen"] = "127.0.0.1",
            ["listen_port"] = proxyPort, ["users"] = users
        });
        plan.Config["route"]!["rules"] = rules;
        return plan;
    }

    public static async Task<Result> MeasureAsync(int port, string secret, string user, CancellationToken token,
        string url = ApiUrl, int timeoutMilliseconds = 5000, X509Certificate2? trustedFixture = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeoutMilliseconds);
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://127.0.0.1:{port}") { Credentials = new NetworkCredential(user, secret) },
            AllowAutoRedirect = false,
            UseCookies = false
        };
        if (trustedFixture is not null)
        {
            var chain = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            chain.CustomTrustStore.Add(trustedFixture);
            handler.SslOptions.CertificateChainPolicy = chain;
        }
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        var elapsed = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            var code = (int)response.StatusCode;
            return new(code is >= 200 and < 300 or 401 ? "reachable" : "response", code, Math.Max(1, (int)elapsed.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("timeout"); }
        catch (HttpRequestException ex)
        {
            if (trustedFixture is not null && ex.HttpRequestError == HttpRequestError.SecureConnectionError)
                throw new IOException(ex.GetBaseException().Message, ex);
            return new(ex.HttpRequestError == HttpRequestError.SecureConnectionError ? "tls" : "failed");
        }
    }
}
