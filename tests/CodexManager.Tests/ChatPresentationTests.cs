using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using ColorTextBlock.Avalonia;
using System.Text;

namespace CodexManager.Tests;

public class ChatPresentationTests
{
    [AvaloniaTheory]
    [InlineData(960, false)]
    [InlineData(480, false)]
    [InlineData(960, true)]
    public async Task WrappedParagraphSelectionCopiesEachWordOnce(double width, bool drag)
    {
        const string text = "AI requests dominate elapsed time, but the running backend still lacks phase measurements, so I can't yet attribute that time to provider wait versus local work.";
        var view = new ChatMarkdown { Text = text };
        var window = new Window { Content = view, Width = width, Height = 240 }; window.Show();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken); window.UpdateLayout();
            var block = Assert.Single(view.GetVisualDescendants().OfType<CTextBlock>());
            if (drag)
            {
                var from = block.TranslatePoint(new Point(0, 2), window)!.Value;
                var to = block.TranslatePoint(new Point(block.Bounds.Width, block.Bounds.Height - 2), window)!.Value;
                window.MouseDown(from, MouseButton.Left); window.MouseMove(to); window.MouseUp(to, MouseButton.Left);
            }
            else block.Select(0, block.Text.Length);
            Assert.Equal(text, view.TouchSelection.SelectedText);
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(text, await data!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(@"Let $ x < y $ hold.", 4, 5, @"$ x < y $")]
    [InlineData(@"Let $ x < y $ hold.", 0, 11, @"Let $ x < y $ hold.")]
    [InlineData(@"Let $ x < y $ hold.", 6, 11, "hold.")]
    [InlineData(@"# Value **\(\tfrac34\)**", 6, 7, @"\(\tfrac34\)")]
    [InlineData("\\[\n\\boxed{\\frac{7}{32}}\n\\]", 0, 1, "\\[\n\\boxed{\\frac{7}{32}}\n\\]")]
    [InlineData("$$  \nx^2\n$$ ", 0, 1, "$$  \nx^2\n$$ ")]
    public async Task SelectingMathCopiesOriginalSource(string markdown, int from, int to, string expected)
    {
        var view = new ChatMarkdown { Text = markdown };
        var window = new Window { Content = view, Width = 420, Height = 240 }; window.Show();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken); window.UpdateLayout();
            var block = Assert.Single(view.GetVisualDescendants().OfType<CTextBlock>());
            block.Select(from, to);
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(data);
            Assert.Equal(expected, await data.TryGetTextAsync());
            var htmlFormat = DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html");
            var html = Encoding.UTF8.GetString((await data.TryGetValueAsync(htmlFormat))!);
            Assert.Contains(System.Net.WebUtility.HtmlEncode(expected), System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", ""));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DisplayMathKeepsItsTypesetWidthAndCopiesSourceWhenHighlighted()
    {
        var source = "\\[\n" + string.Join(" + ", Enumerable.Repeat("x_i^2", 32)) + "\n\\]";
        var view = new ChatMarkdown { Text = source };
        var window = new Window { Content = view, Width = 850, Height = 240 }; window.Show();
        try
        {
            window.UpdateLayout();
            var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "DisplayMath");
            var naturalWidth = scroll.Extent.Width;
            window.Width = 285;
            await Task.Delay(50, TestContext.Current.CancellationToken); window.UpdateLayout();
            Assert.True(scroll.Viewport.Width < scroll.Extent.Width);
            Assert.Equal(naturalWidth, scroll.Extent.Width);

            var block = view.GetVisualDescendants().OfType<CTextBlock>().Single();
            var start = block.TranslatePoint(new Point(1, 4), window)!.Value;
            var end = block.TranslatePoint(new Point(block.Bounds.Width - 2, 4), window)!.Value;
            window.MouseDown(start, MouseButton.Left); window.MouseMove(end); window.MouseUp(end, MouseButton.Left);
            Assert.Equal(source, view.TouchSelection.SelectedText);
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.NotNull(data);
            Assert.Equal(source, await data.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DraggingAcrossMathAndProseKeepsTheirSourceInOrder(bool backwards)
    {
        const string formula = "\\[\n\\boxed{x^2}\n\\]";
        var view = new ChatMarkdown { Text = "Before.\n\n" + formula + "\n\nAfter." };
        var window = new Window { Content = view, Width = 420, Height = 240 }; window.Show();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken); window.UpdateLayout();
            var blocks = view.GetVisualDescendants().OfType<CTextBlock>().ToArray();
            var start = blocks[0].TranslatePoint(new Point(0, blocks[0].Bounds.Height / 2), window)!.Value;
            var end = blocks[^1].TranslatePoint(new Point(blocks[^1].Bounds.Width - 1, blocks[^1].Bounds.Height / 2), window)!.Value;
            if (backwards) (start, end) = (end, start);
            window.MouseDown(start, MouseButton.Left); window.MouseMove(end); window.MouseUp(end, MouseButton.Left);
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal("Before.\n" + formula + "\nAfter.", await data!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Alpha", "Alpha", "Alpha", "<tr><td><p")]
    [InlineData("Alpha", "12", "Alpha\t12", "</td><td>")]
    [InlineData("Alpha", "7", "Alpha\t12\nBeta\t7", "</tr><tr>")]
    public async Task DraggingTableCellsCopiesOnlyTheirText(string from, string to, string expected, string html)
    {
        var view = new ChatMarkdown { Text = "Intro paragraph.\n\n| Name | Score |\n| --- | --- |\n| Alpha | 12 |\n| Beta | 7 |\n\nAfter." };
        var window = new Window { Content = view, Width = 700, Height = 400 }; window.Show();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken); window.UpdateLayout();
            CTextBlock Cell(string text) => view.GetVisualDescendants().OfType<CTextBlock>().First(b => b.Text == text);
            var start = Cell(from).TranslatePoint(new Point(0, 2), window)!.Value;
            var last = Cell(to);
            var end = last.TranslatePoint(new Point(last.Bounds.Width, last.Bounds.Height - 2), window)!.Value;
            window.MouseDown(start, MouseButton.Left); window.MouseMove(end); window.MouseUp(end, MouseButton.Left);
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(expected, await data!.TryGetTextAsync());
            var htmlFormat = DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html");
            Assert.Contains(html, Encoding.UTF8.GetString((await data.TryGetValueAsync(htmlFormat))!));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(400, "Name | Score\r\n:--- | ---:\r\n**A** | a\\|b   ")]
    [InlineData(850, "> | Name | Score |\n> | :--- | ---: |\n> | `A` | [link](https://example.invalid) |")]
    public async Task EachTableCopiesOnlyItsOriginalMarkdown(int width, string first)
    {
        const string second = "| Left | Right |\n| --- | --- |";
        var view = new ChatMarkdown { Text = "Before the tables.\n\n" + first + "\n\nBetween the tables.\n\n" + second + "\n\nAfter the tables." };
        var window = new Window { Content = view, Width = width, Height = 520 }; window.Show();
        try
        {
            window.UpdateLayout();
            var buttons = view.GetVisualDescendants().OfType<IconButton>().Where(b => b.Name == "CopyTable").ToArray();
            async Task Copy(IconButton button, string expected)
            {
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
                using var data = await window.Clipboard!.TryGetDataAsync();
                Assert.Equal(expected, await data!.TryGetTextAsync());
            }
            Assert.Equal(2, buttons.Length);
            await Copy(buttons[0], first);
            await Copy(buttons[1], second);
            Assert.Contains("<table>", view.ExportHtml());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ControlClickActivatesMarkdownLinkWithoutSelectingText()
    {
        // Unsupported targets surface a local popup, proving activation without
        // opening an external browser from the test.
        var view = new ChatMarkdown { Text = "[Report](unsupported://report)" };
        var window = new Window { Content = view, Width = 600, Height = 200 };
        var popups = new List<Avalonia.Controls.Primitives.Popup>();
        using var subscription = Avalonia.Controls.Primitives.Popup.IsOpenProperty.Changed.AddClassHandler<Avalonia.Controls.Primitives.Popup>((popup, _) => { if (popup.IsOpen) popups.Add(popup); });
        window.Show();
        try
        {
            await Task.Delay(150, TestContext.Current.CancellationToken); window.UpdateLayout();
            var block = view.GetVisualDescendants().OfType<CTextBlock>().Single();
            var point = block.TranslatePoint(new Point(8, block.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
            Assert.Single(popups);
            Assert.True(string.IsNullOrEmpty(block.GetSelectedText()));
        }
        finally { foreach (var popup in popups) popup.IsOpen = false; window.Close(); }
    }

    [AvaloniaFact]
    public async Task LinksAndInlineCodeSupportDragSelection()
    {
        AppTheme.Apply(AppTheme.All[0]);
        var view = new ChatMarkdown { Text = "[Report details](https://example.com) and `inline code`" };
        var window = new Window { Content = view, Width = 600, Height = 200 }; window.Show();
        try
        {
            await Task.Delay(150); window.UpdateLayout();
            var block = view.GetVisualDescendants().OfType<CTextBlock>().Single();
            var start = block.TranslatePoint(new Point(2, block.Bounds.Height / 2), window)!.Value;
            var end = block.TranslatePoint(new Point(block.Bounds.Width - 2, block.Bounds.Height / 2), window)!.Value;
            window.MouseMove(start);
            await Task.Delay(50);
            Assert.Equal("https://example.com", ToolTip.GetTip(block));
            window.MouseDown(start, MouseButton.Left); window.MouseMove(end); window.MouseUp(end, MouseButton.Left);
            Assert.Contains("Report details", block.GetSelectedText());
            Assert.Contains("inline code", block.GetSelectedText());
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Contains("inline code", await data!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task PlainCodeBlocksCopyTheWholeCodeOrTheSelection()
    {
        var code = "adb shell " + string.Join(" ", Enumerable.Repeat("long-command-argument", 30));
        var view = new ChatMarkdown { Text = "completed\n\n```\n" + code + "\n```", Muted = true };
        var window = new Window { Content = view, Width = 360, Height = 600 }; window.Show();
        try
        {
            await Task.Delay(150); window.UpdateLayout();
            var block = Assert.Single(view.GetVisualDescendants().OfType<CTextBlock>(), b => b.Text.Contains(code));
            var copy = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => b.Name == "CopyCode");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(50);
            using var data = await window.Clipboard!.TryGetDataAsync(); Assert.Equal(code, (await data!.TryGetTextAsync())!.Trim());
            block.Select(0, 9);
            await view.Copy(true);
            using var selection = await window.Clipboard.TryGetDataAsync();
            Assert.Equal("adb shell", await selection!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HighlightingCanBeDisabledAndRestoredOnVisibleCode()
    {
        var view = new ChatMarkdown { Text = "```csharp\nvar value = 123;\n```" };
        var window = new Window { Content = view }; window.Show();
        try
        {
            await Task.Delay(150); window.UpdateLayout();
            var code = view.GetVisualDescendants().OfType<CTextBlock>().Single(b => b.Tag is ChatMarkdownEngine.CodeElement);
            bool Coloured() => code.Content.Select(run => run.Foreground).Distinct().Count() > 1;
            Assert.True(Coloured());
            AppTheme.SetSyntaxHighlighting(false);
            Assert.False(Coloured());
            Assert.Equal("var value = 123;", code.Text);
            AppTheme.SetSyntaxHighlighting(true);
            Assert.True(Coloured());
        }
        finally { AppTheme.SetSyntaxHighlighting(true); window.Close(); }
    }
    [AvaloniaFact]
    public async Task StyledSelectionCopiesTextWithHtmlAndCodeCopyTakesTheCode()
    {
        var view = new ChatMarkdown { Text = "**bold** and *italic*\n\n```sh\ncargo run --release\n```" };
        var window = new Window { Content = view, Width = 500, Height = 300 }; window.Show(); await Task.Delay(150);
        try
        {
            var block = view.GetVisualDescendants().OfType<CTextBlock>().Single(b => b.Text.Contains("bold"));
            block.Select(0, 4);
            await view.Copy(true);
            using (var data = await window.Clipboard!.TryGetDataAsync())
            {
                Assert.Equal("bold", (await data!.TryGetTextAsync())!.Trim());
                var format = DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html");
                Assert.Contains("<strong>", Encoding.UTF8.GetString((await data!.TryGetValueAsync(format))!));
            }
            var copy = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyCode");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(50);
            using var copied = await window.Clipboard!.TryGetDataAsync(); Assert.Contains("cargo run --release", await copied!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }
    // A mouse drag from prose into a code block selects the code as text too, and copies it as code.
    [Trait("Category", "Integration")]
    [AvaloniaTheory]
    [InlineData(false, "cargo run")]
    [InlineData(true, "cargo run --release")]
    public async Task DraggingFromTextIntoCodeSelectsAndCopiesBoth(bool toEnd, string code)
    {
        var view = new ChatMarkdown { Text = "intro words\n\n```sh\ncargo run --release\n```" };
        var window = new Window { Content = view, Width = 500, Height = 300 }; window.Show(); await Task.Delay(150); window.UpdateLayout();
        try
        {
            var blocks = view.GetVisualDescendants().OfType<CTextBlock>().ToArray();
            var codeBlock = blocks.Single(b => b.Tag is ChatMarkdownEngine.CodeElement);
            var from = blocks[0].TranslatePoint(new Point(1, 4), window)!.Value;
            var to = codeBlock.TranslatePoint(toEnd ? new Point(codeBlock.Bounds.Width - 1, codeBlock.Bounds.Height / 2) : new Point(0, codeBlock.Bounds.Height / 2), window)!.Value;
            if (!toEnd)
            {
                // Stop just after "cargo run": find that caret's x by scanning along the line.
                var x = 0.0; while (x < codeBlock.Bounds.Width && codeBlock.CalcuatePointerFrom(x, codeBlock.Bounds.Height / 2).Index < 9) x += 0.5;
                to = codeBlock.TranslatePoint(new Point(x, codeBlock.Bounds.Height / 2), window)!.Value;
            }
            window.MouseDown(from, MouseButton.Left); window.MouseMove(to); window.MouseUp(to, MouseButton.Left);
            await view.Copy(true);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal("intro words\n" + code, (await data!.TryGetTextAsync())!.Trim());
            var format = DataFormat.CreateBytesPlatformFormat(OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html");
            Assert.Contains("<pre><code>" + code + "</code></pre>", Encoding.UTF8.GetString((await data.TryGetValueAsync(format))!));
        }
        finally { window.Close(); }
    }
    [AvaloniaTheory]
    [InlineData("tool")]
    [InlineData("thought")]
    [InlineData("plan")]
    public void ToolAndThinkingStartCollapsedAndCanCollapseAfterExpansion(string role)
    {
        var view = new MessageView { Message = new Message { Role = role, Text = "command " + new string('x', 3000) } };
        var window = new Window { Content = view }; window.Show();
        try
        {
            Assert.False(view.IsExpandedOutput);
            view.GetVisualDescendants().OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(view.IsExpandedOutput);
            view.Collapse(); Assert.False(view.IsExpandedOutput);
        }
        finally { window.Close(); }
    }
    [AvaloniaFact]
    public async Task CommandOutputOpensSeparatelyAndCopiesAllText()
    {
        var output = string.Join('\n', Enumerable.Range(0, 100).Select(i => $"result line {i:D3}"));
        var message = new Message { Role = "tool", Text = "Run command\n\n*completed*\n\n```\necho results\n```\n\n" + output };
        var view = new MessageView { Message = message };
        var window = new Window { Content = view, Width = 500, Height = 700 }; window.Show();
        try
        {
            var command = view.GetVisualDescendants().OfType<Button>().First();
            command.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
            var toggle = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToggleCommandOutput");
            var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "CommandOutputScroll");
            var text = Assert.IsType<SelectableTextBlock>(scroll.Content);
            Assert.True(toggle.IsVisible); Assert.False(scroll.IsEffectivelyVisible);
            Assert.Equal("", text.Text);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
            Assert.True(scroll.IsEffectivelyVisible);
            Assert.Equal(output, text.Text);
            var copy = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyCommandOutput");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            using var data = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(output, await data!.TryGetTextAsync());
            message.ToolOutputExpanded = false; view.Collapse(); view.Expand(); window.UpdateLayout();
            Assert.False(scroll.IsEffectivelyVisible);
            view.Message = new Message { Role = "tool", Text = "Run command\n\n*completed*\n\n```\necho quiet\n```" };
            command.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
            Assert.False(toggle.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public async Task LargeCommandAndOutputLoadInChunksOnlyWhenOpened()
    {
        var command = new string('c', 40000);
        var output = new string('o', 40000);
        var message = new Message { Role = "tool", Text = "Read file\n\n*completed*\n\n```\n" + command + "\n```\n\n" + output };
        var view = new MessageView { Message = message };
        var window = new Window { Content = view, Width = 500, Height = 700 }; window.Show();
        try
        {
            Assert.Empty(view.GetVisualDescendants().OfType<ChatMarkdown>());
            view.Expand(); window.UpdateLayout();
            var commandText = (SelectableTextBlock)typeof(MessageView).GetField("commandText", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
            var outputText = (SelectableTextBlock)typeof(MessageView).GetField("outputText", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
            Assert.Equal("", commandText.Text);
            Assert.Equal("", outputText.Text);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToggleCommandContents").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(16 * 1024, commandText.Text!.Length);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MoreCommandContents").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(32 * 1024, commandText.Text!.Length);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToggleCommandOutput").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(16 * 1024, outputText.Text!.Length);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyCommandOutput").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            using var copied = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(output, await copied!.TryGetTextAsync());
            view.Collapse();
            Assert.Equal("", commandText.Text);
            Assert.Equal("", outputText.Text);
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("thought")]
    [InlineData("tool")]
    public void LongActionOpensWithATruncatedPlainTextPreview(string role)
    {
        var text = string.Join('\n', Enumerable.Range(1, 600).Select(i => $"line {i}"));
        var view = new MessageView { Message = new Message { Role = role, Text = text } };
        var window = new Window { Content = view, Width = 500, Height = 680 }; window.Show();
        try
        {
            view.Expand(); window.UpdateLayout();
            var preview = Assert.Single(view.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Name == "LargeMessageText");
            Assert.StartsWith("line 1\n", preview.Text);
            Assert.DoesNotContain("line 600", preview.Text);
            Assert.Empty(view.GetVisualDescendants().OfType<ChatMarkdown>());
            var before = preview.Text!.Length;
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MoreLargeMessage").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(preview.Text!.Length > before);
            view.Collapse(); Assert.Equal("", preview.Text);
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData("assistant", true)]
    [InlineData("tool", false)]
    public void MathDelimitersAreTypesetInRepliesButNotToolMessages(string role, bool expected)
    {
        var view = new MessageView { Message = new Message { Role = role, Text = "Result:\n\n$$\nx^2\n$$" } };
        var window = new Window { Content = view, Width = 500, Height = 500 }; window.Show();
        try
        {
            view.Expand(); window.UpdateLayout();
            Assert.Equal(expected, view.GetVisualDescendants().OfType<ScrollViewer>().Any(s => s.Name == "DisplayMath"));
            if (!expected) Assert.Contains("x^2", Assert.Single(view.GetVisualDescendants().OfType<ChatMarkdown>()).Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task LargeRegularMessageLoadsInChunksAndReleasesTextOnCollapse()
    {
        var content = new string('m', 100000);
        var message = new Message { Role = "user", Text = content };
        var view = new MessageView { Message = message };
        var window = new Window { Content = view, Width = 500, Height = 700 }; window.Show();
        try
        {
            var longText = view.GetVisualDescendants().OfType<SelectableTextBlock>().Single(b => b.Name == "LargeMessageText");
            Assert.Empty(view.GetVisualDescendants().OfType<ChatMarkdown>());
            Assert.Equal("", longText.Text);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToggleLargeMessage").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(16 * 1024, longText.Text!.Length);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MoreLargeMessage").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(32 * 1024, longText.Text!.Length);
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyLargeMessage").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            using var copied = await window.Clipboard!.TryGetDataAsync();
            Assert.Equal(content, await copied!.TryGetTextAsync());
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToggleLargeMessage").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("", longText.Text);
        }
        finally { window.Close(); }
    }
}
