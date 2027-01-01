using System.IO.Compression;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Libzora;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.MacOS;

// A real macOS window using the production App/MainWindow/reader and native
// AVAudioPlayer, but only synthetic text and locally generated silent WAVs.
// No credentials, HTTP synthesis, real books, user library or device installs.
if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS preview only");
var scenario = args.ElementAtOrDefault(0) ?? "success";
if (scenario is not ("success" or "missing-key")) throw new ArgumentException("Use success or missing-key");
var language = args.ElementAtOrDefault(1) ?? "zh-CN";
var theme = args.ElementAtOrDefault(2) ?? "Classic";
var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "libzora-tts-preview-" + Guid.NewGuid().ToString("N")));
paths.EnsureDirectories();
var settings = new AppSettings
{
    OnboardingCompleted = true, UiLanguage = language, NetworkEnabled = false,
    AutoUpdateCheckEnabled = false, AutoConnectDevice = false,
    ReaderAppearance = new ReaderAppearanceSettings { Theme = Enum.Parse<ReaderTheme>(theme) }
};
new AppSettingsStore(paths).SaveAsync(settings).GetAwaiter().GetResult();
new TtsSettingsStore(paths).SaveAsync(new TtsSettings { PrefetchCount = 0, AutoAdvance = false, Voice = "offline-preview", Speed = 1, Volume = 50 }).GetAwaiter().GetResult();
var epub = Path.Combine(paths.Root, "synthetic-reader.epub");
using (var zip = ZipFile.Open(epub, ZipArchiveMode.Create))
{
    Add("mimetype", "application/epub+zip");
    Add("META-INF/container.xml", "<container version='1.0' xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='book.opf' media-type='application/oebps-package+xml'/></rootfiles></container>");
    Add("book.opf", "<package version='3.0' xmlns='http://www.idpf.org/2007/opf' unique-identifier='id'><metadata xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:identifier id='id'>offline-tts-preview</dc:identifier><dc:title>听书交互验证</dc:title><dc:language>zh-CN</dc:language></metadata><manifest><item id='body' href='body.xhtml' media-type='application/xhtml+xml'/></manifest><spine><itemref idref='body'/></spine></package>");
    Add("body.xhtml", "<html xmlns='http://www.w3.org/1999/xhtml'><head><title>听书交互验证</title></head><body><h1>听书交互验证</h1>" + string.Concat(Enumerable.Range(1, 40).Select(i => $"<p>这是第 {i} 段离线测试正文。点击顶部听书按钮，将直接使用已保存的设置开始播放。所有音频均为本地生成的静音，不会调用在线接口。</p>")) + "</body></html>");
    void Add(string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(content);
    }
}
Console.WriteLine($"Isolated preview data: {paths.Root}");
var services = new AppServices(new PreviewProtector(), _ => null, Paths: paths,
    TtsEngine: new PreviewEngine(paths), TtsAudioPlayer: new MacOSTtsAudioPlayer());
AppBuilder.Configure(() => new App(services) { Name = "Libzora TTS Preview" })
    .UsePlatformDetect().WithInterFont().LogToTrace()
    .AfterSetup(app => Dispatcher.UIThread.Post(async () =>
    {
        try
        {
            var lifetime = (IClassicDesktopStyleApplicationLifetime)app.Instance!.ApplicationLifetime!;
            var window = (MainWindow)lifetime.MainWindow!;
            window.Width = 1120; window.Height = 780;
            window.Title = "Libzora TTS Preview";
            await window.InitializeLibraryAsync();
            var import = await window.ViewModel.ImportAsync([epub]);
            if (import.FailureCount != 0) throw new InvalidOperationException("Synthetic fixture import failed");
            // Open via the production reader path after import completes.
            var card = window.ViewModel.Books.First();
            await (Task)Call(window, "OpenBookAsync", card, null, false)!;
            await Task.Delay(500);
            if (scenario == "missing-key")
            {
                // The production provider's availability check fails locally on
                // the missing key, before any network request can be made.
                var engine = Field(window, "_desktopTtsEngine")!;
                engine.GetType().GetProperty("FishSelected")!.SetValue(engine, true);
                Set(window, "_appSettings", ((AppSettings)Field(window, "_appSettings")!) with { NetworkEnabled = true });
                Set(window, "_fishAudioApiKey", string.Empty);
            }
            var service = (TtsService)Field(window, "_readerTts")!;
            service.StateChanged += (_, state) => Console.WriteLine($"STATE {state.State}; message={state.Message}");
            Call(window, "UpdateReaderTtsUi");
            Console.WriteLine($"READY {scenario}; click the reader toolbar speaker button");
        }
        catch (Exception exception) { Console.WriteLine("PREVIEW FAILED " + exception); }
    }, DispatcherPriority.Background))
    .StartWithClassicDesktopLifetime([]);

static object? Field(MainWindow window, string name) => typeof(MainWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window);
static void Set(MainWindow window, string name, object? value) => typeof(MainWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, value);
static object? Call(MainWindow window, string name, params object?[] args)
{
    var methods = typeof(MainWindow).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).Where(m => m.Name == name).ToArray();
    var method = methods.Single(m => m.GetParameters().Length >= args.Length && m.GetParameters().Skip(args.Length).All(p => p.IsOptional));
    var supplied = method.GetParameters().Select((_, i) => i < args.Length ? args[i] : Type.Missing).ToArray();
    return method.Invoke(window, supplied);
}

sealed class PreviewProtector : ISecretProtector
{
    public byte[] Protect(byte[] value) => value.ToArray();
    public byte[] Unprotect(byte[] value) => value.ToArray();
}

sealed class PreviewEngine(AppPaths paths) : ITtsEngine
{
    public string Id => LocalSystemTtsEngine.ProviderId;
    public bool IsAvailable => true;
    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TtsAvailability(true, "offline preview ready"));
    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([new("offline-preview", "离线验证音频", "zh-CN")]);
    public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(paths.Root, Guid.NewGuid().ToString("N") + ".wav");
        await File.WriteAllBytesAsync(path, TtsPcmSilence.BuildSilentWav(TtsPcmFormat.Default, TimeSpan.FromSeconds(10)), cancellationToken);
        return TtsResult.Success(path, "wav");
    }
    public void Dispose() { }
}
