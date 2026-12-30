using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;

namespace CodexManager.Tests;

public class PiFastModeTests
{
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public async Task SpeedSelectorAndSlashCommandUseTheSameSessionPriorityTier(bool eligible, bool useResponses, bool canSelect, bool astra)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        using var store = new Store(Directory.CreateTempSubdirectory("pi-fast-test-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath);
        var (bin, launch) = InstallFixture(store, workspace);
        var bridge = Path.Combine(store.DirectoryPath, "pi-fast-mode", "pi-fast-acp.cjs");
        var start = Hosts.Info("node", bridge);
        start.Environment["PATH"] = bin + Path.PathSeparator + launch.Environment["PATH"];
        using var process = Process.Start(start)!;
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(token);
            var id = 0;
            JsonArray? discovered = null;
            JsonArray? available = null;
            async Task<JsonObject> Request(string method, object parameters)
            {
                var current = ++id;
                await process.StandardInput.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", id = current, method, @params = parameters }));
                while (await process.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    var packet = JsonNode.Parse(line)!.AsObject();
                    if ((int?)packet["id"] == current) return packet;
                    var update = packet["params"]?["update"];
                    discovered = update?["availableCommands"]?.AsArray() ?? discovered;
                    available = update?["configOptions"]?.AsArray() ?? available;
                }
                throw new IOException(await stderr);
            }
            static string? Selection(JsonNode? options, string id) => options?.AsArray().FirstOrDefault(v => (string?)v?["id"] == id)?["currentValue"]?.GetValue<string>();
            static string? Speed(JsonNode? options) => Selection(options, "fast-mode");
            async Task<JsonNode?> Prompt(string text) => (await Request("session/prompt", new { sessionId = "chat", prompt = new[] { new { type = "text", text } } }))["result"];
            async Task CheckTier(string? expected)
            {
                var payload = await Prompt("test request");
                Assert.Equal(expected, (string?)payload?["service_tier"]);
                Assert.Equal("xhigh", (string?)payload?["reasoning"]?["effort"]);
            }
            var first = await Request("session/new", new { sessionId = "chat", eligible, useResponses, astra });
            Assert.Equal(canSelect ? "off" : null, Speed(first["result"]?["configOptions"]));
            Assert.Contains(discovered!, command => (string?)command?["name"] == "fast");
            Assert.Equal(astra ? "off" : null, Selection(first["result"]?["configOptions"], "persistent-thinking"));
            await CheckTier(null);
            if (astra)
            {
                var persistent = await Request("session/set_config_option", new { sessionId = "chat", configId = "persistent-thinking", value = "on" });
                Assert.Equal("on", Selection(persistent["result"]?["configOptions"], "persistent-thinking"));
                await Prompt("/fast persistent:off"); // An argument must not act as a second command.
                var body = await Prompt("Long-running task");
                if (useResponses)
                {
                    Assert.Null(body?["reasoning"]?["effort"]);
                    Assert.Equal("24h", (string?)body?["reasoning"]?["experimental"]?["persistent"]?["deadline"]);
                    Assert.Contains(body!["tools"]!.AsArray(), tool => (string?)tool?["type"] == "clock");
                }
                else
                {
                    Assert.Equal("disabled", (string?)body?["reasoning"]?["effort"]);
                    Assert.Contains(body!["input"]!.AsArray(), item => (string?)item?["role"] == "developer");
                }
                await Prompt("/persistent off");
                Assert.Equal("off", Selection(available, "persistent-thinking"));
                await CheckTier(null);
            }
            var selection = await Request("session/set_config_option", new { sessionId = "chat", configId = "fast-mode", value = "on" });
            if (canSelect)
            {
                Assert.Equal("on", Speed(selection["result"]?["configOptions"]));
                await CheckTier("priority");
                var resumed = await Request("session/load", new { sessionId = "chat", eligible, useResponses });
                Assert.Equal("on", Speed(resumed["result"]?["configOptions"]));
                var thinking = await Request("session/set_config_option", new { sessionId = "chat", configId = "thought_level", value = "xhigh" });
                Assert.Equal("on", Speed(thinking["result"]?["configOptions"]));
                var attached = await Request("session/prompt", new { sessionId = "chat", prompt = new[] { new { type = "text", text = "/fast off" }, new { type = "text", text = "Attached file: notes.txt" } } });
                Assert.Equal(-32602, (int?)attached["error"]?["code"]);
                await CheckTier("priority");
                await Request("session/set_model", new { sessionId = "chat", eligible = false });
                Assert.Null(Speed(available));
                await CheckTier(null);
                await Request("session/set_model", new { sessionId = "chat", eligible, useResponses });
                Assert.Equal("on", Speed(available));
                var control = await Prompt("/fast off");
                Assert.True((bool?)control?["_meta"]?["vibeHarderPiSpeedControl"]);
                Assert.Equal("off", Speed(available));
                await CheckTier(null);
            }
            else
            {
                Assert.Equal(-32602, (int?)selection["error"]?["code"]);
                await Prompt("/fast on");
                await CheckTier(null);
            }
            var fresh = await Request("session/new", new { sessionId = "fresh", eligible = true });
            Assert.Equal("off", Speed(fresh["result"]?["configOptions"]));
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, await stderr);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task PiChatSpeedMenuControlsTheCurrentChatOnly()
    {
        var previous = Environment.GetEnvironmentVariable("CODEX_MANAGER_DATA");
        var directory = Directory.CreateTempSubdirectory("pi-speed-ui-").FullName;
        Environment.SetEnvironmentVariable("CODEX_MANAGER_DATA", directory);
        try
        {
            using (var store = new Store(directory))
            {
                var workspace = new Workspace("w", "Pi speed", directory);
                store.Save(workspace);
                store.Save(new Chat { Id = "pi", WorkspaceId = "w", Provider = AgentProvider.Pi });
                InstallFixture(store, workspace);
                var launcher = Path.Combine(directory, "fixture.cjs");
                await File.WriteAllTextAsync(launcher, """
                    const path = require('node:path');
                    process.env.PATH = path.join(__dirname, 'node_modules', '.bin') + path.delimiter + process.env.PATH;
                    require('./pi-fast-mode/pi-fast-acp.cjs');
                    """, TestContext.Current.CancellationToken);
                store.Setting(AgentProviders.CommandKey(AgentProvider.Pi, false), $"node \"{launcher}\"");
                store.Setting("globalConfig:Pi:fast-mode", "on");
            }
            var window = new MainWindow { Width = 700 };
            window.Show();
            try
            {
                var chat = (Chat)UiTests.Named<ListBox>(window, "Chats_w").SelectedItem!;
                var panel = UiTests.Named<WrapPanel>(window, "ConfigOptionsPanel");
                async Task Wait(Func<bool> check)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!check() && DateTime.UtcNow < deadline) await Task.Delay(20, TestContext.Current.CancellationToken);
                    Assert.True(check());
                }
                string? Speed() => chat.ConfigOptions.FirstOrDefault(c => c.Id == "fast-mode")?.Current;
                UiTests.Named<ComposerEditor>(window, "Composer").Text = "/fast status";
                UiTests.Named<Button>(window, "SendButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(() => !chat.Busy && panel.IsEffectivelyEnabled && Speed() == "off");
                var button = panel.Children.OfType<Button>().Single(b => b.Name == "Config_fast-mode");
                var menu = Assert.IsType<MenuFlyout>(button.Flyout);
                menu.ShowAt(button);
                Assert.Single(menu.Items.OfType<MenuItem>(), item => item.IsEnabled).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Wait(() => Speed() == "on");
                Assert.Equal("xhigh", chat.ConfigOptions.Single(c => c.Id == "thought_level").Current);
                menu.Hide();
            }
            finally { window.Close(); await Task.Delay(200, TestContext.Current.CancellationToken); }
        }
        finally { Environment.SetEnvironmentVariable("CODEX_MANAGER_DATA", previous); }
    }

    private static (string Bin, ProcessStartInfo Launch) InstallFixture(Store store, Workspace workspace)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(store.DirectoryPath, "node_modules", "pi-acp", "dist"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "pi-fast-acp-fixture.cjs"), Path.Combine(fixture.FullName, "index.js"));
        var bin = Directory.CreateDirectory(Path.Combine(store.DirectoryPath, "node_modules", ".bin")).FullName;
        BundledPackages.Pin(store, workspace, new Dictionary<string, string> { ["pi-acp"] = "0.0.34" });
        return (bin, AgentProviders.Start(workspace, AgentProviders.LaunchCommand(store, workspace, AgentProvider.Pi), AgentProvider.Pi, profile: store.DirectoryPath));
    }
}
