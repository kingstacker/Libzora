using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Libzora.Layout;
using SkiaSharp;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int samples = 9;
const int frames = 60;
const int width = 390, height = 844;
var options = new TypesetLayoutOptions
{
    WritingMode = TypesetWritingMode.HorizontalTb,
    ViewportWidth = width, ViewportHeight = height,
    InsetHorizontal = 24, InsetVertical = 32, BaseFontSize = 18, LineHeight = 1.65f,
};
Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier} {width}x{height} samples={samples} frames/batch={frames}");
var directory = Directory.CreateTempSubdirectory("libzora-layout-bench-");
try
{
    using var picture = SKSurface.Create(new SKImageInfo(240, 120));
    picture.Canvas.Clear(SKColors.CornflowerBlue);
    using var image = picture.Snapshot();
    using var png = image.Encode(SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(Path.Combine(directory.FullName, "figure.png"), png.ToArray());
    using var surface = SKSurface.Create(new SKImageInfo(width, height));
    using var engine = new TypesetEngine(new TypesetFontLibrary(Path.Combine(AppContext.BaseDirectory, "KingHwaOldSong-v3.0.ttf")));
    var painter = new TypesetPainter(engine.Fonts, imageResolver: _ => image);

    const string prose = "雨后的山路沿着河岸向北延伸，远处的树林渐渐清晰。小船靠岸时，桥上的行人停下脚步，听见山谷里传来一阵钟声。";
    Run("chinese", string.Concat(Enumerable.Repeat($"<p>{string.Concat(Enumerable.Repeat(prose, 8))}</p>", 120)));
    Run("science", string.Concat(Enumerable.Range(1, 600).Select(i =>
        $"<p>第 {i:D4} 次观测，温度 {i / 10.0:F1} °C，误差 ±0.025%，λ = 532.8 nm，N = 6.022 × 10<sup>23</sup> mol⁻¹，H<sub>2</sub>O 的密度为 997 kg/m³。</p>")));
    Run("css-image", string.Concat(Enumerable.Range(1, 200).Select(i =>
        $"<h3>图 {i}</h3><img src='figure.png' alt='山谷'/><p class='note'><strong>记录</strong><span>{prose}</span>{prose}</p><p>{prose}{prose}</p>")),
        "h3 { text-align:center } .note { margin:0.5em; background-color:#efefef } .note span { color:#274264; font-size:90% }");

    void Run(string name, string body, string css = "")
    {
        var path = Path.Combine(directory.FullName, name + ".xhtml");
        File.WriteAllText(path, $"<html xmlns='http://www.w3.org/1999/xhtml'><head><style>{css}</style></head><body>{body}</body></html>");
        ChapterContent Load() => new XhtmlChapterLoader().Load(path);
        var content = Load();
        ChapterLayout First() => engine.Compose(content, options, stopAfterTextOffset: 1);
        var first = First();
        var full = engine.Compose(content, options);
        var page = first.Pages[0];
        if (first.IsComplete || first.Pages.Count != 1 || !full.IsComplete || full.Pages.Count <= 1 ||
            page.TextEndOffset != full.Pages[0].TextEndOffset || page.Runs.Count == 0 ||
            (name == "css-image" && page.Images.Count == 0))
            throw new InvalidOperationException($"Unexpected fixture {name}: prefix={first.Pages.Count}, pages={full.Pages.Count}, images={page.Images.Count}");
        Console.WriteLine($"{name} chars={content.BodyText.Length} pages={full.Pages.Count} firstEnd={page.TextEndOffset} imagesOnFirst={page.Images.Count}");
        Measure("load", () => Load());
        Measure("first", () => First());
        Measure("full", () => engine.Compose(content, options));
        Measure("repaint", () => painter.Paint(surface.Canvas, page), frames);
    }
}
finally
{
    directory.Delete(recursive: true);
}

static void Measure(string stage, Action action, int batch = 1)
{
    var milliseconds = new double[samples];
    var bytes = new double[samples];
    for (var i = -2; i < samples; i++)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (var j = 0; j < batch; j++) action();
        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (i < 0) continue;
        milliseconds[i] = elapsed.TotalMilliseconds / batch;
        bytes[i] = (double)allocated / batch;
    }
    Array.Sort(milliseconds);
    Array.Sort(bytes);
    Console.WriteLine($"  {stage,-8} median {milliseconds[samples / 2],9:F3} ms/op {bytes[samples / 2],12:F0} B/op");
}
