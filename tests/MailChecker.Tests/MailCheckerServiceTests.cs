using MailChecker.Tests.Infrastructure;
using System.Globalization;
using MailChecker.Composition;
using MailChecker.Configuration;
using MailChecker.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ntfy.Client.Abstractions;
using Ntfy.Client.Models;

namespace MailChecker.Tests;

/// <summary>
/// Сценарий целиком: настоящий <see cref="MailCheckerService"/> подключается к фейковому
/// IMAP-серверу через MailKit и публикует уведомление через настоящий
/// <c>NtfyClient</c> на фейковый сервер ntfy.
/// </summary>
public class MailCheckerServiceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public async Task Уведомление_отправляется_для_новых_писем_за_текущее_число()
    {
        await using var imap = new FakeImapServer(
            42,
            [
                new FakeImapMessage(11, "Иван Петров", "ivan@example.com", "Счёт за ноябрь", Now, "Направляю счёт."),
                new FakeImapMessage(12, "Мария", "maria@example.com", "Встреча в 15:00", Now, "Подтвердите встречу.")
            ]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        var service = provider.GetRequiredService<MailCheckerService>();
        await service.CheckOnceAsync(CancellationToken.None);

        var requests = ntfy.Requests;
        Assert.Equal(2, requests.Count);

        var first = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
        using var json = System.Text.Json.JsonDocument.Parse(first.Body);
        var root = json.RootElement;

        Assert.Equal("mailchecker", root.GetProperty("topic").GetString());
        Assert.Equal("Новые письма", root.GetProperty("title").GetString());
        Assert.True(root.GetProperty("markdown").GetBoolean());
        Assert.Equal(["email", "mail"], root.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()));
        Assert.Equal(3, root.GetProperty("priority").GetInt32());

        var body = root.GetProperty("message").GetString();
        Assert.NotNull(body);
        Assert.Contains("**От:** Иван Петров <ivan@example.com>", body);
        Assert.Contains("**Тема:** Счёт за ноябрь", body);
        Assert.Contains("**Краткое содержание:** Направляю счёт.", body);
        Assert.Contains("**Получено:**", body);
    }

    [Fact]
    public async Task Bearer_токен_передаётся_в_заголовке_authorization()
    {
        await using var imap = new FakeImapServer(
            7,
            [new FakeImapMessage(3, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, token: "secret-token-123");

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        var request = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
        Assert.Equal("Bearer secret-token-123", request.Authorization);
    }

    [Fact]
    public async Task Повторные_проверки_не_уведомляют_о_тех_же_письмах()
    {
        await using var imap = new FakeImapServer(
            15,
            [new FakeImapMessage(100, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        var service = provider.GetRequiredService<MailCheckerService>();
        await service.CheckOnceAsync(CancellationToken.None);
        await service.CheckOnceAsync(CancellationToken.None);
        await service.CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
        Assert.Single(ntfy.Requests);
    }

    [Fact]
    public async Task Письма_за_другие_числа_не_уведомляют()
    {
        await using var imap = new FakeImapServer(
            20,
            [
                new FakeImapMessage(1, "Иван", "ivan@example.com", "Вчерашнее", Now.AddDays(-1), "Старое"),
                new FakeImapMessage(2, "Мария", "maria@example.com", "Сегодняшнее", Now, "Новое")
            ]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
        var requests = ntfy.Requests;
        Assert.Single(requests);
        Assert.Contains("Сегодняшнее", requests[0].Body);
        Assert.DoesNotContain("Вчерашнее", requests[0].Body);
    }

    [Fact]
    public async Task Запрашиваются_только_заголовки_без_тела_письма()
    {
        await using var imap = new FakeImapServer(
            25,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        var command = imap.FetchCommand;
        Assert.NotNull(command);
        Assert.Contains("ENVELOPE", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BODY[", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BODY.PEEK", command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RFC822", command, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Сервер_без_PREVIEW_отдаёт_краткое_содержание_без_полного_письма()
    {
        await using var imap = new FakeImapServer(
            27,
            [new FakeImapMessage(9, "Иван", "ivan@example.com", "Без превью", Now, "Начало текста письма.")],
            supportsPreview: false);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
        Assert.Contains("Начало текста письма.", ntfy.Requests[0].Body);

        // Ни одна команда не запрашивает письмо целиком или вложение.
        foreach (var command in imap.Commands)
        {
            Assert.DoesNotContain("RFC822", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BODY.PEEK[]", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BODY[]", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BODY.PEEK[HEADER]", command, StringComparison.OrdinalIgnoreCase);
        }

        // Превью берётся только частичным чтением начала текста, с ограничением диапазона.
        var bodyCommands = imap.Commands
            .Where(command => command.Contains("BODY.PEEK[", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(bodyCommands);
        foreach (var command in bodyCommands)
        {
            Assert.Contains("<0.", command);
        }
    }

    [Theory]
    [InlineData("windows-1251")]
    [InlineData("koi8-r")]
    [InlineData("koi8r")]
    public async Task Письмо_в_кодовой_странице_декодируется_без_кракозябр(string charset)
    {
        await using var imap = new FakeImapServer(
            28,
            [
                new FakeImapMessage(
                    10,
                    "Иван",
                    "ivan@example.com",
                    "Тема письма",
                    Now,
                    "Текст письма.",
                    Charset: charset)
            ],
            supportsPreview: false);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
        var body = ntfy.Requests[0].Body;

        Assert.Contains("**От:** Иван <ivan@example.com>", body);
        Assert.Contains("**Тема:** Тема письма", body);
        Assert.Contains("**Краткое содержание:** Текст письма.", body);
    }

    [Fact]
    public async Task Поиск_ограничен_текущим_числом()
    {
        await using var imap = new FakeImapServer(
            30,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        var search = imap.SearchCommand;
        Assert.NotNull(search);

        var expected = DateTime.Today.ToString("d-MMM-yyyy", CultureInfo.InvariantCulture);
        Assert.Contains($"ON {expected}", search, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Новый_день_сбрасывает_набор_обработанных_писем()
    {
        var stateDirectory = Path.Combine(Path.GetTempPath(), "mailchecker-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);

        try
        {
            var statePath = Path.Combine(stateDirectory, "state.json");

            // Состояние от «вчера» с тем же UID: письмо должно снова попасть в уведомления.
            await File.WriteAllTextAsync(
                statePath,
                """{"Folders":[{"Name":"INBOX","Date":"2000-01-01","UidValidity":40,"SeenUids":[1]}]}""",
                CancellationToken.None);

            await using var imap = new FakeImapServer(
                40,
                [new FakeImapMessage(1, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
            await using var ntfy = new FakeNtfyServer();
            await using var provider = BuildProvider(imap, ntfy, statePath: statePath);

            await provider.GetRequiredService<MailCheckerService>()
                .CheckOnceAsync(CancellationToken.None);

            await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
            Assert.Single(ntfy.Requests);
        }
        finally
        {
            Directory.Delete(stateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Смена_uidvalidity_сбрасывает_набор_обработанных_писем()
    {
        var stateDirectory = Path.Combine(Path.GetTempPath(), "mailchecker-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);

        try
        {
            var statePath = Path.Combine(stateDirectory, "state.json");
            var today = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(
                statePath,
                $$"""{"Folders":[{"Name":"INBOX","Date":"{{today}}","UidValidity":1,"SeenUids":[5]}]}""",
                CancellationToken.None);

            // UIDVALIDITY сменился (2 вместо 1) — письмо с UID 5 считается новым.
            await using var imap = new FakeImapServer(
                2,
                [new FakeImapMessage(5, "Иван", "ivan@example.com", "Тема", Now, "Текст")]);
            await using var ntfy = new FakeNtfyServer();
            await using var provider = BuildProvider(imap, ntfy, statePath: statePath);

            await provider.GetRequiredService<MailCheckerService>()
                .CheckOnceAsync(CancellationToken.None);

            await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(5));
            Assert.Single(ntfy.Requests);
        }
        finally
        {
            Directory.Delete(stateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Без_новых_писем_уведомления_не_отправляются()
    {
        await using var imap = new FakeImapServer(50, []);
        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy);

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task Ошибка_соединения_не_роняет_приложение()
    {
        await using var ntfy = new FakeNtfyServer();

        // Порт без сервера: подключение должно быть отвергнуто.
        await using var provider = BuildRealProvider(
            imapPort: GetClosedPort(),
            ntfy.BaseUrl,
            Path.Combine(Path.GetTempPath(), "mailchecker-" + Guid.NewGuid().ToString("N") + ".json"));

        await provider.GetRequiredService<MailCheckerService>()
            .CheckOnceAsync(CancellationToken.None);

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public void Конфигурация_из_appsettings_привязывается_к_параметрам()
    {
        using var provider = BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:05",
                ["MailChecker:Imap:Host"] = "imap.example.com",
                ["MailChecker:Imap:Port"] = "993",
                ["MailChecker:Imap:UseSsl"] = "true",
                ["MailChecker:Imap:Username"] = "user@example.com",
                ["MailChecker:Imap:Password"] = "secret",
                ["Ntfy:BaseUrl"] = "https://ntfy.sh",
                ["Ntfy:Topic"] = "topic",
                ["Ntfy:Priority"] = "High",
                ["Ntfy:Tags:0"] = "one",
                ["Ntfy:Tags:1"] = "two"
            });

        var options = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(5), options.PollInterval);
        Assert.Equal("imap.example.com", options.Imap.Host);
        Assert.Equal(993, options.Imap.Port);
        Assert.True(options.Imap.UseSsl);

        var ntfy = provider.GetRequiredService<IOptions<NtfyNotificationOptions>>().Value;
        Assert.Equal("topic", ntfy.Topic);
        Assert.Equal(NtfyPriority.High, ntfy.Priority);
        Assert.Equal(["one", "two"], ntfy.Tags);
    }

    [Fact]
    public void Некорректный_интервал_выявляется_валидацией_параметров()
    {
        using var provider = BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:00",
                ["MailChecker:Imap:Host"] = "imap.example.com",
                ["MailChecker:Imap:Username"] = "user",
                ["Ntfy:BaseUrl"] = "https://ntfy.sh",
                ["Ntfy:Topic"] = "topic"
            });

        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value);

        Assert.Contains("PollInterval", exception.Message);
    }

    [Fact]
    public void Служба_зарегистрирована_как_HostedService_и_использует_IOptions()
    {
        using var provider = BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:30",
                ["MailChecker:Imap:Host"] = "imap.example.com",
                ["MailChecker:Imap:Username"] = "user",
                ["Ntfy:BaseUrl"] = "https://ntfy.sh",
                ["Ntfy:Topic"] = "topic"
            });

        var hosted = provider.GetServices<IHostedService>().ToList();
        Assert.Contains(hosted, service => service is MailCheckerService);
        Assert.Same(
            provider.GetRequiredService<MailCheckerService>(),
            hosted.Single(service => service is MailCheckerService));
        Assert.IsType<Ntfy.Client.Services.NtfyClient>(provider.GetRequiredService<INtfyClient>());
    }

    private static ServiceProvider BuildProvider(
        FakeImapServer imap,
        FakeNtfyServer ntfy,
        string? token = null,
        string? statePath = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mailchecker-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        return BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:01",
                ["MailChecker:StateFilePath"] = statePath ?? Path.Combine(directory, "state.json"),
                ["MailChecker:Imap:Host"] = "127.0.0.1",
                ["MailChecker:Imap:Port"] = imap.Port.ToString(CultureInfo.InvariantCulture),
                ["MailChecker:Imap:UseSsl"] = "false",
                ["MailChecker:Imap:Username"] = "user",
                ["MailChecker:Imap:Password"] = "password",
                ["MailChecker:Imap:Folder"] = "INBOX",
                ["Ntfy:BaseUrl"] = ntfy.BaseUrl.ToString(),
                ["Ntfy:Token"] = token,
                ["Ntfy:Topic"] = "mailchecker",
                ["Ntfy:Title"] = "Новые письма",
                ["Ntfy:Priority"] = "Default",
                ["Ntfy:Tags:0"] = "email",
                ["Ntfy:Tags:1"] = "mail"
            });
    }

    private static ServiceProvider BuildRealProvider(int imapPort, Uri ntfyBaseUrl, string statePath)
    {
        return BuildProviderFromSettings(
            new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:01",
                ["MailChecker:StateFilePath"] = statePath,
                ["MailChecker:Imap:Host"] = "127.0.0.1",
                ["MailChecker:Imap:Port"] = imapPort.ToString(CultureInfo.InvariantCulture),
                ["MailChecker:Imap:UseSsl"] = "false",
                ["MailChecker:Imap:Username"] = "user",
                ["MailChecker:Imap:Password"] = "password",
                ["Ntfy:BaseUrl"] = ntfyBaseUrl.ToString(),
                ["Ntfy:Topic"] = "mailchecker"
            });
    }

    private static ServiceProvider BuildProviderFromSettings(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddMailChecker(configuration);

        return services.BuildServiceProvider();
    }

    private static int GetClosedPort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
