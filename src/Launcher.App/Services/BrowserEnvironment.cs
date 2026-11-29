using System.Globalization;

namespace Launcher.App.Services;

internal static class BrowserEnvironment
{
    internal sealed record Identity(string? Id, string Browser, string Language, int Preset);

    private static readonly (int Width, int Height, int Scale)[] Presets =
        [(1280, 800, 100), (1360, 850, 110), (1240, 820, 120), (1280, 840, 125), (1200, 800, 133), (1120, 760, 150)];

    private static string Root => Path.Combine(AppPaths.Root, "browser-environment");
    private static string IdentityFile => Path.Combine(Root, "identity.json");
    internal static string Profile(Identity identity) => Path.Combine(Root, identity.Id!);

    private static void CheckRoot()
    {
        if (!TemporaryData.IsUnlinkedPath(Root) ||
            (File.Exists(IdentityFile) && (File.GetAttributes(IdentityFile) & FileAttributes.ReparsePoint) != 0))
            throw new IOException("独立浏览器环境的路径无效。");
    }

    internal static Identity? Load()
    {
        CheckRoot();
        if (!File.Exists(IdentityFile)) return null;
        var identity = AppPaths.ReadJson<Identity>(IdentityFile);
        if (identity is null || identity.Preset < 0 || identity.Preset >= Presets.Length ||
            (identity.Id is not null && (!Guid.TryParseExact(identity.Id, "N", out _) ||
             identity.Browser is not ("chrome" or "edge") ||
             identity.Language is not ("en-US" or "en-GB" or "zh-CN" or "ja-JP") ||
             !TemporaryData.IsUnlinkedPath(Profile(identity)))))
            throw new IOException("独立浏览器环境记录无法读取。");
        return identity;
    }

    internal static string Describe(Identity identity) =>
        $"已保存 · {(identity.Browser == "chrome" ? "Chrome" : "Edge")} · {identity.Language} · 缩放 {Presets[identity.Preset].Scale}%";

    internal static Identity Prepare(Identity? current, string browser, string language)
    {
        if (current?.Id is not null && Directory.Exists(Profile(current))) return current;
        var choices = Presets.Length - (current is null ? 0 : 1);
        var preset = RandomNumberGenerator.GetInt32(choices);
        if (current is not null && preset >= current.Preset) preset++;
        var identity = new Identity(Guid.NewGuid().ToString("N"), browser, CheckBrowser.NormalizeLanguage(language), preset);
        AppPaths.WriteJson(IdentityFile, identity);
        CheckBrowser.PrepareProfile(Profile(identity), identity.Language);
        return identity;
    }

    internal static ProcessStartInfo StartInfo(BrowserInstallation browser, Identity identity, int? proxyPort)
    {
        var (width, height, scale) = Presets[identity.Preset];
        var info = CheckBrowser.StartInfo(browser, Profile(identity), identity.Language, proxyPort, [], inheritSystemProxy: true);
        info.ArgumentList.Add("--force-device-scale-factor=" + (scale / 100.0).ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(FormattableString.Invariant($"--window-size={width},{height}"));
        info.ArgumentList.Add("--disk-cache-size=67108864");
        info.ArgumentList.Add("--disable-sync");
        info.ArgumentList.Add("--new-window");
        info.ArgumentList.Add("about:blank");
        return info;
    }

    private static async Task RequireIdleAsync(Identity identity)
    {
        var commands = await TemporaryData.RunningCommandsAsync();
        if (commands is null) throw new IOException("暂时无法确认浏览器状态，请稍后重试。");
        if (commands.Any(command => command.Contains(Profile(identity), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("独立浏览器环境仍在使用，请先关闭它的所有窗口后重试。");
    }

    internal static async Task OpenAsync(string browserPreference, string language, int? proxyPort)
    {
        var current = Load();
        var saved = current?.Id is not null && Directory.Exists(Profile(current));
        var browser = CheckBrowser.Select(saved ? current!.Browser : browserPreference);
        if (saved) await RequireIdleAsync(current!);
        var identity = Prepare(current, browser.Id, language);
        using var process = Process.Start(StartInfo(browser, identity, proxyPort)) ?? throw new IOException("无法打开独立浏览器环境。");
    }

    internal static async Task DeleteAsync()
    {
        var identity = Load();
        if (identity?.Id is null) return;
        await RequireIdleAsync(identity);
        if (!TemporaryData.TryRemoveTree(Root, identity.Id)) throw new IOException("独立浏览器环境尚未删除，请关闭窗口并检查目录权限。");
        AppPaths.WriteJson(IdentityFile, identity with { Id = null, Browser = "", Language = "" });
    }
}
