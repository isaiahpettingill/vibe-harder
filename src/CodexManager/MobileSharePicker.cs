using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexManager;

internal sealed class MobileSharePicker : Border, IDisposable
{
    private sealed record Choice(string? Id, string Name) { public override string ToString() => Name; }
    private readonly CancellationTokenSource lifetime = new();
    private readonly ComboBox computer = new() { Name = "ShareComputer", PlaceholderText = "Computer", MinHeight = 44,
        ItemTemplate = new FuncDataTemplate<RemoteHost>((host, _) => new TextBlock { Text = host?.Name, TextTrimming = TextTrimming.CharacterEllipsis }) };
    private readonly ComboBox workspace = new() { Name = "ShareWorkspace", PlaceholderText = "Workspace", MinHeight = 44 };
    private readonly ComboBox chat = new() { Name = "ShareChat", PlaceholderText = "Chat", MinHeight = 44 };
    private readonly ComboBox provider = new() { Name = "ShareProvider", PlaceholderText = "Agent", MinHeight = 44 };
    private readonly Button open = new() { Name = "ShareOpen", Content = "Open chat", IsEnabled = false, MinHeight = 44 };
    private readonly Button retry = new() { Content = "Retry", IsVisible = false, MinHeight = 44 };
    private readonly Button connections = new() { Content = "Connections", IsVisible = false, MinHeight = 44 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly LoadingSpinner spinner = new() { IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
    private JsonObject? catalog;
    private int loadingVersion;
    private bool submitting;

    internal MobileSharePicker(string? error, Func<RemoteHost, JsonObject, CancellationToken, Task<JsonNode?>> request,
        Action<RemoteHost, string> chosen, Action showConnections, Action close)
    {
        Name = "ShareDestination";
        var cancel = new Button { Name = "ShareCancel", Content = "Cancel", MinHeight = 44 };
        cancel.Click += (_, _) => close();
        connections.Click += (_, _) => showConnections();
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, open } };
        DockPanel.SetDock(commands, Dock.Bottom);
        var form = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = "Share to Vibe Harder", FontSize = 18 }, computer, workspace, chat, provider, spinner, status, retry, connections } };
        Child = new DockPanel { Margin = new Thickness(16), Children = { commands, new ScrollViewer { Content = form, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } } };
        if (error is not null)
        {
            computer.IsVisible = workspace.IsVisible = chat.IsVisible = provider.IsVisible = open.IsVisible = false;
            status.Text = error;
            return;
        }
        provider.IsVisible = false;
        computer.SelectionChanged += async (_, _) => await Load();
        retry.Click += async (_, _) => await Load();
        workspace.SelectionChanged += (_, _) => SelectWorkspace();
        chat.SelectionChanged += (_, _) => UpdateAction();
        provider.SelectionChanged += (_, _) => UpdateAction();
        open.Click += async (_, _) =>
        {
            if (submitting || computer.SelectedItem is not RemoteHost host || workspace.SelectedItem is not Choice { Id: { } owner } || chat.SelectedItem is not Choice target) return;
            submitting = true; spinner.IsVisible = true; status.Text = "";
            computer.IsEnabled = workspace.IsEnabled = chat.IsEnabled = provider.IsEnabled = false;
            UpdateAction();
            try
            {
                var id = target.Id;
                if (id is null && provider.SelectedItem is Choice { Id: { } agent })
                    id = (await request(host, new() { ["method"] = "create", ["workspaceId"] = owner, ["provider"] = agent }, lifetime.Token))?["id"]?.GetValue<string>();
                if (id is null) throw new IOException("The host did not create a chat.");
                lifetime.Token.ThrowIfCancellationRequested();
                chosen(host, id);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { status.Text = "Could not open chat: " + ex.Message; }
            finally
            {
                submitting = false; spinner.IsVisible = false;
                computer.IsEnabled = workspace.IsEnabled = chat.IsEnabled = provider.IsEnabled = true;
                UpdateAction();
            }
        };

        async Task Load()
        {
            var version = ++loadingVersion;
            catalog = null; workspace.ItemsSource = null; SelectWorkspace();
            retry.IsVisible = false;
            if (computer.SelectedItem is not RemoteHost host) { spinner.IsVisible = false; return; }
            spinner.IsVisible = true; status.Text = "";
            try
            {
                var result = await request(host, new() { ["method"] = "list" }, lifetime.Token);
                if (version != loadingVersion || lifetime.IsCancellationRequested) return;
                catalog = result as JsonObject ?? throw new IOException("The host did not return any workspaces.");
                var workspaces = (catalog["workspaces"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(w => new Choice(w["id"]?.GetValue<string>(), w["name"]?.GetValue<string>() ?? "Workspace"))
                    .Where(w => w.Id is not null).ToArray();
                workspace.ItemsSource = workspaces;
                if (workspaces.Length == 1) workspace.SelectedIndex = 0;
                if (workspaces.Length == 0) status.Text = "No open workspaces on this computer.";
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { if (version == loadingVersion) { status.Text = "Could not load workspaces: " + ex.Message; retry.IsVisible = true; } }
            finally { if (version == loadingVersion) spinner.IsVisible = false; }
        }
    }

    internal void SetHosts(IReadOnlyList<RemoteHost> hosts, string? lastHost)
    {
        if (!computer.IsVisible) return;
        connections.IsVisible = hosts.Count == 0;
        status.Text = hosts.Count == 0 ? "Pair a computer to send shared content." : "";
        computer.ItemsSource = hosts;
        computer.SelectedItem = hosts.FirstOrDefault(h => MobilePush.Key(h) == lastHost) ?? hosts.FirstOrDefault();
    }

    private void SelectWorkspace()
    {
        chat.ItemsSource = null; provider.ItemsSource = null;
        if (catalog is not null && workspace.SelectedItem is Choice { Id: { } owner })
        {
            var agents = AgentProviders.All.Where(p => catalog["providers"] is JsonArray providers
                ? providers.Any(v => v?.GetValue<string>() == p.Provider.ToString()) : !AgentProviders.IsAdditional(p.Provider))
                .Select(p => new Choice(p.Provider.ToString(), p.Name)).ToArray();
            var targets = (catalog["chats"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(c => c["workspaceId"]?.GetValue<string>() == owner && c["archived"]?.GetValue<bool>() != true)
                .Select(c => new Choice(c["id"]?.GetValue<string>(), c["title"]?.GetValue<string>() ?? "Chat"))
                .Where(c => c.Id is not null).ToList();
            if (agents.Length > 0) targets.Insert(0, new Choice(null, "New chat"));
            provider.ItemsSource = agents; if (agents.Length > 0) provider.SelectedIndex = 0;
            chat.ItemsSource = targets;
        }
        UpdateAction();
    }

    private void UpdateAction()
    {
        var creating = chat.SelectedItem is Choice { Id: null };
        provider.IsVisible = creating;
        open.Content = creating ? "Create chat" : "Open chat";
        open.IsEnabled = !submitting && chat.SelectedItem is Choice && (!creating || provider.SelectedItem is Choice);
    }

    public void Dispose() { if (!lifetime.IsCancellationRequested) lifetime.Cancel(); }
}
