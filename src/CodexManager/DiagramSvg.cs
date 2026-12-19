using System.Diagnostics;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Meziantou.Framework.WasmEngine;
using Mermaider;
using SkiaSharp;
using Svg.Skia;

namespace CodexManager;

internal static class DiagramSvg
{
    private static readonly Lazy<(WasmRuntime Runtime, WasmModule Module)> Pikchr = new(() =>
    {
        using var asset = AssetLoader.Open(new Uri("avares://VibeHarder.UI/Assets/Diagrams/pikchr.wasm"));
        using var bytes = new MemoryStream(); asset.CopyTo(bytes);
        var runtime = new WasmRuntime(new() { CompilationThreshold = -1, MaxMemorySize = 4 * 1024 * 1024 });
        return (runtime, runtime.Compile(bytes.ToArray()));
    });

    internal static string Render(string language, string source, bool dark = false)
    {
        if (source.Length > 32_768) throw new IOException("The diagram source is too large to render.");
        var svg = language == "pikchr" ? RenderPikchr(source, dark) : MermaidRenderer.RenderSvg(source);
        if (!svg.TrimStart().StartsWith("<svg", StringComparison.Ordinal)) throw new IOException("The diagram could not be rendered.");
        return SvgSanitizer.Sanitize(svg).Svg;
    }

    private static string RenderPikchr(string source, bool dark)
    {
        var (runtime, module) = Pikchr.Value;
        var started = Stopwatch.GetTimestamp();
        using var store = runtime.CreateStore(new() { CheckInterrupt = () =>
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(2)) throw new TimeoutException("Pikchr took too long to render.");
        } });
        var i32 = WasmValueType.I32;
        // The bundled module has no access to files, the network, or even stdout.
        const string wasi = "wasi_snapshot_preview1";
        WasmFunction BadFile(params WasmValueType[] args) => store.CreateFunction(new(args, [i32]), (_, results) => results[0] = WasmValue.FromI32(8));
        var imports = new WasmImports()
            .Define(wasi, "proc_exit", store.CreateFunction(new([i32], []), (_, _) => throw new IOException("Pikchr exited without rendering a diagram.")))
            .Define(wasi, "fd_close", BadFile(i32))
            .Define(wasi, "fd_write", BadFile(i32, i32, i32, i32))
            .Define(wasi, "fd_seek", BadFile(i32, WasmValueType.I64, i32, i32));
        var instance = store.Instantiate(module, imports);
        instance.GetFunction("_initialize")!.Call();
        var text = Encoding.UTF8.GetBytes(source);
        var pointer = instance.GetFunction("malloc")!.Call(WasmValue.FromI32(text.Length + 1))[0];
        if (pointer.I32 == 0) throw new IOException("Pikchr ran out of diagram memory.");
        var memory = instance.GetMemory("memory")!;
        text.AsSpan().CopyTo(memory.GetSpan()[pointer.I32..]);
        memory.GetSpan()[pointer.I32 + text.Length] = 0;
        var zero = WasmValue.FromI32(0);
        var result = instance.GetFunction("pikchr")!.Call(pointer, zero, WasmValue.FromI32(dark ? 3 : 1), zero, zero)[0].I32;
        if (result == 0) throw new IOException("Pikchr did not return a diagram.");
        var response = memory.GetSpan()[result..];
        var end = response.IndexOf((byte)0);
        if (end < 0) throw new IOException("Pikchr returned invalid diagram data.");
        var svg = Encoding.UTF8.GetString(response[..end]);
        if (!svg.TrimStart().StartsWith("<svg", StringComparison.Ordinal))
            throw new IOException(svg.Length > 400 ? svg[..400] : svg);
        return svg;
    }

    internal static Bitmap Preview(string svg)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(svg));
        using var document = new SKSvg();
        var picture = document.Load(input) ?? throw new IOException("The diagram preview is invalid.");
        var bounds = picture.CullRect;
        if (bounds.Width <= 0 || bounds.Height <= 0 || !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height)) throw new IOException("The diagram has invalid dimensions.");
        var scale = Math.Min(2, 2048 / Math.Max(bounds.Width, bounds.Height));
        using var surface = SKSurface.Create(new SKImageInfo(Math.Max(1, (int)Math.Ceiling(bounds.Width * scale)), Math.Max(1, (int)Math.Ceiling(bounds.Height * scale))));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(scale); surface.Canvas.Translate(-bounds.Left, -bounds.Top); surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var encoded = data.AsStream();
        return new Bitmap(encoded);
    }
}
