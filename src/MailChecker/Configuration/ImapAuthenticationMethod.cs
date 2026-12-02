namespace MailChecker.Configuration;

/// <summary>
/// Способ аутентификации на IMAP-сервере.
/// </summary>
public enum ImapAuthenticationMethod
{
    /// <summary>Логин и пароль из настроек (механизмы <c>LOGIN</c>/<c>PLAIN</c>).</summary>
    Password = 0,

    /// <summary>
    /// NTLM (Integrated Windows Authentication) через <c>SaslMechanismNtlmNative</c>.
    /// Поддерживается в Windows; в Linux требуется GSSAPI-провайдер NTLM.
    /// </summary>
    Ntlm = 1,

    /// <summary>
    /// Kerberos (GSSAPI) через <c>SaslMechanismGssapi</c>. Работает при наличии
    /// Kerberos-билета (например, после <c>kinit</c>) или настроенного KDC.
    /// </summary>
    Gssapi = 2
}
