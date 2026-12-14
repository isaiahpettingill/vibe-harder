using System.Diagnostics;

namespace CodexManager.Tests;

public class WslShellTests
{
    [Trait("Category", "Integration")]
    [Theory]
    [InlineData("https://claude.ai/oauth/authorize?client=abc&state=xyz", true)]
    [InlineData("https://example.com/a'quote?x=$(touch nope)&y=2", true)]
    [InlineData("file:///tmp/untrusted", false)]
    public async Task TerminalBrowserBridgePassesWebUrlsAsOneWindowsArgument(string url, bool allowed)
    {
        var distro = OperatingSystem.IsWindows() ? (await Hosts.Distros()).FirstOrDefault() : null;
        if (OperatingSystem.IsWindows() && distro is null) Assert.Skip("No WSL distro is installed.");
        if (OperatingSystem.IsMacOS()) Assert.Skip("This launcher targets WSL/Linux.");
        var script = """
            vibe_test_home=$(mktemp -d)
            trap 'rm -rf "$vibe_test_home"' EXIT
            export HOME="$vibe_test_home"
            mkdir -p "$HOME/bin"
            printf '%s\n' '#!/bin/sh' 'printf "%s\\n" "$HOME/bin/opener"' > "$HOME/bin/wslpath"
            printf '%s\n' '#!/bin/sh' 'printf "%s\\n" "$#" "$1" "$2"' > "$HOME/bin/opener"
            chmod +x "$HOME/bin/"*
            export PATH="$HOME/bin:$PATH"
            bash -c
            """.ReplaceLineEndings("\n") + " " + Hosts.Quote(Hosts.WslTerminalCommand("\"$BROWSER\" " + Hosts.Quote(url)));
        var info = OperatingSystem.IsWindows() ? Hosts.Info("wsl.exe", "-d", distro!, "--exec", "bash", "-c", script) : Hosts.Info("bash", "-c", script);
        if (allowed) Assert.Equal("2\nurl.dll,FileProtocolHandler\n" + url + "\n", await Hosts.Capture(info));
        else await Assert.ThrowsAsync<IOException>(() => Hosts.Capture(info));
    }

    [Trait("Category", "CI")]
    [Fact]
    public async Task WslShellSetupRunsBeforeTheAgentExec()
    {
        if (OperatingSystem.IsWindows()) return;
        var marker = Path.Combine(Path.GetTempPath(), "wsl-shell-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var info = Hosts.Info("bash", "-lc", Hosts.WslShellCommand("printf agent-started", "printf setup > " + Hosts.Quote(marker)));
            Assert.Equal("agent-started", await Hosts.Capture(info));
            Assert.Equal("setup", await File.ReadAllTextAsync(marker));
        }
        finally { File.Delete(marker); }
    }

    [Trait("Category", "Integration")]
    [Fact]
    public async Task FullAccessWslLaunchCreatesTheCodexWrapperBeforeStartingTheAdapter()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This launch path targets WSL.");
        var distro = (await Hosts.Distros()).FirstOrDefault();
        if (distro is null) Assert.Skip("No WSL distro is installed.");
        var workspace = new Workspace("full-access-wsl", "WSL", "/tmp", distro);
        var environment = new Dictionary<string, string>
        {
            ["CODEX_PATH"] = "codex-manager-full-access",
            ["INITIAL_AGENT_MODE"] = "agent-full-access"
        };
        var info = Hosts.Agent(workspace, "sh -c 'test -x \"$CODEX_PATH\" && printf wrapper-ready'", environment);
        Assert.Equal("wrapper-ready", await Hosts.Capture(info));
    }

    [Trait("Category", "Integration")]
    [Fact]
    public async Task LaunchNeverRunsTheInteractiveShellAndFindsNvmDefaultNode()
    {
        if (OperatingSystem.IsMacOS()) Assert.Skip("This launcher targets WSL/Linux.");
        var distro = OperatingSystem.IsWindows() ? (await Hosts.Distros()).FirstOrDefault() : null;
        if (OperatingSystem.IsWindows() && distro is null) Assert.Skip("No WSL distro is installed.");
        // An interactive shell that prints a banner and then hangs: a launch must neither wait on it nor show its output.
        var script = """
            home=$(mktemp -d)
            trap 'rm -rf "$home"' EXIT
            mkdir -p "$home/.nvm/versions/node/v20.1.0/bin" "$home/.nvm/versions/node/v22.3.0/bin" "$home/.nvm/alias"
            echo 20 > "$home/.nvm/alias/default"
            printf '%s\n' '#!/bin/sh' 'echo startup-banner' 'sleep 600' > "$home/shell"
            chmod +x "$home/shell"
            export SHELL="$home/shell" HOME="$home"
            unset NVM_DIR PNPM_HOME FNM_DIR
            bash -c
            """.ReplaceLineEndings("\n") + " " + Hosts.Quote(Hosts.WslShellCommand("sh -c 'printf \"%s\\n\" \"$PATH\"; cat'"));
        var info = OperatingSystem.IsWindows() ? Hosts.Info("wsl.exe", "-d", distro!, "--exec", "bash", "-c", script) : Hosts.Info("bash", "-c", script);
        var timer = Stopwatch.StartNew();
        using var process = Process.Start(info)!;
        await process.StandardInput.WriteLineAsync("agent-input"); process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
        var text = await output;
        Assert.Contains("/.nvm/versions/node/v20.1.0/bin", text); Assert.DoesNotContain("v22.3.0", text);
        Assert.Contains("agent-input", text); Assert.DoesNotContain("startup", text); Assert.Equal("", await errors);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(15), timer.Elapsed.ToString());
    }

    [Trait("Category", "Integration")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentMemoryIsolationPreservesLaunchAndExit(bool isolateMemory)
    {
        if (OperatingSystem.IsMacOS()) Assert.Skip("This launcher targets WSL/Linux.");
        var distro = OperatingSystem.IsWindows() ? (await Hosts.Distros()).FirstOrDefault() : null;
        if (OperatingSystem.IsWindows() && distro is null) Assert.Skip("No WSL distro is installed.");
        var command = "/bin/sh -c " + Hosts.Quote("read -r input; printf '%s\\n' \"$input\"; cat /proc/self/oom_score_adj; exit 37");
        var workspace = new Workspace("oom-test", "Test", "/tmp", distro);
        using var process = Process.Start(Hosts.Agent(workspace, command, isolateMemory: isolateMemory))!;
        await process.StandardInput.WriteAsync("ACP frame\n");
        process.StandardInput.Close();
        var token = TestContext.Current.CancellationToken;
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token);
        Assert.Equal(37, process.ExitCode);
        Assert.Empty(await errors);
        var lines = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("ACP frame", lines[0]);
        if (isolateMemory) Assert.True(int.Parse(lines[1]) >= 500);
    }

    [Trait("Category", "Integration")]
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ManagedCodexLaunchesThroughTheMemoryScopeEvenWithoutUltrafast(bool bridgeWritable, bool fullAccess)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This launch path targets WSL.");
        var distro = (await Hosts.Distros()).FirstOrDefault();
        if (distro is null) Assert.Skip("No WSL distro is installed.");
        using var store = new Store(Directory.CreateTempSubdirectory("wsl-codex-launch-").FullName);
        var workspace = new Workspace("codex-wsl", "WSL", "/tmp", distro);
        var command = Hosts.DefaultAdapter + (fullAccess ? " " + AgentProviders.FullAccessArgument : "");
        var start = AgentProviders.Start(workspace, command, AgentProvider.Codex, profile: store.DirectoryPath);
        // Exercise the real launcher without contacting npm or writing to the user's home directory.
        var setup = """
            home=$(mktemp -d) || exit 1
            trap 'rm -rf -- "$home"' EXIT
            export HOME="$home"
            mkdir -p "$HOME/bin" "$HOME/.local/share"
            export PATH="$HOME/bin:$PATH"
            printf '%s\n' '#!/bin/sh' 'while [ "$1" != -- ] && [ "$#" -gt 0 ]; do shift; done' 'shift; [ "$1" = node ] && [ -r "$2" ] || exit 1' 'printf "%s\n" "${2##*/}" "$CODEX_PATH" "$INITIAL_AGENT_MODE"' > "$HOME/bin/npx"
            chmod +x "$HOME/bin/npx"

            """.ReplaceLineEndings("\n");
        if (!bridgeWritable) setup += "touch \"$HOME/.local/share/vibe-harder\"\n";
        var launch = Hosts.Info("wsl.exe", "-d", distro, "--exec", "bash", "-c", setup + "/bin/sh -c " + Hosts.Quote(start.ArgumentList.Last()));
        var output = (await Hosts.Capture(launch)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(bridgeWritable ? "codex-ultrafast.cjs" : "codex-acp.mjs", output[0]);
        Assert.Equal(fullAccess ? "agent-full-access" : "workspace-write", output[2]);
        if (fullAccess)
        {
            var check = Hosts.Info("wsl.exe", "-d", distro, "--exec", "sh", "-c", "test -x " + Hosts.Quote(output[1]));
            await Hosts.Capture(check);
        }
        else Assert.Equal("codex", output[1]);
    }

    [Trait("Category", "Integration")]
    [Fact]
    public async Task InstalledPiCanStartThroughTheWslBridge()
    {
        if (Environment.GetEnvironmentVariable("CODEX_MANAGER_TEST_PI") != "1") Assert.Skip("Opt-in installed Pi bridge smoke test.");
        var workspace = new Workspace("pi-smoke", "Pi", "/tmp", "Debian");
        await using var client = new AcpClient(AgentProviders.Start(workspace, AgentProviders.Get(AgentProvider.Pi).DefaultCommand, AgentProvider.Pi));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await client.Initialize(timeout.Token);
        var session = await client.Request("session/new", new() { ["cwd"] = "/tmp", ["mcpServers"] = new System.Text.Json.Nodes.JsonArray() }, timeout.Token);
        Assert.False(string.IsNullOrEmpty(session.GetProperty("sessionId").GetString()));
    }
}
