using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class CalibreUpdateTests
{
    private static byte[] Bootstrap() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "Calibre-9.21.0-r1.signed.json"));

    [Theory]
    [InlineData("Windows", Architecture.X64, "win-x64.zip")]
    [InlineData("Linux", Architecture.X64, "linux-x64.tar.xz")]
    [InlineData("Linux", Architecture.Arm64, "linux-arm64.tar.xz")]
    [InlineData("MacOS", Architecture.X64, "osx-x64.tar.xz")]
    [InlineData("MacOS", Architecture.Arm64, "osx-arm64.tar.xz")]
    public void ProductionPublicKeyVerifiesOnlyTheSignedOriginal(string platform, Architecture arch, string suffix)
    {
        var os = Enum.Parse<DesktopOperatingSystem>(platform);
        var original = Bootstrap();
        var update = CalibreSetupService.VerifyFeed(original, os, arch);
        Assert.Equal("9.21.0-r1", update.Label);
        Assert.Equal("v1.1.11-dev.1", update.Tag);
        Assert.Equal("calibre-converter-9.21.0-" + suffix, update.File.Name);
        Assert.False(update.IsNewerThan("9.21.0", 1));
        Assert.False(update.IsNewerThan("9.22.0", 1));
        Assert.True(update.IsNewerThan("9.20.0", 3));
        var envelope = JsonNode.Parse(original)!;
        var payload = Convert.FromBase64String(envelope["payload"]!.GetValue<string>());
        payload[10] ^= 1;
        envelope["payload"] = Convert.ToBase64String(payload);
        Assert.Throws<InvalidDataException>(() => CalibreSetupService.VerifyFeed(
            JsonSerializer.SerializeToUtf8Bytes(envelope), os, arch));
        Assert.Throws<InvalidOperationException>(() => CalibreSetupService.NeedsUpdate(update, "", "1.1.10"));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("duplicate")]
    [InlineData("wrong-rid")]
    [InlineData("unsafe-tag")]
    [InlineData("wrong-domain")]
    [InlineData("size")]
    [InlineData("unsupported-schema")]
    public void RevisionValidationBindsNameVersionAndTarget(string change)
    {
        var original = JsonNode.Parse(Bootstrap())!;
        var data = JsonNode.Parse(Convert.FromBase64String(original["payload"]!.GetValue<string>()))!;
        data["releaseTag"] = "v9.21.0-r2";
        data["revision"] = 2;
        var files = data["files"]!.AsArray();
        switch (change)
        {
            case "duplicate": files[1] = files[0]!.DeepClone(); break;
            case "wrong-rid": files[0]!["name"] = "../bad.tar.xz"; break;
            case "unsafe-tag": data["releaseTag"] = "v9.21.0-r2/../latest"; break;
            case "wrong-domain": data["component"] = "desktop"; break;
            case "size": files[0]!["size"] = 268435457; break;
            case "unsupported-schema": data["schema"] = 2; break;
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var payload = JsonSerializer.SerializeToUtf8Bytes(data);
        var signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var envelope = JsonSerializer.SerializeToUtf8Bytes(new { payload, signature });
        CalibreSetupService.ConverterUpdate Read() => CalibreSetupService.VerifyFeed(envelope,
            DesktopOperatingSystem.Windows, Architecture.X64, key.ExportSubjectPublicKeyInfoPem());
        Assert.Throws<InvalidDataException>(() => CalibreSetupService.VerifyFeed(envelope,
            DesktopOperatingSystem.Windows, Architecture.X64));
        if (change == "valid") Assert.True(Read().IsNewerThan("9.21.0", 1));
        else Assert.Throws<InvalidDataException>(Read);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(302, false)]
    [InlineData(500, false)]
    public async Task CheckUsesOneBoundedRequestAndNeverDownloadsTheArchive(int status, bool oversized)
    {
        var handler = new FeedHandler((HttpStatusCode)status, oversized ? new byte[32769] : Bootstrap());
        using var service = new CalibreSetupService(handler);
        if (status == 200 && !oversized)
            Assert.Equal("9.21.0-r1", (await service.FetchUpdateAsync(default)).Label);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => service.FetchUpdateAsync(default));
        Assert.Equal(1, handler.Count);
    }

    private sealed class FeedHandler(HttpStatusCode status, byte[] bytes) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            Assert.Equal(CalibreSetupService.ComponentFeed, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) });
        }
    }
}
