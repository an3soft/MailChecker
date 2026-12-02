namespace MailChecker.Configuration;

/// <summary>
/// Параметры приложения MailChecker (секция конфигурации "MailChecker").
/// </summary>
public sealed class MailCheckerOptions
{
    /// <summary>Имя секции конфигурации приложения.</summary>
    public const string SectionName = "MailChecker";

    /// <summary>Периодичность проверки почтового ящика, например <c>00:01:00</c>.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Путь к файлу состояния с уже обработанными письмами.
    /// Если не задан, используется <c>mailchecker-state.json</c> рядом с исполняемым файлом.
    /// </summary>
    public string? StateFilePath { get; set; }

    /// <summary>Настройки подключения к IMAP-серверу.</summary>
    public ImapOptions Imap { get; set; } = new();
}
