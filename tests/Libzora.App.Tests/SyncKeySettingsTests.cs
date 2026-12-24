using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("zh-CN", "同步密钥已设置。")]
    [InlineData("en-US", "Sync key is set.")]
    [InlineData("zh-Hant", "同步金鑰已設定。")]
    public Task SavedSyncKeyShowsStatusWithoutPopulatingPasswordFields(string language, string status) => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialSyncSettings: new() { EncryptionKey = "synthetic-saved-key" });
        ((Libzora.App)Avalonia.Application.Current!).ApplyLanguage(language);
        scope.Call("SystemS3SyncNavigationButton_Click", null, new RoutedEventArgs());
        scope.Get<Expander>("SettingsS3AdvancedExpander").IsExpanded = true;
        await Render();
        Assert.Equal(status, scope.Get<TextBlock>("S3EncryptionKeyStateText").Text);
        Assert.False(scope.Get<Control>("S3EncryptionKeyEditorPanel").IsVisible);
        Assert.True(scope.Get<Button>("S3ChangeEncryptionKeyButton").IsVisible);
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyBox").Text));
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text));
        Assert.Equal("synthetic-saved-key", scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").EncryptionKey);
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));
        scope.Get<Control>("S3EncryptionKeyStateText").BringIntoView();
        await Render();
        Capture(scope.Window, language + "-sync-key-saved");
    });

    [Fact]
    public Task CancellingSyncKeyEditClearsInputsWithoutDiscardingOtherDrafts() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialSyncSettings: new() { EncryptionKey = "synthetic-saved-key" });
        scope.Call("SystemS3SyncNavigationButton_Click", null, new RoutedEventArgs());
        scope.Get<Expander>("SettingsS3AdvancedExpander").IsExpanded = true;
        scope.Get<TextBox>("S3BucketBox").Text = "keep-this-draft";
        scope.Call("S3ChangeEncryptionKeyButton_Click", null, new RoutedEventArgs());
        Assert.True(scope.Get<Control>("S3EncryptionKeyEditorPanel").IsVisible);
        Assert.False(scope.Get<Button>("S3SaveSettingsButton").IsEnabled);
        scope.Get<TextBox>("S3EncryptionKeyBox").Text = "synthetic-new-key";
        scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text = "different-key";
        Assert.False(await scope.Call<Task<bool>>("SaveS3SyncSettingsFromControlsAsync", true, CancellationToken.None));
        Assert.Equal("synthetic-saved-key", (await scope.Sync.LoadSettingsAsync()).Settings.EncryptionKey);
        scope.Call("S3CancelEncryptionKeyButton_Click", null, new RoutedEventArgs());
        Assert.False(scope.Get<Control>("S3EncryptionKeyEditorPanel").IsVisible);
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyBox").Text));
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text));
        Assert.Equal("keep-this-draft", scope.Get<TextBox>("S3BucketBox").Text);
        Assert.Equal("synthetic-saved-key", scope.Call<S3SyncSettings>("ReadS3SyncSettingsFromControls").EncryptionKey);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConfirmedSyncKeySaveReturnsToStatusAndClearsInputs(bool replacing) => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialSyncSettings: new() { EncryptionKey = replacing ? "synthetic-old-key" : "" });
        scope.Call("SystemS3SyncNavigationButton_Click", null, new RoutedEventArgs());
        scope.Get<Expander>("SettingsS3AdvancedExpander").IsExpanded = true;
        if (replacing) scope.Call("S3ChangeEncryptionKeyButton_Click", null, new RoutedEventArgs());
        scope.Get<TextBox>("S3EncryptionKeyBox").Text = "synthetic-new-key";
        scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text = "synthetic-new-key";
        var saving = scope.Call<Task<bool>>("SaveS3SyncSettingsFromControlsAsync", true, CancellationToken.None);
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        Assert.NotEqual("synthetic-new-key", (await scope.Sync.LoadSettingsAsync()).Settings.EncryptionKey);
        scope.Call("ConfirmationOkButton_Click", null, new RoutedEventArgs());
        Assert.True(await saving);
        Assert.Equal("synthetic-new-key", (await scope.Sync.LoadSettingsAsync()).Settings.EncryptionKey);
        Assert.False(scope.Get<Control>("S3EncryptionKeyEditorPanel").IsVisible);
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyBox").Text));
        Assert.True(string.IsNullOrEmpty(scope.Get<TextBox>("S3EncryptionKeyConfirmBox").Text));
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));
    });

    [Fact]
    public Task ActiveSyncKeyCannotBeEditedUntilDisableHasBeenSaved() => Run(async () =>
    {
        await using var scope = await TestWindow.Create(initialSyncSettings: new()
        {
            Enabled = true, ProviderChosenByUser = true, AutomaticSyncEnabled = false,
            EncryptionKey = "synthetic-saved-key", Endpoint = "https://storage.fixture.invalid",
            AccessKey = "synthetic-access", SecretKey = "synthetic-secret", Bucket = "synthetic-bucket"
        });
        scope.Call("SystemS3SyncNavigationButton_Click", null, new RoutedEventArgs());
        scope.Get<Expander>("SettingsS3AdvancedExpander").IsExpanded = true;
        Assert.False(scope.Get<Button>("S3ChangeEncryptionKeyButton").IsEnabled);
        scope.Get<ToggleSwitch>("S3SyncEnabledCheck").IsChecked = false;
        scope.Call("S3ChangeEncryptionKeyButton_Click", null, new RoutedEventArgs());
        Assert.False(scope.Field<bool>("_syncKeyEditing"));
        Assert.True(await scope.Call<Task<bool>>("SaveS3SyncSettingsFromControlsAsync", true, CancellationToken.None));
        scope.Call("S3ChangeEncryptionKeyButton_Click", null, new RoutedEventArgs());
        Assert.True(scope.Field<bool>("_syncKeyEditing"));
        Assert.True(scope.Get<Control>("S3EncryptionKeyEditorPanel").IsVisible);
    });
}
