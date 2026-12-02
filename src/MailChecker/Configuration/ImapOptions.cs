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

    /// <summary>
    /// Способ аутентификации: пароль из настроек, NTLM (Integrated Windows Authentication)
    /// или Kerberos (GSSAPI).
    /// </summary>
    /// <remarks>
    /// Для <see cref="ImapAuthenticationMethod.Ntlm"/> и <see cref="ImapAuthenticationMethod.Gssapi"/>
    /// параметры <see cref="Username"/> и <see cref="Password"/> не обязательны: если логин
    /// не задан, используются учётные данные текущего пользователя
    /// (<c>CredentialCache.DefaultNetworkCredentials</c>). Домен для NTLM указывается
    /// в <see cref="Username"/> в виде <c>ДОМЕН\пользователь</c>.
    /// </remarks>
    public ImapAuthenticationMethod Authentication { get; set; } = ImapAuthenticationMethod.Password;

    /// <summary>Имя пользователя для аутентификации (не требуется для NTLM/GSSAPI без явных учётных данных).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Пароль для аутентификации (не требуется для NTLM/GSSAPI без явных учётных данных).</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Имя корневого почтового ящика для проверки, по умолчанию INBOX.</summary>
    public string Folder { get; set; } = "INBOX";

    /// <summary>
    /// Проверять также вложенные подпапки <see cref="Folder"/> на любую глубину.
    /// По умолчанию <see langword="false"/> — проверяется только сам ящик.
    /// </summary>
    public bool IncludeSubfolders { get; set; }

    /// <summary>
    /// Полные имена папок, которые нужно пропустить (например, <c>INBOX/Архив</c>),
    /// если включён обход подпапок. Сравнение — без учёта регистра.
    /// </summary>
    public List<string> ExcludedFolders { get; set; } = [];

    /// <summary>
    /// Отправлять привязку к каналу TLS (<c>tls-server-end-point</c>) в SASL-обмене
    /// NTLM и GSSAPI. Требуется в Exchange с включённой расширенной защитой
    /// (Extended Protection, <c>ExtendedProtectionTokenChecking = Require</c>);
    /// без привязки сервер отвечает <c>NO AUTHENTICATE failed.</c>
    /// </summary>
    /// <remarks>Работает только при <see cref="UseSsl"/> = <see langword="true"/>.</remarks>
    public bool UseTlsChannelBinding { get; set; }

    /// <summary>
    /// Имя участника службы (SPN) для Kerberos. Если не задано, используется
    /// <c>IMAP/&lt;Host&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Имя должно быть зарегистрировано в AD именно для той учётной записи, под которой
    /// работает служба Exchange; иначе Kerberos-билет не выдаётся. Проверка:
    /// <c>setspn -Q IMAP/&lt;хост&gt;</c>. Для сервера за балансировщиком укажите его имя,
    /// например <c>IMAP/mail</c> или <c>IMAP/mail.example.com</c>.
    /// </remarks>
    public string? ServicePrincipalName { get; set; }

    /// <summary>
    /// Путь к файлу журнала протокола IMAP. Если не задан, протокол не пишется.
    /// Токены SASL не записываются: для NTLM журнал оставляет их разбор (тип, флаги,
    /// MIC, привязка к каналу TLS), остальное маскируется.
    /// </summary>
    /// <remarks>Относительный путь разрешается от каталога приложения; файл дописывается.</remarks>
    public string? ProtocolLogPath { get; set; }

    /// <summary>
    /// IANA-идентификатор часового пояса, в котором определяется «текущее число»
    /// (например, <c>Europe/Moscow</c>). Если не задан, используется локальный пояс машины.
    /// </summary>
    public string? TimeZoneId { get; set; }

    /// <summary>
    /// Режим проверки сертификата IMAP-сервера. По умолчанию — системное хранилище доверия.
    /// </summary>
    public ImapCertificateTrust CertificateTrust { get; set; } = ImapCertificateTrust.SystemTrust;

    /// <summary>
    /// Путь к корневому сертификату (или PEM-файлу с несколькими сертификатами) внутреннего
    /// центра сертификации, которому нужно доверять при <see cref="ImapCertificateTrust.CustomRoot"/>.
    /// </summary>
    public string? CertificateAuthorityPath { get; set; }
}
