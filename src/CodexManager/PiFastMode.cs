using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Platform;

namespace CodexManager;

internal static partial class PiFastMode
{
    internal const string Option = "fast-mode";
    internal const string PersistentOption = "persistent-thinking";
    private const string Bridge = "pi-fast-acp.cjs";
    private const string Extension = "pi-fast-extension.mjs";

    internal static bool IsManaged(string command) => ManagedCommand().IsMatch(command);
    internal static bool IsChatOption(string? id) => id is Option or PersistentOption;
    internal static string? CommandOption(string text) => ControlCommand().Match(text).Groups[1].Value switch
    { "fast" => Option, "persistent" => PersistentOption, _ => null };

    internal static ProcessStartInfo Start(Workspace workspace, string command, Dictionary<string, string>? environment, string? profile)
    {
        var match = ManagedCommand().Match(command);
        var version = match.Groups["version"].Value;
        if (OperatingSystem.IsWindows() && !workspace.IsWsl && Version.TryParse(version.Split('-')[0], out var pinned) && pinned < new Version(0, 0, 34))
            return Hosts.Agent(workspace, command, environment, isolateMemory: true);
        try
        {
            var directory = Path.Combine(profile ?? Store.DataDirectory, "pi-fast-mode");
            Directory.CreateDirectory(directory);
            Install(directory, "pi-astra-persistent.mjs");
            Install(directory, Extension);
            var bridge = Install(directory, Bridge);
            var package = $"npx -y {match.Groups["offline"].Value}--package=pi-acp@{version} -- node ";
            if (workspace.IsWsl)
            {
                var setup = "vibe_pi_bridge=$(wslpath -u " + Hosts.Quote(bridge) + ") || vibe_pi_bridge=; set -- \"$vibe_pi_bridge\"";
                var script = "if [ -r \"$1\" ]; then exec " + package + "\"$1\"; else exec " + command + "; fi";
                return Hosts.Agent(workspace, "sh -c " + Hosts.Quote(script) + " pi-fast \"$1\"", environment, setup, isolateMemory: true);
            }
            var quoted = OperatingSystem.IsWindows() ? "'" + bridge.Replace("'", "''") + "'" : Hosts.Quote(bridge);
            return Hosts.Agent(workspace, package + quoted, environment, isolateMemory: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine("Pi Fast mode: " + error.Message);
            return Hosts.Agent(workspace, command, environment, isolateMemory: true);
        }
    }

    private static string Install(string directory, string name)
    {
        using var reader = new StreamReader(AssetLoader.Open(new Uri("avares://VibeHarder.UI/Assets/Agents/" + name)));
        var source = reader.ReadToEnd();
        var path = Path.Combine(directory, name);
        if (File.Exists(path) && File.ReadAllText(path) == source) return path;
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temporary, source); File.Move(temporary, path, overwrite: true); }
        finally { File.Delete(temporary); }
        return path;
    }

    [GeneratedRegex(@"^npx -y (?<offline>--prefer-offline )?pi-acp@(?<version>latest|\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)$")]
    private static partial Regex ManagedCommand();
    [GeneratedRegex(@"^\s*/(fast|persistent)(?:\s|$)")]
    private static partial Regex ControlCommand();
}
