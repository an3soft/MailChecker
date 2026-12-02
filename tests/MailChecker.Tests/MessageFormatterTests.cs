using System.Globalization;
using MailChecker.Services;
using MimeKit;

namespace MailChecker.Tests;

/// <summary>Проверки формирования Markdown-тела уведомления.</summary>
public class MessageFormatterTests
{
    [Fact]
    public void ToMarkdown_содержит_отправителя_время_тему_и_превью()
    {
        var moment = new DateTimeOffset(2026, 12, 2, 15, 30, 0, TimeSpan.FromHours(3));
        var brief = new EmailBrief(
            "Иван Петров <ivan@example.com>",
            moment,
            "Счёт за ноябрь",
            "Направляю счёт за прошлый месяц, прошу оплатить до 10 числа.");

        var markdown = MessageFormatter.ToMarkdown(brief);

        Assert.Contains("Иван Петров <ivan@example.com>", markdown);
        Assert.Contains(moment.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture), markdown);
        Assert.Contains("Счёт за ноябрь", markdown);
        Assert.Contains("Направляю счёт за прошлый месяц", markdown);
    }

    [Fact]
    public void ToMarkdown_подставляет_прочерк_для_пустого_превью()
    {
        var brief = new EmailBrief(
            "Аноним",
            new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero),
            "Тема",
            "   ");

        var markdown = MessageFormatter.ToMarkdown(brief);

        Assert.Contains("**Краткое содержание:** —", markdown);
    }

    [Fact]
    public void ToMarkdown_оформляет_каждое_поле_жирным_метками()
    {
        var brief = new EmailBrief(
            "a@example.com",
            new DateTimeOffset(2026, 12, 2, 1, 2, 0, TimeSpan.Zero),
            "Тест",
            "Текст");

        var markdown = MessageFormatter.ToMarkdown(brief);

        Assert.StartsWith("**От:**", markdown, StringComparison.Ordinal);
        Assert.Contains("**Получено:**", markdown);
        Assert.Contains("**Тема:**", markdown);
        Assert.Contains("**Краткое содержание:**", markdown);
    }

    [Fact]
    public void FormatSender_возвращает_имя_и_адрес()
    {
        var list = new InternetAddressList
        {
            new MailboxAddress("Иван Петров", "ivan@example.com")
        };

        Assert.Equal("Иван Петров <ivan@example.com>", MessageFormatter.FormatSender(list));
    }

    [Fact]
    public void FormatSender_без_имени_возвращает_только_адрес()
    {
        var list = new InternetAddressList
        {
            new MailboxAddress(string.Empty, "ivan@example.com")
        };

        Assert.Equal("ivan@example.com", MessageFormatter.FormatSender(list));
    }

    [Fact]
    public void FormatSender_перечисляет_несколько_адресов()
    {
        var list = new InternetAddressList
        {
            new MailboxAddress("A", "a@example.com"),
            new MailboxAddress("B", "b@example.com")
        };

        Assert.Equal("A <a@example.com>, B <b@example.com>", MessageFormatter.FormatSender(list));
    }

    [Fact]
    public void FormatSender_пустого_списка_возвращает_заглушку()
    {
        Assert.Equal("(неизвестно)", MessageFormatter.FormatSender(null));
        Assert.Equal("(неизвестно)", MessageFormatter.FormatSender(new InternetAddressList()));
    }

    [Fact]
    public void FormatSender_для_группы_возвращает_её_имя()
    {
        var list = new InternetAddressList
        {
            new GroupAddress("Команда", new[] { new MailboxAddress("A", "a@example.com") })
        };

        Assert.Equal("Команда", MessageFormatter.FormatSender(list));
    }

    [Fact]
    public void ToMarkdown_учитывает_часовой_пояс_времени_получения()
    {
        var moment = new DateTimeOffset(2026, 12, 2, 23, 45, 0, TimeSpan.FromHours(9));
        var brief = new EmailBrief("a@example.com", moment, "Тема", "Текст");

        var markdown = MessageFormatter.ToMarkdown(brief);
        var expected = moment.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

        Assert.Contains($"**Получено:** {expected}", markdown);
    }
}
