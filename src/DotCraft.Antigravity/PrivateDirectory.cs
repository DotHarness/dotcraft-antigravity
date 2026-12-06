using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace DotCraft.Antigravity;

internal sealed class PrivateDirectory : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const string RunLease = "run.lock";
    private FileStream? _lease;
    private int _disposed;

    public string Path { get; }

    public PrivateDirectory(string root, string prefix) =>
        Path = Create(System.IO.Path.Combine(root, prefix + Guid.NewGuid().ToString("N")));

    private PrivateDirectory(string path, FileStream lease) => (Path, _lease) = (path, lease);

    public static PrivateDirectory CreateRun(string root)
    {
        var path = Create(System.IO.Path.Combine(root, "run-" + Guid.NewGuid().ToString("N")));
        return new PrivateDirectory(path, File.Open(System.IO.Path.Combine(path, RunLease), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
    }

    public static PrivateDirectory? TryOpenRun(string path)
    {
        try
        {
            var lease = new FileInfo(System.IO.Path.Combine(path, RunLease));
            if (IsLink(new DirectoryInfo(path)) || IsLink(lease)) return null;
            return new PrivateDirectory(path, lease.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void ReleaseRun() => Interlocked.Exchange(ref _lease, null)?.Dispose();

    public static string Create(string path)
    {
        if (Directory.Exists(path)) return path;
        var parent = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            FileSystemAclExtensions.Create(new DirectoryInfo(path), security);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    public string EnsureSubdirectory(params string[] segments)
    {
        var full = System.IO.Path.Combine([Path, .. segments]);
        Directory.CreateDirectory(full);
        return full;
    }

    public async Task WriteAsync(string relativePath, string contents, CancellationToken ct)
    {
        var full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, contents, Utf8NoBom, ct);
        ApplyPrivateFileMode(full);
    }

    public async Task WriteAtomicAsync(string relativePath, string contents, CancellationToken ct)
    {
        var full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temp, contents, Utf8NoBom, ct);
        ApplyPrivateFileMode(temp);
        File.Move(temp, full, overwrite: true);
    }

    public static void RetireLegacyTransientDirectories(string root, DateTimeOffset now)
    {
        var parent = new DirectoryInfo(root);
        if (!parent.Exists || IsLink(parent)) return;
        var cutoff = now.UtcDateTime.AddDays(-1);
        foreach (var directory in parent.EnumerateDirectories())
        {
            if ((HasGeneratedName(directory.Name, "usage-") || HasGeneratedName(directory.Name, "probe-"))
                && !IsLink(directory) && directory.LastWriteTimeUtc < cutoff)
                TryDeleteTree(directory.FullName);
        }
    }

    public static bool HasGeneratedName(string name, string prefix) =>
        name.Length == prefix.Length + 32 && name.StartsWith(prefix, StringComparison.Ordinal)
        && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    public static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ReleaseRun();
        for (var attempt = 1; Directory.Exists(Path); attempt++)
        {
            if (TryDeleteTree(Path)) return;
            if (attempt >= 30) break;
            await Task.Delay(100);
        }
    }

    private static bool TryDeleteTree(string root)
    {
        try
        {
            DeleteTreeSafely(root);
            return !Directory.Exists(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void DeleteTreeSafely(string directory)
    {
        if (!Directory.Exists(directory)) return;
        var dirInfo = new DirectoryInfo(directory);
        if (IsLink(dirInfo))
        {
            dirInfo.Delete();
            return;
        }

        foreach (var entry in dirInfo.EnumerateFileSystemInfos())
        {
            if (IsLink(entry))
            {
                entry.Delete();
                continue;
            }
            if (entry is DirectoryInfo sub)
            {
                DeleteTreeSafely(sub.FullName);
            }
            else
            {
                if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
            }
        }

        if ((dirInfo.Attributes & FileAttributes.ReadOnly) != 0)
            dirInfo.Attributes &= ~FileAttributes.ReadOnly;
        dirInfo.Delete();
    }

    private static void ApplyPrivateFileMode(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
