using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Launcher.Core;

public static class BrowserKernel
{
    public const string Version = "159.0-beta.43";
    public sealed record Package(string Platform, long Bytes, string Sha256, string Executable);
    public sealed record Status(bool Supported, bool Installed, long Bytes, string Version);
    public sealed record Progress(string Stage, long Bytes, long Total);

    public static Package? Current => (OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture) switch
    {
        (true, _, Architecture.X64) => new("win.x86_64", 1327924520, "e9bba4a1057dec1ecb84c40d860529b67ecd18a70a3ad47ad4055522f3b092b4", "camoufox.exe"),
        (_, true, Architecture.Arm64) => new("mac.arm64", 1303552990, "7a9e73d261912566ba29170fdaf9d8d98be6b15e228727b3f72ad7a69ef89bdc", "Camoufox.app/Contents/MacOS/camoufox"),
        (_, true, Architecture.X64) => new("mac.x86_64", 1311552357, "388ef3c7c36b53f5ec3fdf1ccc60efd1cea1d8b16656ac1e8025fe421256b695", "Camoufox.app/Contents/MacOS/camoufox"),
        _ => null
    };

    private static string Base(string appRoot) => Path.GetFullPath(Path.Combine(appRoot, "fingerprint-kernel"));
    internal static string InstallPath(string appRoot, Package package) => Path.Combine(Base(appRoot), Version + "-" + package.Platform);

    public static string? InstalledDirectory(string appRoot) => Current is { } package ? InstallPath(appRoot, package) : null;

    public static void Uninstall(string appRoot)
    {
        if (InstalledDirectory(appRoot) is not { } directory || !Directory.Exists(directory)) return;
        EnsureUnlinked(directory);
        var root = Base(appRoot);
        using var lease = InstallLease(root);
        var removed = Path.Combine(root, "removing");
        DeleteStage(removed);
        Directory.Move(directory, removed);
        DeleteStage(removed);
    }

    public static int CleanStaging(string appRoot)
    {
        var root = Base(appRoot);
        if (!Directory.Exists(root)) return 0;
        using var lease = InstallLease(root);
        return StagingDirectories(appRoot).Count(DeleteStage);
    }

    internal static IEnumerable<string> StagingDirectories(string appRoot)
    {
        var root = Base(appRoot);
        yield return Path.Combine(root, "installing");
        yield return Path.Combine(root, "removing");
    }

    private static FileStream InstallLease(string root)
    {
        var lockPath = Path.Combine(root, ".install-lock");
        EnsureUnlinked(lockPath);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public static Status GetStatus(string appRoot) => Current is { } package
        ? new(true, InstalledExecutable(appRoot, package) is not null, package.Bytes, Version)
        : new(false, false, 0, Version);

    public static string? InstalledExecutable(string appRoot, Package package)
    {
        var installed = InstallPath(appRoot, package);
        var marker = Path.Combine(installed, ".verified");
        var executable = Path.Combine(installed, package.Executable);
        if (!File.Exists(marker) || !File.Exists(executable)) return null;
        EnsureUnlinked(marker);
        EnsureUnlinked(executable);
        return File.ReadAllText(marker) == package.Sha256 ? executable : null;
    }

    public static void EnsureUnlinked(string path)
    {
        for (string? part = Path.GetFullPath(path); part is not null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("浏览器组件或配置目录包含链接，无法安全使用。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static async Task InstallAsync(string appRoot, int? proxyPort, Action<Progress> report, CancellationToken token)
    {
        var package = Current ?? throw new IOException("当前系统架构没有可用的指纹内核。");
        var root = Base(appRoot);
        EnsureUnlinked(root);
        Directory.CreateDirectory(root);
        using var lease = InstallLease(root);
        if (InstalledExecutable(appRoot, package) is not null) return;
        var stage = Path.Combine(root, "installing");
        DeleteStage(stage);
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < package.Bytes + 2_700_000_000L)
            throw new IOException("内核下载和解包需要约 4 GB 可用空间。");
        Directory.CreateDirectory(stage);
        try
        {
            var archive = Path.Combine(stage, "browser.zip");
            var payload = Path.Combine(stage, "payload");
            using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) };
            if (proxyPort is { } port) handler.Proxy = new WebProxy($"http://127.0.0.1:{port}");
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ClaudeLink/BrowserKernel");
            var uri = $"https://github.com/daijro/camoufox/releases/download/v{Version}/camoufox-{Version}-{package.Platform}.zip";
            using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            headersDeadline.CancelAfter(TimeSpan.FromSeconds(45));
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, headersDeadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != package.Bytes)
                throw new IOException("内核下载大小与发布信息不一致。");
            await using (var remote = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var local = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                var buffer = new byte[256 * 1024];
                long total = 0, displayed = -1_048_576;
                int count;
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    count = await remote.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    total += count;
                    if (total > package.Bytes) throw new IOException("内核下载超出预期大小。");
                    hash.AppendData(buffer, 0, count);
                    await local.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (total - displayed >= 1_048_576 || total == package.Bytes)
                    {
                        report(new("download", total, package.Bytes));
                        displayed = total;
                    }
                }
                if (total != package.Bytes || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), package.Sha256, StringComparison.Ordinal))
                    throw new IOException("指纹内核完整性校验失败，请重新下载。");
            }
            report(new("extract", package.Bytes, package.Bytes));
            await ExtractAsync(archive, payload, token).ConfigureAwait(false);
            if (!File.Exists(Path.Combine(payload, package.Executable))) throw new IOException("压缩包内缺少浏览器程序。");
            await File.WriteAllTextAsync(Path.Combine(payload, ".verified"), package.Sha256, token).ConfigureAwait(false);
            var installed = InstallPath(appRoot, package);
            if (Directory.Exists(installed)) throw new IOException("已有内核目录无法验证，请检查数据目录。");
            Directory.Move(payload, installed);
        }
        finally { DeleteStage(stage); }
    }

    private static bool DeleteStage(string stage)
    {
        if (!Directory.Exists(stage)) return false;
        EnsureUnlinked(stage);
        Directory.Delete(stage, recursive: true);
        return true;
    }

    public static async Task ExtractAsync(string archive, string payload, CancellationToken token)
    {
        var root = Path.GetFullPath(payload) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(payload);
        using var zip = ZipFile.OpenRead(archive);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var path = Path.GetFullPath(Path.Combine(payload, name));
            var mode = (entry.ExternalAttributes >> 16) & 0xffff;
            if (!path.StartsWith(root, StringComparison.Ordinal) || name.Contains(':') || (mode & 0xf000) == 0xa000 ||
                (total += entry.Length) > 6L * 1024 * 1024 * 1024)
                throw new IOException("内核压缩包含有无效的路径或文件。");
            if (name.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var source = entry.Open();
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous);
            await source.CopyToAsync(target, token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows() && (mode & 0x49) != 0)
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
    }
}
