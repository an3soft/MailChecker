using MimeKit;

namespace MailChecker.Services;

/// <summary>Краткие сведения о письме для уведомления.</summary>
/// <param name="From">Отправитель в виде строки «Имя &lt;адрес&gt;».</param>
/// <param name="ReceivedAt">Момент получения письма.</param>
/// <param name="Subject">Тема письма.</param>
/// <param name="Preview">Краткое содержание письма (текстовый превью).</param>
/// <param name="Folder">Полное имя папки, в которой найдено письмо; <see langword="null"/> — не указывать.</param>
public sealed record EmailBrief(
    string From,
    DateTimeOffset ReceivedAt,
    string Subject,
    string? Preview,
    string? Folder = null);

/// <summary>Формирует тело уведомления в формате Markdown.</summary>
public static class MessageFormatter
{
    /// <summary>
    /// Формирует текст уведомления: от кого, когда получено, тема и краткое содержание.
    /// </summary>
    public static string ToMarkdown(EmailBrief brief)
    {
        ArgumentNullException.ThrowIfNull(brief);

        var preview = string.IsNullOrWhiteSpace(brief.Preview) ? "—" : brief.Preview;
        var lines = new List<string> { $"**От:** {brief.From}" };

        if (!string.IsNullOrWhiteSpace(brief.Folder))
        {
            lines.Add($"**Папка:** {brief.Folder}");
        }

        lines.Add($"**Получено:** {brief.ReceivedAt.ToLocalTime():dd.MM.yyyy HH:mm}");
        lines.Add($"**Тема:** {brief.Subject}");
        lines.Add($"**Краткое содержание:** {preview}");

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Форматирует список отправителей в строку «Имя &lt;адрес&gt;», разделяя несколько адресов запятыми.
    /// </summary>
    public static string FormatSender(InternetAddressList? from)
    {
        if (from is null || from.Count == 0)
        {
            return "(неизвестно)";
        }

        var parts = new List<string>(from.Count);
        foreach (var address in from)
        {
            parts.Add(address switch
            {
                MailboxAddress mailbox => FormatMailbox(mailbox),
                GroupAddress group => string.IsNullOrWhiteSpace(group.Name) ? "(группа)" : group.Name,
                _ => address.ToString()
            });
        }

        return string.Join(", ", parts);
    }

    private static string FormatMailbox(MailboxAddress mailbox)
    {
        var name = mailbox.Name?.Trim();
        return string.IsNullOrEmpty(name)
            ? mailbox.Address
            : $"{name} <{mailbox.Address}>";
    }
}
