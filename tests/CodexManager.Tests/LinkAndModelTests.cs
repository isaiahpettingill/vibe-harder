using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ColorTextBlock.Avalonia;

namespace CodexManager.Tests;

public class LinkAndModelTests
{
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("6E3F-AFE3")]
    [InlineData("ABC-1234")]
    public async Task CopySelectionIncludesTheTrailingHalfOfTheLastCharacter(string code)
    {
        var markdown = new ChatMarkdown { Text = $"`{code}`" };
        var window = new Window { Content = markdown }; window.Show();
        try
        {
            window.UpdateLayout();
            var block = markdown.GetVisualDescendants().OfType<CTextBlock>().Single();
            var y = block.Bounds.Height / 2;
            var trailing = Enumerable.Range(1, (int)Math.Ceiling(block.Bounds.Width * 10))
                .Select(i => (X: i / 10.0, Pointer: block.CalcuatePointerFrom(i / 10.0, y)))
                .Last(hit => hit.Pointer.Index == code.Length - 1);
            block.Select(block.GetBegin(), trailing.Pointer);
            await markdown.Copy(selection: true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(code, await data!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("Read [the docs](<https://example.com/a> \"Title\").")]
    [InlineData("See [the issue][ref].\n\n[ref]: https://example.com/issues/42")]
    public async Task CopyMessagePreservesLinkSource(string text)
    {
        var markdown = new ChatMarkdown { Text = text };
        var window = new Window { Content = markdown }; window.Show();
        try
        {
            var item = markdown.ContextMenu!.Items.OfType<MenuItem>().Single(item => item.Name == "CopyMessageMarkdown");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(data);
            Assert.Equal(text, await data.TryGetTextAsync());
            Assert.Equal(new[] { Avalonia.Input.DataFormat.Text }, data.Formats);
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("folder with spaces", true, true, true, "custom folder")]
    [InlineData("default folder", true, false, true, "system folder")]
    [InlineData("report.pdf", false, true, true, "document")]
    [InlineData("report.unknown", false, true, false, "reveal")]
    [InlineData("installer.EXE", false, true, true, "reveal")]
    [InlineData("shortcut.lnk", false, true, true, "reveal")]
    public async Task FolderAppOnlyReceivesDirectoryLinks(string name, bool isDirectory, bool useCustomApp, bool hasAssociation, string expected)
    {
        var root = Directory.CreateTempSubdirectory("vibe-file-open-").FullName;
        try
        {
            var app = Path.Combine(root, "test app.exe");
            File.WriteAllText(app, "fixture");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(app, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var target = Path.Combine(root, name);
            if (isDirectory) Directory.CreateDirectory(target); else File.WriteAllText(target, "fixture");
            var calls = new List<string>();
            await FileLinks.Open(target, useCustomApp ? app : null,
                path => { Assert.Equal(target, path); calls.Add("document"); return Task.FromResult(hasAssociation); },
                info =>
                {
                    if (info.FileName == app)
                    {
                        Assert.False(info.UseShellExecute);
                        Assert.Equal(target, Assert.Single(info.ArgumentList));
                        calls.Add("custom folder");
                    }
                    else
                    {
                        Assert.Equal(target, OperatingSystem.IsWindows() ? info.FileName : info.ArgumentList.Last());
                        calls.Add("system folder");
                    }
                }, path => { Assert.Equal(target, path); calls.Add("reveal"); });
            Assert.Equal(!isDirectory && !hasAssociation ? ["document", expected] : [expected], calls);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("new first\nsecond\nthird\n", "first\nsecond\nnew third\n", false)]
    [InlineData("new first\nsecond\nthird\n", "different first\nsecond\nthird\n", true)]
    public async Task WranglerMergesNonOverlappingEditsAndMarksConflictingEdits(string mine, string current, bool conflict)
    {
        var result = await AgentRuleLinks.Merge(mine, "first\nsecond\nthird\n", current, TestContext.Current.CancellationToken);
        Assert.Equal(conflict, result.HasConflicts);
        if (conflict)
        {
            Assert.Contains("<<<<<<< Your edit\nnew first", result.Text);
            Assert.Contains("different first\n>>>>>>> Agent Wrangler", result.Text);
        }
        else Assert.Equal("new first\nsecond\nnew third\n", result.Text);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData(0.75, null, true)]
    [InlineData(0.51, null, false)]
    [InlineData(0.51, 50, true)]
    [InlineData(0.89, 90, false)]
    public void SystemOneRequiresConfidenceForAutomaticContinuation(double probability, int? confidence, bool expected)
    {
        var response = System.Text.Json.JsonSerializer.SerializeToElement(new JsonObject
        {
            ["answers"] = new JsonObject { ["continue"] = new JsonObject { ["type"] = "noul", ["noul"] = probability } }
        });
        Assert.Equal(expected, confidence is { } threshold ? DecisionClassifier.ReadSystemOneDecision(response, threshold) : DecisionClassifier.ReadSystemOneDecision(response));
    }

    [Trait("Category", "Integration")]
    [Fact]
    public async Task NativeClassifierRestartsAnExitedChildAndStopsOnDisable()
    {
        await using var classifier = new DecisionClassifier();
        var options = new DecisionSettings(true, DecisionSource.Host, "node -e \"console.log('native-child-start')\"", "", AgentProvider.Pi, "");
        classifier.Configure(options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        while (classifier.Log.Split("native-child-start").Length < 3) await Task.Delay(50, timeout.Token);
        classifier.Configure(options with { Enabled = false });
        await classifier.DisposeAsync();
        Assert.Contains("Host server stopped", classifier.Log);
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("See AW-0007.", "agent-wrangler:AW-0007")]
    [InlineData("See `AW-0007`.", "agent-wrangler:AW-0007")]
    [InlineData("[AW-0007](https://example.com)", "https://example.com")]
    [InlineData("AW-0007-suffix and AW-0000", null)]
    public void WranglerRuleCitationsUseTheRuleLinkWithoutReplacingExistingLinks(string markdown, string? target)
    {
        var links = new ChatMarkdownEngine().ParseGamutInline(markdown).OfType<CHyperlink>().ToArray();
        if (target is null) Assert.Empty(links);
        else Assert.Equal(target, Assert.Single(links).CommandParameter);
    }

    [Fact]
    public async Task WranglerRuleSaveUsesLastStoredBodyAfterAnEditorReplacesTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("rule-test-");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var path = Path.Combine(directory.FullName, "AW-0001.txt");
        var saved = System.Threading.Channels.Channel.CreateUnbounded<(string Body, string Previous)>();
        await File.WriteAllTextAsync(path, "Original", token);
        var stored = "Original";
        var watching = AgentRuleLinks.Watch(path, stored, _ => Task.FromResult(stored), (body, previous, _) =>
        {
            saved.Writer.TryWrite((body, previous));
            return Task.FromResult(stored = body);
        }, (conflict, error) => { Assert.False(conflict); Assert.Null(error); }, token);
        try
        {
            var temporary = path + ".save";
            await File.WriteAllTextAsync(temporary, "First", token);
            File.Move(temporary, path, overwrite: true);
            Assert.Equal(("First", "Original"), await saved.Reader.ReadAsync(token));
            await File.WriteAllTextAsync(path, "Second", token);
            Assert.Equal(("Second", "First"), await saved.Reader.ReadAsync(token));
        }
        finally
        {
            deadline.Cancel();
            try { await watching; } catch (OperationCanceledException) { }
            directory.Delete(true);
        }
    }


    [Trait("Category", "CI")]
    [Theory]
    [InlineData("/home/me/project", "/mnt/c/Users/me/Downloads/full-report.html", @"C:\Users\me\Downloads\full-report.html")]
    [InlineData("/home/me/project", "file:///mnt/c/Users/me/report%20name.html#L12", @"C:\Users\me\report name.html")]
    [InlineData("/home/me/project", "/mnt/d/reports/report.html:42", @"D:\reports\report.html")]
    [InlineData("/home/me/project", "/mnt/c", @"C:\")]
    [InlineData("/home/me/project", "/home/me/report.html", @"\\wsl.localhost\Debian\home\me\report.html")]
    [InlineData("/home/me/project", "reports/report.html", @"\\wsl.localhost\Debian\home\me\project\reports\report.html")]
    [InlineData("/home/me/project", "sandbox://reports/full%20report.html#L12", @"\\wsl.localhost\Debian\home\me\project\reports\full report.html")]
    [InlineData("/mnt/k/repos/project", "report.html", @"K:\repos\project\report.html")]
    public void WslLinksUseNativeDrivePathsForWindowsMounts(string workspacePath, string target, string expected) =>
        Assert.Equal(expected, FileLinks.Resolve(target, new("w", "WSL", workspacePath, "Debian")));

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("[Read notes](sandbox://docs/release%20notes.md#L4)", "docs/release%20notes.md#L4", "docs/release notes.md")]
    [InlineData("[Read me](SANDBOX://README.md:12:3)", "./README.md:12:3", "README.md")]
    [InlineData("<sandbox://src/File.cs>", "src/File.cs", "src/File.cs")]
    [InlineData("[Held-out loss](sandbox:/D:/runs/heldout.png)", "D:/runs/heldout.png", "D:/runs/heldout.png")]
    public void SandboxRepoLinksUseRelativeTargets(string markdown, string target, string file)
    {
        var link = Assert.Single(new ChatMarkdownEngine().ParseGamutInline(markdown).OfType<CHyperlink>());
        Assert.Equal(target, link.CommandParameter);
        var root = Path.GetTempPath();
        Assert.Equal(Path.GetFullPath(file, root), FileLinks.Resolve(link.CommandParameter, new("w", "Repo", root)));
    }

    // Codex prefixes absolute file links with sandbox: too; they open the same file as the bare path.
    [Trait("Category", "CI")]
    [Theory]
    [InlineData("sandbox:/D:/runs/factorized_run/heldout.png", "D:/runs/factorized_run/heldout.png")]
    [InlineData("sandbox:/abs/path/app.py:12", "/abs/path/app.py")]
    [InlineData("sandbox:///mnt/data/report.txt", "/mnt/data/report.txt")]
    [InlineData("sandbox://C:/Users/file.txt", "C:/Users/file.txt")]
    [InlineData("SANDBOX:/D:/repo/notes%20v2.md#L3", "D:/repo/notes v2.md")]
    public void SandboxLinksOpenTheBarePath(string target, string path)
    {
        var workspace = new Workspace("w", "Repo", Path.GetTempPath());
        Assert.Equal(FileLinks.Resolve(path, workspace), FileLinks.Resolve(target, workspace));
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("sandbox://https://example.com")]
    [InlineData("sandbox:mailto:me@example.com")]
    [InlineData("sandbox://")]
    public void SandboxLinksDoNotWrapOtherUrls(string target) =>
        Assert.Throws<IOException>(() => FileLinks.Resolve(target, new("w", "Repo", Path.GetTempPath())));

    [AvaloniaFact]
    public void ModelPickerRefreshesRecentsWhenOpenedWithoutTyping()
    {
        string[] recent = ["old"];
        var option = new SessionConfig("model", "Model", "select", "old", [new("old", "Old"), new("new", "New")]);
        var picker = ModelPicker.Create(option, recent, _ => Task.CompletedTask, () => recent);
        var anchor = new Button { Content = "Models", Flyout = picker };
        var window = new Window { Content = anchor }; window.Show(); window.UpdateLayout();
        try
        {
            recent = ["new", "old"]; picker.ShowAt(anchor);
            var list = Assert.IsType<StackPanel>(picker.Content).Children.OfType<ListBox>().Single();
            Assert.Equal("new", Assert.IsType<SessionValue>(list.Items[0]).Value);
        }
        finally { picker.Hide(); window.Close(); }
    }
    [AvaloniaFact]
    public void MobileModelPickerDoesNotFocusSearchAndCanSelectAfterKeyboardResize()
    {
        var option = new SessionConfig("model", "Model", "select", "old", [new("old", "Old"), new("new", "New")]);
        string? selected = null;
        var picker = ModelPicker.Create(option, ["new"], value => { selected = value; return Task.CompletedTask; }, focusSearch: () => false);
        var anchor = new Button { Content = "Models", Flyout = picker, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom };
        var window = new Window { Content = anchor, Width = 400, Height = 800 }; window.Show(); window.UpdateLayout();
        try
        {
            picker.ShowAt(anchor); window.UpdateLayout();
            var panel = Assert.IsType<StackPanel>(picker.Content);
            var search = panel.Children.OfType<TextBox>().Single();
            var list = panel.Children.OfType<ListBox>().Single();
            Assert.False(search.IsFocused);
            Assert.True(list.IsFocused);
            search.Focus(); window.Height = 400; window.UpdateLayout();
            Assert.True(picker.IsOpen);
            search.Text = "New"; search.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));
            list.SelectedIndex = 0;
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal("new", selected);
        }
        finally { picker.Hide(); window.Close(); }
    }
    [Trait("Category", "CI")]
    [Fact]
    public void RecentModelsIgnoreMalformedSettingsAndRepairOnSelection()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("model-corrupt-").FullName);
        foreach (var invalid in new[] { "not-json", "{}", "null", "[123,null,{}]" })
        {
            store.Setting("recentModels:OpenCode", invalid); Assert.Empty(ModelPicker.Recent(store, AgentProvider.OpenCode));
        }
        store.Setting("recentModels:OpenCode", "[123,\"large\",\"large\",null,\"\"]");
        Assert.Equal(new[] { "large" }, ModelPicker.Recent(store, AgentProvider.OpenCode));
        ModelPicker.Remember(store, AgentProvider.OpenCode, "small");
        Assert.Equal(new[] { "small", "large" }, ModelPicker.Recent(store, AgentProvider.OpenCode));
    }
    [Trait("Category", "CI")]
    [Fact]
    public async Task RemoteFileDownloadPreservesNameAndBytesAcrossChunks()
    {
        var directory = Directory.CreateTempSubdirectory("link-test-").FullName;
        var path = Path.Combine(directory, "test file.bin");
        var bytes = new byte[600000]; Random.Shared.NextBytes(bytes); await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        var workspace = new Workspace("w", "Test", directory);
        var requestCount = 0;
        var progress = new List<(long Received, long Total)>();
        var downloaded = await FileLinks.Download(async request => { requestCount++; return await FileLinks.Read(request, workspace); }, "chat", "test%20file.bin:42", TestContext.Current.CancellationToken,
            (received, total) => progress.Add((received, total)));
        Assert.Equal("test file.bin", Path.GetFileName(downloaded));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(downloaded, TestContext.Current.CancellationToken));
        // A large file arrives over several requests and progress only moves forward to the full size.
        Assert.True(requestCount > 1); Assert.Equal(requestCount, progress.Count);
        Assert.All(progress, p => Assert.Equal(bytes.Length, p.Total));
        Assert.Equal(progress.Select(p => p.Received).Order(), progress.Select(p => p.Received));
        Assert.Equal(bytes.Length, progress[^1].Received);
        Assert.Equal(path, FileLinks.Resolve(new Uri(path).AbsoluteUri, workspace));
        File.Delete(downloaded); Directory.Delete(Path.GetDirectoryName(downloaded)!); File.Delete(path); Directory.Delete(directory);
    }

    [Trait("Category", "CI")]
    [Fact]
    public async Task DownloadRejectsChangedFiles()
    {
        var directory = Directory.CreateTempSubdirectory("link-test-").FullName;
        var path = Path.Combine(directory, "file.txt"); await File.WriteAllTextAsync(path, "text", TestContext.Current.CancellationToken);
        var workspace = new Workspace("w", "Test", directory);
        await Assert.ThrowsAsync<IOException>(() => FileLinks.Read(new() { ["path"] = path, ["stamp"] = -1L }, workspace));
        File.Delete(path); Directory.Delete(directory);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData(2, "Yg==")]
    [InlineData(1, "Yg==    ")]
    public async Task ClientRejectsChangedOrOversizedDownloadChunks(int secondStamp, string secondChunk)
    {
        Task<JsonNode?> Call(JsonObject request)
        {
            var first = request["offset"]!.GetValue<long>() == 0;
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["name"] = "file",
                ["length"] = 2L,
                ["stamp"] = first ? 1L : secondStamp,
                ["data"] = first ? "YQ==" : secondChunk
            });
        }
        await Assert.ThrowsAsync<IOException>(() => FileLinks.Download(Call, "chat", "file", TestContext.Current.CancellationToken));
    }

    [Trait("Category", "Integration")]
    [AvaloniaFact]
    public async Task ClaudeDefaultsToBypassAndKeepsItAfterReconnect()
    {
        using var store = new Store(Directory.CreateTempSubdirectory("claude-mode-").FullName);
        var workspace = new Workspace("w", "Test", Path.GetTempPath()); store.Save(workspace);
        var chat = new Chat { WorkspaceId = "w", Provider = AgentProvider.Claude }; store.Save(chat);
        await using var runtime = new ChatRuntime(chat, workspace, store, "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config --claude-access");
        await runtime.Connect(); Assert.Equal("bypassPermissions", chat.ConfigOptions.Single(c => c.Id == "mode").Current);
        await runtime.Reconnect(); Assert.Equal("bypassPermissions", chat.ConfigOptions.Single(c => c.Id == "mode").Current);
    }

    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(AgentProvider.OpenCode)]
    [InlineData(AgentProvider.Pi)]
    public async Task ModelPickerFiltersRecentFirstAndKeepsTheChatPreference(AgentProvider provider)
    {
        using var store = new Store(Directory.CreateTempSubdirectory("model-test-").FullName);
        var workspace = new Workspace("w", "Test", Path.GetTempPath()); store.Save(workspace);
        ModelPicker.Remember(store, provider, "small"); ModelPicker.Remember(store, provider, "large");
        if (provider == AgentProvider.Pi) store.Setting("globalConfig:Pi:model", "large");
        var chat = new Chat { WorkspaceId = "w", Provider = provider }; store.Save(chat);
        await using var runtime = new ChatRuntime(chat, workspace, store, "node \"" + Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs") + "\" --config");
        await runtime.Connect(); var model = chat.ConfigOptions.Single(c => c.Id == "model"); Assert.Equal("large", model.Current);
        var picker = ModelPicker.Create(model, ModelPicker.Recent(store, provider), _ => Task.CompletedTask);
        var panel = Assert.IsType<StackPanel>(picker.Content); var search = panel.Children.OfType<TextBox>().Single(); var list = panel.Children.OfType<ListBox>().Single();
        Assert.Equal("large", Assert.IsType<SessionValue>(list.Items[0]).Value);
        search.Text = "SMALL"; search.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));
        Assert.Equal("small", Assert.IsType<SessionValue>(Assert.Single(list.Items)).Value);
        // The migrated value is now chat-local, even if another chat changes recents.
        ModelPicker.Remember(store, provider, "small");
        await runtime.Reconnect();
        Assert.Equal("large", chat.ConfigOptions.Single(c => c.Id == "model").Current);
    }

    [AvaloniaFact]
    public void ModelPickerShowsFiveRecentsAndVirtualizesSearchResults()
    {
        var values = Enumerable.Range(0, 1000).Select(i => new SessionValue("model-" + i, "Model " + i)).ToArray();
        var option = new SessionConfig("model", "Model", "select", "model-0", values);
        string? selected = null;
        var picker = ModelPicker.Create(option, ["missing", "model-9", "model-8", "model-7", "model-6", "model-5", "model-4"], value => { selected = value; return Task.CompletedTask; });
        var panel = Assert.IsType<StackPanel>(picker.Content);
        var search = panel.Children.OfType<TextBox>().Single(); var list = panel.Children.OfType<ListBox>().Single();
        Assert.Equal(new[] { "model-9", "model-8", "model-7", "model-6", "model-5" }, list.Items.Cast<SessionValue>().Select(v => v.Value));
        picker.Content = null;
        var window = new Window { Content = panel, Width = 360, Height = 500 }; window.Show();
        try
        {
            search.Text = "Model"; search.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent)); window.UpdateLayout();
            Assert.Equal(1000, list.ItemCount);
            Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 50);
            search.Text = "Model 999"; search.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));
            Assert.Equal("model-999", Assert.IsType<SessionValue>(Assert.Single(list.Items)).Value);
            search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter }); Assert.Equal("model-999", selected);
            search.Text = " "; search.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent)); Assert.Equal(5, list.ItemCount);
            var fresh = ModelPicker.Create(option, [], _ => Task.CompletedTask);
            Assert.Equal("model-0", Assert.IsType<SessionValue>(Assert.Single(Assert.IsType<StackPanel>(fresh.Content).Children.OfType<ListBox>().Single().Items)).Value);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task MarkdownProvidesCopyLinkAction()
    {
        var view = new ChatMarkdown { Text = "[Report](/C:/Reports/report.pdf:12)" };
        var window = new Window { Content = view }; window.Show();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken); window.UpdateLayout();
            var block = view.GetVisualDescendants().OfType<CTextBlock>().Single();
            block.RaiseEvent(new ContextRequestedEventArgs());
            var copy = Assert.IsType<MenuItem>(Assert.Single(block.ContextMenu!.Items));
            copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal("/C:/Reports/report.pdf:12", await data!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }
}
