namespace MailChecker.Configuration;

/// <summary>
/// Режим проверки сертификата IMAP-сервера.
/// </summary>
public enum ImapCertificateTrust
{
    /// <summary>
    /// Стандартная проверка по хранилищу доверенных корневых сертификатов операционной системы.
    /// </summary>
    SystemTrust = 0,

    /// <summary>
    /// Доверять цепочке, построенной от собственного корневого сертификата
    /// (<see cref="ImapOptions.CertificateAuthorityPath"/>). Имя хоста по-прежнему проверяется.
    /// </summary>
    CustomRoot = 1,

    /// <summary>
    /// Принимать любой сертификат. Небезопасно: соединение уязвимо к подмене сервера.
    /// </summary>
    AcceptAny = 2
}
