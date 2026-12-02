namespace Launcher.Core;

public static class ConnectionDiagnosis
{
    public sealed record Facts(int ApiCode = 0, int WebCode = 0, int SignInCode = 0, int OAuthCode = 0,
        string ApiFailure = "", bool Connected = false, bool HasReport = false, bool StartFailed = false,
        bool RecoveryPending = false, bool StrictPending = false, bool HasNodes = true, bool? ApiReachable = null, bool? ExitVerified = null);
    public sealed record Advice(string Title, string Detail, string Action, string Button);

    public static Advice Suggest(Facts facts)
    {
        if (facts.RecoveryPending)
            return new("上次会话需要恢复", "先恢复上次记录的临时网络设置，再重新连接。", "restore", "恢复临时设置");
        if (!facts.HasNodes)
            return new("还没有可用节点", "导入节点或订阅后即可检查连接。", "add", "添加节点");
        if (!facts.HasReport)
            return facts.StartFailed
                ? new("本地代理启动失败", "复制诊断摘要，或在节点管理里测试其他常用节点。", "nodes", "查看节点")
                : new("等待连接检测", "连接当前节点，检查本地代理、API 和登录页。", "retry", "连接并检测");
        if (facts.ApiCode is 429 or >= 500)
            return new($"API 返回 HTTP {facts.ApiCode}", "已收到服务端响应。请查看服务状态，稍后重新检测。", "status", "查看服务状态");
        if (facts.ApiCode is 403 or 451)
            return new($"API 拒绝请求 · HTTP {facts.ApiCode}", "请核对服务可用性和组织访问设置。", "help", "查看官方排障说明");
        if (!(facts.ApiReachable ?? (facts.ApiCode is >= 200 and < 300 or 401)))
        {
            if (FailureLabel(facts.ApiFailure) == "TLS 校验失败")
                return new("API 的 TLS 校验失败", "检查系统日期、系统证书和代理设置，再重新检测。", "retry", "重新检测");
            return new("当前连接未通过 API 检测", "可在节点管理中对比常用节点。", "nodes", "查看节点");
        }
        if (facts.WebCode is < 200 or >= 400 || facts.SignInCode is < 200 or >= 400 || facts.OAuthCode is < 200 or >= 400)
            return new(facts.WebCode == 403 ? "API 可达 · 登录页返回 HTTP 403" : "API 可达 · 登录流程待核对",
                "在浏览器中打开 Claude 登录页，核对实际访问结果。", "browser", "用浏览器核对登录页");
        if (facts.ExitVerified == false)
            return new("API 可达 · 出口未验证", "重新检测以核对当前代理的网络出口。", "retry", "重新检测");
        if (facts.StrictPending)
            return new("API 可达 · 自定义预检有待核对", "查看下方出口、TUN、IPv6 和时区结果。", "", "");
        return new("API 和登录页已响应", "可打开 Claude，在官方客户端确认账户授权。", "", "");
    }

    public static string Summary(Facts facts, string version)
    {
        string Http(int code) => !facts.HasReport ? "未检测" : code is >= 100 and <= 599 ? $"HTTP {code}" : "无 HTTP 响应";
        var api = Http(facts.ApiCode);
        if (facts.HasReport && facts.ApiCode == 0) api += $" · {FailureLabel(facts.ApiFailure)}";
        return string.Join(Environment.NewLine,
            $"Claude Link {version} · {(OperatingSystem.IsWindows() ? "Windows" : "macOS")}",
            facts.Connected ? "本地代理：已连接" : facts.StartFailed ? "本地代理：启动失败" : "本地代理：未连接",
            $"API：{api}",
            $"登录页：{Http(facts.WebCode)}",
            $"登录跳转：{Http(facts.SignInCode)}",
            $"OAuth：{Http(facts.OAuthCode)}",
            facts.RecoveryPending ? "临时网络设置：等待恢复" : "临时网络设置：无待恢复记录",
            "账户授权：未验证");
    }

    private static string FailureLabel(string reason) =>
        reason.Contains("TLS", StringComparison.Ordinal) ? "TLS 校验失败" :
        reason.Contains("DNS", StringComparison.Ordinal) ? "DNS 解析失败" :
        reason.Contains("超时", StringComparison.Ordinal) ? "超时" :
        reason.Length > 0 ? "请查看检查结果" : "请求已检查";
}
