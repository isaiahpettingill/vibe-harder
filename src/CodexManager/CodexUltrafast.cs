using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Platform;

namespace CodexManager;

internal static class CodexUltrafast
{
    private const string Argument = "--vibe-harder-codex-ultrafast";
    internal const string SpeedOption = "fast-mode";
    private const string FullAccessKey = "VIBE_HARDER_ULTRAFAST_FULL_ACCESS";
    private const string Script = "codex-ultrafast.cjs";
    // The bridge runs the codex-acp built from packages/codex-acp, which supports Daybreak.
    private const string Adapter = "codex-acp.mjs";
    private const string AdapterKey = "VIBE_HARDER_CODEX_ACP";
    private static readonly Lazy<string> Bridge = new(() => Asset(Script));
    private static readonly Lazy<string> AdapterSource = new(() => Asset(Adapter));

    private static string Asset(string name)
    {
        using var reader = new StreamReader(AssetLoader.Open(new Uri("avares://VibeHarder.UI/Assets/Agents/" + name)));
        return reader.ReadToEnd();
    }

    // The shipped launcher with its pinned Codex, and launchers saved before the adapter moved into the app.
    internal static bool IsManagedAdapter(string command) =>
        Regex.IsMatch(command, @"^npx -y (?:--prefer-offline )?(?:--package=@agentclientprotocol/codex-acp@\S+ )?--package=@openai/codex@\S+ -- codex-acp(?:\s|$)");

    internal static string RemoveArgument(string command) => Regex.Replace(command, $@"(?<!\S){Argument}(?!\S)", "").Trim();

    internal static ProcessStartInfo Start(Workspace workspace, string command, Dictionary<string, string> environment, bool fullAccess, string? profile)
    {
        // Apply only the approval settings that the normal Codex launcher resolved.
        environment[FullAccessKey] = fullAccess ? "1" : "0";
        // The bridge is optional. Both launch paths use the same bundled adapter and approval settings.
        var adapter = InstallAdapter(profile);
        if (workspace.IsWsl)
        {
            // The adapter is too large for the command line, so WSL's node reads the Windows copy.
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Bridge.Value));
            var setup = $$"""
                {{AdapterKey}}=$(wslpath -u {{Hosts.Quote(adapter)}}) || exit 1
                export {{AdapterKey}}
                vibe_codex_dir="$HOME/.local/share/vibe-harder/codex-ultrafast"
                if (
                  umask 077
                  mkdir -p "$vibe_codex_dir" || exit 1
                  vibe_codex_tmp=$(mktemp -d "$vibe_codex_dir/install.XXXXXX") || exit 1
                  trap 'rm -rf -- "$vibe_codex_tmp"' 0
                  printf '%s' '{{encoded}}' | base64 -d > "$vibe_codex_tmp/{{Script}}" &&
                  printf '%s\n' '#!/bin/sh' 'exec node "$(dirname "$0")/{{Script}}" "$@"' > "$vibe_codex_tmp/codex" &&
                  chmod 700 "$vibe_codex_tmp/codex" &&
                  mv -f "$vibe_codex_tmp/{{Script}}" "$vibe_codex_dir/{{Script}}" &&
                  mv -f "$vibe_codex_tmp/codex" "$vibe_codex_dir/codex"
                ) && [ -f "$vibe_codex_dir/{{Script}}" ] && [ -r "$vibe_codex_dir/{{Script}}" ] &&
                    [ -f "$vibe_codex_dir/codex" ] && [ -x "$vibe_codex_dir/codex" ]; then
                  export VIBE_HARDER_CODEX_WRAPPER="$vibe_codex_dir/codex"
                  set -- "$vibe_codex_dir/{{Script}}" --acp
                else
                  printf '%s\n' 'Codex Ultrafast bridge is unavailable; running standard Codex.' >&2
                  set -- "${{AdapterKey}}"
                fi
                """.ReplaceLineEndings("\n");
            command = command.Replace(" -- codex-acp", " -- node \"$@\"", StringComparison.Ordinal);
            return Hosts.Agent(workspace, command, environment, setup, isolateMemory: true);
        }

        var directory = Path.Combine(profile ?? Store.DataDirectory, "codex-ultrafast");
        var bridge = Path.Combine(directory, Script);
        var wrapper = Path.Combine(directory, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        string Quote(string value) => OperatingSystem.IsWindows() ? "'" + value.Replace("'", "''") + "'" : Hosts.Quote(value);
        try
        {
            Directory.CreateDirectory(directory);
            Install(bridge, Bridge.Value);
            Install(wrapper, OperatingSystem.IsWindows()
                ? $"@echo off\r\nnode \"%~dp0{Script}\" %*\r\n"
                : $"#!/bin/sh\nexec node \"$(dirname \"$0\")/{Script}\" \"$@\"\n", executable: true);
            environment[AdapterKey] = adapter;
            environment["VIBE_HARDER_CODEX_WRAPPER"] = wrapper;
            command = command.Replace(" -- codex-acp", " -- node " + Quote(bridge) + " --acp", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine("Codex Ultrafast bridge: " + error.Message);
            command = command.Replace(" -- codex-acp", " -- node " + Quote(adapter), StringComparison.Ordinal);
        }
        return Hosts.Agent(workspace, command, environment, isolateMemory: true);
    }

    private static string InstallAdapter(string? profile)
    {
        var directory = Path.Combine(profile ?? Store.DataDirectory, "agent-adapters");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Adapter);
        Install(path, AdapterSource.Value);
        return path;
    }

    private static void Install(string path, string content, bool executable = false)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, content);
            if (executable && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
