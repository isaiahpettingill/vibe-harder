using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.Media;

namespace CodexManager;

public partial class MainView
{
    private static readonly IBrush openPullRequestBrush = Brush.Parse("#3fb950");
    private static readonly IBrush mergedPullRequestBrush = Brush.Parse("#a371f7");
    private static readonly IBrush closedPullRequestBrush = Brush.Parse("#f85149");
    internal static PathIcon PullRequestIcon(ChatPullRequest request)
    {
        var icon = AppIcons.Create(request.State switch { "MERGED" => "git-merge", "CLOSED" => "git-pull-request-closed", _ => "git-pull-request" });
        icon.Foreground = request.State switch { "MERGED" => mergedPullRequestBrush, "CLOSED" => closedPullRequestBrush, _ => openPullRequestBrush };
        ToolTip.SetTip(icon, request.Title + " · " + request.State.ToLowerInvariant());
        return icon;
    }
    // One sidebar icon stands for every pull request of a chat; hovering summarizes them.
    private static PathIcon PullRequestSummaryIcon(IReadOnlyList<ChatPullRequest> requests)
    {
        var state = requests.Any(p => p.State == "OPEN") ? "OPEN" : requests.Any(p => p.State == "MERGED") ? "MERGED" : "CLOSED";
        var icon = AppIcons.Create(state switch { "MERGED" => "git-merge", "CLOSED" => "git-pull-request-closed", _ => "git-pull-request" });
        icon.Foreground = state switch { "MERGED" => mergedPullRequestBrush, "CLOSED" => closedPullRequestBrush, _ => openPullRequestBrush };
        ToolTip.SetTip(icon, PullRequestSummary(requests));
        return icon;
    }
    private static string PullRequestSummary(IReadOnlyList<ChatPullRequest> requests)
    {
        var counts = new[] { ("OPEN", "open"), ("MERGED", "merged"), ("CLOSED", "closed") }
            .Select(state => (state.Item2, Count: requests.Count(p => p.State == state.Item1))).Where(state => state.Count > 0)
            .Select(state => state.Count + " " + state.Item2);
        var lines = new List<string> { requests.Count + (requests.Count == 1 ? " pull request · " : " pull requests · ") + string.Join(", ", counts) };
        lines.AddRange(requests.Select(p => "#" + p.Url[(p.Url.LastIndexOf('/') + 1)..] + " " + (p.Title.Length > 60 ? p.Title[..59] + "…" : p.Title) + " · " + p.State.ToLowerInvariant()));
        return string.Join("\n", lines);
    }
    private long pullRequestHighlightSequence;
    private async Task HighlightPullRequestChat(Chat chat)
    {
        var sequence = ++pullRequestHighlightSequence;
        chat.RecentPullRequest = sequence;
        try { await Task.Delay(TimeSpan.FromSeconds(6), discoveryLifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (chat.RecentPullRequest == sequence) chat.RecentPullRequest = 0;
    }
    private void HighlightNewRemotePullRequest(Chat chat, DateTimeOffset? previous)
    {
        if (chat.PullRequestOpenedAt is { } opened && opened != previous && DateTimeOffset.UtcNow - opened is var age &&
            age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(15)) _ = HighlightPullRequestChat(chat);
    }
    private bool refreshingPullRequests;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Message, object> scannedPullRequestTools = new();
    private string pullRequestSignature = "";
    private void ConfigurePullRequests()
    {
        var timer = new DispatcherTimer { Interval = GitHubRefreshSchedule.Interval };
        timer.Tick += async (_, _) => await RefreshPullRequests();
        AttachedToVisualTree += (_, _) => { timer.Start(); _ = RefreshPullRequests(); };
        DetachedFromVisualTree += (_, _) => timer.Stop();
    }
    private async Task RefreshPullRequests()
    {
        if (closing || refreshingPullRequests) return;
        refreshingPullRequests = true;
        try
        {
            foreach (var chat in chats.Where(c => !c.IsRemote).ToArray())
                if (!closing && workspaces.FirstOrDefault(w => w.Id == chat.WorkspaceId) is { } owner)
                    await remoteSessions.RefreshGitHub(chat, owner, discoveryLifetime.Token);
            if (!closing) { UpdatePullRequestPane(); UpdateIssuePane(); }
        }
        finally { refreshingPullRequests = false; }
    }
    private void PullRequestWaitsChanged(Chat chat)
    {
        if (!closing && ReferenceEquals(current, chat)) UpdatePullRequestPane();
    }
    private void UpdatePullRequestPane()
    {
        if (current is { IsRemote: false } chat)
        {
            ChatPullRequests.Load(store, chat);
            foreach (var message in chat.Messages.Where(m => m.Role == "tool" && m.Text.Contains("*completed*", StringComparison.Ordinal)))
            {
                if (scannedPullRequestTools.TryGetValue(message, out _)) continue;
                scannedPullRequestTools.Add(message, new object());
                var call = AcpToolCall.FromText(message.Text);
                foreach (var url in call.CreatedGitHubPullRequests()) ChatPullRequests.Add(store, chat, url);
                // Merges recorded before the next GitHub poll, including ones already in a saved transcript.
                foreach (var merged in call.MergedGitHubPullRequests()) ChatPullRequests.Merged(store, chat, merged);
            }
        }
        var requests = current?.PullRequests.Where(p => !p.Dismissed).ToArray() ?? [];
        var waits = current is { Archived: false } selected
            ? selected.IsRemote ? selected.RemotePullRequestWaits : remoteSessions.PullRequestWaits.Pending(selected) : [];
        var signature = current?.Id + "\n" + string.Join("\n", requests.Select(p => p.ToString())) + "\n" + string.Join("\n", waits);
        if (signature == pullRequestSignature) return;
        pullRequestSignature = signature;
        PullRequestScroll.IsVisible = requests.Length > 0 || waits.Length > 0;
        ChatGitHubPanes.ShowPullRequests(PullRequestPane, waits, requests, GitHubActions(current));
    }
    // Local chats change their own records; remote chats ask their host, whose reply updates the pane.
    private ChatGitHubActions GitHubActions(Chat? chat)
    {
        async Task Open(Uri uri) { if (Launcher is { } launcher) await launcher.LaunchUriAsync(uri); }
        if (chat is null) return new(Open);
        if (RemoteSessionOf(chat) is { } remote)
            return !remote.CanChangeGitHub ? new(Open) : new(Open,
                (request, anchor) => ChatGitHubPanes.EditMergePrompt(desktopWindow, anchor, request, prompt => remote.SetMergePrompt(request.Url, prompt)),
                request => remote.DismissPullRequest(request.Url),
                issue => remote.HideIssue(issue.Url));
        return new(Open,
            (request, anchor) => ChatGitHubPanes.EditMergePrompt(desktopWindow, anchor, request, prompt => { ChatPullRequests.SetMergePrompt(store, chat, request.Url, prompt); UpdatePullRequestPane(); return Task.FromResult(true); }),
            request => { ChatPullRequests.Dismiss(store, chat, request.Url); UpdatePullRequestPane(); return Task.CompletedTask; },
            issue => { ChatIssues.Dismiss(store, chat, issue.Url); UpdateIssuePane(); return Task.CompletedTask; });
    }
}
