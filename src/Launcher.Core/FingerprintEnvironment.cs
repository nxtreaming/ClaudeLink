using System.Security.Cryptography;
using System.Text.Json;

namespace Launcher.Core;

public static class FingerprintEnvironment
{
    public sealed record Identity(Guid? Id, int Preset, string Language);
    public sealed record LaunchPlan(string Executable, string ProfilePath, string[] Arguments, string Configuration);

    private sealed record Preset(int Cores, string Vendor, string Renderer, string DefaultSansSerif, string[] Fonts);
    private static readonly Preset[] WindowsPresets =
    [
        new(4, "Google Inc. (Intel)", "ANGLE (Intel, Intel(R) UHD Graphics 630 Direct3D11 vs_5_0 ps_5_0, D3D11)", "Tahoma", ["Arial", "Calibri", "Consolas", "Segoe UI", "Tahoma", "Times New Roman"]),
        new(8, "Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce GTX 1660 SUPER Direct3D11 vs_5_0 ps_5_0, D3D11)", "Segoe UI", ["Arial", "Calibri", "Cambria", "Georgia", "Segoe UI", "Times New Roman"]),
        new(12, "Google Inc. (AMD)", "ANGLE (AMD, AMD Radeon RX 6600 Direct3D11 vs_5_0 ps_5_0, D3D11)", "Verdana", ["Arial", "Consolas", "Segoe UI", "Trebuchet MS", "Verdana", "Times New Roman"])
    ];
    private static readonly Preset[] MacPresets =
    [
        new(8, "Apple Inc.", "Apple M1", "Verdana", ["Arial", "Helvetica", "Menlo", "Times New Roman", "Verdana"]),
        new(10, "Apple Inc.", "Apple M2 Pro", "Helvetica Neue", ["Arial", "Georgia", "Helvetica Neue", "Menlo", "Times New Roman"]),
        new(12, "Apple Inc.", "Apple M3 Pro", "Trebuchet MS", ["Arial", "Helvetica", "Monaco", "Times New Roman", "Trebuchet MS"])
    ];
    private static readonly Preset[] MacIntelPresets =
    [
        new(4, "Intel Inc.", "Intel(R) Iris(TM) Plus Graphics 650", "Verdana", ["Arial", "Helvetica", "Menlo", "Times New Roman", "Verdana"]),
        new(8, "Intel Inc.", "Intel(R) UHD Graphics 630", "Helvetica Neue", ["Arial", "Georgia", "Helvetica Neue", "Menlo", "Times New Roman"]),
        new(12, "ATI Technologies Inc.", "AMD Radeon Pro 5500M", "Trebuchet MS", ["Arial", "Helvetica", "Monaco", "Times New Roman", "Trebuchet MS"])
    ];
    private static Preset[] Presets => OperatingSystem.IsMacOS()
        ? BrowserKernel.Current?.Platform == "mac.arm64" ? MacPresets : MacIntelPresets
        : WindowsPresets;
    private static string Root(string appRoot) => Path.Combine(appRoot, "fingerprint-environment");
    private static string IdentityPath(string appRoot) => Path.Combine(Root(appRoot), "identity.json");

    public static Identity? Load(string appRoot)
    {
        var path = IdentityPath(appRoot);
        BrowserKernel.EnsureUnlinked(path);
        if (!File.Exists(path)) return null;
        var identity = JsonSerializer.Deserialize<Identity>(File.ReadAllText(path));
        if (identity is null || identity.Preset < 0 || identity.Preset >= Presets.Length)
            throw new IOException("已保存的指纹配置无法读取。");
        return identity;
    }

    public static string? ProfilePath(string appRoot) => Load(appRoot)?.Id is { } id ? Profile(appRoot, id) : null;
    private static string Profile(string appRoot, Guid id) => Path.Combine(Root(appRoot), id.ToString("D"));

    public static Identity Prepare(string appRoot, string language)
    {
        var previous = Load(appRoot);
        if (previous?.Id is not null) return previous;
        var preset = RandomNumberGenerator.GetInt32(Presets.Length - (previous is null ? 0 : 1));
        if (previous is not null && preset >= previous.Preset) preset++;
        var identity = new Identity(Guid.NewGuid(), preset, language);
        Save(appRoot, identity);
        return identity;
    }

    private static void Save(string appRoot, Identity identity)
    {
        var path = IdentityPath(appRoot);
        Directory.CreateDirectory(Root(appRoot));
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(stage, JsonSerializer.Serialize(identity)); File.Move(stage, path, true); }
        finally { File.Delete(stage); }
    }

    public static void Forget(string appRoot)
    {
        if (Load(appRoot) is { Id: { } id } identity)
        {
            if (Directory.Exists(Profile(appRoot, id))) throw new IOException("请先关闭并清除指纹环境的独立配置。");
            Save(appRoot, identity with { Id = null });
        }
    }

    public static string Configuration(Identity identity)
    {
        var preset = Presets[identity.Preset];
        var fallbackFonts = OperatingSystem.IsMacOS() ? new[] { "PingFang SC", "Songti SC" } : new[] { "Microsoft YaHei", "SimSun" };
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["webGl:vendor"] = preset.Vendor,
            ["webGl:renderer"] = preset.Renderer,
            ["fonts"] = preset.Fonts.Concat(fallbackFonts).ToArray(),
            ["navigator.hardwareConcurrency"] = preset.Cores,
            ["navigator.language"] = identity.Language
        });
    }

    public static LaunchPlan PrepareLaunch(string appRoot, string language, int? proxyPort)
    {
        var package = BrowserKernel.Current ?? throw new IOException("当前架构不支持指纹内核。");
        var executable = BrowserKernel.InstalledExecutable(appRoot, package) ?? throw new IOException("请先下载指纹内核。");
        var identity = Prepare(appRoot, language);
        var profile = Profile(appRoot, identity.Id!.Value);
        BrowserKernel.EnsureUnlinked(Path.Combine(profile, "user.js"));
        Directory.CreateDirectory(profile);
        var prefs = new Dictionary<string, object>
        {
            ["intl.accept_languages"] = identity.Language,
            ["browser.startup.page"] = 0,
            ["browser.shell.checkDefaultBrowser"] = false,
            ["browser.cache.disk.capacity"] = 65536,
            ["browser.cache.disk.smart_size.enabled"] = false,
            ["identity.fxaccounts.enabled"] = false,
            ["font.name.sans-serif.x-western"] = Presets[identity.Preset].DefaultSansSerif,
            // The dedicated profile supplies a persistent rendering preset. Firefox's built-in
            // readback randomization would otherwise add a different offset on each browser restart.
            ["privacy.baselineFingerprintingProtection.overrides"] = "-CanvasRandomization,-EfficientCanvasRandomization",
            ["privacy.fingerprintingProtection.overrides"] = "-CanvasRandomization,-EfficientCanvasRandomization",
            ["network.proxy.type"] = proxyPort.HasValue ? 1 : 5
        };
        if (proxyPort is { } port)
        {
            prefs["network.proxy.http"] = prefs["network.proxy.ssl"] = "127.0.0.1";
            prefs["network.proxy.http_port"] = prefs["network.proxy.ssl_port"] = port;
        }
        File.WriteAllLines(Path.Combine(profile, "user.js"), prefs.Select(item =>
            $"user_pref({JsonSerializer.Serialize(item.Key)}, {JsonSerializer.Serialize(item.Value)});"));
        return new(executable, profile, ["-no-remote", "-profile", profile, "about:blank"], Configuration(identity));
    }
}
