using System.Text.RegularExpressions;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax;

namespace CodexManager;

internal static partial class MathEnvironments
{
    // The typesetter understands the inner forms. In chat, authors often use the
    // corresponding document environments too, even inside display delimiters.
    private static string? TypesetterName(string name) => name switch
    {
        "align" or "align*" => "aligned",
        "gather*" or "gathered" or "multline" or "multline*" => "gather",
        "equation" or "equation*" => "",
        "aligned" or "gather" or "split" or "cases" or "array" or
        "matrix" or "pmatrix" or "bmatrix" or "Bmatrix" or "vmatrix" or "Vmatrix" => name,
        _ => null
    };

    [GeneratedRegex(@"\\\\|\\(begin|end)\{([A-Za-z]+\*?)\}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Tags();

    internal static string Normalize(string latex) => Tags().Replace(latex, match =>
    {
        if (!match.Groups[1].Success || TypesetterName(match.Groups[2].Value) is not { } mapped) return match.Value;
        return mapped.Length == 0 ? "" : "\\" + match.Groups[1].Value + "{" + mapped + "}";
    });

    internal sealed class DisplayBlock(BlockParser parser, int closingPosition) : LeafBlock(parser)
    {
        internal int ClosingPosition { get; } = closingPosition;
        internal bool Complete { get; set; }
    }

    internal sealed class Parser : BlockParser
    {
        public Parser() => OpeningCharacters = ['\\'];

        public override BlockState TryOpen(BlockProcessor processor)
        {
            var line = processor.Line;
            var text = line.Text.AsSpan(line.Start, line.Length);
            if (processor.IsCodeIndent || !text.StartsWith(@"\begin{")) return BlockState.None;
            var nameEnd = text.IndexOf('}');
            if (nameEnd is < 7 or > 20) return BlockState.None;
            var name = text[7..nameEnd].ToString();
            if (TypesetterName(name) is null) return BlockState.None;
            // An unfinished environment must not swallow the rest of the message.
            var opening = text[..(nameEnd + 1)];
            var afterOpening = line.Start + opening.Length;
            var remaining = line.Text.AsSpan(afterOpening, Math.Min(ChatMath.MaxFormulaLength, line.Text.Length - afterOpening));
            var offset = FindClosingLine(remaining, opening, @"\end{" + name + "}");
            if (offset < 0) return BlockState.None;
            var block = new DisplayBlock(this, afterOpening + offset) { Column = processor.Column, Span = new SourceSpan(processor.Start, line.End) };
            processor.NewBlocks.Push(block);
            if (block.ClosingPosition > line.End) return BlockState.Continue;
            block.Complete = true;
            block.AppendLine(ref line, processor.Column, processor.LineIndex, processor.CurrentLineStartPosition, processor.TrackTrivia);
            return BlockState.BreakDiscard;
        }

        private static int FindClosingLine(ReadOnlySpan<char> text, ReadOnlySpan<char> opening, ReadOnlySpan<char> ending)
        {
            var depth = 1;
            foreach (var match in Tags().EnumerateMatches(text))
            {
                var tag = text.Slice(match.Index, match.Length);
                if (tag.SequenceEqual(opening)) depth++;
                else if (tag.SequenceEqual(ending) && --depth == 0)
                {
                    var tail = text[(match.Index + match.Length)..];
                    var lineEnd = tail.IndexOfAny('\r', '\n');
                    return (lineEnd < 0 ? tail : tail[..lineEnd]).Trim().IsEmpty ? match.Index : -1;
                }
            }
            return -1;
        }

        public override BlockState TryContinue(BlockProcessor processor, Block block)
        {
            var display = (DisplayBlock)block;
            processor.GoToColumn(processor.ColumnBeforeIndent);
            var line = processor.Line;
            if (display.ClosingPosition > line.End) return BlockState.Continue;
            display.Complete = true;
            block.UpdateSpanEnd(line.End);
            display.AppendLine(ref line, processor.Column, processor.LineIndex, processor.CurrentLineStartPosition, processor.TrackTrivia);
            return BlockState.BreakDiscard;
        }
    }
}
