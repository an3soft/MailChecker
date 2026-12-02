namespace MailChecker.Configuration;

/// <summary>
/// Параметры подключения к IMAP-серверу (секция "MailChecker:Imap").
/// </summary>
public sealed class ImapOptions
{
    /// <summary>Имя секции конфигурации IMAP.</summary>
    public const string SectionName = "Imap";

    /// <summary>Адрес IMAP-сервера (хост или IP).</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>Порт IMAP-сервера. По умолчанию 993 (IMAPS).</summary>
    public int Port { get; set; } = 993;

    /// <summary>Включает шифрование: <see langword="true"/> — TLS при подключении (IMAPS), <see langword="false"/> — без шифрования.</summary>
    public bool UseSsl { get; set; } = true;

    /// <summary>Имя пользователя для аутентификации.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Пароль для аутентификации.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Имя почтового ящика для проверки, по умолчанию INBOX.</summary>
    public string Folder { get; set; } = "INBOX";

    /// <summary>
    /// IANA-идентификатор часового пояса, в котором определяется «текущее число»
    /// (например, <c>Europe/Moscow</c>). Если не задан, используется локальный пояс машины.
    /// </summary>
    public string? TimeZoneId { get; set; }
}
