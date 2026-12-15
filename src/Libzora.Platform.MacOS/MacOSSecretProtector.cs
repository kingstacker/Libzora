using System.ComponentModel;
using System.Diagnostics;
using Libzora.Core;
using Libzora.Platform.Common;

namespace Libzora.Platform.MacOS;

public sealed class MacOSSecretProtector : AesGcmSecretProtector
{
    private readonly string _serviceName;

    public MacOSSecretProtector() : this(null) { }

    public MacOSSecretProtector(Guid? qaProfile)
    {
        _serviceName = qaProfile is { } id && id != Guid.Empty
            ? $"Libzora.OfficialCloudQA.{id:N}.SecretProtectionKey" : "Libzora.SecretProtectionKey";
    }

    protected override byte[] GetOrCreateKey()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("macOS secret protection can only run on macOS.");
        var account = Environment.UserName;
        var lookup = RunSecurity(["find-generic-password", "-s", _serviceName, "-a", account, "-w"], allowFailure: true);
        if (lookup.ExitCode == 0 && !string.IsNullOrWhiteSpace(lookup.Output)) return ParseStoredKey(lookup.Output);
        if (lookup.ExitCode == 0 || !IsMissingSecret(lookup.Error))
            throw new SecretStoreUnavailableException(
                $"Unable to read the existing Libzora key from Keychain; no new key was created. {lookup.Error}");

        var key = CreateKey();
        var command = "add-generic-password -s " + QuoteInteractiveArgument(_serviceName)
            + " -a " + QuoteInteractiveArgument(account)
            + " -w " + QuoteInteractiveArgument(Convert.ToBase64String(key));
        var store = RunSecurity(["-i"], command + Environment.NewLine, allowFailure: true);
        var verified = RunSecurity(
            ["find-generic-password", "-s", _serviceName, "-a", account, "-w"],
            allowFailure: true);
        if (verified.ExitCode == 0 && !string.IsNullOrWhiteSpace(verified.Output))
            return ParseStoredKey(verified.Output);
        if (store.ExitCode != 0)
        {
            throw new SecretStoreUnavailableException($"Unable to store the Libzora key in Keychain: {store.Error}");
        }
        throw new SecretStoreUnavailableException("Keychain did not retain the generated Libzora key.");
    }

    private static bool IsMissingSecret(string error) =>
        string.IsNullOrWhiteSpace(error)
        || error.Contains("item could not be found", StringComparison.OrdinalIgnoreCase)
        || error.Contains("errsecitemnotfound", StringComparison.OrdinalIgnoreCase)
        || error.Contains("not found", StringComparison.OrdinalIgnoreCase);

    private static string QuoteInteractiveArgument(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static CommandResult RunSecurity(
        IReadOnlyList<string> arguments,
        string? standardInput = null,
        bool allowFailure = false)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/security",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start the macOS security tool.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (standardInput is not null)
            {
                process.StandardInput.Write(standardInput);
                process.StandardInput.Close();
            }
            process.WaitForExit();
            Task.WaitAll(outputTask, errorTask);
            var result = new CommandResult(process.ExitCode, outputTask.Result.Trim(), errorTask.Result.Trim());
            if (!allowFailure && result.ExitCode != 0)
                throw new InvalidOperationException($"The macOS security tool failed: {result.Error}");
            return result;
        }
        catch (Win32Exception exception)
        {
            throw new SecretStoreUnavailableException("The macOS security tool is unavailable.", exception);
        }
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error);
}
