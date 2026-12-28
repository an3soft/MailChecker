using MailChecker.Configuration;
using MailChecker.Services;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Ntfy.Client.Configuration;
using Ntfy.Client.DependencyInjection;

namespace MailChecker.Composition;

/// <summary>
/// Регистрация всех служб MailChecker в контейнере зависимостей.
/// </summary>
/// <remarks>
/// Тот же метод используется приложением и тестами, поэтому проверяется именно
/// продакшн-конфигурация контейнера.
/// </remarks>
public static class MailCheckerServiceCollectionExtensions
{
    /// <summary>
    /// Добавляет параметры, службу проверки почты и клиент ntfy.
    /// </summary>
    /// <param name="services">Коллекция служб.</param>
    /// <param name="configuration">Конфигурация приложения (<c>appsettings.json</c>).</param>
    /// <returns>Та же коллекция служб.</returns>
    public static IServiceCollection AddMailChecker(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // MimeKit ищет кодовые страницы (windows-1251, koi8-r и другие) через Encoding.GetEncoding,
        // а .NET по умолчанию их не знает: без провайдера MailKit декодирует такое письмо как Latin-1
        // и получается «кракозябрами». Регистрация должна быть выполнена до первого обращения MimeKit
        // к кодировке: найденный код страницы кэшируется, в том числе неудачный результат.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // Секции appsettings.json привязываются к строго типизированным параметрам (IOptions).
        services
            .AddOptions<MailCheckerOptions>()
            .Bind(configuration.GetSection(MailCheckerOptions.SectionName))
            .Validate(
                options => options.PollInterval > TimeSpan.Zero,
                "Значение настройки MailChecker:PollInterval должно быть положительным, например '00:01:00'.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Imap.Host),
                "Значение настройки MailChecker:Imap:Host обязательно.")
            .Validate(
                options => options.Imap.Port is > 0 and <= 65535,
                "Значение настройки MailChecker:Imap:Port должно быть в диапазоне 1..65535.")
            .Validate(
                options => !options.Imap.UseTlsChannelBinding || options.Imap.UseSsl,
                "Привязка к каналу TLS (MailChecker:Imap:UseTlsChannelBinding) " +
                "требует MailChecker:Imap:UseSsl = true.")
            .Validate(
                options => Enum.IsDefined(options.Imap.Authentication),
                "Значение настройки MailChecker:Imap:Authentication должно быть одним из: " +
                "Password, Ntlm, Gssapi.")
            .Validate(
                options => options.Imap.Authentication != ImapAuthenticationMethod.Password
                    || !string.IsNullOrWhiteSpace(options.Imap.Username),
                "Значение настройки MailChecker:Imap:Username обязательно, " +
                "если MailChecker:Imap:Authentication = Password.")
            .Validate(
                options => ImapServerCertificateValidator.HasTrustedRootFile(options.Imap),
                "Для режима MailChecker:Imap:CertificateTrust=CustomRoot " +
                "задайте существующий файл MailChecker:Imap:CertificateAuthorityPath.")
            .ValidateOnStart();

        // Службе параметры нужны напрямую, поэтому регистрируем и сам объект параметров.
        services.TryAddSingleton(provider =>
            provider.GetRequiredService<IOptions<MailCheckerOptions>>().Value);

        services
            .AddOptions<NtfyNotificationOptions>()
            .Bind(configuration.GetSection(NtfyNotificationOptions.SectionName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Topic),
                "Значение настройки Ntfy:Topic обязательно.")
            .ValidateOnStart();

        services.TryAddSingleton(provider =>
            provider.GetRequiredService<IOptions<NtfyNotificationOptions>>().Value);

        // NtfyClient читает BaseUrl, Token и Timeout из той же секции "Ntfy".
        services.AddNtfyClient(configuration, NtfyClientOptions.DefaultSectionName);

        services.TryAddSingleton<SeenStateStore>();
        services.TryAddSingleton<ImapServerCertificateValidator>();
        services.TryAddSingleton<MailCheckerService>();
        services.AddHostedService(provider => provider.GetRequiredService<MailCheckerService>());

        return services;
    }
}
