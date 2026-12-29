using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace CodexManager;

public enum AgentProvider { Codex, Claude, OpenCode, VTCode, Dirac, Pi, Cline }

public sealed record AgentOption(AgentProvider Provider, string Name, string Icon, string DefaultCommand)
{
    public string Label => Name;
    public override string ToString() => Label;
}

public static class AgentProviders
{
    internal const string FullAccessArgument = "--dangerously-bypass-approvals-and-sandbox";
    public const string FullAccessKey = "codexFullAccess";
    public const string AutoReviewKey = "codexAutoReview";
    private const string AutoReviewArgument = "--codex-auto-review";
    public static IReadOnlyList<AgentOption> All { get; } = [
        new(AgentProvider.Codex, "Codex", "◇", Hosts.DefaultAdapter),
        new(AgentProvider.Claude, "Claude", "✳", "npx -y @agentclientprotocol/claude-agent-acp@latest"),
        new(AgentProvider.OpenCode, "OpenCode", "▣", "opencode acp"),
        new(AgentProvider.VTCode, "VT Code", "◇", "vtcode acp"),
        new(AgentProvider.Dirac, "Dirac", "◇", "npx -y dirac-cli@latest --acp"),
        new(AgentProvider.Pi, "Pi", "◇", "npx -y pi-acp@latest"),
        new(AgentProvider.Cline, "Cline", "◇", "cline --acp")
    ];
    public static bool IsAdditional(AgentProvider provider) => provider is AgentProvider.VTCode or AgentProvider.Dirac or AgentProvider.Pi or AgentProvider.Cline;
    public static string EnabledKey(AgentProvider provider) => $"agentEnabled:{provider}";
    public static bool IsEnabled(Store store, AgentProvider provider) => Enum.IsDefined(provider) &&
        (store.Setting(EnabledKey(provider)) is { } enabled ? enabled == "1" : !IsAdditional(provider) || store.Setting("additionalAgentsEnabled") == "1");
    public static IEnumerable<AgentOption> Enabled(Store store) => All.Where(p => IsEnabled(store, p.Provider));
    public static AgentOption Get(AgentProvider provider) => All.Single(p => p.Provider == provider);
    public static string CommandKey(AgentProvider provider, bool wsl) =>
        provider == AgentProvider.Codex ? (wsl ? "wslCommand" : "localCommand") : $"{provider}:{(wsl ? "wsl" : "local")}Command";
    public static string Command(Store store, Workspace workspace, AgentProvider provider)
    {
        var key = CommandKey(provider, workspace.IsWsl);
        var command = store.Setting(key);
        // Settings previously saved unchanged defaults as explicit commands.
        // Upgrade that exact shipped command without rewriting custom launchers.
        if (IsPreviousDefault(provider, command?.Trim())) store.Setting(key, command = Get(provider).DefaultCommand);
        return command ?? Get(provider).DefaultCommand;
    }
    // What actually runs: the configured command with bundled packages at their pinned versions.
    public static string LaunchCommand(Store store, Workspace workspace, AgentProvider provider)
    {
        var command = Command(store, workspace, provider);
        if (provider == AgentProvider.Codex) command = RemoveFullAccessArgument(command);
        command = BundledPackages.Apply(store, workspace, provider, command);
        if (provider == AgentProvider.Codex && store.Setting(AutoReviewKey) == "1") command += " " + AutoReviewArgument;
        return provider == AgentProvider.Codex && store.Setting(FullAccessKey) == "1"
            ? command + " " + FullAccessArgument
            : command;
    }
    private static bool IsPreviousDefault(AgentProvider provider, string? command) => provider switch
    {
        AgentProvider.Codex => command is "npx -y @agentclientprotocol/codex-acp@1.11.0" or "npx -y @agentclientprotocol/codex-acp@1.13.0" or "npx -y @agentclientprotocol/codex-acp@latest"
            or "npx -y @agentclientprotocol/codex-acp@latest --package @openai/codex@latest" or Hosts.PreviousDefaultAdapter,
        AgentProvider.Claude => command == "npx -y @agentclientprotocol/claude-agent-acp@0.76.0",
        AgentProvider.Dirac => command == "npx -y dirac-cli@0.5.13 --acp",
        AgentProvider.Pi => command == "npx -y pi-acp@0.0.33",
        _ => false
    };
    public static System.Diagnostics.ProcessStartInfo Start(Workspace workspace, string command, AgentProvider provider, string? chatId = null, string? profile = null)
    {
        if (provider == AgentProvider.Codex) command = CodexUltrafast.RemoveArgument(command);
        var autoReview = provider == AgentProvider.Codex && Regex.IsMatch(command, $@"(?<!\S){AutoReviewArgument}(?!\S)");
        if (autoReview) command = Regex.Replace(command, $@"(?<!\S){AutoReviewArgument}(?!\S)", "").Trim();
        var fullAccess = RequestsFullAccess(command, provider);
        if (fullAccess) command = RemoveFullAccessArgument(command);
        var environment = provider switch
        {
            AgentProvider.VTCode => new Dictionary<string, string> { ["VT_ACP_ENABLED"] = "1", ["VT_ACP_ZED_ENABLED"] = "1", ["NO_COLOR"] = "1" },
            // npx puts the command's own node_modules/.bin first on PATH, so "codex" is the
            // @openai/codex installed with the adapter rather than its older nested copy.
            AgentProvider.Codex when command.Contains("--package=@openai/codex@", StringComparison.Ordinal) => new Dictionary<string, string> { ["CODEX_PATH"] = "codex" },
            _ => null
        };
        if (fullAccess)
        {
            environment ??= [];
            environment["INITIAL_AGENT_MODE"] = "agent-full-access";
            environment["CODEX_PATH"] = Hosts.FullAccessCodexPath;
        }
        if (provider == AgentProvider.Codex)
        {
            environment ??= [];
            var config = JsonNode.Parse(Environment.GetEnvironmentVariable("CODEX_CONFIG") ?? "{}")!.AsObject();
            var features = config["features"] as JsonObject ?? new JsonObject();
            features["guardian_approval"] = autoReview && !fullAccess;
            config["features"] = features.DeepClone();
            config["approvals_reviewer"] = autoReview && !fullAccess ? "auto_review" : "user";
            environment["CODEX_CONFIG"] = config.ToJsonString();
            if (!fullAccess) environment["INITIAL_AGENT_MODE"] = autoReview ? "agent" : "workspace-write";
        }
        if (chatId is not null && profile is not null)
        {
            environment ??= [];
            environment["VIBE_HARDER_CHAT_ID"] = chatId;
            environment["CODEX_MANAGER_DATA"] = profile;
            if (workspace.IsWsl) environment["VIBE_HARDER_HOST_CLI"] = Path.Combine(AppContext.BaseDirectory, "vh.exe");
        }
        if (provider == AgentProvider.Pi && PiFastMode.IsManaged(command))
            return PiFastMode.Start(workspace, command, environment, profile);
        return provider == AgentProvider.Codex && CodexUltrafast.IsManagedAdapter(command)
            ? CodexUltrafast.Start(workspace, command, environment!, fullAccess, profile)
            : Hosts.Agent(workspace, command, environment, isolateMemory: true);
    }
    internal static bool RequestsFullAccess(string command, AgentProvider provider) =>
        provider == AgentProvider.Codex && Regex.IsMatch(command, $@"(?<!\S){Regex.Escape(FullAccessArgument)}(?!\S)");
    internal static string RemoveFullAccessArgument(string command) =>
        Regex.Replace(command, $@"(?<!\S){Regex.Escape(FullAccessArgument)}(?!\S)", "").Trim();
    public static string HiddenHistoryKey(Chat chat) => $"hiddenHistory:{chat.WorkspaceId}:{chat.Provider}:{chat.SessionId}";
    public static string LoginCommand(Store store, Workspace workspace, AgentProvider provider) =>
        NormalizeLoginCommand(provider, store.Setting($"{provider}:{(workspace.IsWsl ? "wsl" : "local")}LoginCommand")) ?? (provider switch
        {
            AgentProvider.Codex => (store.Setting(workspace.IsWsl ? "wslCodexCommand" : "localCodexCommand") ?? ChatHistory.DefaultCodexCommand) + " login",
            AgentProvider.Claude => "npx -y @anthropic-ai/claude-code@latest auth login",
            AgentProvider.OpenCode => "opencode auth login",
            AgentProvider.VTCode => "vtcode login openai",
            AgentProvider.Dirac => "npx -y dirac-cli@latest auth",
            AgentProvider.Pi => "pi",
            AgentProvider.Cline => "cline auth",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        });
    private static string? NormalizeLoginCommand(AgentProvider provider, string? command) => (provider, command?.Trim()) switch
    {
        (AgentProvider.VTCode, "vtcode login") => null,
        (AgentProvider.Claude, "npx -y @anthropic-ai/claude-code@2.1.268 auth login") => null,
        (AgentProvider.Dirac, "npx -y dirac-cli@0.5.13 auth") => null,
        _ => command
    };
    public static bool IsAuthenticationError(Exception error) => error is AcpException { AuthenticationRequired: true }
        || error is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized }
        || AuthenticationText(error.Message)
        || error is AggregateException aggregate && aggregate.InnerExceptions.Any(IsAuthenticationError)
        || error.InnerException is { } inner && IsAuthenticationError(inner);
    internal static bool AuthenticationText(string message) => new[]
    {
        "not logged in", "authentication required", "auth_required", "authentication_error", "call authenticate", "unauthenticated", "login required", "unauthorized", "api key", "auth login", "codex login",
        "refresh_token_expired", "refresh_token_reused", "refresh_token_revoked", "invalid_grant", "invalid_token", "token_expired", "expired_token",
        "token has expired", "token is expired", "token expired", "credentials have expired", "credentials expired", "session has expired", "please log in again", "please login again", "please re-authenticate"
    }.Any(text => message.Contains(text, StringComparison.OrdinalIgnoreCase));
}
