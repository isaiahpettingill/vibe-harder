using System.Diagnostics;
using System.Text;

namespace CodexManager;

public static class Hosts
{
    internal const string FullAccessCodexPath = "codex-manager-full-access";
    private const string WslFullAccessCodexPath = "/tmp/codex-manager-codex-full-access";
    // The app ships its own codex-acp (packages/codex-acp, see CodexUltrafast); npx installs
    // only the Codex it drives, so Codex updates do not wait for an adapter release.
    public const string DefaultAdapter = "npx -y --package=@openai/codex@latest -- codex-acp";
    internal const string PreviousDefaultAdapter = "npx -y --package=@agentclientprotocol/codex-acp@latest --package=@openai/codex@latest -- codex-acp";
    public static string ResourceDirectory => OperatingSystem.IsMacOS() && Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) == "MacOS" && Directory.Exists(Path.Combine(AppContext.BaseDirectory, "..", "Resources")) ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources")) : AppContext.BaseDirectory;
    public static string WindowsShellCommand(string command)
    {
        if (command.StartsWith("npx ", StringComparison.Ordinal)) return "npx.cmd " + command[4..];
        foreach (var name in new[] { "npm", "opencode", "codex", "claude", "dirac", "pi", "pi-acp", "cline", "vtcode" })
            if (command == name || command.StartsWith(name + " ", StringComparison.Ordinal))
                return "& $(if (Get-Command " + name + ".cmd -ErrorAction SilentlyContinue) { '" + name + ".cmd' } else { '" + name + "' })" + command[name.Length..];
        return command;
    }
    public static string LocalShellCommand(string command)
    {
        if (OperatingSystem.IsWindows()) return command;
        // Finder and desktop launchers do not inherit an interactive shell's PATH.
        var brew = OperatingSystem.IsMacOS() ? "export PATH=\"/opt/homebrew/bin:/usr/local/bin:$PATH\"\n" : "";
        return brew + MinimalPath + command;
    }
    public static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    // Agents start from the login shell's PATH plus common per-user tool directories
    // (nvm's default Node, fnm, volta, mise, pnpm, bun, ...). The user's interactive
    // shell is never run: its startup (nvm, compinit, Windows PATH entries on /mnt/c)
    // can stall for minutes, ignores SIGTERM, and a stuck launch blocks every chat.
    // Normalized: a CRLF checkout would otherwise put carriage returns into the shell script.
    private static readonly string MinimalPath = """
        vibe_add() { [ -d "$1" ] && case ":$PATH:" in *":$1:"*) ;; *) PATH="$1:$PATH" ;; esac; }
        vibe_nvm="${NVM_DIR:-$HOME/.nvm}"
        if [ -d "$vibe_nvm/versions/node" ]; then
          vibe_default=$(cat "$vibe_nvm/alias/default" 2>/dev/null); vibe_default=${vibe_default#v}
          vibe_node=$(ls -1 "$vibe_nvm/versions/node" | grep -E "^v${vibe_default}([.]|$)" | sort -V | tail -n 1)
          [ -n "$vibe_node" ] || vibe_node=$(ls -1 "$vibe_nvm/versions/node" | sort -V | tail -n 1)
          [ -n "$vibe_node" ] && vibe_add "$vibe_nvm/versions/node/$vibe_node/bin"
        fi
        for vibe_dir in /home/linuxbrew/.linuxbrew/bin "$HOME/.cargo/bin" "$HOME/go/bin" "$HOME/.deno/bin" "$HOME/.asdf/shims" \
          "$HOME/.local/share/mise/shims" "$HOME/.volta/bin" "${FNM_DIR:-$HOME/.local/share/fnm}/aliases/default/bin" \
          "${PNPM_HOME:-$HOME/.local/share/pnpm}" "${PNPM_HOME:-$HOME/.local/share/pnpm}/bin" "$HOME/.bun/bin" "$HOME/.opencode/bin" "$HOME/.local/bin"; do
          vibe_add "$vibe_dir"
        done
        export PATH

        """.ReplaceLineEndings("\n");
    public static string WslShellCommand(string command, string? setup = null, bool isolateMemory = false) =>
        MinimalPath + (isolateMemory ? LinuxAgentCommand(command, setup) : AgentShell(command, setup));
    private static string AgentShell(string command, string? setup) =>
        (string.IsNullOrEmpty(setup) ? "" : setup + "\n") + "exec " + command;
    public static string WslTerminalCommand(string command)
    {
        var opener = Path.Combine(Environment.SystemDirectory, "rundll32.exe");
        var setup = $$"""
            vibe_browser_dir="$HOME/.local/share/vibe-harder/terminal-bin"
            mkdir -p "$vibe_browser_dir"
            vibe_opener=$(wslpath -u {{Quote(opener)}})
            (umask 077; cat > "$vibe_browser_dir/xdg-open" <<VIBE_BROWSER
            #!/bin/sh
            case "\$1" in http://*|https://*) ;; *) exit 1 ;; esac
            exec "$vibe_opener" url.dll,FileProtocolHandler "\$1"
            VIBE_BROWSER
            )
            chmod 700 "$vibe_browser_dir/xdg-open"
            export BROWSER="$vibe_browser_dir/xdg-open" PATH="$vibe_browser_dir:$PATH"
            """.ReplaceLineEndings("\n");
        return WslShellCommand(command, setup);
    }
    public static string WindowsArgument(string value)
    {
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"')) return value;
        var result = new StringBuilder("\""); var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); result.Append(c); slashes = 0;
        }
        result.Append('\\', slashes * 2); return result.Append('"').ToString();
    }
    // Keep agents and their tools out of the desktop's cgroup. Scope mode keeps ACP's
    // stdio, working directory and environment; no shell or tool needs to be modified.
    internal static string LinuxAgentCommand(string command, string? setup = null) => $$"""
        { printf '%s\n' 500 > /proc/self/oom_score_adj; } 2>/dev/null || :
        # Setup and exec must share a shell: launchers can use setup's local variables and arguments.
        set -- {{Quote(AgentShell(command, setup))}}
        if [ -f /sys/fs/cgroup/cgroup.controllers ] && command -v systemd-run >/dev/null && command -v timeout >/dev/null &&
          timeout 3s systemd-run --user --scope --quiet --property=MemoryMax=75% -- /bin/true </dev/null >/dev/null 2>&1; then
          exec systemd-run --user --scope --quiet --property=MemoryMax=75% -- /bin/sh -c "$1"
        fi
        exec /bin/sh -c "$1"
        """.ReplaceLineEndings("\n");

    public static ProcessStartInfo Agent(Workspace workspace, string command, IReadOnlyDictionary<string, string>? environment = null, string? wslSetup = null, bool isolateMemory = false)
    {
        var fullAccessCodex = environment?.TryGetValue("CODEX_PATH", out var codexPath) == true && codexPath == FullAccessCodexPath;
        var launchEnvironment = environment is null ? null : new Dictionary<string, string>(environment);
        if (fullAccessCodex && !workspace.IsWsl)
        {
            var wrapper = Path.Combine(Path.GetTempPath(), OperatingSystem.IsWindows() ? "codex-manager-codex-full-access.cmd" : "codex-manager-codex-full-access");
            var content = OperatingSystem.IsWindows()
                ? "@echo off\r\ncodex --disable guardian_approval --dangerously-bypass-approvals-and-sandbox %*\r\n"
                : "#!/bin/sh\nexec codex --disable guardian_approval --dangerously-bypass-approvals-and-sandbox \"$@\"\n";
            File.WriteAllText(wrapper, content);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            launchEnvironment!["CODEX_PATH"] = wrapper;
        }
        ProcessStartInfo info;
        if (workspace.IsWsl)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WSL workspaces require Windows.");
            var setup = wslSetup;
            if (fullAccessCodex)
            {
                launchEnvironment!["CODEX_PATH"] = WslFullAccessCodexPath;
                setup = "printf '%s\\n' '#!/bin/sh' 'exec codex --disable guardian_approval --dangerously-bypass-approvals-and-sandbox \"$@\"' > " + WslFullAccessCodexPath + " && chmod +x " + WslFullAccessCodexPath + " || exit 1\n" + setup;
            }
            if (launchEnvironment is not null) command = "env " + string.Join(" ", launchEnvironment.Select(pair => Quote(pair.Key + "=" + pair.Value))) + " " + command;
            info = Info("wsl.exe", "--distribution", workspace.Distro!, "--cd", workspace.Path, "--exec", "bash", "-lc", WslShellCommand(command, setup, isolateMemory));
        }
        else if (OperatingSystem.IsWindows())
        {
            info = Info("powershell.exe", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", WindowsShellCommand(command));
            info.WorkingDirectory = workspace.Path;
            var paths = new[] { Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process), Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User), Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".opencode", "bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims") };
            paths = [.. paths, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bun", "bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VT Code")];
            info.Environment["PATH"] = string.Join(Path.PathSeparator, paths.Where(p => !string.IsNullOrWhiteSpace(p)).SelectMany(p => Environment.ExpandEnvironmentVariables(p!).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        else
        {
            var shell = isolateMemory && OperatingSystem.IsLinux() ? LinuxAgentCommand(command) : "exec " + command;
            info = Info("/bin/sh", "-lc", LocalShellCommand(shell)); info.WorkingDirectory = workspace.Path;
        }
        if (!workspace.IsWsl && launchEnvironment is not null) foreach (var pair in launchEnvironment) info.Environment[pair.Key] = pair.Value;
        return info;
    }
    public static ProcessStartInfo Info(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false) };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }
    public static async Task<string> Capture(ProcessStartInfo info, TimeSpan? duration = null)
    {
        using var process = Process.Start(info) ?? throw new IOException("Could not start " + info.FileName);
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(duration ?? TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        var output = await stdout; var error = await stderr;
        if (process.ExitCode != 0) throw new IOException(error.Trim());
        return output;
    }
    public static async Task<string[]> Distros()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var info = Info("wsl.exe", "--list", "--quiet"); info.StandardOutputEncoding = Encoding.Unicode;
        return (await Capture(info)).Replace("\0", "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
    public static async Task Validate(Workspace workspace)
    {
        if (workspace.IsWsl)
        {
            if (!workspace.Path.StartsWith('/')) throw new ArgumentException("Enter an absolute Linux path, such as /home/you/project.");
            await Capture(Info("wsl.exe", "-d", workspace.Distro!, "--exec", "test", "-d", workspace.Path));
        }
        else if (!System.IO.Path.IsPathFullyQualified(workspace.Path) || !Directory.Exists(workspace.Path)) throw new DirectoryNotFoundException("Choose an existing absolute folder path.");
    }
    public static async Task<string[]> Directories(string? distro, string path)
    {
        if (distro is null) return await Task.Run(() => Directory.GetDirectories(path).Order().ToArray());
        var output = await Capture(Info("wsl.exe", "-d", distro, "--exec", "find", "-L", path, "-mindepth", "1", "-maxdepth", "1", "-type", "d", "-print0"));
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Order().ToArray();
    }
    public static async Task<string> CreateDirectory(string? distro, string parent, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 255 || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("Enter a folder name without path separators.");
        if (distro is not null)
        {
            await Validate(new Workspace("new-folder", "", parent, distro));
            var destination = parent.TrimEnd('/') + "/" + name;
            await Capture(Info("wsl.exe", "-d", distro, "--exec", "mkdir", "--", destination));
            return destination;
        }
        return await Task.Run(() =>
        {
            if (!Path.IsPathFullyQualified(parent) || !Directory.Exists(parent)) throw new DirectoryNotFoundException("Choose an existing parent folder first.");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || OperatingSystem.IsWindows() && (name.EndsWith('.') || name.EndsWith(' ')))
                throw new ArgumentException("This folder name contains invalid characters.");
            var destination = Path.Combine(parent, name);
            if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("A folder or file with this name already exists.");
            return Directory.CreateDirectory(destination).FullName;
        });
    }
}
