using System.Net;
using System.Net.Sockets;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using MimeKit;

namespace Libzora.Tests;

public sealed class KindleEmailTests
{
    [Fact]
    public void SelectsEpubBeforePdfAndRejectsUnsupportedFormats()
    {
        var bookId = Guid.NewGuid();
        var files = new[]
        {
            new BookFile { BookId = bookId, Format = "mobi" },
            new BookFile { BookId = bookId, Format = "PDF" },
            new BookFile { BookId = bookId, Format = "EPUB" }
        };

        var selected = KindleEmailSelectionPolicy.SelectPreferred(files);

        Assert.NotNull(selected);
        Assert.Equal("EPUB", selected!.Format);
        Assert.False(KindleEmailSelectionPolicy.IsSupportedFormat("mobi"));
    }

    [Fact]
    public void ExposesAllSupportedFilesForExplicitEmailSelection()
    {
        var original = new BookFile { Format = "epub", RelativePath = "book.epub" };
        var bilingual = new BookFile { Format = "epub", RelativePath = "book-双语.epub" };
        var pdf = new BookFile { Format = "pdf", RelativePath = "book.pdf" };
        var mobi = new BookFile { Format = "mobi", RelativePath = "book.mobi" };

        var candidates = KindleEmailSelectionPolicy.GetCandidates([original, bilingual, pdf, mobi]);

        Assert.Equal([original, bilingual, pdf], candidates);
    }

    [Fact]
    public void AllowsAttachmentsUpToFiftyMegabytes()
    {
        Assert.True(KindleEmailSelectionPolicy.IsWithinAttachmentLimit(KindleEmailSelectionPolicy.MaximumAttachmentBytes));
        Assert.False(KindleEmailSelectionPolicy.IsWithinAttachmentLimit(KindleEmailSelectionPolicy.MaximumAttachmentBytes + 1));
    }

    [Fact]
    public async Task SenderRejectsOversizedAttachmentBeforeConnecting()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var filePath = Path.Combine(root, "oversized.epub");
            await using (var stream = File.Create(filePath))
                stream.SetLength(KindleEmailSelectionPolicy.MaximumAttachmentBytes + 1);

            var settings = new KindleEmailSettings
            {
                KindleEmailAddress = "kindle@example.com",
                SenderEmailAddress = "sender@example.com",
                SmtpHost = "smtp.example.com",
                SmtpPort = 587,
                SmtpUsername = "sender@example.com",
                SmtpPassword = "app-password"
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new KindleEmailSender().SendAsync(settings, filePath, "Send to Kindle"));

            Assert.Contains("超过 Send to Kindle 邮箱单本 50 MB 的限制", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task TestSenderRejectsInvalidSettingsBeforeConnecting()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new KindleEmailSender().SendTestAsync(new KindleEmailSettings()));

        Assert.Contains("请输入有效的 Kindle 收件邮箱地址", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendsTestMessageAndBookAttachmentOverLoopbackSmtp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new KindleEmailSettings
        {
            KindleEmailAddress = "kindle@example.com",
            SenderEmailAddress = "sender@example.com",
            SmtpHost = IPAddress.Loopback.ToString(),
            SmtpPort = ((IPEndPoint)listener.LocalEndpoint).Port,
            SmtpUsername = "fixture-user",
            SmtpPassword = "fixture-value",
            EnableSsl = false
        };
        var sender = new KindleEmailSender();
        var receiveTest = ReceiveFixtureMessageAsync(listener, timeout.Token);
        await Task.WhenAll(receiveTest, sender.SendTestAsync(settings, timeout.Token));
        var testMessage = await receiveTest;
        Assert.False(string.IsNullOrWhiteSpace(testMessage.Subject));
        Assert.Empty(testMessage.Attachments);

        var root = TestHelpers.CreateTempDirectory();
        try
        {
            const string filename = "示例.epub";
            var path = Path.Combine(root, filename);
            byte[] payload = [0, 1, 2, 127, 128, 255];
            await File.WriteAllBytesAsync(path, payload, timeout.Token);
            var receiveBook = ReceiveFixtureMessageAsync(listener, timeout.Token);
            await Task.WhenAll(receiveBook, sender.SendAsync(settings, path, "示例", timeout.Token));
            var message = await receiveBook;
            Assert.Equal("示例", message.Subject);
            var attachment = Assert.IsType<MimePart>(Assert.Single(message.Attachments));
            Assert.Equal(filename, attachment.FileName);
            using var decoded = new MemoryStream();
            var content = attachment.Content;
            Assert.NotNull(content);
            await content.DecodeToAsync(decoded, timeout.Token);
            Assert.Equal(payload, decoded.ToArray());
        }
        finally
        {
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task RequiresStartTlsBeforeSendingCredentials()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sending = new KindleEmailSender().SendTestAsync(new KindleEmailSettings
        {
            KindleEmailAddress = "kindle@example.com",
            SenderEmailAddress = "sender@example.com",
            SmtpHost = IPAddress.Loopback.ToString(),
            SmtpPort = ((IPEndPoint)listener.LocalEndpoint).Port,
            SmtpUsername = "fixture-user",
            SmtpPassword = "fixture-value",
            EnableSsl = true
        }, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };
        await writer.WriteLineAsync("220 loopback.example ESMTP fixture");
        Assert.StartsWith("EHLO ", await reader.ReadLineAsync(timeout.Token));
        await writer.WriteLineAsync("250-loopback.example\r\n250 AUTH PLAIN");
        await Assert.ThrowsAsync<NotSupportedException>(() => sending);
        Assert.Null(await reader.ReadLineAsync(timeout.Token));
    }

    private static async Task<MimeMessage> ReceiveFixtureMessageAsync(TcpListener listener, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true
        };
        await writer.WriteLineAsync("220 loopback.example ESMTP fixture");
        var data = new StringBuilder();
        var authenticated = false;
        while (await reader.ReadLineAsync(token) is { } command)
        {
            if (command.StartsWith("EHLO ", StringComparison.Ordinal))
                await writer.WriteLineAsync("250-loopback.example\r\n250 AUTH PLAIN");
            else if (command.StartsWith("AUTH PLAIN ", StringComparison.Ordinal))
            {
                authenticated = true;
                await writer.WriteLineAsync("235 Authentication successful");
            }
            else if (command.StartsWith("MAIL FROM:", StringComparison.Ordinal) ||
                     command.StartsWith("RCPT TO:", StringComparison.Ordinal))
            {
                Assert.True(authenticated);
                await writer.WriteLineAsync("250 OK");
            }
            else if (command == "DATA")
            {
                await writer.WriteLineAsync("354 End with dot");
                while (await reader.ReadLineAsync(token) is { } line && line != ".")
                    data.Append(line.StartsWith("..", StringComparison.Ordinal) ? line[1..] : line).Append("\r\n");
                await writer.WriteLineAsync("250 Accepted");
            }
            else if (command == "QUIT")
            {
                await writer.WriteLineAsync("221 Bye");
                using var message = new MemoryStream(Encoding.UTF8.GetBytes(data.ToString()));
                return await MimeMessage.LoadAsync(message, token);
            }
            else
                throw new InvalidOperationException("Unexpected fixture SMTP command.");
        }

        throw new IOException("SMTP connection closed before QUIT.");
    }

    [Fact]
    public void DescribesWrappedSmtpFailureWithItsRootCause()
    {
        var exception = new System.Net.Mail.SmtpException(
            "Failure sending mail.",
            new IOException("The connection was closed."));

        var description = KindleEmailSender.DescribeFailure(exception);

        Assert.Contains("Failure sending mail.", description, StringComparison.Ordinal);
        Assert.Contains("The connection was closed.", description, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatesSmtpSettingsAndNormalizesWhitespace()
    {
        var settings = new KindleEmailSettings
        {
            KindleEmailAddress = " kindle@example.com ",
            SenderEmailAddress = " sender@example.com ",
            SmtpHost = " smtp.example.com ",
            SmtpPort = 587,
            SmtpUsername = " sender@example.com ",
            SmtpPassword = "app-password"
        };

        Assert.Null(settings.Validate());
        var normalized = KindleEmailSettings.Normalize(settings);
        Assert.Equal("kindle@example.com", normalized.KindleEmailAddress);
        Assert.Equal("smtp.example.com", normalized.SmtpHost);
        Assert.Equal("app-password", normalized.SmtpPassword);
    }

    [Fact]
    public async Task EncryptsSmtpPasswordAtRest()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var paths = new AppPaths(Path.Combine(root, "app"));
            var store = new KindleEmailSettingsStore(paths, new TestHelpers.PlaintextSecretProtector());
            const string secret = "smtp-app-password";
            await store.SaveAsync(new KindleEmailSettings
            {
                KindleEmailAddress = "kindle@example.com",
                SenderEmailAddress = "sender@example.com",
                SmtpHost = "smtp.example.com",
                SmtpPort = 587,
                SmtpUsername = "sender@example.com",
                SmtpPassword = secret
            });

            var json = await File.ReadAllTextAsync(Path.Combine(paths.Data, "kindle-email-settings.json"));
            var loaded = await store.LoadAsync();

            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
            Assert.Equal(secret, loaded.SmtpPassword);
        }
        finally
        {
            TestHelpers.TryDelete(root);
        }
    }

    [Fact]
    public async Task LoadsLegacy163PortWithCorrectedStartTlsPort()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var paths = new AppPaths(Path.Combine(root, "app"));
            paths.EnsureDirectories();
            var protector = new TestHelpers.PlaintextSecretProtector();
            var store = new KindleEmailSettingsStore(paths, protector);
            var settingsPath = Path.Combine(paths.Data, "kindle-email-settings.json");
            await File.WriteAllTextAsync(settingsPath, """
                {
                  "KindleEmailAddress": "kindle@example.com",
                  "SenderEmailAddress": "sender@163.com",
                  "SmtpHost": "smtp.163.com",
                  "SmtpPort": 587,
                  "SmtpUsername": "sender@163.com",
                  "ProtectedPassword": "",
                  "EnableSsl": true
                }
                """);

            var loaded = await store.LoadAsync();

            Assert.Equal(25, loaded.SmtpPort);
            Assert.True(loaded.EnableSsl);
        }
        finally
        {
            TestHelpers.TryDelete(root);
        }
    }
}
