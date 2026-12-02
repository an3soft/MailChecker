using System.Globalization;
using MailChecker.Composition;
using MailChecker.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MailChecker.Tests;

/// <summary>
/// Проверяет работу приложения целиком в режиме хоста: Generic Host, DI, фоновый цикл
/// с интервалом из конфигурации и обнаружение писем, пришедших между проверками.
/// </summary>
public class HostedServiceLoopTests
{
    [Fact]
    public async Task Фоновый_цикл_периодически_находит_новые_письма()
    {
        var now = DateTimeOffset.Now;
        await using var imap = new FakeImapServer(
            77,
            [new FakeImapMessage(1, "Иван", "ivan@example.com", "Первое", now, "Текст первого письма")]);
        await using var ntfy = new FakeNtfyServer();

        var stateDirectory = Path.Combine(Path.GetTempPath(), "mailchecker-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDirectory);

        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["MailChecker:PollInterval"] = "00:00:01",
                ["MailChecker:StateFilePath"] = Path.Combine(stateDirectory, "state.json"),
                ["MailChecker:Imap:Host"] = "127.0.0.1",
                ["MailChecker:Imap:Port"] = imap.Port.ToString(CultureInfo.InvariantCulture),
                ["MailChecker:Imap:UseSsl"] = "false",
                ["MailChecker:Imap:Username"] = "user",
                ["MailChecker:Imap:Password"] = "password",
                ["Ntfy:BaseUrl"] = ntfy.BaseUrl.ToString(),
                ["Ntfy:Topic"] = "mailchecker",
                ["Ntfy:Title"] = "Новые письма"
            };

            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddMailChecker(builder.Configuration);

            using var host = builder.Build();
            await host.StartAsync(CancellationToken.None);

            try
            {
                // Первая проверка выполняется сразу при старте.
                var first = await ntfy.WaitForRequestAsync(0, TimeSpan.FromSeconds(10));
                Assert.Contains("Первое", first.Body);

                // Письмо приходит уже после старта: его должен найти следующий тик таймера.
                imap.AddMessage(new FakeImapMessage(2, "Мария", "maria@example.com", "Второе", DateTimeOffset.Now, "Текст второго письма"));

                var second = await ntfy.WaitForRequestAsync(1, TimeSpan.FromSeconds(10));
                Assert.Contains("Второе", second.Body);

                // Третьего уведомления быть не должно: письма уже обработаны.
                await Task.Delay(TimeSpan.FromMilliseconds(2200), CancellationToken.None);
                Assert.Equal(2, ntfy.Requests.Count);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Directory.Delete(stateDirectory, recursive: true);
        }
    }
}
