using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(SyncProviderReadinessState.SignedOut)]
    [InlineData(SyncProviderReadinessState.Unavailable)]
    [InlineData(SyncProviderReadinessState.AccountChanged)]
    public Task DesktopICloudReadinessBlocksSyncAndRecheckPreservesDraft(SyncProviderReadinessState initialState) => Run(async () =>
    {
        var factory = new ReadinessFactory { State = initialState };
        var registry = SyncProviderRegistry.CreateDefault().Register(factory);
        await using var scope = await TestWindow.Create(syncProviders: registry, initialSyncSettings: new S3SyncSettings
        {
            Provider = SyncProvider.ICloud, EncryptionKey = "fictional-sync-key", ProviderChosenByUser = true
        });
        scope.Call("OpenSettingsExpander", "Data", scope.Get<Expander>("SettingsS3Expander"));
        await (Task)scope.Call("RefreshICloudReadinessAsync")!;
        Assert.False(scope.Get<Button>("S3SyncNowButton").IsEnabled);
        Assert.False(scope.Get<Button>("S3TestConnectionButton").IsEnabled);
        Assert.True(scope.Get<Button>("ICloudRecheckButton").IsEnabled);
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsVisible);
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.Equal(new SyncProviderReadiness(initialState).Title, scope.Get<TextBlock>("ICloudReadinessTitleText").Text);
        Capture(scope.Window, "desktop-icloud-unavailable");
        var store = new S3SyncSettingsStore(scope.Paths, new AccountTestProtector());
        var original = await File.ReadAllBytesAsync(store.SettingsPath);
        Assert.False(scope.Get<Control>("S3PrefixRow").IsVisible);
        factory.State = SyncProviderReadinessState.Ready;
        scope.Get<Button>("ICloudRecheckButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => scope.Get<TextBlock>("ICloudReadinessTitleText").Text == new SyncProviderReadiness(SyncProviderReadinessState.Ready).Title);
        Assert.Equal("libzora", scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").Prefix);
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyBox").Text));
        Assert.Equal("fictional-sync-key", scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").EncryptionKey);
        Assert.Equal(original, await File.ReadAllBytesAsync(store.SettingsPath));
        Assert.False(scope.Get<Button>("S3SyncNowButton").IsEnabled);
        Assert.False(scope.Get<Button>("S3TestConnectionButton").IsVisible);
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsVisible);
        Assert.True(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        // A change between displaying the page and persisting must roll back, not rebind.
        factory.State = SyncProviderReadinessState.AccountChanged;
        scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked = true;
        await Until(() => scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked == false);
        Assert.Equal(original, await File.ReadAllBytesAsync(store.SettingsPath));
        Capture(scope.Window, "desktop-icloud-ready");
        factory.State = SyncProviderReadinessState.SignedOut;
        await (Task)scope.Call("RefreshICloudReadinessAsync")!;
        Assert.False(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        var selector = scope.Get<ComboBox>("SyncProviderBox");
        selector.SelectedItem = selector.Items.OfType<ComboBoxItem>().Single(item => item.Tag is SyncProviderDescriptor { Provider: SyncProvider.S3, Id: "s3" });
        Assert.True(scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsEnabled);
        Assert.True(scope.Get<Button>("S3TestConnectionButton").IsEnabled);
    });

    private sealed class ReadinessFactory : ISyncProviderFactory, ISyncProviderReadiness
    {
        public SyncProviderReadinessState State { get; set; }
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.ICloud, "icloud", "iCloud", new SyncProviderCapabilities());
        public Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken token) =>
            Task.FromResult(new SyncProviderReadiness(State));
        public ISyncObjectStore Create(S3SyncSettings settings) => throw new InvalidOperationException("UI readiness must not start syncing");
        public string BuildStorageIdentity(S3SyncSettings settings) => "fictional-icloud";
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => true;
    }
}
