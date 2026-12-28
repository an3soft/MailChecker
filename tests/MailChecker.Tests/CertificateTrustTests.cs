using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using MailChecker.Composition;
using MailChecker.Configuration;
using MailChecker.Services;
using MailChecker.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailChecker.Tests;

/// <summary>
/// Проверяет настройку доверия сертификату IMAP-сервера: по умолчанию самоподписанный
/// сертификат отвергается, а режимы <c>CustomRoot</c> и <c>AcceptAny</c> позволяют
/// подключиться осознанно.
/// </summary>
public class CertificateTrustTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public async Task Системное_хранилище_отвергает_самоподписанный_сертификат()
    {
        using var pki = TestCertificateAuthority.Create();
        await using var imap = new TlsImapServer(
            pki.ServerCertificate,
            1,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap.Port, ntfy, ImapCertificateTrust.SystemTrust);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        Assert.Empty(ntfy.Requests);
        Assert.Empty(imap.Commands);
    }

    [Fact]
    public async Task Режим_AcceptAny_пропускает_самоподписанный_сертификат()
    {
        using var pki = TestCertificateAuthority.Create();
        await using var imap = new TlsImapServer(
            pki.ServerCertificate,
            2,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap.Port, ntfy, ImapCertificateTrust.AcceptAny);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        var request = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Contains("Тема", request.Body);
    }

    [Fact]
    public async Task Режим_CustomRoot_доверяет_указанному_корню()
    {
        using var pki = TestCertificateAuthority.Create();
        await using var imap = new TlsImapServer(
            pki.ServerCertificate,
            3,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Свой корень", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap.Port,
            ntfy,
            ImapCertificateTrust.CustomRoot,
            pki.CaPemPath);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        var request = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Contains("Свой корень", request.Body);
    }

    [Fact]
    public async Task Режим_CustomRoot_пишет_кто_предъявил_сертификат()
    {
        using var pki = TestCertificateAuthority.Create();
        await using var imap = new TlsImapServer(
            pki.ServerCertificate,
            5,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        var recorder = new RecordingLoggerProvider();
        await using var provider = BuildProvider(
            imap.Port,
            ntfy,
            ImapCertificateTrust.CustomRoot,
            pki.CaPemPath,
            recorder);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        var messages = recorder.Messages(LogLevel.Information);
        var certificateLine = Assert.Single(
            messages,
            message => message.Contains("Сертификат IMAP-сервера", StringComparison.Ordinal));
        Assert.Contains("издатель:", certificateLine, StringComparison.Ordinal);
        Assert.Contains(pki.ServerCertificate.Thumbprint, certificateLine, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("принят: да", certificateLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Режим_CustomRoot_отвергает_чужой_корень()
    {
        using var pki = TestCertificateAuthority.Create();
        using var otherPki = TestCertificateAuthority.Create("Другой CA");

        await using var imap = new TlsImapServer(
            pki.ServerCertificate,
            4,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap.Port,
            ntfy,
            ImapCertificateTrust.CustomRoot,
            otherPki.CaPemPath);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public void Режим_CustomRoot_без_файла_корня_не_проходит_валидацию()
    {
        using var provider = BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:01:00",
                ["MailChecker:Imap:Host"] = "imap.example.com",
                ["MailChecker:Imap:Username"] = "user",
                ["MailChecker:Imap:CertificateTrust"] = "CustomRoot",
                ["MailChecker:Imap:CertificateAuthorityPath"] = "/nonexistent/root.pem",
                ["Ntfy:BaseUrl"] = "https://ntfy.sh",
                ["Ntfy:Topic"] = "topic"
            });

        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value);

        Assert.Contains("CertificateAuthorityPath", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Режим_по_умолчанию_это_системное_хранилище()
    {
        Assert.Equal(ImapCertificateTrust.SystemTrust, new ImapOptions().CertificateTrust);
        Assert.Null(new ImapOptions().CertificateAuthorityPath);
    }

    [Fact]
    public void Значения_режимов_читаются_из_конфигурации()
    {
        using var provider = BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:01:00",
                ["MailChecker:Imap:Host"] = "imap.example.com",
                ["MailChecker:Imap:Username"] = "user",
                ["MailChecker:Imap:CertificateTrust"] = "AcceptAny",
                ["Ntfy:BaseUrl"] = "https://ntfy.sh",
                ["Ntfy:Topic"] = "topic"
            });

        var options = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value;
        Assert.Equal(ImapCertificateTrust.AcceptAny, options.Imap.CertificateTrust);
    }

    [Fact]
    public async Task AcceptAny_предупреждает_один_раз_на_сертификат()
    {
        using var pki = TestCertificateAuthority.Create();
        await using var imap = new TlsImapServer(
            pki.ServerCertificate,
            11,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();

        var recorder = new RecordingLoggerProvider();
        await using var provider = BuildProvider(
            imap.Port,
            ntfy,
            ImapCertificateTrust.AcceptAny,
            recorder: recorder);

        var service = provider.GetRequiredService<MailCheckerService>();
        await service.CheckOnceAsync(CancellationToken.None);
        await service.CheckOnceAsync(CancellationToken.None);
        await service.CheckOnceAsync(CancellationToken.None);

        // Три подключения — одно предупреждение с отпечатком сертификата.
        var warnings = recorder.Messages(LogLevel.Warning);
        Assert.Single(warnings, warning => warning.Contains("AcceptAny", StringComparison.Ordinal));
        Assert.Contains(pki.ServerCertificate.GetCertHashString(), warnings[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AcceptAny_предупреждает_отдельно_о_каждом_сертификате()
    {
        using var firstPki = TestCertificateAuthority.Create();
        using var secondPki = TestCertificateAuthority.Create("Второй CA");

        var recorder = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(recorder));

        var options = Options.Create(new MailCheckerOptions
        {
            Imap = new ImapOptions { CertificateTrust = ImapCertificateTrust.AcceptAny }
        });

        using var validator = new ImapServerCertificateValidator(
            options,
            loggerFactory.CreateLogger<ImapServerCertificateValidator>());

        var callback = validator.CreateCallback();
        Assert.NotNull(callback);

        // Два разных сертификата и повтор первого.
        var sender = new object();
        Assert.True(callback(sender, firstPki.ServerCertificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(callback(sender, secondPki.ServerCertificate, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(callback(sender, firstPki.ServerCertificate, null, SslPolicyErrors.RemoteCertificateChainErrors));

        var warnings = recorder.Messages(LogLevel.Warning);
        Assert.Equal(2, warnings.Count(warning => warning.Contains("AcceptAny", StringComparison.Ordinal)));
        Assert.Contains(warnings, warning => warning.Contains("Второй CA", StringComparison.Ordinal) ||
                                            warning.Contains(secondPki.ServerCertificate.GetCertHashString(), StringComparison.OrdinalIgnoreCase));
    }

    private static ServiceProvider BuildProvider(
        int imapPort,
        FakeNtfyServer ntfy,
        ImapCertificateTrust trust,
        string? authorityPath = null,
        RecordingLoggerProvider? recorder = null)
    {
        var stateDirectory = Path.Combine(Path.GetTempPath(), "mailchecker-cert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);

        return BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:01",
                ["MailChecker:StateFilePath"] = Path.Combine(stateDirectory, "state.json"),
                ["MailChecker:Imap:Host"] = "localhost",
                ["MailChecker:Imap:Port"] = imapPort.ToString(CultureInfo.InvariantCulture),
                ["MailChecker:Imap:UseSsl"] = "true",
                ["MailChecker:Imap:Username"] = "user",
                ["MailChecker:Imap:Password"] = "password",
                ["MailChecker:Imap:CertificateTrust"] = trust.ToString(),
                ["MailChecker:Imap:CertificateAuthorityPath"] = authorityPath,
                ["Ntfy:BaseUrl"] = ntfy.BaseUrl.ToString(),
                ["Ntfy:Topic"] = "mailchecker",
                ["Ntfy:Title"] = "Новые письма"
            },
            recorder);
    }

    private static ServiceProvider BuildProviderFromSettings(
        Dictionary<string, string?> settings,
        RecordingLoggerProvider? recorder = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            if (recorder is not null)
            {
                builder.AddProvider(recorder);
            }
        });
        services.AddMailChecker(configuration);

        return services.BuildServiceProvider();
    }
}
