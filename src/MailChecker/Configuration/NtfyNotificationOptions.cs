using Ntfy.Client.Models;

namespace MailChecker.Configuration;

/// <summary>
/// Параметры уведомления ntfy (секция "Ntfy" — та же, из которой
/// <c>Ntfy.Client</c> читает <c>BaseUrl</c>, <c>Token</c> и <c>Timeout</c>).
/// </summary>
public sealed class NtfyNotificationOptions
{
    /// <summary>Имя секции конфигурации ntfy (совпадает с <c>NtfyClientOptions.DefaultSectionName</c>).</summary>
    public const string SectionName = "Ntfy";

    /// <summary>Тема подписки (topic), в которую публикуются уведомления.</summary>
    public string Topic { get; set; } = string.Empty;

    /// <summary>Заголовок уведомления.</summary>
    public string Title { get; set; } = "Новые письма";

    /// <summary>Приоритет уведомления (Min, Low, Default, High, Max/Urgent).</summary>
    public NtfyPriority Priority { get; set; } = NtfyPriority.Default;

    /// <summary>Теги уведомления (например, эмодзи или ключевые слова).</summary>
    public List<string> Tags { get; set; } = [];
}
