using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace CodexManager.Tests;

public class UiTests
{
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("build/artifact/ready")]
    [InlineData("release/windows/finished")]
    public async Task HookRegistrationAppearsInTheOwningChatAndClearsWhenCanceled(string hook)
    {
        var store = new Store(Directory.CreateTempSubdirectory("hook-indicator-").FullName);
        store.Setting("remoteEnabled", "0");
        var workspace = new Workspace("w", "Workspace", store.DirectoryPath);
        var chat = new Chat { WorkspaceId = workspace.Id };
        store.Save(workspace); store.Save(chat);
        var window = new MainWindow(store); window.Show();
        var closed = new TaskCompletionSource(); window.Closed += (_, _) => closed.TrySetResult();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var panel = Named<Expander>(window, "HookPanel");
            Task Set(bool cancel) => CliPipe.Request(store.DirectoryPath, new()
            {
                ["method"] = "hook/wait", ["chatId"] = chat.Id, ["hook"] = hook, ["cancel"] = cancel
            }, token);
            Assert.False(panel.IsVisible);
            await Set(false);
            Assert.True(panel.IsVisible);
            panel.IsExpanded = true;
            window.UpdateLayout();
            await Set(true);
            Assert.False(panel.IsVisible);
        }
        finally { window.RequestExit(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), token); }
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CostHistoryBuildsWithAndWithoutReportedCosts(bool reported)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("cost-chart-").FullName);
        if (reported) store.Setting("usage:daily", """{"2026-11-09":{"USD":1.25},"2026-11-10":{"USD":2.50,"EUR":1.00}}""");
        var window = new Window { Width = 600, Height = 400, Content = CostHistoryView.Create(store) };
        try { window.Show(); window.UpdateLayout(); Assert.NotNull(window.Content); }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(820, "org/repo", "4")]
    [InlineData(1200, "another-org/another-repo", "42")]
    public async Task RegisteredPullRequestWaitAppearsOnlyInItsChatAndClearsOnCancel(int width, string repository, string number)
    {
        var store = new Store(Directory.CreateTempSubdirectory("pr-wait-ui-").FullName);
        store.Setting("remoteEnabled", "0");
        var workspace = new Workspace("pr-wait", "", store.DirectoryPath);
        store.Save(workspace);
        var waiting = new Chat { WorkspaceId = workspace.Id, Title = "Waiting" };
        var other = new Chat { WorkspaceId = workspace.Id, Title = "Other" };
        store.Save(waiting); store.Save(other);
        var window = new MainWindow(store) { Width = width };
        var closed = new TaskCompletionSource(); window.Closed += (_, _) => closed.TrySetResult();
        var token = TestContext.Current.CancellationToken;
        window.Show();
        try
        {
            var chats = Named<ListBox>(window, "Chats_" + workspace.Id);
            void Select(Chat chat) => chats.SelectedItem = chats.Items.OfType<Chat>().Single(item => item.Id == chat.Id);
            var requests = window.FindControl<ScrollViewer>("PullRequestScroll")!;
            Task Set(bool cancel) => CliPipe.Request(store.DirectoryPath, new()
            {
                ["method"] = "pr/wait", ["chatId"] = waiting.Id, ["repository"] = repository, ["number"] = number, ["cancel"] = cancel
            }, token);
            Select(waiting);
            Assert.False(requests.IsVisible);
            await Set(false);
            Assert.True(requests.IsVisible);
            window.UpdateLayout();
            Control SidebarWait(Chat chat) => window.GetVisualDescendants().OfType<Control>().Single(indicator => indicator.Name == "PullRequestWait_" + chat.Id);
            Assert.True(SidebarWait(waiting).IsEffectivelyVisible);
            Assert.False(SidebarWait(other).IsEffectivelyVisible);
            Select(other);
            Assert.False(requests.IsVisible);
            Select(waiting);
            Assert.True(requests.IsVisible);
            await Set(true);
            Assert.False(requests.IsVisible);
            Assert.False(SidebarWait(waiting).IsEffectivelyVisible);
        }
        finally { window.RequestExit(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), token); }
    }

    [AvaloniaTheory]
    [InlineData("SettingsButton")]
    [InlineData("SearchBox")]
    public void HealthReminderLeavesWorkspaceControlsClickable(string targetName)
    {
        var directory = Directory.CreateTempSubdirectory("health-card-").FullName;
        using var store = new Store(directory);
        store.Setting("remoteEnabled", "0");
        var window = new MainWindow(store); window.Show();
        try
        {
            window.FindControl<Canvas>("HealthOverlay")!.IsVisible = true;
            window.UpdateLayout();
            var card = window.FindControl<Border>("HealthCard")!;
            var handle = window.FindControl<Border>("BreakDragHandle")!;
            var from = handle.TranslatePoint(new Point(20, handle.Bounds.Height / 2), window)!.Value;
            var to = new Point(from.X - 70, from.Y + 35);
            window.MouseMove(from); window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton); window.MouseUp(to, MouseButton.Left);
            Assert.True(Canvas.GetLeft(card) < window.FindControl<Canvas>("HealthOverlay")!.Bounds.Width - card.Bounds.Width - 16);
            var target = window.FindControl<Control>(targetName)!;
            var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            var reached = false;
            target.AddHandler(InputElement.PointerPressedEvent, (_, _) => reached = true, RoutingStrategies.Tunnel, handledEventsToo: true);
            window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
            Assert.True(reached);
            if (targetName == "SettingsButton") Assert.Single(window.OwnedWindows);
            if (targetName == "SearchBox") Assert.True(target.IsFocused);
        }
        finally { window.RequestExit(); }
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task WorkspaceHistoryFiltersRemovesAndStartsLastProvider()
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-manager-ui", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("CODEX_MANAGER_DATA", directory);
        using (var store = new Store(directory))
        {
            store.Save(new Workspace("empty", "Empty project", directory));
            store.Save(new Workspace("gone", "Deleted project", Path.Combine(directory, "gone")));
            store.Setting("closed:empty", "1"); store.Setting("closed:gone", "1");
            store.Setting("lastProvider", "Claude");
            foreach (var provider in AgentProviders.All) store.Setting(AgentProviders.CommandKey(provider.Provider, false), FixtureCommand);
        }
        var window = new MainWindow(); window.Show();
        window.FindControl<Button>("OpenWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        var flyout = Assert.IsType<Flyout>(Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(window.FindControl<Button>("OpenWorkspaceButton")!));
        var selector = Assert.IsType<WorkspaceSelector>(flyout.Content);
        var list = selector.GetVisualDescendants().OfType<ListBox>().Single();
        await WaitUntil(() => list.ItemCount == 1);
        selector.GetVisualDescendants().OfType<TextBox>().Single().Text = "Empty";
        Assert.Equal(1, list.ItemCount);
        selector.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await WaitUntil(() => window.FindControl<Button>("SendButton")!.IsEnabled);
        Assert.Equal(AgentProvider.Claude, Assert.IsType<Chat>(Named<ListBox>(window, "Chats_empty").SelectedItem).Provider);
        window.Close(); await Task.Delay(200);
        using var saved = new Store(directory);
        Assert.Equal("1", saved.Setting("historyRemoved:gone"));
        Assert.Single(saved.Chats());
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task ClosingWorkspaceKeepsChatsAndReopeningRestoresHierarchy()
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-manager-ui", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("CODEX_MANAGER_DATA", directory);
        using (var store = new Store(directory))
        {
            store.Save(new Workspace("one", "First workspace", directory));
            store.Save(new Workspace("two", "Second workspace", Path.GetTempPath()));
            foreach (var provider in AgentProviders.All) store.Setting(AgentProviders.CommandKey(provider.Provider, false), FixtureCommand);
            store.Save(new Chat { WorkspaceId = "one", Provider = AgentProvider.Claude, Title = "Claude history" });
            store.Save(new Chat { WorkspaceId = "one", Provider = AgentProvider.OpenCode, Title = "OpenCode history" });
            store.Save(new Chat { WorkspaceId = "two", Title = "Codex history" });
            store.Setting("workspace", "one");
        }
        var window = new MainWindow(); window.Show();
        Assert.Equal(2, Named<ListBox>(window, "Chats_one").ItemCount);
        Assert.Equal(1, Named<ListBox>(window, "Chats_two").ItemCount);
        window.FindControl<ComposerEditor>("Composer")!.Text = "Saved before closing";
        Named<Button>(window, "CloseWorkspace_one").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => window.FindControl<StackPanel>("WorkspaceTree")!.Children.Count == 1);
        using (var store = new Store(directory)) { Assert.Equal(3, store.Chats().Count); Assert.Equal("1", store.Setting("closed:one")); }
        window.Close(); await Task.Delay(200);
        window = new MainWindow(); window.Show();
        Assert.Single(window.FindControl<StackPanel>("WorkspaceTree")!.Children);
        window.FindControl<Button>("OpenWorkspaceButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var historyFlyout = Assert.IsType<Flyout>(Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(window.FindControl<Button>("OpenWorkspaceButton")!));
        var historyPicker = Assert.IsType<WorkspaceSelector>(historyFlyout.Content);
        Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(historyPicker).OfType<Button>().Single(b => b.Name == "BrowseWorkspaceHistory").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var dialog = Assert.IsType<WorkspaceDialog>(window.OwnedWindows.Single());
        var controls = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(dialog).OfType<Control>().ToArray();
        controls.OfType<TextBox>().Single(c => c.Name == "FolderPath").Text = directory;
        controls.OfType<Button>().Single(c => c.Name == "OpenFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => window.FindControl<StackPanel>("WorkspaceTree")!.Children.Count == 2);
        Assert.Equal(2, Named<ListBox>(window, "Chats_one").ItemCount);
        Assert.Equal("Saved before closing", window.FindControl<ComposerEditor>("Composer")!.Text);
        var active = Assert.IsType<Chat>(Named<ListBox>(window, "Chats_one").SelectedItem);
        window.FindControl<ComposerEditor>("Composer")!.Text = "hang";
        window.FindControl<Button>("SendButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => active.Busy && active.Messages.Any(m => m.Text == "Working"));
        Named<Button>(window, "CloseWorkspace_one").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Close();
        await WaitUntil(() => !window.IsVisible);
        using var saved = new Store(directory);
        Assert.Equal("hang", saved.Chats().Single(c => c.Id == active.Id).Draft);
    }

    internal static T Named<T>(MainWindow window, string name) where T : Control =>
        Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(window).OfType<T>().Single(c => c.Name == name);
    internal static async Task NewChat(MainWindow window, string workspace, AgentProvider provider = AgentProvider.Codex)
    {
        var menu = Assert.IsType<MenuFlyout>(Named<Button>(window, "NewChat_" + workspace).Flyout);
        menu.Items.OfType<MenuItem>().Single(i => (string)i.Header! == AgentProviders.Get(provider).Name).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitUntil(() => window.FindControl<Button>("SendButton")!.IsEnabled);
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task FailedSendKeepsInputTypedWhileConnecting()
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-manager-ui", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("CODEX_MANAGER_DATA", directory);
        using (var store = new Store(directory))
        {
            store.Save(new Workspace("w", "Recovery", directory)); store.Setting("localCommand", FixtureCommand); foreach (var p in AgentProviders.All.Skip(1)) { store.Setting(AgentProviders.CommandKey(p.Provider, false), FixtureCommand); store.Setting(AgentProviders.CommandKey(p.Provider, true), "node /missing-fixture.mjs"); }
        }
        var window = new MainWindow(); window.Show();
        await NewChat(window, "w");
        var composer = window.FindControl<ComposerEditor>("Composer")!;
        composer.Text = "disconnect";
        window.FindControl<Button>("SendButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        composer.Text = "My next unsent thought";
        await WaitUntil(() => composer.Text?.Contains("[Recovered interrupted request]") == true);
        Assert.StartsWith("My next unsent thought", composer.Text); Assert.EndsWith("disconnect", composer.Text);
        window.Close(); await Task.Delay(200);
        using var reopened = new Store(directory);
        Assert.Contains(reopened.Chats(), c => c.Draft.Contains("My next unsent thought") && c.Draft.Contains("disconnect"));
    }
    private static string FixtureCommand => "node " + (OperatingSystem.IsWindows() ? "'" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs").Replace("'", "''") + "'" : Hosts.Quote(Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs")));

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task PaletteFiltersCommandsAndLoginUsesIntegratedTerminal()
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-manager-ui", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("CODEX_MANAGER_DATA", directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "fake-login.mjs"), "import {writeFileSync} from 'node:fs';writeFileSync('login-ran.txt',process.argv[2]);console.log('LOGIN_FLOW_READY');");
        using (var store = new Store(directory))
        {
            store.Save(new Workspace("w", "Accounts", directory)); store.Setting("localCommand", FixtureCommand); foreach (var p in AgentProviders.All.Skip(1)) { store.Setting(AgentProviders.CommandKey(p.Provider, false), FixtureCommand); store.Setting(AgentProviders.CommandKey(p.Provider, true), "node /missing-fixture.mjs"); }
            store.Setting(AgentProviders.CommandKey(AgentProvider.OpenCode, false), FixtureCommand);
            store.Setting("OpenCode:localLoginCommand", "node fake-login.mjs opencode");
        }
        var window = new MainWindow(); window.Show();
        window.KeyPress(Key.P, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.P, "P");
        var palette = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(window).OfType<CommandPalette>().Single();
        Assert.Empty(window.OwnedWindows);
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        T Named<T>(string name) where T : Control => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(palette).OfType<T>().Single(c => c.Name == name);
        Named<TextBox>("CommandQuery").Text = "new opencode";
        await WaitUntil(() => Named<ListBox>("CommandResults").ItemCount == 1);
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await WaitUntil(() => UiTests.Named<ListBox>(window, "Chats_w").SelectedItem is Chat);
        var chat = Assert.IsType<Chat>(UiTests.Named<ListBox>(window, "Chats_w").SelectedItem);
        Assert.Equal(AgentProvider.OpenCode, chat.Provider);
        window.FindControl<Button>("LoginButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(window.FindControl<Border>("LoginPanel")!.IsVisible);
        Assert.True(window.FindControl<ContentControl>("LoginTerminalHost")!.IsVisible);
        Assert.False(window.FindControl<Grid>("TerminalDrawer")!.IsVisible);
        Assert.Equal(0, window.FindControl<TabControl>("TerminalTabs")!.ItemCount);
        await WaitUntil(() => File.Exists(Path.Combine(directory, "login-ran.txt")));
        Assert.Equal("opencode", await File.ReadAllTextAsync(Path.Combine(directory, "login-ran.txt")));
        window.Close(); await Task.Delay(200);
    }

    [AvaloniaFact]
    public async Task SingleSelectedFolderOpensChildAndManualPathWins()
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-manager-folders", Guid.NewGuid().ToString("N"));
        var child = Directory.CreateDirectory(Path.Combine(directory, "child")).FullName;
        var owner = new Window(); owner.Show();
        var dialog = new WorkspaceDialog(new Workspace("w", "Test", directory));
        var completion = dialog.ShowDialog<Workspace?>(owner);
        T Named<T>(string name) where T : Control => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(dialog).OfType<T>().Single(c => c.Name == name);
        var folders = Named<ListBox>("FolderList");
        await WaitUntil(() => folders.Items.Contains(child));
        folders.SelectedItem = child;
        Assert.Equal(child, Named<TextBox>("FolderPath").Text);
        Named<Button>("OpenFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(child, (await completion)!.Path);
        var second = new WorkspaceDialog(new Workspace("w", "Test", directory));
        var next = second.ShowDialog<Workspace?>(owner); dialog = second;
        await WaitUntil(() => Named<ListBox>("FolderList").Items.Contains(child));
        Named<ListBox>("FolderList").SelectedItem = child;
        Named<TextBox>("FolderPath").Text = directory;
        Assert.Null(Named<ListBox>("FolderList").SelectedItem);
        Named<Button>("OpenFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(directory, (await next)!.Path); owner.Close();
    }
    private static async Task WaitUntil(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!ready() && DateTime.UtcNow < until) await Task.Delay(30);
        Assert.True(ready());
    }
    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task WslFolderPickerDiscoversDistrosAndNavigates()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("CODEX_MANAGER_TEST_WSL") != "1") return;
        await Hosts.Capture(Hosts.Info("wsl.exe", "-d", "Debian", "--exec", "mkdir", "-p", "/tmp/codex-manager-smoke"));
        var dialog = new WorkspaceDialog(new Workspace("w", "Temp", "/tmp/codex-manager-smoke", "Debian")); dialog.Show();
        T Named<T>(string name) where T : Control => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(dialog).OfType<T>().Single(c => c.Name == name);
        var picker = Named<ComboBox>("HostPicker"); var folderPath = Named<TextBox>("FolderPath");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (folderPath.Text != "/tmp/codex-manager-smoke" && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Contains("Debian", picker.Items.Cast<string>()); Assert.Equal("Debian", picker.SelectedItem);
        Assert.Equal("/tmp/codex-manager-smoke", folderPath.Text);
        Named<Button>("ParentFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (folderPath.Text != "/tmp" && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal("/tmp", folderPath.Text);
        Assert.Contains("/tmp/codex-manager-smoke", Named<ListBox>("FolderList").Items.Cast<string>());
        dialog.Close();
    }
}
