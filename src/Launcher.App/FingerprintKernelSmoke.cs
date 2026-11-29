using Launcher.App.Services;
using Launcher.Core;

namespace Launcher.App;

public static partial class IntegrationSmoke
{
    private sealed record FingerprintReading(string Canvas, string? Renderer, string Fonts, int Cores);

    public static async Task<int> VerifyFingerprintKernelAsync(string output)
    {
        using var workspace = new TemporaryData.TestWorkspace();
        var root = workspace.DirectoryPath;
        const string html = """
<!doctype html><html lang="en"><meta charset="utf-8"><script>
const c = document.createElement('canvas'); c.width = 220; c.height = 60;
const ctx = c.getContext('2d'); ctx.font = '17px sans-serif';
ctx.fillStyle='#142b44'; ctx.fillRect(1,2,150,28); ctx.fillStyle='#ece5cc'; ctx.fillText('Claude Link / browser test',5,24);
const fonts=['Arial','Consolas','Cambria','Georgia','Tahoma','Segoe UI','Verdana'].map(name=>{
    ctx.font='18px "'+name+'", monospace'; return ctx.measureText('WMl final 123').width;
}).join(',');
let renderer=null;
try { const gl=document.createElement('canvas').getContext('webgl');
    const info=gl?.getExtension('WEBGL_debug_renderer_info');
    if (gl && info) renderer=String(gl.getParameter(info.UNMASKED_RENDERER_WEBGL));
} catch {}
fetch('/result?'+encodeURIComponent(JSON.stringify({Canvas:c.toDataURL(), Renderer:renderer, Fonts:fonts, Cores:navigator.hardwareConcurrency}))).catch(()=>{});
</script>
""";
        try
        {
            using var download = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            await BrowserKernel.InstallAsync(root, null, _ => { }, download.Token);
            TaskCompletionSource<string>? sample = null;
            await using var fixture = new HttpFixture(html) { ContentType = "text/html; charset=utf-8", ObserveRequest = header =>
            {
                const string marker = "GET /result?";
                if (!header.StartsWith(marker, StringComparison.Ordinal)) return;
                var end = header.IndexOf(' ', marker.Length);
                if (end > marker.Length) Volatile.Read(ref sample)?.TrySetResult(Uri.UnescapeDataString(header[marker.Length..end]));
            } };
            async Task<FingerprintReading> Observe(FingerprintEnvironment.LaunchPlan plan)
            {
                var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref sample, result);
                var launch = ProcessTools.Hidden(plan.Executable, [..plan.Arguments[..^1], "-headless", $"http://127.0.0.1:{fixture.Port}/"]);
                launch.WorkingDirectory = Path.GetDirectoryName(plan.Executable)!;
                launch.Environment["CAMOU_CONFIG_1"] = plan.Configuration;
                using var browser = Process.Start(launch) ?? throw new IOException("Can not start the optional browser fixture.");
                try
                {
                    var data = await result.Task.WaitAsync(TimeSpan.FromSeconds(75));
                    return JsonSerializer.Deserialize<FingerprintReading>(data) ?? throw new IOException("Empty browser fixture response.");
                }
                finally
                {
                    if (!browser.HasExited) { browser.Kill(entireProcessTree: true); await browser.WaitForExitAsync(); }
                }
            }
            var plan = FingerprintEnvironment.PrepareLaunch(root, "en-US", null);
            var original = await Observe(plan);
            var reopened = await Observe(FingerprintEnvironment.PrepareLaunch(root, "ja-JP", null));
            if (!TemporaryData.TryRemoveTree(Path.GetDirectoryName(plan.ProfilePath)!, Path.GetFileName(plan.ProfilePath)))
                throw new IOException("Temporary browser fixture did not unlock its profile.");
            FingerprintEnvironment.Forget(root);
            var renewed = await Observe(FingerprintEnvironment.PrepareLaunch(root, "en-US", null));
            var stable = original == reopened;
            var canvasChanged = original.Canvas != renewed.Canvas;
            var fontsChanged = original.Fonts != renewed.Fonts;
            var hardwareChanged = original.Cores != renewed.Cores;
            var webglMeasured = original.Renderer is not null && renewed.Renderer is not null;
            var webglChanged = webglMeasured && original.Renderer != renewed.Renderer;
            var verified = stable && canvasChanged && fontsChanged && hardwareChanged && (!webglMeasured || webglChanged);
            AppPaths.WriteJson(output, new { Verified = verified, Stable = stable, CanvasChanged = canvasChanged, FontsChanged = fontsChanged,
                HardwareChanged = hardwareChanged, WebGlMeasured = webglMeasured, WebGlChanged = webglChanged, Kernel = BrowserKernel.Version,
                CanvasStable = original.Canvas == reopened.Canvas, FontsStable = original.Fonts == reopened.Fonts,
                HardwareStable = original.Cores == reopened.Cores, WebGlStable = original.Renderer == reopened.Renderer });
            return verified ? 0 : 1;
        }
        catch (Exception ex)
        {
            AppPaths.WriteJson(output, new { Verified = false, Error = ex.Message, Type = ex.GetType().Name });
            return 1;
        }
    }
}
