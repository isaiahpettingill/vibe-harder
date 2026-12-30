using System.Text;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using Avalonia.Collections;
using ColorDocument.Avalonia;
using ColorDocument.Avalonia.DocumentElements;
using ColorTextBlock.Avalonia;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Markdown.Avalonia;
using Markdown.Avalonia.Controls;
using Markdown.Avalonia.Parsers;
using Markdown.Avalonia.SyntaxHigh;
using Markdown.Avalonia.Utils;
using TextMarkerStyle = ColorDocument.Avalonia.DocumentElements.TextMarkerStyle;

namespace CodexManager;

// Keep the existing selectable Avalonia document model, but never send chat text
// through Markdown.Avalonia's regex parser. Its table detector can monopolize the
// UI thread for minutes on long non-table lines (including restored messages).
public sealed class ChatMarkdownEngine : IMarkdownEngine2
{
    private static readonly MarkdownPipeline MathPipeline = CreatePipeline(renderMath: true);
    private static readonly MarkdownPipeline PlainPipeline = CreatePipeline(renderMath: false);
    private MarkdownPipeline Pipeline => MathEnabled ? MathPipeline : PlainPipeline;
    private static MarkdownPipeline CreatePipeline(bool renderMath)
    {
        var builder = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
            .UseTaskLists().UseAutoLinks().DisableHtml();
        if (renderMath)
        {
            builder.InlineParsers.Insert(0, new ChatMath.DelimitedInlineParser());
            builder.InlineParsers.Insert(0, new ChatMath.DollarInlineParser());
            builder.BlockParsers.Insert(0, new ChatMath.DollarBlockParser());
            builder.BlockParsers.Insert(0, new ChatMath.BackslashBlockParser());
            builder.BlockParsers.Insert(0, new MathEnvironments.Parser());
        }
        return builder.Build();
    }
    private static readonly SyntaxHighlightProvider Highlighting = new([]);
    public string AssetPathRoot { get; set; } = "";
    public ICommand? HyperlinkCommand { get; set; }
    public IContainerBlockHandler? ContainerBlockHandler { get; set; }
    public MdAvPlugins Plugins { get; set; } = new();
    public bool UseResource { get; set; }
    internal bool LinkAgentRules { get; set; } = true;
    internal bool MathEnabled { get; set; } = true;
    public CascadeDictionary CascadeResources { get; } = new();
    public IResourceDictionary Resources { get; set; } = new ResourceDictionary();

    public Control Transform(string text) => TransformElement(text).Control;
    public DocumentElement TransformElement(string text) => new DocumentRootElement(Parse(text));
    public IEnumerable<DocumentElement> ParseGamutElement(string? text, ParseStatus status) => Parse(text ?? "");
    public IEnumerable<CInline> ParseGamutInline(string? text)
    {
        var document = Markdig.Markdown.Parse(text ?? "", Pipeline);
        return document.OfType<LeafBlock>().SelectMany(block => Inlines(block.Inline)).ToArray();
    }
    private DocumentElement[] Parse(string text)
    {
        var document = Markdig.Markdown.Parse(text, Pipeline);
        return Blocks(document, text).ToArray();
    }
    private IEnumerable<DocumentElement> Blocks(ContainerBlock blocks, string markdown)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var headingInlines = Inlines(heading.Inline);
                    yield return HasMath(headingInlines) ? new MathHeader(headingInlines, heading.Level) : new HeaderElement(headingInlines, heading.Level);
                    break;
                case ParagraphBlock { Inline.FirstChild: ChatMath.SourceInline math } when math.NextSibling is null && ChatMath.IsDisplay(math):
                    yield return TextElement([RenderMath(math)], TextAlignment.Center);
                    break;
                case ParagraphBlock paragraph:
                    // Linked images render below their paragraph; a paragraph of only images is replaced.
                    var images = new List<(string Url, string Alt)>();
                    var inlines = Inlines(paragraph.Inline, images);
                    if (images.Count == 0 || paragraph.Inline?.Any(i => i is not LineBreakInline && !(i is LinkInline { IsImage: true }) && !(i is LiteralInline l && l.Content.IsEmptyOrWhitespace())) == true)
                        yield return TextElement(inlines);
                    foreach (var (url, alt) in images) yield return new ImageElement(url, alt);
                    break;
                case MathEnvironments.DisplayBlock environment:
                    var environmentSource = environment.Lines.ToString();
                    yield return environment.Complete
                        ? TextElement([ChatMath.Render(environmentSource, environmentSource, display: true)], TextAlignment.Center)
                        : new CTextBlockElement([new CRun { Text = environmentSource }], "Paragraph");
                    break;
                case ChatMath.SourceBlock math:
                    var latex = math.Lines.ToString();
                    var source = math.Opening + "\n" + latex;
                    if (math.Closing is { } closing)
                        yield return TextElement([ChatMath.Render(latex, source + "\n" + closing, display: true)], TextAlignment.Center);
                    else yield return new CTextBlockElement([new CRun { Text = source }], "Paragraph");
                    break;
                case CodeBlock code:
                    var language = (code as FencedCodeBlock)?.Info ?? "";
                    var text = code.Lines.ToString();
                    // An unclosed fence is still streaming; show its source until the diagram is complete.
                    if (code is FencedCodeBlock { ClosingFencedCharCount: > 0 } && language.ToLowerInvariant() is "mermaid" or "pikchr")
                        yield return new DiagramElement(language.ToLowerInvariant(), text);
                    else yield return new CodeElement(language, string.IsNullOrWhiteSpace(language) ? null : Highlighting.Solve(language), text);
                    break;
                case QuoteBlock quote:
                    yield return new BlockquoteElement(Blocks(quote, markdown).ToArray());
                    break;
                case ListBlock list:
                    yield return new ListBlockElement(list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        list.OfType<ListItemBlock>().Select(item => new ListItemElement(Blocks(item, markdown).ToArray())).ToArray());
                    break;
                case Table table:
                    yield return RenderTable(table, markdown);
                    break;
                case ThematicBreakBlock:
                    yield return new UnBlockElement(new Rule(RuleType.Single));
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                case ContainerBlock container:
                    foreach (var child in Blocks(container, markdown)) yield return child;
                    break;
                case LeafBlock leaf:
                    yield return TextElement(leaf.Inline is { } inline ? Inlines(inline) : [new CRun { Text = leaf.Lines.ToString() }]);
                    break;
            }
        }
    }
    private TableBlockElement RenderTable(Table table, string markdown)
    {
        var headers = new List<TableCellElement[]>();
        var rows = new List<TableCellElement[]>();
        foreach (var row in table.OfType<TableRow>())
        {
            var cells = row.OfType<TableCell>().Select((cell, index) => new TableCellElement(Blocks(cell, markdown).ToArray())
            {
                ColSpan = Math.Max(1, cell.ColumnSpan),
                RowSpan = Math.Max(1, cell.RowSpan),
                // Pipe-table cells use -1 for ColumnIndex; their row order is authoritative.
                Horizontal = index < table.ColumnDefinitions.Count ? table.ColumnDefinitions[index].Alignment switch
                {
                    TableColumnAlign.Left => TextAlignment.Left,
                    TableColumnAlign.Center => TextAlignment.Center,
                    TableColumnAlign.Right => TextAlignment.Right,
                    _ => null
                } : null
            }).ToArray();
            (row.IsHeader ? headers : rows).Add(cells);
        }
        // A block span can start or end inside a cell. Take complete source
        // lines so the pipes, alignment markers and escapes copy as written.
        var start = Math.Clamp(table.Span.Start, 0, markdown.Length);
        var end = Math.Clamp(Math.Max(table.Span.End, table.LastChild?.Span.End ?? 0) + 1, start, markdown.Length);
        while (start > 0 && markdown[start - 1] is not ('\r' or '\n')) start--;
        while (end < markdown.Length && markdown[end] is not ('\r' or '\n')) end++;
        return new CopyableTable(headers.ToArray(), rows.ToArray(), markdown[start..end]);
    }

    internal sealed class CopyableTable(TableCellElement[][] headers, TableCellElement[][] rows, string source)
        : TableBlockElement(headers, rows, [], true)
    {
        internal TableCellElement[][] Rows { get; } = [.. headers, .. rows];
        private Control? control;
        public override Control Control => control ??= Build();

        private Control Build()
        {
            var copy = new IconButton { Name = "CopyTable", Label = "Copy table as Markdown", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
            copy.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(copy)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(source);
            };
            var table = base.Control;
            var panel = new Grid { RowDefinitions = new("Auto,Auto"), Children = { copy, table } };
            Grid.SetRow(table, 1);
            return panel;
        }

        // The base table writes a tab or newline for every cell, selected or not, so
        // copying one cell brought the whole grid's separators. Copy only selected cells.
        public override void ConstructSelectedText(StringBuilder builder)
        {
            var lines = Rows.Select(row => string.Join('\t', row.Select(SelectedText).Where(text => text.Length > 0)))
                .Where(line => line.Length > 0);
            builder.Append(string.Join('\n', lines));
        }
        private static string SelectedText(TableCellElement cell)
        {
            var text = new StringBuilder();
            cell.ConstructSelectedText(text);
            return text.ToString().Trim();
        }
    }
    private CInline[] Inlines(ContainerInline? container, List<(string Url, string Alt)>? images = null, bool insideLink = false)
    {
        if (container is null) return [];
        var result = new List<CInline>();
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    var text = literal.Content.ToString();
                    if (insideLink || !LinkAgentRules) result.Add(new CRun { Text = text });
                    else AddRuleCitations(result, text);
                    break;
                case ChatMath.SourceInline math:
                    result.Add(RenderMath(math));
                    break;
                case CodeInline code:
                    var formatted = new CCode([new CRun { Text = code.Content }]);
                    var rule = insideLink || !LinkAgentRules ? null : AgentRuleLinks.Parse(AgentRuleLinks.Prefix + code.Content);
                    result.Add(rule is null ? formatted : Link([formatted], AgentRuleLinks.Prefix + rule));
                    break;
                case LineBreakInline line:
                    result.Add(line.IsHard ? new CLineBreak() : new CRun { Text = " " });
                    break;
                case EmphasisInline emphasis:
                    var children = Inlines(emphasis, images, insideLink);
                    result.Add(emphasis.DelimiterChar == '~' ? new CStrikethrough(children)
                        : emphasis.DelimiterCount == 2 ? new CBold(children) : new CItalic(children));
                    break;
                case LinkInline link:
                    var url = FileLinks.NormalizeSandboxLink(link.GetDynamicUrl?.Invoke() ?? link.Url ?? "");
                    if (link.IsImage)
                    {
                        var alt = string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
                        images?.Add((url, alt));
                        result.Add(Link([new CRun { Text = alt.Length > 0 ? alt : url }], url));
                    }
                    else
                    {
                        if (ChatImages.IsImageLink(url)) images?.Add((url, ""));
                        var label = Inlines(link, insideLink: true);
                        if (!LinkAgentRules && AgentRuleLinks.Parse(url) is not null) result.AddRange(label);
                        else result.Add(Link(label, url));
                    }
                    break;
                case AutolinkInline link:
                    var address = FileLinks.NormalizeSandboxLink(link.Url);
                    if (!link.IsEmail && ChatImages.IsImageLink(address)) images?.Add((address, ""));
                    var target = link.IsEmail ? "mailto:" + address : address;
                    var display = new CRun { Text = address };
                    result.Add(!LinkAgentRules && AgentRuleLinks.Parse(target) is not null ? display : Link([display], target));
                    break;
                case HtmlEntityInline entity:
                    result.Add(new CRun { Text = entity.Transcoded.ToString() });
                    break;
                case TaskList task:
                    result.Add(new CRun { Text = task.Checked ? "☑" : "☐" });
                    break;
                case ContainerInline nested:
                    result.AddRange(Inlines(nested, images, insideLink));
                    break;
            }
        }
        return result.ToArray();
    }
    private static CInline RenderMath(ChatMath.SourceInline math) =>
        ChatMath.Render(math.Content.ToString(), math.Source, ChatMath.IsDisplay(math));

    private static bool HasMath(IEnumerable<CInline> inlines) =>
        inlines.Any(inline => inline is ChatMath.FormulaInline || inline is CSpan span && HasMath(span.Content));

    private static CTextBlockElement TextElement(CInline[] inlines, TextAlignment alignment = TextAlignment.Left) =>
        HasMath(inlines) ? new MathTextElement(inlines, alignment) : new CTextBlockElement(inlines, "Paragraph", alignment);

    private sealed class MathTextElement(CInline[] inlines, TextAlignment alignment) : CTextBlockElement(inlines, "Paragraph", alignment)
    {
        public override void ConstructSelectedText(StringBuilder builder) => builder.Append(ChatMarkdown.SelectedBlockSource((CTextBlock)Control));
    }

    private sealed class MathHeader(CInline[] inlines, int level) : HeaderElement(inlines, level)
    {
        public override void ConstructSelectedText(StringBuilder builder) => builder.Append(ChatMarkdown.SelectedBlockSource((CTextBlock)Control));
    }

    private void AddRuleCitations(List<CInline> inlines, string text)
    {
        var start = 0;
        if (text.Contains("AW-", StringComparison.OrdinalIgnoreCase))
        {
            foreach (System.Text.RegularExpressions.Match match in AgentRuleLinks.Citations().Matches(text))
            {
                if (AgentRuleLinks.Parse(AgentRuleLinks.Prefix + match.Value) is not { } id) continue;
                if (match.Index > start) inlines.Add(new CRun { Text = text[start..match.Index] });
                inlines.Add(Link([new CRun { Text = match.Value }], AgentRuleLinks.Prefix + id));
                start = match.Index + match.Length;
            }
        }
        if (start < text.Length) inlines.Add(new CRun { Text = text[start..] });
    }
    private CHyperlink Link(CInline[] children, string url) => new(children)
    {
        CommandParameter = url,
        Command = target => { if (HyperlinkCommand?.CanExecute(target) == true) HyperlinkCommand.Execute(target); }
    };

    // ChatMarkdown fills these placeholders, so loading and theming stay with its resources.
    private sealed class ImageElement(string url, string alt) : DocumentElement
    {
        private readonly Lazy<Control> control = new(() => new Border { Classes = { "ChatImage" }, Tag = new ChatImage(url, alt), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Margin = new Thickness(0, 4) });
        public override Control Control => control.Value;
        public override IEnumerable<DocumentElement> Children => [];
        public override void Select(Point from, Point to) => Helper?.Register(Control);
        public override void UnSelect() => Helper?.Unregister(Control);
        public override void ConstructSelectedText(StringBuilder builder) => builder.Append("![").Append(alt).Append("](").Append(url).Append(')');
    }
    private sealed class DiagramElement(string language, string text) : DocumentElement
    {
        private readonly Lazy<Control> control = new(() => new Border { Classes = { "CodeBlock", language == "pikchr" ? "PikchrBlock" : "MermaidBlock" }, Tag = text });
        public override Control Control => control.Value;
        public override IEnumerable<DocumentElement> Children => [];
        public override void Select(Point from, Point to) => Helper?.Register(Control);
        public override void UnSelect() => Helper?.Unregister(Control);
        public override void ConstructSelectedText(StringBuilder builder) => builder.Append("```").Append(language).Append('\n').Append(text).Append("\n```");
    }

    // Code is text in the document like any other, so it selects and copies with the message
    // around it. ChatMarkdown adds the header and copy button, and colours the syntax.
    public sealed class CodeElement : DocumentElement
    {
        private readonly Lazy<CTextBlock> block;
        private readonly Lazy<Control> control;
        public CodeElement(string language, IHighlightingDefinition? syntax, string text)
        {
            Language = language; Syntax = syntax; Text = text;
            block = new(() => new CTextBlock { Classes = { "CodeText" }, Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap, Content = new AvaloniaList<CInline>(Runs(text, null)), Tag = this });
            control = new(() => new Border { Classes = { "CodeBlock" }, Child = block.Value });
        }
        public string Language { get; }
        public IHighlightingDefinition? Syntax { get; }
        public string Text { get; }
        public CTextBlock Block => block.Value;
        public override Control Control => control.Value;
        public override IEnumerable<DocumentElement> Children => [];
        // Points arrive relative to the whole block, header included.
        public override void Select(Point from, Point to)
        {
            var origin = Block.TranslatePoint(default, Control) ?? default;
            Block.Select(Block.CalcuatePointerFrom(from.X - origin.X, from.Y - origin.Y), Block.CalcuatePointerFrom(to.X - origin.X, to.Y - origin.Y));
        }
        public override void UnSelect() => Block.ClearSelection();
        public override void ConstructSelectedText(StringBuilder builder) => builder.Append(Block.GetSelectedText());

        // One run per stretch of same-coloured characters, and a line break between lines.
        public static IEnumerable<CInline> Runs(string text, IHighlightingDefinition? syntax)
        {
            var document = new TextDocument(text);
            using var highlighter = syntax is null ? null : new DocumentHighlighter(document, syntax);
            var runs = new List<CInline>();
            foreach (var line in document.Lines)
            {
                if (line.LineNumber > 1) runs.Add(new CLineBreak());
                var content = document.GetText(line);
                if (content.Length == 0) continue;
                var colors = new HighlightingColor?[content.Length];
                if (highlighter?.HighlightLine(line.LineNumber) is { } highlighted)
                    // Sections are ordered outermost first, so a nested section paints over its parent.
                    foreach (var section in highlighted.Sections)
                        for (var i = Math.Max(0, section.Offset - line.Offset); i < Math.Min(content.Length, section.Offset + section.Length - line.Offset); i++) colors[i] = section.Color;
                for (var start = 0; start < content.Length;)
                {
                    var end = start + 1;
                    while (end < content.Length && colors[end] == colors[start]) end++;
                    var run = new CRun { Text = content[start..end] };
                    if (colors[start] is { } color)
                    {
                        if (color.Foreground?.GetBrush(null) is { } brush) run.Foreground = brush;
                        if (color.FontWeight is { } weight) run.FontWeight = weight;
                        if (color.FontStyle is { } style) run.FontStyle = style;
                    }
                    runs.Add(run); start = end;
                }
            }
            return runs;
        }
    }
}
public sealed record ChatImage(string Url, string Alt);
