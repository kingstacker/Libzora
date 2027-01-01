using Libzora.Core;
using Libzora.Layout;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Fact]
    public Task LiveTypographyCancelsObsoletePassAndKeepsTextThroughCompletion() => session.Session.Dispatch<bool>(async () =>
    {
        await using var fixture = await ScrollFixture.Create([300, 28, 28], flow: 1);
        var reader = fixture.Reader;
        var host = fixture.Host;
        var shell = GetField<MobileShell>(reader, "_shell");
        // The fixture starts with generic host defaults. Install the mobile layout first.
        await reader.NativeApplySettingsAsync();
        await host.EnsureCompleteLayoutAsync();
        var anchor = new ReaderContentPosition { TextOffset = 1200 };
        Assert.True(host.RestoreContentPosition(anchor));
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        host.PaginatedComposeStarting = (_, complete, token) =>
        {
            if (!complete && started.TrySetResult(token)) release.Wait(TimeSpan.FromSeconds(10), token);
        };
        try
        {
            shell.Preferences.Update(p => p with { ReaderFontScale = 1.6 });
            await reader.NativeApplySettingsAsync(allowConcurrentTypography: true);
            var obsolete = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            shell.Preferences.Update(p => p with { ReaderLineHeight = 2.0 });
            var latest = reader.NativeApplySettingsAsync();
            Assert.True(obsolete.IsCancellationRequested);
            await latest;
            Assert.True(host.IsContentPositionVisible(anchor));
            await host.EnsureCompleteLayoutAsync();
            Assert.True(host.IsLayoutComplete);
            Assert.Equal(anchor.TextOffset, host.CaptureContentPosition()!.TextOffset);
            Assert.True(host.IsContentPositionVisible(anchor));
            Assert.Equal(GetField<ReaderLayoutSettings>(reader, "_layout"),
                GetField<ReaderLayoutSettings>(host, "_installedLayoutSettings"));
        }
        finally
        {
            release.Set();
            host.PaginatedComposeStarting = null;
        }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task NativeThemeChangeReusesInstalledPages() => session.Session.Dispatch<bool>(async () =>
    {
        await using var fixture = await ScrollFixture.Create([28, 28, 28], flow: 1);
        await fixture.Reader.NativeApplySettingsAsync();
        await fixture.Host.EnsureCompleteLayoutAsync();
        var pages = GetField<ChapterLayout>(fixture.Host, "_layout");
        var shell = GetField<MobileShell>(fixture.Reader, "_shell");
        shell.Preferences.Update(p => p with { ReaderThemeFollowsAppearance = false, ReaderTheme = ReaderTheme.Ink });
        await fixture.Reader.NativeApplySettingsAsync();
        Assert.Equal(ReaderTheme.Ink, GetField<ReaderAppearanceSettings>(fixture.Host, "_appearance").Theme);
        Assert.Same(pages, GetField<ChapterLayout>(fixture.Host, "_layout"));
        return true;
    }, CancellationToken.None);
}
