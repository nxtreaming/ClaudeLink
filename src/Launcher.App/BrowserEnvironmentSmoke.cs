using Launcher.App.Services;

namespace Launcher.App;

public static partial class IntegrationSmoke
{
    private static async Task CheckBrowserEnvironmentAsync(Action<bool, string> assert)
    {
        const string html = """
<!doctype html><meta charset="utf-8"><pre id="browser-state"></pre><script>
const previous = localStorage.getItem('profile-value');
const cookie = document.cookie.includes('profile-cookie=saved');
localStorage.setItem('profile-value', 'saved');
document.cookie = 'profile-cookie=saved; Max-Age=3600; SameSite=Lax';
document.getElementById('browser-state').textContent = JSON.stringify({previous, cookie, language: navigator.language, scale: devicePixelRatio});
</script>
""";
        await using var fixture = new HttpFixture(html) { ContentType = "text/html; charset=utf-8" };
        var url = $"http://127.0.0.1:{fixture.Port}/profile";
        var browser = CheckBrowser.Select("auto");
        var identity = BrowserEnvironment.Prepare(BrowserEnvironment.Load(), browser.Id, "en-GB");
        var profile = BrowserEnvironment.Profile(identity);
        Task<JsonNode> Read(BrowserEnvironment.Identity item, Func<Task>? inspect = null)
        {
            var start = BrowserEnvironment.StartInfo(browser, item, proxyPort: null);
            start.ArgumentList[^1] = url;
            return ReadNativeBrowserStateAsync(browser, BrowserEnvironment.Profile(item), item.Language, url, launch: start, inspect: inspect);
        }

        var first = await Read(identity, async () =>
        {
            var blocked = false;
            try { await BrowserEnvironment.DeleteAsync(); }
            catch (IOException ex) { blocked = ex.Message.Contains("仍在使用", StringComparison.Ordinal); }
            assert(blocked && Directory.Exists(profile), "Active reusable browser profile cannot be removed");
        });
        var saved = BrowserEnvironment.Prepare(BrowserEnvironment.Load(), browser.Id, "ja-JP");
        var reopened = await Read(saved);
        assert(identity == saved && first["previous"] is null && reopened["previous"]?.ToString() == "saved" &&
            first["cookie"]?.GetValue<bool>() == false && reopened["cookie"]?.GetValue<bool>() == true &&
            reopened["language"]?.ToString() == "en-GB" && first["scale"]?.ToString() == reopened["scale"]?.ToString(),
            "Reopened browser keeps persistent cookies, website storage, language and effective device scale");
        await BrowserEnvironment.DeleteAsync();
        assert(!Directory.Exists(profile) && BrowserEnvironment.Load()?.Id is null && File.Exists(Path.Combine(AppPaths.Root, "settings.dat")),
            "Deleting the reusable environment removes its profile and preserves launcher settings");
        var replacement = BrowserEnvironment.Prepare(BrowserEnvironment.Load(), browser.Id, "en-GB");
        var fresh = await Read(replacement);
        assert(replacement.Id != identity.Id && replacement.Preset != identity.Preset && fresh["previous"] is null && fresh["cookie"]?.GetValue<bool>() == false &&
            first["scale"]?.ToString() != fresh["scale"]?.ToString(), "Recreating the environment starts with empty storage and a different observed device scale");
        await BrowserEnvironment.DeleteAsync();
    }
}
