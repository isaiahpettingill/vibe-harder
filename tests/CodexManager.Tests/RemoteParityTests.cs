using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

namespace CodexManager.Tests;

// Paired phones, browsers and desktops get the desktop chat pane's actions on a host's chat.
public class RemoteParityTests
{
    private const string PullRequest = "https://github.com/org/repo/pull/7";
    private const string Issue = "https://github.com/org/repo/issues/3";
    private static string Fixture => "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config";
    private static int Port() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static async Task Wait(Func<bool> ready, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready() && DateTime.UtcNow < until) await Task.Delay(25);
        Assert.True(ready());
    }
    private static void Seed(Store store, string state)
    {
        store.Setting("pullRequests:c", new JsonArray(new JsonObject { ["url"] = PullRequest, ["title"] = "Feature", ["state"] = state, ["mergePrompt"] = "Old" }).ToJsonString());
        store.Setting("issues:c", new JsonArray(new JsonObject { ["url"] = Issue, ["title"] = "Bug", ["state"] = "OPEN" }).ToJsonString());
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("pullRequest/dismiss", "MERGED", null, false, 0, 1, null)]
    [InlineData("pullRequest/dismiss", "CLOSED", null, false, 0, 1, null)]
    [InlineData("pullRequest/dismiss", "OPEN", null, true, 1, 1, "Old")]
    [InlineData("pullRequest/mergePrompt", "OPEN", "Deploy it", false, 1, 1, "Deploy it")]
    [InlineData("pullRequest/mergePrompt", "OPEN", "", false, 1, 1, null)]
    [InlineData("pullRequest/mergePrompt", "MERGED", "Deploy it", true, 1, 1, "Old")]
    [InlineData("issue/dismiss", "OPEN", null, false, 1, 0, "Old")]
    public async Task HostChangesAChatsGitHubRecordsOnlyWhereTheDesktopWould(string method, string state, string? prompt, bool rejected, int pullRequests, int issues, string? mergePrompt)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("remote-github-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath); var chat = new Chat { Id = "c", WorkspaceId = "w" };
        store.Save(workspace); store.Save(chat); Seed(store, state);
        using var service = new SessionService(store, [workspace], [chat], (_, _) => throw new InvalidOperationException("GitHub actions must not start an agent"));
        var request = new JsonObject { ["method"] = method, ["chatId"] = "c", ["url"] = method.StartsWith("issue", StringComparison.Ordinal) ? Issue : PullRequest };
        if (prompt is not null) request["prompt"] = prompt;
        if (rejected) await Assert.ThrowsAsync<IOException>(() => service.Handle(request));
        else await service.Handle(request);

        // What a paired client reads from the host's catalog.
        var summary = (await service.Handle(new() { ["method"] = "list" }))!["chats"]![0]!;
        var shown = RemoteChatIndicators.PullRequests(summary);
        Assert.Equal(pullRequests, shown.Length);
        Assert.Equal(issues, RemoteChatIndicators.Issues(summary).Length);
        if (pullRequests > 0) Assert.Equal(mergePrompt, shown[0].MergePrompt);
        // The change is saved on the host, as a local change would be.
        var reopened = new Chat { Id = "c", WorkspaceId = "w" };
        ChatPullRequests.Load(store, reopened); ChatIssues.Load(store, reopened);
        Assert.Equal(pullRequests, reopened.PullRequests.Count(p => !p.Dismissed));
        Assert.Equal(issues, reopened.Issues.Count(i => !i.Dismissed));
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("Fix the bug", 1)]
    [InlineData("", 2)]
    [InlineData("First line\nSecond line", 0)]
    public async Task QueueReadReturnsTheWholeMessageAndLeavesItQueued(string text, int files)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("remote-queue-read-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath); var chat = new Chat { Id = "c", WorkspaceId = "w" };
        store.Save(workspace); store.Save(chat);
        await using var runtime = new ChatRuntime(chat, workspace, store, "unused");
        var input = new PendingInput(text, Enumerable.Range(0, files).Select(i => new Attachment($"file{i}.txt", "text/plain", "data" + i)).ToArray());
        runtime.Queue(input); runtime.Queue(new("Next", []));
        using var service = new SessionService(store, [workspace], [chat], (_, _) => runtime);

        var read = RemoteQueue.Recovered((await service.Handle(new() { ["method"] = "queue/read", ["chatId"] = "c", ["queueId"] = input.Id }))!);
        Assert.Equal(input.Text, read.Text); Assert.Equal(input.Attachments, read.Attachments);
        // Reading never removes it: a reply lost on the way leaves the message queued.
        Assert.Equal([input.Id, chat.QueuedInputs[1].Id], chat.QueuedInputs.Select(q => q.Id));
        Assert.Contains(SessionService.QueueReadFeature, RemoteQueue.Features((await service.Handle(new() { ["method"] = "list" }))!));
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("schedule/add", null, 24, null, false, "New,Existing", "notes,kept")]
    [InlineData("schedule/add", null, -24, null, true, "Existing", "kept")]
    [InlineData("schedule/add", null, 24, "Not/AZone", true, "Existing", "kept")]
    [InlineData("schedule/edit", "c", 72, null, false, "New", "kept")]
    [InlineData("schedule/edit", "other", 72, null, true, "Existing", "kept")]
    [InlineData("schedule/remove", "c", 0, null, false, "", "")]
    [InlineData("schedule/remove", "other", 0, null, true, "Existing", "kept")]
    public async Task PairedDevicesScheduleOnlyTheirChatsSendsAndOnlyWhenTheyCanRun(string method, string? owner, int hours, string? zone, bool rejected, string expected, string contents)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("remote-schedules-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath);
        var chat = new Chat { Id = "c", WorkspaceId = "w" }; var other = new Chat { Id = "other", WorkspaceId = "w" };
        using var service = new SessionService(store, [workspace], [chat, other], (_, _) => throw new InvalidOperationException("Scheduling must not start an agent"));
        SendSchedule At(int offset, string? at = null) => new(DateTime.Now.AddHours(offset), SendRepeat.Once, 0b1111111, 2, null, at ?? TimeZoneInfo.Local.Id);
        foreach (var id in new[] { "c", "other" }) service.Schedules.Add(id, new("Existing", [new Attachment("existing.txt", "text/plain", "kept")]), At(48));
        var request = new JsonObject
        {
            ["method"] = method, ["chatId"] = "c", ["text"] = "New",
            ["attachments"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { new Attachment("notes.txt", "text/plain", "notes") }, StoreJsonContext.Default.AttachmentArray),
            ["schedule"] = System.Text.Json.JsonSerializer.SerializeToNode(At(hours, zone), ScheduledSendJson.Default.SendSchedule)
        };
        if (owner is not null) request["scheduleId"] = service.Schedules.ForChat(owner).Single().Id;

        if (rejected) await Assert.ThrowsAsync<IOException>(() => service.Handle(request));
        else
        {
            // The reply carries the chat's records as the client reads them, without attachment contents.
            var shown = RemoteChatIndicators.Schedules((await service.Handle(request))!)!;
            Assert.Equal(expected, string.Join(",", shown.Select(send => send.Input.Text)));
            Assert.All(shown.SelectMany(send => send.Input.Attachments), attachment => Assert.Equal("", attachment.Data));
        }
        Assert.Equal(expected, string.Join(",", service.Schedules.ForChat("c").Select(send => send.Input.Text)));
        Assert.Equal("Existing", Assert.Single(service.Schedules.ForChat("other")).Input.Text);
        // The host keeps the real contents: new ones from the request, existing ones through an edit.
        Assert.Equal(contents, string.Join(",", service.Schedules.ForChat("c").SelectMany(send => send.Input.Attachments).Select(a => a.Data)));
    }

    // A start is the clock time the user picked in the schedule's zone, whatever UTC offset the
    // device that wrote it was in.
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("+05:00")]
    [InlineData("-08:00")]
    [InlineData("Z")]
    [InlineData("")]
    public async Task ScheduledStartsKeepTheirClockTimeBetweenDevicesInDifferentOffsets(string offset)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("remote-schedule-clock-").FullName);
        var workspace = new Workspace("w", "Test", store.DirectoryPath); var chat = new Chat { Id = "c", WorkspaceId = "w" };
        using var service = new SessionService(store, [workspace], [chat], (_, _) => throw new InvalidOperationException("Scheduling must not start an agent"));
        var day = DateTime.Today.AddDays(3);
        var schedule = new JsonObject { ["Start"] = day.ToString("yyyy-MM-dd") + "T10:30:00" + offset, ["Repeat"] = (int)SendRepeat.Once, ["Days"] = 0b1111111, ["Hours"] = 2, ["End"] = null, ["Zone"] = TimeZoneInfo.Local.Id };
        var reply = await service.Handle(new() { ["method"] = "schedule/add", ["chatId"] = "c", ["text"] = "Later", ["schedule"] = schedule });
        Assert.Equal(day.AddHours(10.5), Assert.Single(service.Schedules.ForChat("c")).Schedule.Start);
        // And the device reads back the same clock time.
        Assert.Equal(day.AddHours(10.5), Assert.Single(RemoteChatIndicators.Schedules(reply!)!).Schedule.Start);
    }

    private static JsonObject FakeHost(JsonObject request, bool current) => request["method"]!.GetValue<string>() switch
    {
        "list" => new()
        {
            ["workspaces"] = new JsonArray(new JsonObject { ["id"] = "w", ["name"] = "Project" }),
            ["chats"] = new JsonArray(new JsonObject { ["id"] = "c", ["workspaceId"] = "w", ["title"] = "Chat", ["archived"] = false, ["updated"] = DateTimeOffset.UtcNow.ToString("O"), ["status"] = "Working", ["busy"] = true, ["provider"] = "Codex" }),
            ["features"] = current ? new JsonArray(SessionService.Features.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()) : null
        },
        "chat" => new()
        {
            ["id"] = "c", ["provider"] = "Codex", ["busy"] = true, ["status"] = "Working", ["messages"] = new JsonArray(), ["permissions"] = new JsonArray(), ["config"] = new JsonArray(),
            ["queue"] = new JsonArray(new JsonObject { ["id"] = "q", ["text"] = "Queued", ["attachments"] = 0 }),
            ["pullRequests"] = new JsonArray(new JsonObject { ["url"] = PullRequest, ["title"] = "Feature", ["state"] = "MERGED" })
        },
        "queue/read" => new() { ["text"] = "Queued", ["attachments"] = new JsonArray() },
        _ => new()
    };

    // New clients offer the newer actions only to hosts that list them, and edit in place otherwise.
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(true, new[] { "queue/read", "queue/remove" })]
    [InlineData(false, new string[0])]
    public async Task RemoteViewUsesNewerQueueAndGitHubRequestsOnlyWhenTheHostOffersThem(bool current, string[] expected)
    {
        var directory = Directory.CreateTempSubdirectory("remote-features-").FullName; var port = Port();
        var requests = new List<string>();
        await using var server = new RemoteServer(Path.Combine(directory, "host"), "127.0.0.1", port, request =>
        {
            lock (requests) requests.Add(request["method"]!.GetValue<string>());
            return Task.FromResult<JsonNode?>(FakeHost(request, current));
        });
        await Wait(() => server.Fingerprint is not null);
        var host = await RemoteConnection.Pair(RemoteTrust.Invite(Path.Combine(directory, "host"), "localhost", port, "Host"), Path.Combine(directory, "key"), "Phone", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(directory, "phone"));
        using var store = new Store(Path.Combine(directory, "phone"));
        using var view = new RemoteView(host, preferences: store) { OpenRecentChat = true };
        var window = new Window { Content = view, Width = 900, Height = 800 }; window.Show();
        try
        {
            IconButton[] Buttons(string pane) => view.GetLogicalDescendants().OfType<StackPanel>().First(p => p.Name == pane).GetLogicalDescendants().OfType<IconButton>().ToArray();
            await Wait(() => Buttons("RemoteQueueItems").Any(b => b.Name == "EditQueued") && view.GetLogicalDescendants().OfType<StackPanel>().First(p => p.Name == "RemotePullRequestPane").Children.Count > 0);
            Assert.Equal(current, Buttons("RemotePullRequestPane").Any(b => b.Name == "DismissPullRequest"));
            Assert.Equal(current, view.GetLogicalDescendants().OfType<IconButton>().First(b => b.Name == "ScheduleSend").IsVisible);
            Buttons("RemoteQueueItems").First(b => b.Name == "EditQueued").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var composer = view.GetLogicalDescendants().OfType<ComposerEditor>().First(c => c.Name == "RemoteComposer");
            if (current) await Wait(() => composer.Text == "Queued" && requests.Contains("queue/remove"));
            else await Wait(() => window.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text == "Queued"));
            lock (requests) Assert.Equal(expected, requests.Where(m => m is "queue/read" or "queue/remove" or "queue/edit"));
        }
        finally { window.Close(); }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task RemoteViewEditsQueuedMessagesHandlesGitHubRowsAndManagesTheChatLikeTheDesktop()
    {
        var directory = Directory.CreateTempSubdirectory("remote-parity-").FullName;
        var hostDirectory = Path.Combine(directory, "host"); Directory.CreateDirectory(hostDirectory);
        using var hostStore = new Store(hostDirectory);
        foreach (var provider in AgentProviders.All) hostStore.Setting(AgentProviders.CommandKey(provider.Provider, false), Fixture);
        var hostWorkspace = new Workspace("w", "Host project", hostDirectory); hostStore.Save(hostWorkspace);
        var hostChat = new Chat { Id = "c", WorkspaceId = "w", Title = "Parity chat" }; hostStore.Save(hostChat); Seed(hostStore, "MERGED");
        var hostChats = new List<Chat> { hostChat }; var runtimes = new Dictionary<string, ChatRuntime>();
        using var service = new SessionService(hostStore, [hostWorkspace], hostChats, (chat, owner) =>
            runtimes.TryGetValue(chat.Id, out var runtime) ? runtime : runtimes[chat.Id] = new ChatRuntime(chat, owner, hostStore, Fixture));
        var port = Port();
        await using var server = new RemoteServer(hostDirectory, "127.0.0.1", port, service.Handle);
        await Wait(() => server.Fingerprint is not null);
        var phoneDirectory = Path.Combine(directory, "phone"); Directory.CreateDirectory(phoneDirectory);
        using var store = new Store(phoneDirectory);
        var host = await RemoteConnection.Pair(RemoteTrust.Invite(hostDirectory, "localhost", port, "Host"), Path.Combine(phoneDirectory, "key"), "Phone", TestContext.Current.CancellationToken);
        using var view = new RemoteView(host, preferences: store) { OpenRecentChat = true };
        var window = new Window { Content = view, Width = 400, Height = 800 }; window.Show();
        T Named<T>(string name) where T : Control => view.GetLogicalDescendants().OfType<T>().First(c => c.Name == name);
        void Click(Control button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            await Wait(() => view.SelectedChatId == "c" && Named<TextBlock>("RemoteChatHeading").Text == "Parity chat");

            // A message's image attachment is previewed in the transcript.
            var image = new Attachment("screen.png", "image/png", Convert.ToBase64String([137, 80, 78, 71]));
            await service.Handle(new() { ["method"] = "send", ["chatId"] = "c", ["text"] = "hang", ["attachments"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { image }, StoreJsonContext.Default.AttachmentArray) });
            await Wait(() => hostChat.Busy && view.GetVisualDescendants().OfType<AttachmentPreview>().Any(p => p.Attachment?.Name == "screen.png"));

            // Edit takes a queued message back into the composer with its attachment.
            var notes = new Attachment("notes.txt", "text/plain", "notes");
            await service.Handle(new() { ["method"] = "queue", ["chatId"] = "c", ["text"] = "Queued edit", ["attachments"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { notes }, StoreJsonContext.Default.AttachmentArray) });
            await Wait(() => Named<StackPanel>("RemoteQueueItems").GetVisualDescendants().OfType<IconButton>().Any(b => b.Name == "EditQueued"));
            Click(Named<StackPanel>("RemoteQueueItems").GetVisualDescendants().OfType<IconButton>().First(b => b.Name == "EditQueued"));
            await Wait(() => Named<ComposerEditor>("RemoteComposer").Text == "Queued edit" && hostChat.QueuedInputs.Count == 0);
            Assert.Equal([notes], Named<ItemsControl>("RemoteAttachmentList").Items.OfType<Attachment>());

            // A merged pull request is dismissed on the host; the issue is hidden there too.
            await Wait(() => Named<StackPanel>("RemotePullRequestPane").GetVisualDescendants().OfType<IconButton>().Any(b => b.Name == "DismissPullRequest"));
            Click(Named<StackPanel>("RemotePullRequestPane").GetVisualDescendants().OfType<IconButton>().First(b => b.Name == "DismissPullRequest"));
            Click(Named<StackPanel>("RemoteIssuePane").GetVisualDescendants().OfType<IconButton>().First(b => b.Name == "HideIssue"));
            await Wait(() => hostChat.PullRequests.All(p => p.Dismissed) && hostChat.Issues.All(i => i.Dismissed) && !Named<StackPanel>("RemotePullRequestPane").IsEffectivelyVisible && !Named<StackPanel>("RemoteIssuePane").IsEffectivelyVisible);

            // A send scheduled from the phone is kept on the host and can be cancelled there.
            Named<ComposerEditor>("RemoteComposer").Text = "Later";
            var clock = Named<IconButton>("ScheduleSend");
            await Wait(() => clock.IsVisible);
            var schedule = Assert.IsType<Flyout>(clock.Flyout); schedule.ShowAt(clock);
            Assert.IsType<StackPanel>(Assert.IsType<ScrollViewer>(schedule.Content).Content).Children.OfType<Button>().Single(b => b.Name == "ConfirmScheduleSend").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(() => service.Schedules.ForChat("c").SingleOrDefault()?.Input.Text == "Later" && Named<ComposerEditor>("RemoteComposer").Text == "");
            await Wait(() => Named<StackPanel>("ScheduledItems").GetLogicalDescendants().OfType<IconButton>().Any(b => b.Name == "CancelScheduledSend"));
            Click(Named<StackPanel>("ScheduledItems").GetLogicalDescendants().OfType<IconButton>().First(b => b.Name == "CancelScheduledSend"));
            await Wait(() => !service.Schedules.ForChat("c").Any());

            // While the agent works the header action stops it; then the chat can be deleted.
            var archive = Named<IconButton>("RemoteArchiveChat");
            Assert.True(hostChat.Busy && archive.IsEnabled);
            Click(archive);
            await Wait(() => !hostChat.Busy && Named<IconButton>("RemoteDeleteChat").IsEnabled);
            Assert.False(hostChat.Archived);
            Click(Named<IconButton>("RemoteDeleteChat"));
            await Wait(() => window.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "RemoteConfirmDelete"));
            Click(window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "RemoteConfirmDelete"));
            await Wait(() => hostChats.Count == 0 && view.SelectedChatId is null && !Named<Grid>("RemoteChatHeader").IsVisible);
        }
        finally { window.Close(); foreach (var runtime in runtimes.Values) await runtime.DisposeAsync(); }
    }
}
