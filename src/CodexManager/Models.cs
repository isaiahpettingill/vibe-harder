using System.Text.Json.Nodes;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Avalonia.Media.Imaging;

namespace CodexManager;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    { if (EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; Changed(name); return true; }
}

public sealed record Workspace(string Id, string Name, string Path, string? Distro = null)
{
    public static string DefaultName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var separator = trimmed.LastIndexOfAny(['/', '\\']);
        var folder = trimmed[(separator + 1)..];
        return folder.Length > 0 ? folder : path;
    }
    public bool IsWsl => !string.IsNullOrEmpty(Distro);
    // Set for a workspace on a paired computer. Its Id is scoped (remote:<address>:<port>:<id>);
    // RemoteId is the host's own id. Such workspaces are never saved to the local store.
    [System.Text.Json.Serialization.JsonIgnore] public RemoteHost? Remote { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? RemoteId { get; init; }
    public bool IsRemote => Remote is not null;
    public string Host => Remote is { } remote ? (IsWsl ? $"{remote.Name} · WSL {Distro}" : remote.Name)
        : IsWsl ? $"WSL · {Distro}" : OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
    public string Caption => $"{Name}  ·  {Host}";
    public override string ToString() => Caption;
}

public sealed class Chat : Observable
{
    public bool IsDeleting { get; set; }
    public const int HistoryPageSize = 64;
    public int NextSequence { get; set; }
    public bool HistoryLoaded { get; set; }
    public bool RetainHistory { get; set; } = true;
    public IReadOnlyList<SessionConfig> ConfigOptions { get; set; } = [];
    public int ConfigVersion { get; set; }
    public IReadOnlyList<SlashCommand> Commands { get; set; } = [];
    public PendingInput? PendingInput { get; set; }
    public PendingInput? InterruptedInput { get; set; }
    public ObservableCollection<PendingInput> QueuedInputs { get; } = [];
    public bool NeedsLogin { get; set; }
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string WorkspaceId { get; init; }
    // Set for a chat on a paired computer; see Workspace.Remote. Never saved to the local store.
    public RemoteHost? Remote { get; init; }
    public string? RemoteId { get; init; }
    public bool IsRemote => Remote is not null;
    public string? SessionId { get; set; }
    internal bool UsageLoaded { get; set; }
    private string costLabel = "";
    public string CostLabel { get => costLabel; set { if (Set(ref costLabel, value)) Changed(nameof(UsageLabel)); } }
    private string contextLabel = "";
    public string ContextLabel { get => contextLabel; set { if (Set(ref contextLabel, value)) Changed(nameof(UsageLabel)); } }
    public string UsageLabel => string.Join(" · ", new[] { CostLabel, ContextLabel }.Where(s => s.Length > 0));
    public List<ChatIssue> Issues { get; } = [];
    internal bool IssuesLoaded { get; set; }
    public List<ChatPullRequest> PullRequests { get; } = [];
    internal bool PullRequestsLoaded { get; set; }
    private int openPullRequestCount;
    public int OpenPullRequestCount { get => openPullRequestCount; internal set => Set(ref openPullRequestCount, value); }
    public bool HasOpenPullRequests => OpenPullRequestCount > 0;
    public int PullRequestVersion { get; private set; }
    internal DateTimeOffset? PullRequestOpenedAt { get; set; }
    private string[] remotePullRequestWaits = [];
    internal string[] RemoteHookWaits { get; set; } = [];
    internal BackgroundJob[] RemoteBackgroundCommands { get; set; } = [];
    internal string[] RemotePullRequestWaits { get => remotePullRequestWaits; set => Set(ref remotePullRequestWaits, value); }
    internal RemoteScheduledIndicator[] RemoteScheduledIndicators { get; set; } = [];
    // The host's whole schedule records, when the host sends them (null otherwise).
    internal ScheduledSend[]? RemoteSchedules { get; set; }
    private long recentPullRequest;
    internal long RecentPullRequest { get => recentPullRequest; set => Set(ref recentPullRequest, value); }
    internal void PullRequestsChanged() { PullRequestVersion++; Changed(nameof(PullRequestVersion)); OpenPullRequestCount = PullRequests.Count(p => p.State != "MERGED" && !p.Dismissed); Changed(nameof(HasOpenPullRequests)); }

    public AgentProvider Provider { get; init; }
    public string ProviderIcon => AgentProviders.Get(Provider).Icon;
    public string ProviderLabel => AgentProviders.Get(Provider).Label;
    public bool Archived { get; set; }
    private bool pinned;
    public bool Pinned { get => pinned; set => Set(ref pinned, value); }
    public bool CanArchive => !Pinned;
    private int remoteScheduledSendCount;
    internal int RemoteScheduledSendCount { get => remoteScheduledSendCount; set => Set(ref remoteScheduledSendCount, value); }
    private string title = "New chat";
    public string Title { get => title; set => Set(ref title, value); }
    private string status = "Ready";
    public string Status { get => status; set => Set(ref status, value); }
    public string Draft { get; set; } = "";
    public void RecoverInput(PendingInput input)
    {
        Draft = RecoveredDraft(Draft, input.Text);
        foreach (var attachment in input.Attachments) if (!Attachments.Contains(attachment)) Attachments.Add(attachment);
    }
    // A recovered or re-edited message goes back into the draft without losing what was typed.
    public static string RecoveredDraft(string draft, string text) =>
        string.IsNullOrEmpty(draft) ? text : draft != text && !string.IsNullOrEmpty(text) ? draft + "\n\n[Recovered interrupted request]\n" + text : draft;
    public ObservableCollection<Attachment> Attachments { get; } = [];
    public ObservableCollection<Message> Messages { get; } = [];
    private bool busy;
    public bool Busy { get => busy; set => Set(ref busy, value); }
    private bool needsPermission;
    public bool NeedsPermission { get => needsPermission; set => Set(ref needsPermission, value); }
    private bool hasUnreadCompletion;
    public bool HasUnreadCompletion { get => hasUnreadCompletion; set => Set(ref hasUnreadCompletion, value); }
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    public override string ToString() => Title;
}

public sealed record PendingInput(string Text, Attachment[] Attachments)
{
    public bool Automated { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresManualResume { get; init; }
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
}

public sealed class Message : Observable
{
    public Message() => Attachments.CollectionChanged += (_, _) => Revision++;
    public int Sequence { get; set; } = -1;
    public int Revision { get; private set; }
    public bool OutputExpanded { get; set; }
    public bool ToolOutputExpanded { get; set; }
    public bool ToolCommandExpanded { get; set; }
    public bool LargeTextExpanded { get; set; }
    public bool ActionGroupExpanded { get; set; }
    public AgentProvider? Provider { get; init; }
    public ObservableCollection<Attachment> Attachments { get; } = [];
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Role { get; init; } = "assistant";
    public DateTimeOffset? Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? ToolId { get; init; }
    public string? ProviderMessageId { get; set; }
    public string ToolInput { get; set; } = "";
    private SubagentInfo? subagent;
    public SubagentInfo? Subagent { get => subagent; set { if (!Equals(subagent, value)) { subagent = value; Revision++; Changed(); } } }
    private string text = "";
    public string Text { get => text; set { if (Set(ref text, value)) Revision++; } }
    private AsyncTaskInfo? asyncTask;
    // A background task the agent runs for this card; live state, not saved.
    public AsyncTaskInfo? AsyncTask { get => asyncTask; set { if (!Equals(asyncTask, value)) { asyncTask = value; Revision++; Changed(); } } }
    public bool Automated { get; init; }
    public string Label => Role switch { "user" => Automated ? "YOU (Automated)" : "YOU", "tool" => "TOOL", "system" => "SESSION", "thought" => "THINKING", "plan" => "PLAN", _ => Provider is { } provider && Enum.IsDefined(provider) ? AgentProviders.Get(provider).Name.ToUpperInvariant() : "AGENT" };
}

public sealed record Attachment(string Name, string MimeType, string Data, string? SourcePath = null, string? Reference = null, bool Binary = false)
{
    private WeakReference<Bitmap>? thumbnail;
    [JsonIgnore]
    public Bitmap? Thumbnail
    {
        get
        {
            if (!IsImage) return null;
            try
            {
                if (thumbnail?.TryGetTarget(out var cached) == true) return cached;
                using var stream = new MemoryStream(Convert.FromBase64String(Data));
                var bitmap = Bitmap.DecodeToWidth(stream, 320);
                thumbnail = new(bitmap); return bitmap;
            }
            catch { return null; }
        }
    }
    public bool IsImage => MimeType.StartsWith("image/", StringComparison.Ordinal);
    public JsonObject ToContent() => IsImage
        ? RpcJson.Object(("type", "image"), ("mimeType", MimeType), ("data", Data))
        : RpcJson.Object(("type", "resource"), ("resource", RpcJson.Object(("uri", SourcePath is null ? "file:///" + Uri.EscapeDataString(Name) : new Uri(SourcePath).AbsoluteUri), ("mimeType", MimeType), (Binary ? "blob" : "text", Data))));
}
// An agent's background task (AIR async task): a backgrounded command, a workflow, or a monitor.
public sealed record AsyncTaskInfo(string Id, string State, string? Summary, bool CanStop)
{
    public bool Running => State is "running" or "paused";
    public System.Text.Json.Nodes.JsonObject ToJson() => new() { ["id"] = Id, ["state"] = State, ["summary"] = Summary, ["canStop"] = CanStop };
    public static AsyncTaskInfo? FromJson(System.Text.Json.Nodes.JsonNode? node) => node is System.Text.Json.Nodes.JsonObject task && task["id"]?.GetValue<string>() is { } id
        ? new(id, task["state"]?.GetValue<string>() ?? "running", task["summary"]?.GetValue<string>(), task["canStop"]?.GetValue<bool>() == true) : null;
}
