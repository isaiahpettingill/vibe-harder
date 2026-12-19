using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ColorDocument.Avalonia.DocumentElements;
using ColorTextBlock.Avalonia;

namespace CodexManager.Tests;

public class ChatMediaTests
{
    [Trait("Category", "CI")]
    [Fact]
    public async Task DifferentWorkspaceImagePathsDoNotShareALoadWhenTheyContainSeparators()
    {
        var scope = Guid.NewGuid().ToString();
        var resolve = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = ChatImages.Load("album|pic.png", scope, (_, _) => resolve.Task);
        var second = ChatImages.Load("pic.png", scope + "|album", (_, _) => resolve.Task);
        resolve.SetException(new IOException("Missing file"));
        await Assert.ThrowsAsync<IOException>(() => first);
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.NotSame(first, second);
    }

    [AvaloniaTheory]
    [InlineData("mermaid", "graph TD\n  A[First] --> B[Second]")]
    [InlineData("pikchr", "box \"First\"\narrow\nbox \"Second\"")]
    public async Task DiagramCopiesItsSourceAndAnSvg(string language, string source)
    {
        var view = new ChatMarkdown { Text = $"```{language}\n{source}\n```" };
        var window = new Window { Content = view, Width = 360, Height = 460 }; window.Show();
        try
        {
            window.UpdateLayout();
            var copySource = view.GetVisualDescendants().OfType<IconButton>().Single(b => b.Name == "CopyDiagramSource");
            copySource.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using (var data = await window.Clipboard!.TryGetDataAsync()) Assert.Equal(source, await data!.TryGetTextAsync());
            var copySvg = view.GetVisualDescendants().OfType<IconButton>().Single(b => b.Name == "CopyDiagramSvg");
            copySvg.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!copySvg.IsEnabled) await Task.Delay(20, timeout.Token);
            using var copied = await window.Clipboard!.TryGetDataAsync();
            var svg = System.Xml.Linq.XElement.Parse((await copied!.TryGetTextAsync())!);
            Assert.Equal("svg", svg.Name.LocalName);
            Assert.Contains("First", svg.Value); Assert.Contains("Second", svg.Value);
            if (language == "pikchr")
            {
                while (!view.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null))
                    await Task.Delay(20, timeout.Token);
            }
            view.SelectionDocument!.Select(default, new Point(double.PositiveInfinity, double.PositiveInfinity));
            await view.Copy(true);
            using var selection = await window.Clipboard.TryGetDataAsync();
            Assert.Equal($"```{language}\n{source}\n```", await selection!.TryGetTextAsync());
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void MermaidFencesAndImageLinksBecomeTheirOwnBlocks()
    {
        var engine = new ChatMarkdownEngine();
        var diagram = Assert.Single(engine.TransformElement("```mermaid\ngraph TD\n  A --> B\n```").Children).Control;
        Assert.Contains("MermaidBlock", diagram.Classes); Assert.Equal("graph TD\n  A --> B", diagram.Tag);
        // While the fence is still streaming the diagram is incomplete, so show its source.
        var streaming = Assert.Single(engine.TransformElement("```mermaid\ngraph TD\n  A -->").Children).Control;
        Assert.Contains("CodeBlock", streaming.Classes); Assert.DoesNotContain("MermaidBlock", streaming.Classes);

        var only = Assert.Single(engine.TransformElement("![The chart](https://example.com/chart.png)").Children).Control;
        Assert.Equal(new ChatImage("https://example.com/chart.png", "The chart"), only.Tag);
        var linked = engine.TransformElement("See [the chart](https://example.com/a/chart.PNG?x=1) and https://example.com/b.webp or [docs](https://example.com/docs).").Children.ToArray();
        var text = Assert.IsType<CTextBlock>(linked[0].Control);
        Assert.Equal(3, text.Content.OfType<CHyperlink>().Count());
        Assert.Equal(["https://example.com/a/chart.PNG?x=1", "https://example.com/b.webp"], linked.Skip(1).Select(e => ((ChatImage)e.Control.Tag!).Url));
        var inline = engine.TransformElement("Before ![logo](logo.png) after").Children.ToArray();
        Assert.Contains("logo", Assert.IsType<CTextBlock>(inline[0].Control).Text);
        Assert.Equal("logo.png", ((ChatImage)inline[1].Control.Tag!).Url);
        Assert.False(ChatImages.IsImageLink("https://example.com/chart.png.html"));
        Assert.True(ChatImages.IsImageLink("data:image/png;base64,AAAA"));
    }

}
