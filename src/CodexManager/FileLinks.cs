using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodexManager;

public static class FileLinks
{
    public static string CacheDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "VibeHarder-links");
    public static Func<string, Task>? OpenNativeFile { get; set; }
    private const string SandboxPrefix = "sandbox:";
    private const string LocationSuffix = @"(?::\d+(?::\d+)?|#L\d+(?:C\d+)?(?:-L?\d+(?:C\d+)?)?)$";

    // Codex writes file links as sandbox:/abs/path, sandbox:/D:/path or sandbox://relative/path.
    // The prefix is stripped so they open like the plain path; another URL behind it stays unsupported.
    internal static string NormalizeSandboxLink(string target)
    {
        if (!target.StartsWith(SandboxPrefix, StringComparison.OrdinalIgnoreCase)) return target;
        var path = target[SandboxPrefix.Length..];
        if (path.StartsWith("//", StringComparison.Ordinal)) path = path[2..];
        if (Regex.IsMatch(path, @"^/[A-Za-z]:[/\\]")) path = path[1..];
        var decoded = Regex.Replace(Uri.UnescapeDataString(path), LocationSuffix, "");
        if (string.IsNullOrWhiteSpace(decoded) || decoded.Any(char.IsControl) || Regex.IsMatch(decoded, @"^[A-Za-z][A-Za-z0-9+.-]+:")) return target;
        // Resolve reads a drive path as a file URI, which keeps percent escapes.
        if (path[0] is '/' or '\\' || Regex.IsMatch(path, @"^[A-Za-z]:[/\\]")) return Uri.UnescapeDataString(path);
        // A root-level file with a line suffix otherwise looks like a URI scheme.
        return Uri.TryCreate(path, UriKind.Absolute, out _) ? "./" + path : path;
    }

    public static string Resolve(string target, Workspace workspace)
    {
        var path = NormalizeSandboxLink(target.Trim());
        if (path.StartsWith(SandboxPrefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unsupported sandbox link.");
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile) path = uri.LocalPath;
        else path = Uri.UnescapeDataString(path);
        path = Regex.Replace(path, LocationSuffix, "");
        if (Regex.IsMatch(path, @"^/[A-Za-z]:[/\\]")) path = path[1..];
        if (workspace.IsWsl && !Regex.IsMatch(path, @"^[A-Za-z]:[/\\]") && !path.StartsWith(@"\\"))
        {
            if (!path.StartsWith('/')) path = workspace.Path.TrimEnd('/') + "/" + path;
            // DrvFS files already have a Windows path. Routing them through the
            // WSL network share can fail with access denied even when C:\ is readable.
            var drive = Regex.Match(path, @"^/mnt/([a-zA-Z])(?:/|$)");
            if (drive.Success)
                return drive.Groups[1].Value.ToUpperInvariant() + @":\" + path[drive.Length..].Replace('/', '\\');
            return @"\\wsl.localhost\" + workspace.Distro + path.Replace('/', '\\');
        }
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : Path.GetFullPath(path, workspace.Path);
    }

    internal const string DirectoryAppKey = "directoryLinkApp";
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".appref-ms", ".application", ".bat", ".cmd", ".com", ".command", ".cpl", ".desktop", ".exe", ".hta", ".inf", ".ins", ".isp", ".jar", ".js", ".jse", ".lnk",
        ".mjs", ".cjs", ".msc", ".msi", ".msp", ".pif", ".pl", ".ps1", ".ps1xml", ".py", ".pyw", ".rb", ".reg", ".scf", ".scr", ".sh", ".url", ".vb", ".vbe", ".vbs", ".ws", ".wsc", ".wsf", ".wsh"
    };

    internal static Task Open(string path, string? directoryApp, TopLevel top) => Open(path, directoryApp, async filePath =>
    {
        if (await top.StorageProvider.TryGetFileFromPathAsync(new Uri(filePath)) is not { } file) return false;
        using (file) return await top.Launcher.LaunchFileAsync(file);
    }, info => Process.Start(info)?.Dispose(), Reveal);

    internal static async Task Open(string path, string? directoryApp, Func<string, Task<bool>> openDocument, Action<ProcessStartInfo> start, Action<string> reveal)
    {
        if (Directory.Exists(path))
        {
            if (!IsApplicationBundle(path)) start(DirectoryLaunch(path, directoryApp));
            else reveal(path);
            return;
        }
        if (!File.Exists(path)) throw new FileNotFoundException("File not found on this host.", path);
        // A file link must not launch a program, shortcut, or install script.
        try
        {
            var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
            if (CanOpenDocument(path) && CanOpenDocument(target) && await openDocument(path)) return;
        }
        catch (Exception error) when (error is Win32Exception or IOException or NotSupportedException)
        { AppDiagnostics.Record("Open linked document", error); }
        reveal(path);
    }

    internal static bool IsDirectoryApp(string? app) => !string.IsNullOrWhiteSpace(app) && Path.IsPathFullyQualified(app) &&
        (OperatingSystem.IsWindows() ? Path.GetExtension(app).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(app) :
            IsApplicationBundle(app) && Directory.Exists(app) || File.Exists(app) &&
            (File.GetUnixFileMode(app) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);

    private static bool CanOpenDocument(string path)
    {
        var extension = Path.GetExtension(path).TrimEnd(' ', '.');
        return !ExecutableExtensions.Contains(extension) && (!OperatingSystem.IsWindows() || extension.Length > 0);
    }

    private static bool IsApplicationBundle(string path) => OperatingSystem.IsMacOS() &&
        Path.GetExtension(Path.TrimEndingDirectorySeparator(path)).Equals(".app", StringComparison.OrdinalIgnoreCase);

    private static ProcessStartInfo DirectoryLaunch(string path, string? app)
    {
        if (IsDirectoryApp(app))
        {
            var custom = new ProcessStartInfo(app!) { UseShellExecute = false };
            if (IsApplicationBundle(app!))
            {
                custom.FileName = "/usr/bin/open";
                custom.ArgumentList.Add("-a"); custom.ArgumentList.Add(app!); custom.ArgumentList.Add("--");
            }
            custom.ArgumentList.Add(path);
            return custom;
        }
        if (OperatingSystem.IsWindows()) return new ProcessStartInfo(path) { UseShellExecute = true };
        return OperatingSystem.IsMacOS() ? new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-a", "Finder", "--", path } }
            : new ProcessStartInfo("xdg-open") { ArgumentList = { path } };
    }

    public static void Reveal(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("File not found on this host.", path);
        var info = new ProcessStartInfo { UseShellExecute = true };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = "explorer.exe";
            if (File.Exists(path)) info.ArgumentList.Add("/select,");
            info.ArgumentList.Add(path);
        }
        else if (OperatingSystem.IsMacOS()) { info.FileName = "open"; info.ArgumentList.Add("-R"); info.ArgumentList.Add(path); }
        else { info.FileName = "xdg-open"; info.ArgumentList.Add(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!); }
        Process.Start(info)?.Dispose();
    }

    public static async Task<JsonNode> Read(JsonObject request, Workspace workspace)
    {
        var path = Resolve(request["path"]!.GetValue<string>(), workspace);
        if (Directory.Exists(path)) throw new IOException("This link points to a folder. Open it through Open workspace.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var offset = request["offset"]?.GetValue<long>() ?? 0;
        if (offset < 0 || offset > stream.Length) throw new IOException("Invalid file offset.");
        var stamp = File.GetLastWriteTimeUtc(path).Ticks;
        if (request["stamp"] is { } expected && expected.GetValue<long>() != stamp) throw new IOException("File changed while downloading. Open the link again.");
        stream.Position = offset;
        var bytes = new byte[(int)Math.Min(256 * 1024, stream.Length - offset)];
        await stream.ReadExactlyAsync(bytes);
        return new JsonObject { ["name"] = Path.GetFileName(path), ["length"] = stream.Length, ["stamp"] = stamp, ["data"] = Convert.ToBase64String(bytes) };
    }

    public static async Task<string> Download(Func<JsonObject, Task<JsonNode?>> call, string chatId, string target, CancellationToken token, Action<long, long>? progress = null)
    {
        var folder = Path.Combine(CacheDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string? path = null;
        try
        {
            long offset = 0; long? length = null, stamp = null;
            FileStream? output = null;
            try
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    var chunk = await call(new() { ["method"] = "file/read", ["chatId"] = chatId, ["path"] = target, ["offset"] = offset, ["stamp"] = stamp }) ?? throw new IOException("File download failed.");
                    var size = chunk["length"]!.GetValue<long>();
                    if (size < 0 || size > 512L * 1024 * 1024 || (length is not null && length != size)) throw new IOException("File is too large or changed during download.");
                    var version = chunk["stamp"]!.GetValue<long>();
                    if (stamp is not null && stamp != version) throw new IOException("File changed while downloading. Open the link again.");
                    length = size; stamp = version;
                    if (output is null)
                    {
                        var name = Path.GetFileName(chunk["name"]!.GetValue<string>().Replace('\\', '/'));
                        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") throw new IOException("Invalid filename.");
                        path = Path.Combine(folder, name); output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    }
                    var encoded = chunk["data"]!.GetValue<string>();
                    var remaining = Math.Min(256 * 1024, size - offset);
                    if (encoded.Length > (remaining + 2) / 3 * 4) throw new IOException("Invalid file download response.");
                    var bytes = Convert.FromBase64String(encoded);
                    if (bytes.Length > remaining || (bytes.Length == 0 && offset < size)) throw new IOException("Invalid file download response.");
                    await output.WriteAsync(bytes, token); offset += bytes.Length;
                    progress?.Invoke(offset, size);
                } while (offset < length);
            }
            finally { if (output is not null) await output.DisposeAsync(); }
            return path!;
        }
        catch { if (path is not null) File.Delete(path); Directory.Delete(folder); throw; }
    }
}
