using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

namespace CodexManager.Tests;

public class MobileStartTests
{
    private static int Port()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port;
    }
    private static async Task Wait(Func<bool> predicate)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!predicate() && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(predicate());
    }
    private static T Named<T>(Control root, string name) where T : Control => root.GetLogicalDescendants().OfType<T>().First(c => c.Name == name);
    private static JsonObject Row(string id, string workspace, DateTimeOffset updated) => new() { ["id"] = id, ["workspaceId"] = workspace, ["title"] = id, ["archived"] = false, ["updated"] = updated.ToString("O"), ["status"] = "Ready", ["busy"] = false, ["provider"] = "Codex" };
    private static JsonObject Chat() => new()
    {
        ["provider"] = "Codex", ["busy"] = false, ["messages"] = new JsonArray(), ["permissions"] = new JsonArray(),
        ["config"] = new JsonArray(
            new JsonObject { ["id"] = "model", ["name"] = "Model", ["current"] = "large", ["values"] = new JsonArray(new JsonObject { ["value"] = "small", ["name"] = "Small" }, new JsonObject { ["value"] = "large", ["name"] = "Large" }) },
            new JsonObject { ["id"] = "mode", ["name"] = "Mode", ["current"] = "ask", ["values"] = new JsonArray(new JsonObject { ["value"] = "ask", ["name"] = "Ask" }, new JsonObject { ["value"] = "auto", ["name"] = "Auto" }) })
    };

    private static async Task<(RemoteServer Server, RemoteHost Host, Store Store)> Host(Func<JsonObject, JsonNode?> respond)
    {
        var directory = Path.Combine(Path.GetTempPath(), "vibe-mobile-start", Guid.NewGuid().ToString("N")); var port = Port();
        var server = new RemoteServer(Path.Combine(directory, "host"), "127.0.0.1", port, request => Task.FromResult(respond(request)));
        await Wait(() => server.Fingerprint is not null);
        var host = await RemoteConnection.Pair(RemoteTrust.Invite(Path.Combine(directory, "host"), "localhost", port, "Host"), Path.Combine(directory, "key"), "Phone", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(directory, "phone"));
        return (server, host, new Store(Path.Combine(directory, "phone")));
    }

    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShareStagesContentInTheChosenChatUntilTheUserSendsIt(bool create)
    {
        var created = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (server, host, store) = await Host(request => request["method"]!.GetValue<string>() switch
        {
            "list" => new JsonObject
            {
                ["workspaces"] = new JsonArray(new JsonObject { ["id"] = "workspace", ["name"] = "Project" }),
                ["chats"] = new JsonArray(new[] { Row("existing", "workspace", DateTimeOffset.UtcNow), Row("other", "workspace", DateTimeOffset.UtcNow.AddDays(-1)) }
                    .Concat(created.Task.IsCompleted ? [Row("new", "workspace", DateTimeOffset.UtcNow)] : []).ToArray<JsonNode>()),
                ["providers"] = new JsonArray(JsonValue.Create("Pi"))
            },
            "chat" => Chat(),
            "create" => Create(request),
            "send" => Send(request),
            _ => new JsonObject()
        });
        await using var _ = server;
        RemoteSettings.SaveHosts(store, [host]);
        JsonObject Create(JsonObject request) { created.TrySetResult(request); return new() { ["id"] = "new" }; }
        JsonObject Send(JsonObject request) { sent.TrySetResult(request); return new(); }
        var view = new MainView(store, remoteOnly: true);
        var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
        try
        {
            var bytes = new byte[] { 137, 80, 78, 71, 0, 255 };
            var share = await MobileShare.Read("https://example.invalid/report", [
                new("screenshot", "image/png", () => new MemoryStream(bytes)),
                new("notes.txt", "text/plain", () => new MemoryStream("notes"u8.ToArray()))
            ], TestContext.Current.CancellationToken);
            var choosing = view.ShowMobileShare(share);
            var chat = Named<ComboBox>(view, "ShareChat");
            await Wait(() => chat.ItemCount >= 3);
            chat.SelectedIndex = create ? 0 : 1;
            Named<Button>(view, "ShareOpen").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await choosing.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var expectedChat = create ? "new" : "existing";
            var remote = Assert.Single(view.GetLogicalDescendants().OfType<RemoteView>());
            Assert.Equal(expectedChat, remote.SelectedChatId);
            if (create)
            {
                Assert.Equal("workspace", (await created.Task)["workspaceId"]!.GetValue<string>());
                Assert.Equal("Pi", (await created.Task)["provider"]!.GetValue<string>());
            }
            else Assert.False(created.Task.IsCompleted);
            Assert.False(sent.Task.IsCompleted);
            var composer = Named<ComposerEditor>(view, "RemoteComposer");
            var attachments = Named<ItemsControl>(view, "RemoteAttachmentList");
            Assert.Equal(share.Text, composer.Text);
            Assert.Collection(attachments.Items.OfType<Attachment>(), screenshot =>
            {
                Assert.True(screenshot.IsImage);
                Assert.Equal(bytes, AttachmentFiles.Bytes(screenshot));
            }, notes => Assert.Equal("notes", notes.Data));
            remote.SelectChat("other");
            Assert.Empty(attachments.Items);
            remote.SelectChat(expectedChat);
            Assert.Equal(share.Files, attachments.Items.OfType<Attachment>());
            var send = Named<Button>(view, "RemoteSend");
            await Wait(() => send.IsEnabled);
            send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var request = await sent.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(expectedChat, request["chatId"]!.GetValue<string>());
            Assert.Equal(share.Text, request["text"]!.GetValue<string>());
            var delivered = System.Text.Json.JsonSerializer.Deserialize(request["attachments"], StoreJsonContext.Default.AttachmentArray);
            Assert.Equal(share.Files, delivered!);
        }
        finally { window.Close(); view.DisposeMobile(); }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task OpensTheMostRecentChatAndEditsOptionsInADrawer()
    {
        var now = DateTimeOffset.UtcNow; var changes = new List<string>();
        var (server, host, store) = await Host(request => request["method"]!.GetValue<string>() switch
        {
            "list" => new JsonObject
            {
                ["workspaces"] = new JsonArray(new JsonObject { ["id"] = "one", ["name"] = "One" }, new JsonObject { ["id"] = "two", ["name"] = "Two" }),
                ["chats"] = new JsonArray(Row("older", "one", now.AddHours(-2)), Row("newest", "two", now.AddMinutes(-1)))
            },
            "chat" => Chat(),
            "config" => Record(changes, request),
            _ => new JsonObject()
        });
        await using var _ = server;
        using var view = new RemoteView(host, preferences: store) { OpenRecentChat = true };
        var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
        try
        {
            await Wait(() => view.SelectedChatId == "newest");
            var summary = Named<Button>(view, "RemoteOptionsSummary");
            await Wait(() => summary.IsVisible);
            Assert.False(Named<WrapPanel>(view, "RemoteConfigOptions").IsVisible);

            summary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(view.OptionsOpen);
            var mode = Named<ComboBox>(view, "RemoteOption_mode");
            Assert.Equal("Ask", mode.SelectedItem);
            mode.SelectedIndex = 1;
            await Wait(() => changes.Contains("mode=auto"));
            // Tapping outside the drawer closes it.
            window.UpdateLayout();
            window.MouseDown(new Point(200, 20), MouseButton.Left); window.MouseUp(new Point(200, 20), MouseButton.Left);
            Assert.False(view.OptionsOpen);
        }
        finally { window.Close(); }
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task ConnectedPhoneShowsAndClearsHostChatIndicators()
    {
        var showIndicators = true;
        var (server, host, store) = await Host(request => request["method"]!.GetValue<string>() switch
        {
            "list" => new JsonObject
            {
                ["workspaces"] = new JsonArray(new JsonObject { ["id"] = "workspace", ["name"] = "Project" }),
                ["chats"] = new JsonArray(Row("newest", "workspace", DateTimeOffset.UtcNow))
            },
            "chat" => WithIndicators(),
            _ => new JsonObject()
        });
        JsonNode WithIndicators()
        {
            var result = Chat();
            if (Volatile.Read(ref showIndicators))
            {
                result["pullRequests"] = JsonNode.Parse("""[{"url":"https://github.com/org/repo/pull/3","title":"Feature","state":"OPEN"}]""");
                result["scheduled"] = 1;
                result["scheduledSends"] = JsonNode.Parse("""[{"preview":"Follow up","due":"2030-01-01T00:00:00Z"}]""");
            }
            return result;
        }
        await using var _ = server;
        using var profile = store;
        using var view = new RemoteView(host, preferences: store) { OpenRecentChat = true };
        var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
        try
        {
            var github = Named<StackPanel>(view, "RemoteGitHubIndicators");
            var scheduled = Named<Expander>(view, "ScheduledPanel");
            await Wait(() => github.IsEffectivelyVisible && scheduled.IsEffectivelyVisible);
            Volatile.Write(ref showIndicators, false);
            await Wait(() => !github.IsEffectivelyVisible && !scheduled.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    private static JsonNode Record(List<string> changes, JsonObject request)
    {
        lock (changes) changes.Add(request["configId"] + "=" + request["value"]);
        return new JsonObject();
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task ReopensTheChatLastOpenedOnThePhoneUnlessTheHostMovedOn()
    {
        var now = DateTimeOffset.UtcNow;
        var (server, host, store) = await Host(request => request["method"]!.GetValue<string>() switch
        {
            "list" => new JsonObject
            {
                ["workspaces"] = new JsonArray(new JsonObject { ["id"] = "one", ["name"] = "One" }),
                ["chats"] = new JsonArray(Row("mine", "one", now.AddHours(-3)), Row("host", "one", now.AddHours(-1)))
            },
            "chat" => Chat(),
            _ => new JsonObject()
        });
        await using var _ = server;
        var key = "lastRemoteChat:" + host.Address + ":" + host.Port;
        store.Setting(key, "mine|" + now.AddMinutes(-5).ToString("O"));
        using (var view = new RemoteView(host, preferences: store) { OpenRecentChat = true })
        {
            var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
            try { await Wait(() => view.SelectedChatId == "mine"); }
            finally { window.Close(); }
        }
        store.Setting(key, "mine|" + now.AddHours(-2).ToString("O"));
        using (var view = new RemoteView(host, preferences: store) { OpenRecentChat = true })
        {
            var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
            try { await Wait(() => view.SelectedChatId == "host"); }
            finally { window.Close(); }
        }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task OffersToStartAChatOrOpenAWorkspaceInsteadOfAnEmptyChat()
    {
        var workspaces = new JsonArray();
        var (server, host, store) = await Host(request => request["method"]!.GetValue<string>() == "list"
            ? new JsonObject { ["workspaces"] = workspaces.DeepClone(), ["chats"] = new JsonArray() } : new JsonObject());
        await using var _ = server;
        using var view = new RemoteView(host, preferences: store) { OpenRecentChat = true };
        Control? requested = null; view.OpenWorkspaceRequested += anchor => requested = anchor;
        var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
        try
        {
            var empty = Named<StackPanel>(view, "RemoteEmptyState");
            var open = Named<Button>(view, "RemoteOpenWorkspace"); var start = Named<Button>(view, "RemoteStartChat");
            await Wait(() => empty.IsVisible);
            Assert.True(open.IsVisible); Assert.False(start.IsVisible);
            Assert.False(Named<ChatComposer>(view, "RemoteComposerBorder").IsVisible);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Same(open, requested);

            workspaces.Add(new JsonObject { ["id"] = "one", ["name"] = "One" });
            await Wait(() => start.IsVisible);
            Assert.False(open.IsVisible); Assert.True(empty.IsVisible);
            Assert.Null(view.SelectedChatId);
        }
        finally { window.Close(); }
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task TappedPushOpensItsChatWhetherTheAppIsRunningOrStarting()
    {
        var now = DateTimeOffset.UtcNow;
        var (server, host, store) = await Host(request => request["method"]!.GetValue<string>() switch
        {
            "list" => new JsonObject
            {
                ["workspaces"] = new JsonArray(new JsonObject { ["id"] = "one", ["name"] = "One" }, new JsonObject { ["id"] = "two", ["name"] = "Two" }),
                ["chats"] = new JsonArray(Row("pushed", "one", now.AddHours(-3)), Row("newest", "two", now.AddMinutes(-1)))
            },
            "chat" => Chat(),
            _ => new JsonObject()
        });
        await using var _ = server;
        RemoteSettings.SaveHosts(store, [host]);
        var key = MobilePush.Key(host);
        RemoteView Remote(Window window) => window.GetLogicalDescendants().OfType<RemoteView>().Single(v => v.IsVisible);

        // Running: the most recent chat is open when the notification is tapped.
        var running = new MainView(store, remoteOnly: true);
        var window = new Window { Content = running, Width = 400, Height = 800 }; window.Show();
        try
        {
            await Wait(() => window.GetLogicalDescendants().OfType<RemoteView>().Any(v => v.IsVisible) && Remote(window).SelectedChatId == "newest");
            running.OpenPushedChat(key, "pushed");
            await Wait(() => Remote(window).SelectedChatId == "pushed");
            await Task.Delay(2500); Assert.Equal("pushed", Remote(window).SelectedChatId);
        }
        finally { window.Close(); }

        // Starting: the notification arrives before the view has loaded.
        var starting = new MainView(store, remoteOnly: true);
        starting.OpenPushedChat(key, "pushed");
        window = new Window { Content = starting, Width = 400, Height = 800 }; window.Show();
        try
        {
            await Wait(() => window.GetLogicalDescendants().OfType<RemoteView>().Any() && Remote(window).SelectedChatId is not null);
            await Task.Delay(2500); Assert.Equal("pushed", Remote(window).SelectedChatId);
        }
        finally { window.Close(); }
    }
    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void ChatOpenedWhileAsleepWakesToThatChatNotTheSavedPage()
    {
        using var view = new RemoteView(new RemoteHost("Test", "localhost", 1, "", ""));
        var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
        try
        {
            var output = (ListBox)typeof(RemoteView).GetField("output", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(view)!;
            view.SelectChat("first");
            // Scrolled back through the first chat's history when the app went to the background.
            var olderPage = new[] { new Message { Role = "assistant", Text = "From the first chat" } };
            output.ItemsSource = olderPage;
            view.SetPresentationSleeping(true);
            view.SelectChat("second");
            view.SetPresentationSleeping(false);
            Assert.Equal("second", view.SelectedChatId);
            Assert.NotSame(olderPage, output.ItemsSource);
            Assert.Empty(output.Items.OfType<Message>());
        }
        finally { window.Close(); }
    }
}
