using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.iOSHead;
using Libzora.Mobile.Views.Sheets;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class FishAudioMobileSettingsTests(MobileUiSession session)
{
    [Fact]
    public Task SharedMobileHasProviderAndConsistentModelsAndPersistsWithoutOverwritingSystemVoice()
        => session.Session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "libzora-fish-mobile-tests", Guid.NewGuid().ToString("N"));
            var paths = new AppPaths(root);
            var protector = new Protector();
            var fishStore = new FishAudioSettingsStore(paths, protector);
            var ttsStore = new TtsSettingsStore(paths);
            await ttsStore.SaveAsync(new TtsSettings { Voice = "system-voice", Model = "system-model" });
            var services = new MobileServices(paths, protector, new BookMetadataService(),
                new UnavailableBookFormatConverter(), new NoFileImportSource(),
                CreateTtsEngine: () => new SystemEngine(), FishAudioSettings: fishStore);
            var stopped = 0;
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sheet = await SpeechSettingsSheet.CreateAsync(services, ttsStore,
                () => { stopped++; return Task.CompletedTask; }, () => saved.TrySetResult(), error => throw new Exception(error));
            var window = new Window { Content = sheet, Width = 411, Height = 880 };
            try
            {
                window.Show();
                var provider = sheet.FindControl<ComboBox>("ProviderBox")!;
                var models = sheet.FindControl<ComboBox>("FishModelBox")!;
                Assert.False(sheet.FindControl<Control>("FishPanel")!.IsVisible);
                provider.SelectedIndex = 1;
                Assert.True(sheet.FindControl<Control>("FishPanel")!.IsVisible);
                var items = models.ItemsSource!.Cast<ComboBoxItem>().ToArray();
                Assert.Equal(FishAudioModelCatalog.Models.Select(model => model.Id), items.Select(item => item.Tag));
                Assert.Equal("s3-pro-free", ((ComboBoxItem)models.SelectedItem!).Tag);
                models.SelectedItem = items.Single(item => Equals(item.Tag, "s2.1-pro"));
                sheet.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(stopped >= 2);
                Assert.Equal("s2.1-pro", (await new FishAudioSettingsStore(paths, protector).LoadAsync()).Model);
                Assert.Equal("system-voice", (await ttsStore.LoadAsync()).Voice);
                Assert.Equal("system-model", (await ttsStore.LoadAsync()).Model);
                var active = await MobileSpeechConfiguration.LoadSettingsAsync(services, ttsStore);
                Assert.Equal("s2.1-pro", active.Model);
                Assert.Equal(FishAudioTtsEngine.PresetVoices[0].Id, active.Voice);
                using var engine = await MobileSpeechConfiguration.CreateEngineAsync(services);
                Assert.Equal("fish-audio", engine.Id);
                Assert.False(engine.IsAvailable); // No key and no fallback.
                var reopened = new Window { Content = await SpeechSettingsSheet.CreateAsync(services, ttsStore, null, () => { }, _ => { }) };
                var reopenedSheet = (SpeechSettingsSheet)reopened.Content!;
                Assert.Equal("s2.1-pro", ((ComboBoxItem)reopenedSheet.FindControl<ComboBox>("FishModelBox")!.SelectedItem!).Tag);
                reopened.Close();
            }
            finally { window.Close(); Directory.Delete(root, true); }
        }, CancellationToken.None);

    [Fact]
    public void NativeModelListHasAotMetadataAndUsesSameCanonicalIds()
    {
        var json = IOSNativeJson.Serialize(IOSNativeJson.Data(
            ("fishModel", FishAudioModelCatalog.DefaultModel), ("fishModels", FishAudioModelCatalog.Models.ToArray())));
        using var document = JsonDocument.Parse(json);
        Assert.Equal("s3-pro-free", document.RootElement.GetProperty("fishModel").GetString());
        Assert.Equal(FishAudioModelCatalog.Models.Select(model => model.Id),
            document.RootElement.GetProperty("fishModels").EnumerateArray().Select(model => model.GetProperty("id").GetString()));
        Assert.All(document.RootElement.GetProperty("fishModels").EnumerateArray(), model =>
            Assert.NotEmpty(model.GetProperty("description").GetString()!));
    }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data.ToArray();
        public byte[] Unprotect(byte[] data) => data.ToArray();
    }
    private sealed class SystemEngine : ITtsEngine
    {
        public string Id => "system-test";
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TtsAvailability(true, "ready"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([new("system-voice", "System")]);
        public Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
