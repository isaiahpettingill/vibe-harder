using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ColorTextBlock.Avalonia;
using CSharpMath.Atom;
using Markdig.Extensions.Mathematics;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax;

namespace CodexManager;

internal static class ChatMath
{
    internal const int MaxFormulaLength = 4096;

    internal static bool IsDisplay(MathInline inline) => inline.Delimiter is '[' || inline.DelimiterCount == 2;

    internal static CInline Render(string latex, string source, bool display)
    {
        // Bound the work and nesting passed to the typesetter for arbitrary chat text.
        if (string.IsNullOrWhiteSpace(latex) || latex.Length > MaxFormulaLength || latex.Count(c => c is '\\' or '{' or '^' or '_') > 128)
            return new CRun { Text = source };
        var painter = new ChatMathPainter { LineStyle = display ? LineStyle.Display : LineStyle.Text, LaTeX = MathEnvironments.Normalize(latex) };
        if (painter.ErrorMessage is not null) return new CRun { Text = source };
        var view = new FormulaView(painter, latex, fitWidth: !display);
        if (!display) return new FormulaInline(view, source);
        // Display math retains its typeset size. Only the viewport changes when
        // the window narrows; long equations can still be read by scrolling.
        var scroll = new ScrollViewer
        {
            Name = "DisplayMath", AllowAutoHide = false, Content = new Border { Child = view, Background = Brushes.Transparent },
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        ScrollViewer.SetIsScrollChainingEnabled(scroll, true);
        Avalonia.Automation.AutomationProperties.SetName(scroll, latex);
        return new FormulaInline(scroll, source);
    }

    internal sealed class FormulaInline(Control view, string source) : CInlineUIContainer(view)
    {
        public override string AsString() => source;
    }

    internal sealed class SourceInline(string source) : MathInline
    {
        internal string Source { get; } = source;
    }

    internal sealed class SourceBlock(BlockParser parser, string opening) : MathBlock(parser)
    {
        internal string Opening { get; } = opening;
        internal string? Closing { get; set; }
    }

    internal sealed class DollarBlockParser : MathBlockParser
    {
        protected override MathBlock CreateFencedBlock(BlockProcessor processor) => new SourceBlock(this, processor.Line.ToString());

        public override BlockState TryContinue(BlockProcessor processor, Block block)
        {
            var line = processor.Line;
            var result = base.TryContinue(processor, block);
            if (result == BlockState.BreakDiscard) ((SourceBlock)block).Closing = line.ToString();
            return result;
        }
    }

    internal sealed class DollarInlineParser : MathInlineParser
    {
        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            var start = slice.Start;
            if (!base.Match(processor, ref slice)) return false;
            var math = (MathInline)processor.Inline!;
            processor.Inline = new SourceInline(slice.Text[start..slice.Start])
            {
                Content = math.Content, Delimiter = math.Delimiter, DelimiterCount = math.DelimiterCount,
                Span = math.Span, Line = math.Line, Column = math.Column
            };
            return true;
        }
    }

    private sealed class FormulaView : Control
    {
        private static readonly StyledProperty<double> FormulaFontSizeProperty = AvaloniaProperty.Register<FormulaView, double>("FormulaFontSize", 14);
        private static readonly StyledProperty<IBrush?> FormulaForegroundProperty = AvaloniaProperty.Register<FormulaView, IBrush?>("FormulaForeground");
        private readonly ChatMathPainter painter;
        private readonly bool fitWidth;
        private Size naturalSize;

        static FormulaView()
        {
            AffectsMeasure<FormulaView>(FormulaFontSizeProperty);
            AffectsRender<FormulaView>(FormulaForegroundProperty);
        }

        internal FormulaView(ChatMathPainter painter, string latex, bool fitWidth)
        {
            this.painter = painter;
            this.fitWidth = fitWidth;
            IsHitTestVisible = false;
            Avalonia.Automation.AutomationProperties.SetName(this, latex);
            this.Bind(FormulaFontSizeProperty, this.GetResourceObservable("ChatFontSize"));
            this.Bind(FormulaForegroundProperty, this.GetResourceObservable("AppText"));
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            painter.FontSize = (float)GetValue(FormulaFontSizeProperty);
            var measured = painter.Measure(float.PositiveInfinity);
            naturalSize = new Size(Math.Ceiling(measured.Width), Math.Ceiling(measured.Height));
            var scale = ScaleFor(availableSize.Width);
            return new Size(naturalSize.Width * scale, naturalSize.Height * scale);
        }

        private double ScaleFor(double width) => fitWidth && naturalSize.Width > width ? width / naturalSize.Width : 1;

        public override void Render(DrawingContext context)
        {
            var scale = ScaleFor(Bounds.Width);
            if (scale <= 0) return;
            painter.TextColor = (GetValue(FormulaForegroundProperty) as ISolidColorBrush)?.Color ?? Colors.Black;
            using var transform = context.PushTransform(Matrix.CreateScale(scale, scale));
            painter.Draw(context, naturalSize);
        }
    }

    // Let Markdig decide where Markdown can contain math, so code spans/fences and
    // escaped delimiters never get rewritten by a text preprocessor.
    internal sealed class DelimitedInlineParser : InlineParser
    {
        public DelimitedInlineParser() => OpeningCharacters = ['\\', '$'];

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            var opener = slice.PeekChar();
            var dollars = slice.CurrentChar == '$';
            if (dollars ? opener != '$' || slice.PeekCharExtra(-1) == '$' || slice.PeekChar(2) == '$' : opener is not ('(' or '[')) return false;
            var closer = dollars ? '$' : opener == '(' ? ')' : ']';
            var start = slice.Start;
            var end = Math.Min(slice.End, start + MaxFormulaLength + 3);
            for (var i = start + 2; i < end; i++)
            {
                var c = slice.Text[i];
                if (opener == '(' && c is ('\n' or '\r')) return false;
                if (dollars && c == '\\') { i++; continue; }
                if (c != (dollars ? '$' : '\\')) continue;
                if (slice.Text[i + 1] != closer) { if (!dollars) i++; continue; }
                if (dollars && i + 2 <= slice.End && slice.Text[i + 2] == '$')
                {
                    while (i < end && slice.Text[i + 1] == '$') i++;
                    continue;
                }
                var content = new StringSlice(slice.Text, start + 2, i - 1);
                if (content.IsEmptyOrWhitespace()) return false;
                var sourceStart = processor.GetSourcePosition(start, out var line, out var column);
                processor.Inline = new SourceInline(slice.Text[start..(i + 2)])
                {
                    Span = new SourceSpan(sourceStart, processor.GetSourcePosition(i + 1)),
                    Line = line, Column = column, Delimiter = opener, DelimiterCount = dollars ? 2 : 1, Content = content
                };
                slice.Start = i + 2;
                return true;
            }
            return false;
        }
    }

    internal sealed class BackslashBlockParser : BlockParser
    {
        public BackslashBlockParser() => OpeningCharacters = ['\\'];

        public override BlockState TryOpen(BlockProcessor processor)
        {
            if (processor.IsCodeIndent || !IsFence(processor.Line, '[')) return BlockState.None;
            processor.NewBlocks.Push(new SourceBlock(this, processor.Line.ToString()) { Column = processor.Column, Span = new SourceSpan(processor.Start, processor.Line.End) });
            return BlockState.ContinueDiscard;
        }

        public override BlockState TryContinue(BlockProcessor processor, Block block)
        {
            if (!processor.IsCodeIndent && IsFence(processor.Line, ']'))
            {
                ((SourceBlock)block).Closing = processor.Line.ToString();
                block.UpdateSpanEnd(processor.Line.End);
                return BlockState.BreakDiscard;
            }
            processor.GoToColumn(processor.ColumnBeforeIndent);
            return BlockState.Continue;
        }

        private static bool IsFence(StringSlice line, char bracket)
        {
            if (line.CurrentChar != '\\' || line.PeekChar() != bracket) return false;
            line.Start += 2;
            return line.IsEmptyOrWhitespace();
        }
    }
}
