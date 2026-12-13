using Avalonia;
using Avalonia.Media;
using CSharpMath.Atom;
using CSharpMath.Atom.Atoms;
using CSharpMath.Avalonia;
using CSharpMath.Rendering.FrontEnd;
using MathColor = System.Drawing.Color;

namespace CodexManager;

internal sealed class ChatMathPainter : MathPainter<ICanvas, Color>
{
    // A ColorBox carries the typeset bounds of its contents to the canvas. Use a
    // transparent sentinel to draw an outline for \boxed instead of a background.
    private static readonly MathColor BoxOutline = MathColor.FromArgb(0, 19, 87, 163);

    static ChatMathPainter()
    {
        LaTeXSettings.Commands.Add(@"\tfrac", (parser, _, _) => ReadFraction(parser, LineStyle.Text));
        LaTeXSettings.Commands.Add(@"\dfrac", (parser, _, _) => ReadFraction(parser, LineStyle.Display));
        LaTeXSettings.Commands.Add(@"\tbinom", (parser, _, _) => ReadFraction(parser, LineStyle.Text, binomial: true));
        LaTeXSettings.Commands.Add(@"\dbinom", (parser, _, _) => ReadFraction(parser, LineStyle.Display, binomial: true));
        LaTeXSettings.Commands.Add(@"\boxed", (parser, _, _) => ReadArgument(parser).Bind(inner =>
        {
            inner.Insert(0, new Style(LineStyle.Display));
            return Atom(new Inner(Boundary.Empty, new MathList(new ColorBox(BoxOutline, inner)), Boundary.Empty));
        }));
    }

    private static Result<(MathAtom? Atom, MathList? Return)> ReadFraction(LaTeXParser parser, LineStyle style, bool binomial = false) =>
        ReadArgument(parser).Bind(numerator => ReadArgument(parser).Bind(denominator =>
        {
            var fraction = new Fraction(numerator, denominator, hasRule: !binomial);
            if (binomial)
            {
                fraction.LeftDelimiter = new Boundary("(");
                fraction.RightDelimiter = new Boundary(")");
            }
            return Atom(new Inner(Boundary.Empty, new MathList(new Style(style), fraction), Boundary.Empty));
        }));

    private static Result<MathList> ReadArgument(LaTeXParser parser)
    {
        parser.SkipSpaces();
        return parser.HasCharacters && parser.Chars[parser.NextChar] != '}' ? parser.ReadArgument() : "Expected a math argument";
    }

    private static Result<(MathAtom? Atom, MathList? Return)> Atom(MathAtom atom) => (atom, null);

    public override ICanvas WrapCanvas(ICanvas canvas) => canvas;
    public override MathColor WrapColor(Color color) => MathColor.FromArgb(color.A, color.R, color.G, color.B);
    public override Color UnwrapColor(MathColor color) => new(color.A, color.R, color.G, color.B);

    internal void Draw(DrawingContext context, Size size) =>
        Draw(new FormulaCanvas(new AvaloniaCanvas(context, size)), CSharpMath.Rendering.FrontEnd.TextAlignment.TopLeft);

    private sealed class FormulaCanvas(AvaloniaCanvas canvas) : ICanvas
    {
        public float Width => canvas.Width;
        public float Height => canvas.Height;
        public MathColor DefaultColor { get => canvas.DefaultColor; set => canvas.DefaultColor = value; }
        public MathColor? CurrentColor { get => canvas.CurrentColor; set => canvas.CurrentColor = value; }
        public PaintStyle CurrentStyle { get => canvas.CurrentStyle; set => canvas.CurrentStyle = value; }
        public CSharpMath.Rendering.FrontEnd.Path StartNewPath() => canvas.StartNewPath();
        public void DrawLine(float x1, float y1, float x2, float y2, float thickness) => canvas.DrawLine(x1, y1, x2, y2, thickness);
        public void StrokeRect(float x, float y, float width, float height) => canvas.StrokeRect(x, y, width, height);
        public void FillRect(float x, float y, float width, float height)
        {
            if (CurrentColor != BoxOutline) { canvas.FillRect(x, y, width, height); return; }
            canvas.CurrentColor = null;
            canvas.StrokeRect(x - 2, y - 2, width + 4, height + 4);
            canvas.CurrentColor = BoxOutline;
        }
        public void Save() => canvas.Save();
        public void Restore() => canvas.Restore();
        public void Translate(float x, float y) => canvas.Translate(x, y);
        public void Scale(float x, float y) => canvas.Scale(x, y);
    }
}
