using Microsoft.Data.Sqlite;

namespace CodexManager.Tests;

[Trait("Category", "CI")]
public class ScheduledSendTests
{
    [Theory]
    [InlineData(0, 0, 0, null, "2026-10-04T09:00Z", "2026-10-05T09:00Z")]
    [InlineData(0, 0, 0, null, "2026-10-05T09:00Z", null)]
    [InlineData(1, 10, 0, null, "2026-10-05T09:00Z", "2026-10-07T09:00Z")]
    [InlineData(1, 10, 0, "2026-10-06", "2026-10-05T09:00Z", null)]
    [InlineData(2, 10, 4, "2026-10-07", "2026-10-05T10:00Z", "2026-10-05T13:00Z")]
    [InlineData(2, 10, 4, "2026-10-07", "2026-10-05T21:00Z", "2026-10-07T01:00Z")]
    [InlineData(2, 10, 4, null, "2026-10-05T10:00Z", null)]
    [InlineData(1, 0, 0, null, "2026-10-05T10:00Z", null)]
    public void NextOccurrenceRespectsSchedule(int mode, int days, int hours, string? end, string after, string? expected)
    {
        var schedule = new SendSchedule(new DateTime(2026, 10, 5, 9, 0, 0), (SendRepeat)mode, days, hours, end is null ? null : DateOnly.Parse(end), "UTC");
        Assert.Equal(expected is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(expected), schedule.Next(DateTimeOffset.Parse(after)));
    }

    [Theory]
    [InlineData("Check [CI](https://github.com/Org/Repo/actions/runs/45483362226?x=1).", "https://github.com/org/repo/actions/runs/45483362226")]
    [InlineData("https://github.com/org/repo/actions/runs/42 and https://github.com/ORG/repo/actions/runs/42#jobs", "https://github.com/org/repo/actions/runs/42")]
    [InlineData("https://github.com/org/repo/actions/runs/42 https://github.com/org/repo/actions/runs/43", null)]
    [InlineData("https://github.com.evil.example/org/repo/actions/runs/42", null)]
    [InlineData("https://github.com/org/repo;echo/actions/runs/42", null)]
    [InlineData("https://github.com/org/repo/actions/runs/42/job/123", null)]
    [InlineData("https://github.com/org/repo/actions/runs/0", null)]
    public void FindsOnlyAnUnambiguousGitHubRunLink(string message, string? expected) =>
        Assert.Equal(expected, GitHubWorkflowRun.FindInMessage(message)?.Url);

    [Theory]
    [InlineData("in_progress", "", false)]
    [InlineData("queued", "", false)]
    [InlineData("completed", "success", true)]
    [InlineData("completed", "failure", true)]
    public async Task WorkflowSendWaitsForCompletionAndDispatchesOnlyOnce(string status, string conclusion, bool finished)
    {
        var path = Directory.CreateTempSubdirectory("scheduled-workflow-").FullName;
        try
        {
            var owner = new Workspace("w", "Project", path);
            var chat = new Chat { Id = "chat", WorkspaceId = owner.Id, Busy = true };
            var run = GitHubWorkflowRun.Parse("https://github.com/org/repo/actions/runs/42")!;
            var input = new PendingInput("Review the CI outcome", []);
            using (var store = new Store(path))
            using (var scheduler = new ScheduledSends(store, [owner], [chat], (_, _) => throw new InvalidOperationException()))
            {
                Assert.True(scheduler.Add(chat.Id, input, SendSchedule.After(run)));
                await scheduler.CheckRuns((workspace, target) =>
                {
                    Assert.Same(owner, workspace);
                    Assert.Equal(run, target);
                    return Task.FromResult(GitHubWorkflowRun.IsComplete($$"""{"status":"{{status}}","conclusion":"{{conclusion}}"}"""));
                });
                scheduler.Dispatch((_, _, _) => throw new InvalidOperationException("The chat is still busy."));
                Assert.Equal(!finished, Assert.Single(scheduler.ForChat(chat.Id)).WaitingForRun);
            }

            using var reopened = new Store(path);
            using var reloaded = new ScheduledSends(reopened, [owner], [chat], (_, _) => throw new InvalidOperationException());
            chat.Busy = false;
            var delivered = new List<PendingInput>();
            Task Send(Chat target, Workspace _, PendingInput message)
            { Assert.Same(chat, target); delivered.Add(message); return Task.CompletedTask; }
            reloaded.Dispatch(Send);
            reloaded.Dispatch(Send);
            Assert.Equal(finished ? [input.Text] : Array.Empty<string>(), delivered.Select(message => message.Text));
            Assert.All(delivered, message => Assert.True(message.Automated));
            Assert.Equal(finished ? 0 : 1, reloaded.CountFor(chat.Id));
        }
        finally { RemoveTestDirectory(path); }
    }

    [Theory]
    [InlineData(1, 62, 2, true)]
    [InlineData(2, 10, 6, false)]
    public void DraftSurvivesReloadWithoutBecomingAScheduledSend(int repeat, int days, int hours, bool limitDaily)
    {
        var path = Directory.CreateTempSubdirectory("scheduled-send-draft-").FullName;
        try
        {
            var draft = new ScheduledSendDraft(new DateTime(2026, 10, 5), TimeSpan.FromHours(14), (SendRepeat)repeat, days, hours, limitDaily, null);
            using (var store = new Store(path))
            using (var scheduler = new ScheduledSends(store, [], [], (_, _) => throw new InvalidOperationException()))
                scheduler.SaveDraft("chat-a", draft);

            using var reopened = new Store(path);
            using var reloaded = new ScheduledSends(reopened, [], [], (_, _) => throw new InvalidOperationException());
            Assert.Equal(draft, reloaded.DraftFor("chat-a"));
            Assert.Null(reloaded.DraftFor("chat-b"));
            Assert.Empty(reloaded.ForChat("chat-a"));
        }
        finally { RemoveTestDirectory(path); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void EditPreservesAttachmentsAndUpdatesTheExistingSend(int changeByHours)
    {
        var path = Directory.CreateTempSubdirectory("scheduled-send-edit-").FullName;
        try
        {
            var original = new SendSchedule(DateTime.UtcNow.Date.AddDays(2), SendRepeat.Once, 0, 0, null, "UTC");
            var updated = original with { Start = original.Start.AddHours(changeByHours) };
            var attachment = new Attachment("agenda.txt", "text/plain", "agenda");
            string id;
            using (var store = new Store(path))
            using (var scheduler = new ScheduledSends(store, [], [], (_, _) => throw new InvalidOperationException()))
            {
                Assert.True(scheduler.Add("chat", new("Original", [attachment]), original));
                id = Assert.Single(scheduler.ForChat("chat")).Id;
                Assert.True(scheduler.Edit(id, "Revised", updated));
                Assert.False(scheduler.Edit(id, "Not saved", updated with { Start = updated.Start.AddDays(-7) }));
            }

            using var reopened = new Store(path);
            using var reloaded = new ScheduledSends(reopened, [], [], (_, _) => throw new InvalidOperationException());
            var saved = Assert.Single(reloaded.ForChat("chat"));
            Assert.Equal(id, saved.Id);
            Assert.Equal(new DateTimeOffset(updated.Start), saved.Due);
            Assert.Equal("Revised", saved.Input.Text);
            Assert.Equal(attachment, Assert.Single(saved.Input.Attachments));
            reloaded.Remove(id);
            Assert.Throws<IOException>(() => reloaded.Edit(id, "Stale edit", updated));
            Assert.Empty(reloaded.ForChat("chat"));
        }
        finally { RemoveTestDirectory(path); }
    }

    [Theory]
    [InlineData("chat-a", "chat-b", "Prepare the weekly report")]
    [InlineData("chat-b", "chat-a", "Review the next release")]
    public void ReloadKeepsInputBoundToItsChatAndCancellationPersists(string target, string other, string text)
    {
        var path = Directory.CreateTempSubdirectory("scheduled-send-").FullName;
        try
        {
            var schedule = new SendSchedule(DateTime.UtcNow.Date.AddDays(2), SendRepeat.Once, 0, 0, null, "UTC");
            using (var store = new Store(path))
            using (var scheduler = new ScheduledSends(store, [], [], (_, _) => throw new InvalidOperationException()))
                Assert.True(scheduler.Add(target, new(text, []), schedule));

            using (var store = new Store(path))
            using (var scheduler = new ScheduledSends(store, [], [], (_, _) => throw new InvalidOperationException()))
            {
                Assert.Empty(scheduler.ForChat(other));
                var send = Assert.Single(scheduler.ForChat(target));
                Assert.Equal(text, send.Input.Text);
                scheduler.Remove(send.Id);
            }

            using var reopened = new Store(path);
            using var reloaded = new ScheduledSends(reopened, [], [], (_, _) => throw new InvalidOperationException());
            Assert.Empty(reloaded.ForChat(target));
        }
        finally { RemoveTestDirectory(path); }
    }

    private static void RemoveTestDirectory(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(path, "sessions.db") }.ToString());
        SqliteConnection.ClearPool(connection);
        Directory.Delete(path, recursive: true);
    }
}
