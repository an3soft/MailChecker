using System.Globalization;
using MailChecker.Composition;
using MailChecker.Services;
using MailChecker.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MailChecker.Tests;

/// <summary>
/// Проверяет обход иерархии папок: по умолчанию проверяется только корневой ящик,
/// при <c>IncludeSubfolders</c> — все подпапки на любую глубину.
/// </summary>
public class SubfolderScanningTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public async Task По_умолчанию_подпапки_не_проверяются()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Проекты", 2)
        ]);
        imap.AddMessage(new FakeImapMessage(1, "Иван", "ivan@example.com", "Входящее", Now, "Текст"));
        imap.AddMessage("INBOX/Проекты", new FakeImapMessage(7, "Мария", "maria@example.com", "В подпапке", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: false);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Single(ntfy.Requests);
        Assert.Contains("Входящее", ntfy.Requests[0].Body);
        Assert.DoesNotContain("В подпапке", ntfy.Requests[0].Body);
    }

    [Fact]
    public async Task IncludeSubfolders_проверяет_корень_и_подпапки()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Проекты", 2),
            new FakeFolder("INBOX/Проекты/2026", 3)
        ]);
        imap.AddMessage(new FakeImapMessage(1, "Иван", "ivan@example.com", "Входящее", Now, "Текст"));
        imap.AddMessage("INBOX/Проекты", new FakeImapMessage(7, "Мария", "maria@example.com", "Первый уровень", Now, "Текст"));
        imap.AddMessage("INBOX/Проекты/2026", new FakeImapMessage(9, "Пётр", "petr@example.com", "Второй уровень", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: true);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        var first = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        var second = await ntfy.WaitForRequestAsync(1, TimeSpan.FromSeconds(10));
        var third = await ntfy.WaitForRequestAsync(2, TimeSpan.FromSeconds(10));

        var bodies = string.Join('\n', first.Body, second.Body, third.Body);
        Assert.Contains("Входящее", bodies);
        Assert.Contains("Первый уровень", bodies);
        Assert.Contains("Второй уровень", bodies);

        // В теле указана папка, в которой найдено письмо.
        Assert.Contains("**Папка:** INBOX", first.Body);
        Assert.Contains("**Папка:** INBOX/Проекты", second.Body);
        Assert.Contains("**Папка:** INBOX/Проекты/2026", third.Body);
    }

    [Fact]
    public async Task IncludeSubfolders_обходит_глубокую_вложенность()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/A", 2),
            new FakeFolder("INBOX/A/B", 3),
            new FakeFolder("INBOX/A/B/C", 4)
        ]);
        imap.AddMessage("INBOX/A/B/C", new FakeImapMessage(5, "Пётр", "petr@example.com", "Глубоко", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: true);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        var request = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Contains("Глубоко", request.Body);
        Assert.Contains("INBOX/A/B/C", request.Body);
    }

    [Fact]
    public async Task ExcludedFolders_пропускает_указанные_папки()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Архив", 2)
        ]);
        imap.AddMessage(new FakeImapMessage(1, "Иван", "ivan@example.com", "Входящее", Now, "Текст"));
        imap.AddMessage("INBOX/Архив", new FakeImapMessage(7, "Мария", "maria@example.com", "Архивное", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(
            imap,
            ntfy,
            includeSubfolders: true,
            excludedFolders: ["inbox/архив"]);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Single(ntfy.Requests);
        Assert.Contains("Входящее", ntfy.Requests[0].Body);
    }

    [Fact]
    public async Task Невыбираемая_папка_пропускается_без_ошибки()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Узел", 2, Selectable: false),
            new FakeFolder("INBOX/Узел/Письма", 3)
        ]);
        imap.AddMessage("INBOX/Узел/Письма", new FakeImapMessage(4, "Пётр", "petr@example.com", "В листе", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: true);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        var request = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Contains("В листе", request.Body);
        Assert.DoesNotContain(imap.Commands, command => command.Contains("EXAMINE INBOX/Узел ", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Ошибка_в_одной_папке_не_прерывает_проверку_остальных()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Сломана", 2, Broken: true),
            new FakeFolder("INBOX/Рабочая", 3)
        ]);
        imap.AddMessage(new FakeImapMessage(1, "Иван", "ivan@example.com", "Входящее", Now, "Текст"));
        imap.AddMessage("INBOX/Рабочая", new FakeImapMessage(6, "Мария", "maria@example.com", "Рабочее", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: true);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        var first = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        var second = await ntfy.WaitForRequestAsync(1, TimeSpan.FromSeconds(10));

        Assert.Equal(2, ntfy.Requests.Count);
        Assert.Contains("Входящее", first.Body + second.Body);
        Assert.Contains("Рабочее", first.Body + second.Body);
    }

    [Fact]
    public async Task Одно_письмо_в_двух_папках_уведомляет_один_раз()
    {
        const string messageId = "<same@example.com>";

        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Копия", 2)
        ]);
        imap.AddMessage(new FakeImapMessage(1, "Иван", "ivan@example.com", "Дубликат", Now, "Текст", messageId));
        imap.AddMessage("INBOX/Копия", new FakeImapMessage(4, "Иван", "ivan@example.com", "Дубликат", Now, "Текст", messageId));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: true);

        await provider.GetRequiredService<MailCheckerService>().CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Single(ntfy.Requests);
    }

    [Fact]
    public async Task Состояние_ведётся_отдельно_по_папкам()
    {
        await using var imap = FakeImapServer.WithFolders(
        [
            new FakeFolder("INBOX", 1),
            new FakeFolder("INBOX/Проекты", 2)
        ]);
        imap.AddMessage(new FakeImapMessage(1, "Иван", "ivan@example.com", "Входящее", Now, "Текст"));
        imap.AddMessage("INBOX/Проекты", new FakeImapMessage(7, "Мария", "maria@example.com", "Проектное", Now, "Текст"));

        await using var ntfy = new FakeNtfyServer();
        await using var provider = BuildProvider(imap, ntfy, includeSubfolders: true);

        var service = provider.GetRequiredService<MailCheckerService>();
        await service.CheckOnceAsync(CancellationToken.None);
        await service.CheckOnceAsync(CancellationToken.None);

        await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
        Assert.Equal(2, ntfy.Requests.Count);

        // Новое письмо в подпапке после повторной проверки уведомляет только о нём.
        imap.AddMessage("INBOX/Проекты", new FakeImapMessage(8, "Пётр", "petr@example.com", "Ещё одно", Now, "Текст"));
        await service.CheckOnceAsync(CancellationToken.None);

        var third = await ntfy.WaitForRequestAsync(2, TimeSpan.FromSeconds(10));
        Assert.Contains("Ещё одно", third.Body);
        Assert.Equal(3, ntfy.Requests.Count);
    }

    private static ServiceProvider BuildProvider(
        FakeImapServer imap,
        FakeNtfyServer ntfy,
        bool includeSubfolders,
        IEnumerable<string>? excludedFolders = null)
    {
        var stateDirectory = Path.Combine(Path.GetTempPath(), "mailchecker-sub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);

        var settings = new Dictionary<string, string?>
        {
            ["MailChecker:PollInterval"] = "00:00:01",
            ["MailChecker:StateFilePath"] = Path.Combine(stateDirectory, "state.json"),
            ["MailChecker:Imap:Host"] = "127.0.0.1",
            ["MailChecker:Imap:Port"] = imap.Port.ToString(CultureInfo.InvariantCulture),
            ["MailChecker:Imap:UseSsl"] = "false",
            ["MailChecker:Imap:Username"] = "user",
            ["MailChecker:Imap:Password"] = "password",
            ["MailChecker:Imap:Folder"] = "INBOX",
            ["MailChecker:Imap:IncludeSubfolders"] = includeSubfolders ? "true" : "false",
            ["Ntfy:BaseUrl"] = ntfy.BaseUrl.ToString(),
            ["Ntfy:Topic"] = "mailchecker",
            ["Ntfy:Title"] = "Новые письма"
        };

        var index = 0;
        foreach (var folder in excludedFolders ?? [])
        {
            settings[$"MailChecker:Imap:ExcludedFolders:{index++}"] = folder;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddMailChecker(configuration);

        return services.BuildServiceProvider();
    }
}
