using Xunit;

namespace Libzora.Ui.Tests;

public sealed class OnboardingInstallationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CalibreRequiresAnExplicitRequestAndNetworkPermission(bool requested, bool networkEnabled)
    {
        var downloads = 0;
        Task<string> Download()
        {
            downloads++;
            return Task.FromResult("downloaded");
        }

        Assert.Equal("existing", await MainWindow.ResolveCalibreAsync("existing", requested, networkEnabled, Download));
        Assert.Equal(0, downloads);
        if (requested && networkEnabled)
            Assert.Equal("downloaded", await MainWindow.ResolveCalibreAsync(null, requested, networkEnabled, Download));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                MainWindow.ResolveCalibreAsync(null, requested, networkEnabled, Download));
        Assert.Equal(requested && networkEnabled ? 1 : 0, downloads);
    }

    [Fact]
    public async Task SkippingCalibreStillPreparesSelectedSpeechComponents()
    {
        var coordinator = new OnboardingInstallationCoordinator();
        var checkedSpeech = false;
        Assert.True(await coordinator.PrepareAsync(false, true,
            () => throw new InvalidOperationException("Calibre was not selected"),
            () => Task.FromResult(checkedSpeech = true)));
        Assert.True(checkedSpeech);
    }

    [Fact]
    public async Task RunsOnlySelectedInstallationsAndRetriesOnlyFailures()
    {
        var coordinator = new OnboardingInstallationCoordinator();
        var calibreCalls = 0;
        var ttsCalls = 0;
        Task<bool> Calibre() => Task.FromResult(++calibreCalls > 1);
        Task<bool> Tts() { ttsCalls++; return Task.FromResult(true); }

        Assert.False(await coordinator.PrepareAsync(true, true, Calibre, Tts));
        Assert.Equal(1, calibreCalls);
        Assert.Equal(1, ttsCalls);
        Assert.True(await coordinator.PrepareAsync(true, true, Calibre, Tts));
        Assert.Equal(2, calibreCalls);
        Assert.Equal(1, ttsCalls);

        var skipped = new OnboardingInstallationCoordinator();
        Assert.True(await skipped.PrepareAsync(false, false, Calibre, Tts));
        Assert.Equal(2, calibreCalls);
        Assert.Equal(1, ttsCalls);
    }

    [Fact]
    public async Task ClearingAFailedSelectionAllowsContinuing()
    {
        var coordinator = new OnboardingInstallationCoordinator();
        Task<bool> Fail() => Task.FromResult(false);
        Assert.False(await coordinator.PrepareAsync(true, false, Fail, Fail));
        Assert.True(await coordinator.PrepareAsync(false, false, Fail, Fail));
    }
}
