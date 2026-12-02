namespace Launcher.Core;

public static class StorageUsage
{
    public sealed record Snapshot(long Temporary, long BrowserProfiles, long Kernel, bool KernelPresent, string? KernelDirectory);

    public static Snapshot Read(string root, long temporary)
    {
        var kernel = BrowserKernel.Current is { } package ? BrowserKernel.InstallPath(root, package) : null;
        var profiles = Bytes(Path.Combine(root, "browser-environment")) + Bytes(Path.Combine(root, "fingerprint-environment"));
        return new(temporary + BrowserKernel.StagingDirectories(root).Sum(Bytes), profiles, kernel is null ? 0 : Bytes(kernel),
            kernel is not null && Directory.Exists(kernel), kernel);
    }

    public static long Bytes(string path)
    {
        BrowserKernel.EnsureUnlinked(path);
        if (!Directory.Exists(path)) return 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        long bytes = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (item is FileInfo file)
                {
                    try { bytes += file.Length; }
                    catch (FileNotFoundException) { }
                }
                else if (item is DirectoryInfo child) pending.Push(child);
            }
        }
        return bytes;
    }

    public static string Format(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000.0:0.00} GB",
        >= 1_000_000 => $"{bytes / 1_000_000.0:0.0} MB",
        >= 1_000 => $"{bytes / 1_000.0:0.0} KB",
        _ => $"{bytes} B"
    };
}
