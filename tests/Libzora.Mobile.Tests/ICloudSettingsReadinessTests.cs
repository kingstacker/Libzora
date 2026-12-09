using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class ICloudSettingsReadinessTests(MobileUiSession session)
{
    [Fact]
    public Task SystemReadinessControlsSyncWithoutRequiringLibzoraSignInOrSavingDraft() => session.Session.Dispatch(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-icloud-readiness-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var protector = new Protector();
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(Path.Combine(paths.Data, "account-session.json"), "{\"activeRegion\":0}");
        var factory = new ReadinessFactory();
        var registry = SyncProviderRegistry.CreateDefault().Register(factory);
        var service = new S3SyncSettingsStore(paths, protector);
        await service.SaveAsync("fictional-device", new S3SyncSettings
        {
            Provider = SyncProvider.ICloud, EncryptionKey = "fictional-key", ProviderChosenByUser = true,
            Prefix = "saved", AccountRegion = AccountRegion.China
        });
        var services = new MobileServices(paths, protector, new BookMetadataService(),
            new Libzora.ApplicationServices.UnavailableBookFormatConverter(), new NoFileImportSource(), SyncProviders: registry);
        using var modules = MobileComposition.Create(services);
        var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
        var page = new SyncSettingsPage(modules, shell);
        var window = new Window { Width = 411, Height = 880, Content = page };
        try
        {
            window.Show();
            Assert.False(MobileDataCoordinator.IsRestartRequired);
            T Get<T>(string name) where T : Control => page.FindControl<T>(name)!;
            await Until(() => Get<TextBlock>("ICloudReadinessTitleText").Text == new SyncProviderReadiness(SyncProviderReadinessState.SignedOut).Title);
            Assert.False(Get<Button>("SyncNowButton").IsEnabled);
            Assert.False(Get<Button>("TestButton").IsEnabled);
            Assert.False(Get<StackPanel>("LibzoraAccountPanel").IsVisible);
            Assert.False((await modules.Accounts.Service.GetStatusAsync()).IsLoggedIn);
            var bytes = await File.ReadAllBytesAsync(service.SettingsPath);
            Get<TextBox>("PrefixBox").Text = "unsaved";
            factory.State = SyncProviderReadinessState.Ready;
            Get<Button>("ICloudRecheckButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<Button>("SyncNowButton").IsEnabled);
            Assert.True(Get<Button>("TestButton").IsEnabled);
            Assert.Equal("unsaved", Get<TextBox>("PrefixBox").Text);
            Assert.Equal("fictional-key", Get<TextBox>("EncryptionKeyBox").Text);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(service.SettingsPath));
            factory.State = SyncProviderReadinessState.Unavailable;
            Get<Button>("ICloudRecheckButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Get<TextBlock>("ICloudReadinessTitleText").Text == new SyncProviderReadiness(SyncProviderReadinessState.Unavailable).Title);
            Assert.False(Get<Button>("SyncNowButton").IsEnabled);
            Get<ToggleSwitch>("EnabledSwitch").IsChecked = false;
            Assert.True(Get<Button>("SaveButton").IsEnabled); // Disabling/saving an unavailable connection remains possible.
        }
        finally
        {
            page.OnClosed(); window.Close(); SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;
    }, CancellationToken.None);

    private sealed class ReadinessFactory : ISyncProviderFactory, ISyncProviderReadiness
    {
        public SyncProviderReadinessState State { get; set; } = SyncProviderReadinessState.SignedOut;
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.ICloud, "icloud", "iCloud", new SyncProviderCapabilities());
        public Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken token) =>
            Task.FromResult(new SyncProviderReadiness(State));
        public ISyncObjectStore Create(S3SyncSettings settings) => throw new InvalidOperationException("No sync during readiness check");
        public string BuildStorageIdentity(S3SyncSettings settings) => "fictional-icloud";
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => true;
    }
    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }
    private static async Task Until(Func<bool> condition)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10, cancellation.Token);
        }
    }
}
