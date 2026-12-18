using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ColorDocument.Avalonia;
using ColorDocument.Avalonia.DocumentElements;
using ColorTextBlock.Avalonia;

namespace CodexManager.Tests;

public class ChatMarkdownEngineTests
{
    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void LongNonTableLinesDoNotRunTheBacktrackingTableDetector(bool pipe)
    {
        // Synthetic equivalent of the restored long messages that hung the UI.
        // A missing delimiter row forced the old unanchored regex to rescan the
        // entire remaining line at every character.
        var text = new string('x', 250_000) + (pipe ? " | not a table" : "");
        var timer = Stopwatch.StartNew();
        var document = new ChatMarkdownEngine().TransformElement(text);
        var paragraph = Assert.IsType<CTextBlockElement>(Assert.Single(document.Children));
        Assert.Equal(text, Assert.IsType<CTextBlock>(paragraph.Control).Text);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3), $"Parsing took {timer.Elapsed}");
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void TablesComeFromTheAstAndKeepAlignmentEscapesAndInlineFormatting()
    {
        var document = new ChatMarkdownEngine().TransformElement("| Left | Right |\n| :--- | ---: |\n| **bold** | a\\|b |\n");
        var table = Assert.IsAssignableFrom<TableBlockElement>(Assert.Single(document.Children));
        var cells = Descendants(table).OfType<TableCellElement>().ToArray();
        Assert.Equal(4, cells.Length);
        Assert.Equal(Avalonia.Media.TextAlignment.Left, cells[2].Horizontal);
        Assert.Equal(Avalonia.Media.TextAlignment.Right, cells[3].Horizontal);
        var body = Assert.IsType<CTextBlock>(Assert.Single(cells[2].Children).Control);
        Assert.Single(body.Content.OfType<CBold>());
        Assert.Equal("a|b", Assert.IsType<CTextBlock>(Assert.Single(cells[3].Children).Control).Text.Trim());
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void CommonMarkBlocksAndReferencesKeepTheirDocumentStructure()
    {
        var document = new ChatMarkdownEngine().TransformElement("# Title\n\n> Quote\n\n- one\n  - nested\n- [x] done\n\n[report][r]\n\n[r]: https://example.com\n\n---\n");
        Assert.Contains(document.Children, child => child is HeaderElement);
        Assert.Contains(document.Children, child => child is BlockquoteElement);
        Assert.Equal(2, Descendants(document).OfType<ListBlockElement>().Count());
        var blocks = Descendants(document).OfType<CTextBlockElement>().Select(element => (CTextBlock)element.Control).ToArray();
        Assert.Contains(blocks, block => block.Text.Contains("☑ done"));
        var link = Assert.Single(blocks.SelectMany(block => block.Content).OfType<CHyperlink>());
        Assert.Equal("https://example.com", link.CommandParameter);
        Assert.DoesNotContain(blocks, block => block.Text.Contains("[r]:"));
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void InlineCodeEmphasisEntitiesAndAutolinksAreNotLost()
    {
        var document = new ChatMarkdownEngine().TransformElement("**bold** *italic* ~~gone~~ `x < y` &amp; <https://example.com>");
        var block = Assert.IsType<CTextBlock>(Assert.Single(document.Children).Control);
        Assert.Contains(block.Content, inline => inline is CBold);
        Assert.Contains(block.Content, inline => inline is CItalic);
        Assert.Contains(block.Content, inline => inline is CStrikethrough);
        Assert.Contains(block.Content, inline => inline is CCode);
        Assert.Contains(block.Content, inline => inline is CHyperlink);
        Assert.Contains("x < y &", block.Text);
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void UnclosedStreamingFencesKeepTheirExactCodeWithoutParsingIt()
    {
        var source = "```csharp\nvar text = \"| ---- ** not markdown\";";
        var document = new ChatMarkdownEngine().TransformElement(source);
        var element = Assert.Single(document.Children);
        var code = Assert.IsType<ChatMarkdownEngine.CodeElement>(element);
        Assert.Equal("var text = \"| ---- ** not markdown\";", code.Block.Text);
        Assert.NotNull(code.Syntax);
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void RawHtmlIsVisibleTextRatherThanActiveControls()
    {
        const string source = "<script>alert('test')</script>";
        var document = new ChatMarkdownEngine().TransformElement(source);
        Assert.Equal(source, Assert.IsType<CTextBlock>(Assert.Single(document.Children).Control).Text);
    }

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(@"Mass: \(E = mc^2\).", "E = mc^2", false)]
    [InlineData("Mass: $ E = mc^2 $.", "E = mc^2", false)]
    [InlineData(@"\[\frac{1}{2}\]", @"\frac{1}{2}", true)]
    [InlineData(@"$$ \frac{1}{2} $$", @"\frac{1}{2}", true)]
    [InlineData("\\[\n\\frac{1}{2}\n\\]", @"\frac{1}{2}", true)]
    [InlineData("$$\n\\frac{1}{2}\n$$", @"\frac{1}{2}", true)]
    [InlineData(@"Bounds \(x\) to \(\tfrac34\).", @"\tfrac34", false, 2)]
    [InlineData(@"Height \(y=\tfrac12\).", @"y=\tfrac12", false)]
    [InlineData(@"Value $\dfrac{1+x}{2}$.", @"\dfrac{1+x}{2}", false)]
    [InlineData("\\[\n\\int_0^{1/2}\\int_x^{3/4} 8xy\\,dy\\,dx\n=\\int_0^{1/2}4x\\left(\\frac9{16}-x^2\\right)\\,dx\n=\\boxed{\\frac7{32}}.\n\\]", "\\int_0^{1/2}\\int_x^{3/4} 8xy\\,dy\\,dx\n=\\int_0^{1/2}4x\\left(\\frac9{16}-x^2\\right)\\,dx\n=\\boxed{\\frac7{32}}.", true)]
    public void TypesetsInlineAndDisplayMath(string markdown, string latex, bool display, int formulaCount = 1)
    {
        var root = new ChatMarkdownEngine().TransformElement(markdown + "\n\nAfter the formula.");
        var block = Assert.IsType<CTextBlock>(root.Children.First().Control);
        var formulas = block.Content.OfType<CInlineUIContainer>().ToArray();
        Assert.Equal(formulaCount, formulas.Length);
        var view = Assert.IsAssignableFrom<Control>(formulas[^1].Content);
        Assert.Equal(latex, Avalonia.Automation.AutomationProperties.GetName(view).Trim());
        Assert.Contains(latex, block.Text);
        Assert.Equal(display, block.TextAlignment == Avalonia.Media.TextAlignment.Center);
        var renderSize = new Avalonia.Size(160, 100);
        block.Measure(renderSize);
        block.Arrange(new Avalonia.Rect(renderSize));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(160, 100));
        bitmap.Render(block);
        Assert.Equal("After the formula.", Assert.IsType<CTextBlock>(root.Children.Last().Control).Text);
    }

    public static TheoryData<string, string> MathEnvironmentsAndMultilineDelimiters => new()
    {
        { "$$x^2\n+y^2=z^2$$", "x^2\n+y^2=z^2" },
        { "\\begin{align*}\na &= b \\\\\nb &= c\n\\end{align*}", "\\begin{align*}\na &= b \\\\\nb &= c\n\\end{align*}" },
        { @"\begin{equation*}\dbinom{n}{k}=\frac{n!}{k!(n-k)!}\end{equation*}", @"\begin{equation*}\dbinom{n}{k}=\frac{n!}{k!(n-k)!}\end{equation*}" },
        { @"\[\begin{gathered}x=1 \\ y=2\end{gathered}\]", @"\begin{gathered}x=1 \\ y=2\end{gathered}" },
        { @"\[\begin{cases}0 & \text{if } x<0 \\ x & \text{otherwise}\end{cases}\]", @"\begin{cases}0 & \text{if } x<0 \\ x & \text{otherwise}\end{cases}" },
        { @"\begin{pmatrix}1 & 2 \\ 3 & 4\end{pmatrix}", @"\begin{pmatrix}1 & 2 \\ 3 & 4\end{pmatrix}" },
        { "\\begin{pmatrix}\n\\begin{pmatrix}1\\end{pmatrix}\n\\end{pmatrix}", "\\begin{pmatrix}\n\\begin{pmatrix}1\\end{pmatrix}\n\\end{pmatrix}" }
    };

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [MemberData(nameof(MathEnvironmentsAndMultilineDelimiters))]
    public void TypesetsMathEnvironmentsAndMultilineDelimiters(string markdown, string latex) =>
        TypesetsInlineAndDisplayMath(markdown, latex, display: true);

    [Trait("Category", "CI")]
    [AvaloniaTheory]
    [InlineData(@"`\(x\)` and `$y$`", @"\(x\) and $y$")]
    [InlineData(@"`\begin{align*}a &= b\end{align*}`", @"\begin{align*}a &= b\end{align*}")]
    [InlineData(@"\begin{align*}a &= b", @"\begin{align*}a &= b")]
    [InlineData(@"\\(x\\) and \$y\$", @"\(x\) and $y$")]
    [InlineData("Prices are $5 or $10.", "Prices are $5 or $10.")]
    [InlineData(@"Unrecognized: $\notarealmacro{x}$", @"Unrecognized: $\notarealmacro{x}$")]
    [InlineData(@"Incomplete: \(\tfrac{1}\)", @"Incomplete: \(\tfrac{1}\)")]
    public void PreservesNonMathText(string markdown, string expected)
    {
        var root = new ChatMarkdownEngine().TransformElement(markdown);
        var block = Assert.IsType<CTextBlock>(Assert.Single(root.Children).Control);
        Assert.Empty(block.Content.OfType<CInlineUIContainer>());
        Assert.Equal(expected, block.Text);
    }

    private static IEnumerable<DocumentElement> Descendants(DocumentElement element)
    {
        foreach (var child in element.Children)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
