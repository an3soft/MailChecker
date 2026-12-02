using System.Globalization;
using System.Security.Authentication.ExtendedProtection;
using MailChecker.Composition;
using MailChecker.Configuration;
using MailChecker.Services;
using MailChecker.Tests.Infrastructure;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailChecker.Tests;

/// <summary>
/// Проверяет выбор способа аутентификации: пароль, NTLM (Integrated Windows Authentication)
/// и Kerberos (GSSAPI).
/// </summary>
/// <remarks>
/// Сам обмен выполняет системный <c>NegotiateAuthentication</c>. В контейнере без Kerberos
/// и Windows рукопожатие заведомо не завершится, поэтому тесты проверяют протокол: нужный
/// механизм выбран, отправлена команда <c>AUTHENTICATE</c>, а вход по логину не используется.
/// </remarks>
public class SaslAuthenticationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public void Механизм_NTLM_создаётся_с_учётными_данными_из_настроек()
    {
        var mechanism = MailCheckerService.CreateNtlmMechanism(new ImapOptions
        {
            Authentication = ImapAuthenticationMethod.Ntlm,
            Username = "user",
            Password = "password"
        });

        Assert.Equal("NTLM", mechanism.MechanismName);
    }

    [Fact]
    public void Без_логина_механизм_NTLM_берёт_учётные_данные_текущего_пользователя()
    {
        var mechanism = MailCheckerService.CreateNtlmMechanism(
            new ImapOptions { Authentication = ImapAuthenticationMethod.Ntlm });

        Assert.Equal("NTLM", mechanism.MechanismName);
    }

    [Fact]
    public void Механизм_GSSAPI_создаётся_с_учётными_данными_из_настроек()
    {
        var mechanism = MailCheckerService.CreateGssapiMechanism(new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Gssapi,
            Username = "user@EXAMPLE.COM",
            Password = "password"
        });

        Assert.Equal("GSSAPI", mechanism.MechanismName);
    }

    [Fact]
    public void Механизм_GSSAPI_использует_SPN_IMAP()
    {
        var mechanism = MailCheckerService.CreateGssapiMechanism(new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Gssapi
        });

        // MailKit по умолчанию подставляет SMTPSVC/<хост>; для IMAP нужен IMAP/<хост>.
        Assert.Equal("IMAP/mail.example.com", mechanism.ServicePrincipalName);
    }

    [Fact]
    public void Механизм_GSSAPI_берёт_SPN_из_настроек()
    {
        var mechanism = MailCheckerService.CreateGssapiMechanism(new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Gssapi,
            ServicePrincipalName = " IMAP/balancer.example.com "
        });

        Assert.Equal("IMAP/balancer.example.com", mechanism.ServicePrincipalName);
    }

    [Fact]
    public void Механизм_NTLM_берёт_SPN_из_настроек()
    {
        var mechanism = MailCheckerService.CreateNtlmMechanism(new ImapOptions
        {
            Authentication = ImapAuthenticationMethod.Ntlm,
            ServicePrincipalName = " IMAP/balancer.example.com "
        });

        // Имя службы уходит в AV-пару MsvAvTargetName: его сверяет расширенная защита.
        Assert.Equal("IMAP/balancer.example.com", mechanism.ServicePrincipalName);
    }

    [Fact]
    public void Механизм_NTLM_без_SPN_оставляет_имя_пустым()
    {
        var mechanism = MailCheckerService.CreateNtlmMechanism(new ImapOptions
        {
            Authentication = ImapAuthenticationMethod.Ntlm
        });

        Assert.True(string.IsNullOrEmpty(mechanism.ServicePrincipalName));
    }

    [Fact]
    public void Механизм_GSSAPI_игнорирует_пустой_SPN()
    {
        var mechanism = MailCheckerService.CreateGssapiMechanism(new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Gssapi,
            ServicePrincipalName = "   "
        });

        Assert.Equal("IMAP/mail.example.com", mechanism.ServicePrincipalName);
    }

    [Fact]
    public void CreateSaslMechanism_выбирает_механизм_по_настройке()
    {
        Assert.Null(MailCheckerService.CreateSaslMechanism(
            new ImapOptions { Authentication = ImapAuthenticationMethod.Password }));
        Assert.Equal(
            "NTLM",
            MailCheckerService.CreateSaslMechanism(
                new ImapOptions { Authentication = ImapAuthenticationMethod.Ntlm })?.MechanismName);
        Assert.Equal(
            "GSSAPI",
            MailCheckerService.CreateSaslMechanism(
                new ImapOptions { Authentication = ImapAuthenticationMethod.Gssapi })?.MechanismName);
    }

    [Fact]
    public void CreateSaslMechanism_проверяет_аргумент()
    {
        Assert.Throws<ArgumentNullException>(() => MailCheckerService.CreateSaslMechanism(null!));
        Assert.Throws<ArgumentNullException>(() => MailCheckerService.CreateNtlmMechanism(null!));
        Assert.Throws<ArgumentNullException>(() => MailCheckerService.CreateGssapiMechanism(null!));
    }

    [Fact]
    public async Task При_Authentication_Ntlm_отправляется_AUTHENTICATE_NTLM()
    {
        await using var imap = new FakeImapServer(
            1,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")],
            supportsNtlm: true);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            ImapAuthenticationMethod.Ntlm,
            "user",
            "password");

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        Assert.Contains(imap.Commands, command => command.Contains("AUTHENTICATE NTLM", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(imap.Commands, command => command.Contains("LOGIN", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task При_Authentication_Gssapi_отправляется_AUTHENTICATE_GSSAPI()
    {
        await using var imap = new FakeImapServer(
            2,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")],
            supportsGssapi: true);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            ImapAuthenticationMethod.Gssapi,
            "user",
            "password");

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        Assert.Contains(imap.Commands, command => command.Contains("AUTHENTICATE GSSAPI", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(imap.Commands, command => command.Contains("LOGIN", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task При_Gssapi_без_логина_используются_учётные_данные_пользователя()
    {
        await using var imap = new FakeImapServer(
            3,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")],
            supportsGssapi: true);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            ImapAuthenticationMethod.Gssapi,
            string.Empty,
            string.Empty);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        Assert.Contains(imap.Commands, command => command.Contains("AUTHENTICATE GSSAPI", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task При_Authentication_Password_используется_LOGIN()
    {
        // Сервер без AUTH=NTLM/GSSAPI: MailKit выбирает LOGIN.
        await using var imap = new FakeImapServer(
            4,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            ImapAuthenticationMethod.Password,
            "user",
            "password");

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        Assert.Contains(imap.Commands, command => command.Contains("LOGIN user password", StringComparison.Ordinal));
        Assert.DoesNotContain(imap.Commands, command => command.Contains("AUTHENTICATE", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Ntlm")]
    [InlineData("Gssapi")]
    public void Для_Ntlm_и_Gssapi_логин_не_обязателен(string method)
    {
        using var provider = BuildProviderFromSettings(MinimalSettings(method));

        var options = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value;
        Assert.Equal(Enum.Parse<ImapAuthenticationMethod>(method), options.Imap.Authentication);
        Assert.Equal(string.Empty, options.Imap.Username);
    }

    [Fact]
    public void Для_Password_логин_обязателен()
    {
        using var provider = BuildProviderFromSettings(MinimalSettings("Password"));

        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value);

        Assert.Contains("Username", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Недопустимое_числовое_значение_способа_аутентификации_не_проходит_валидацию()
    {
        var settings = MinimalSettings("Password");
        settings["MailChecker:Imap:Authentication"] = "99";
        settings["MailChecker:Imap:Username"] = "user";

        using var provider = BuildProviderFromSettings(settings);

        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value);

        Assert.Contains("Authentication", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Способ_по_умолчанию_это_пароль()
    {
        Assert.Equal(ImapAuthenticationMethod.Password, new ImapOptions().Authentication);
    }

    [Fact]
    public void UseTlsChannelBinding_включает_привязку_для_NTLM()
    {
        var options = new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Ntlm,
            UseTlsChannelBinding = true
        };

        var mechanism = MailCheckerService.CreateNtlmMechanism(options);

        Assert.Equal(ChannelBindingKind.Endpoint, mechanism.DesiredChannelBinding);
    }

    [Fact]
    public void UseTlsChannelBinding_включает_привязку_для_GSSAPI()
    {
        var options = new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Gssapi,
            UseTlsChannelBinding = true
        };

        var mechanism = MailCheckerService.CreateGssapiMechanism(options);

        Assert.Equal(ChannelBindingKind.Endpoint, mechanism.DesiredChannelBinding);
    }

    [Fact]
    public void Без_UseTlsChannelBinding_привязка_не_запрашивается()
    {
        var mechanism = MailCheckerService.CreateNtlmMechanism(new ImapOptions
        {
            Host = "mail.example.com",
            Authentication = ImapAuthenticationMethod.Ntlm
        });

        Assert.Equal(ChannelBindingKind.Unknown, mechanism.DesiredChannelBinding);
    }

    [Fact]
    public void Привязка_к_каналу_требует_TLS()
    {
        var settings = MinimalSettings("Ntlm");
        settings["MailChecker:Imap:UseSsl"] = "false";
        settings["MailChecker:Imap:UseTlsChannelBinding"] = "true";

        using var provider = BuildProviderFromSettings(settings);

        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value);

        Assert.Contains("UseTlsChannelBinding", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ImapAuthenticationMethod.Ntlm, "ДОМЕН")]
    [InlineData(ImapAuthenticationMethod.Gssapi, "klist")]
    public void BuildAuthenticationHint_даёт_подсказку_для_нативных_механизмов(
        ImapAuthenticationMethod authentication,
        string expected)
    {
        var hint = MailCheckerService.BuildAuthenticationHint(authentication);

        Assert.Contains(expected, hint, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(hint));
    }

    [Fact]
    public void BuildAuthenticationHint_для_пароля_пустая()
    {
        Assert.Equal(string.Empty, MailCheckerService.BuildAuthenticationHint(ImapAuthenticationMethod.Password));
    }

    [Fact]
    public void BuildAuthenticationHint_для_неизвестного_значения_пустая()
    {
        Assert.Equal(string.Empty, MailCheckerService.BuildAuthenticationHint((ImapAuthenticationMethod)99));
    }

    [Fact]
    public void DescribeCredentials_показывает_пользователя_без_пароля()
    {
        var current = MailCheckerService.DescribeCredentials(new ImapOptions { Authentication = ImapAuthenticationMethod.Ntlm });

        Assert.Contains("текущего пользователя", current, StringComparison.Ordinal);
        Assert.Contains($"{Environment.UserDomainName}\\{Environment.UserName}", current, StringComparison.Ordinal);

        var explicitCredentials = MailCheckerService.DescribeCredentials(new ImapOptions
        {
            Authentication = ImapAuthenticationMethod.Ntlm,
            Username = "EXAMPLE\\user",
            Password = "секрет"
        });

        Assert.Equal("из настроек (EXAMPLE\\user)", explicitCredentials);
        Assert.DoesNotContain("секрет", explicitCredentials, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeCredentials_проверяет_аргумент()
    {
        Assert.Throws<ArgumentNullException>(() => MailCheckerService.DescribeCredentials(null!));
    }

    [Theory]
    [InlineData("DESKTOP-1", "DESKTOP-1", true)]
    [InlineData("desktop-1", "DESKTOP-1", true)]
    [InlineData("EXAMPLE", "SRV01", false)]
    [InlineData("", "MAIL", false)]
    public void IsLocalAccount_сравнивает_домен_с_именем_машины(
        string userDomainName,
        string machineName,
        bool expected)
    {
        Assert.Equal(expected, MailCheckerService.IsLocalAccount(userDomainName, machineName));
    }

    [Fact]
    public void IsLocalAccount_проверяет_аргументы()
    {
        Assert.Throws<ArgumentNullException>(() => MailCheckerService.IsLocalAccount(null!, "MACHINE"));
        Assert.Throws<ArgumentNullException>(() => MailCheckerService.IsLocalAccount("DOMAIN", null!));
    }

    [Fact]
    public void IsLocalAccount_вне_Windows_не_срабатывает()
    {
        if (OperatingSystem.IsWindows())
        {
            // На Windows результат зависит от машины: под доменной учётной записью — false,
            // под локальной — true. Проверка самой логики — в тесте выше.
            return;
        }

        Assert.False(MailCheckerService.IsLocalAccount());
    }

    [Fact]
    public async Task Сервер_без_NTLM_даёт_предупреждение_со_списком_механизмов()
    {
        var recorder = new RecordingLoggerProvider();
        await using var imap = new FakeImapServer(
            10,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            ImapAuthenticationMethod.Ntlm,
            "user",
            "password",
            recorder);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        var warnings = recorder.Messages(LogLevel.Warning);
        Assert.Contains(warnings, warning => warning.Contains("не объявляет механизм NTLM", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Отказ_аутентификации_логируется_с_механизмами_и_подсказкой()
    {
        var recorder = new RecordingLoggerProvider();
        await using var imap = new FakeImapServer(
            11,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")],
            supportsNtlm: true,
            rejectsAuthentication: true);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            ImapAuthenticationMethod.Ntlm,
            "user",
            "password",
            recorder);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        var error = Assert.Single(
            recorder.MessagesWithExceptions(LogLevel.Error),
            message => message.Contains("Ошибка при проверке почтового ящика", StringComparison.Ordinal));

        Assert.Contains("Механизмы сервера", error, StringComparison.Ordinal);
        Assert.Contains("NTLM", error, StringComparison.Ordinal);
        Assert.Contains("ProtocolLogPath", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtocolLogPath_записывает_обмен_и_скрывает_пароль()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mailchecker-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var logPath = Path.Combine(directory, "imap.log");

        try
        {
            await using var imap = new FakeImapServer(
                12,
                [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
            await using var ntfy = new FakeNtfyServer();
            await using var provider = BuildProvider(
                imap,
                ntfy,
                ImapAuthenticationMethod.Password,
                "user",
                "s3cret-password",
                protocolLogPath: logPath);

            await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

            Assert.True(File.Exists(logPath), $"Журнал протокола не создан: {logPath}");

            var log = await File.ReadAllTextAsync(logPath, CancellationToken.None);
            Assert.Contains("LOGIN", log, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("EXAMINE", log, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("s3cret-password", log, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Dictionary<string, string?> MinimalSettings(string authentication) => new()
    {
        ["MailChecker:PollInterval"] = "00:01:00",
        ["MailChecker:Imap:Host"] = "imap.example.com",
        ["MailChecker:Imap:Authentication"] = authentication,
        ["Ntfy:BaseUrl"] = "https://ntfy.sh",
        ["Ntfy:Topic"] = "topic"
    };

    private static ServiceProvider BuildProvider(
        FakeImapServer imap,
        FakeNtfyServer ntfy,
        ImapAuthenticationMethod authentication,
        string username,
        string password,
        RecordingLoggerProvider? recorder = null,
        string? protocolLogPath = null)
    {
        var stateDirectory = Path.Combine(Path.GetTempPath(), "mailchecker-sasl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);

        return BuildProviderFromSettings(new Dictionary<string, string?>
        {
            ["MailChecker:PollInterval"] = "00:00:01",
            ["MailChecker:StateFilePath"] = Path.Combine(stateDirectory, "state.json"),
            ["MailChecker:Imap:Host"] = "127.0.0.1",
            ["MailChecker:Imap:Port"] = imap.Port.ToString(CultureInfo.InvariantCulture),
            ["MailChecker:Imap:UseSsl"] = "false",
            ["MailChecker:Imap:Authentication"] = authentication.ToString(),
            ["MailChecker:Imap:Username"] = username,
            ["MailChecker:Imap:Password"] = password,
            ["Ntfy:BaseUrl"] = ntfy.BaseUrl.ToString(),
            ["Ntfy:Topic"] = "mailchecker",
            ["MailChecker:Imap:ProtocolLogPath"] = protocolLogPath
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
            builder.SetMinimumLevel(recorder is null ? LogLevel.Critical : LogLevel.Debug);
            if (recorder is not null)
            {
                builder.AddProvider(recorder);
            }
        });
        services.AddMailChecker(configuration);

        return services.BuildServiceProvider();
    }
}
