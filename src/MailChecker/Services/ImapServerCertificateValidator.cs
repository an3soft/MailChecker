using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using MailChecker.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailChecker.Services;

/// <summary>
/// Создаёт обработчик проверки сертификата IMAP-сервера с учётом режима доверия
/// из <see cref="ImapOptions.CertificateTrust"/>.
/// </summary>
/// <remarks>
/// Обработчик передаётся в <c>MailKit</c> через
/// <see cref="MailKit.MailService.ServerCertificateValidationCallback"/>.
/// </remarks>
public sealed class ImapServerCertificateValidator : IDisposable
{
    private readonly ImapCertificateTrust _trust;
    private readonly X509Certificate2Collection _trustedRoots;
    private readonly ILogger<ImapServerCertificateValidator> _logger;

    // Обработчик вызывается на каждое подключение (раз в интервал опроса), поэтому
    // предупреждения дедуплицируются: одно сообщение на сертификат или набор ошибок.
    private readonly ConcurrentDictionary<string, bool> _reportedWarnings = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>
    /// Создаёт обработчик и загружает доверенные корневые сертификаты для режима
    /// <see cref="ImapCertificateTrust.CustomRoot"/>.
    /// </summary>
    /// <param name="options">Параметры IMAP.</param>
    /// <param name="logger">Журнал.</param>
    /// <exception cref="InvalidOperationException">
    /// Для режима <see cref="ImapCertificateTrust.CustomRoot"/> не задан или не читается файл
    /// корневого сертификата.
    /// </exception>
    public ImapServerCertificateValidator(
        IOptions<MailCheckerOptions> options,
        ILogger<ImapServerCertificateValidator> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;

        var imap = options.Value.Imap;
        _trust = imap.CertificateTrust;
        _trustedRoots = new X509Certificate2Collection();

        if (_trust != ImapCertificateTrust.CustomRoot)
        {
            return;
        }

        var path = imap.CertificateAuthorityPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException(
                "Для режима MailChecker:Imap:CertificateTrust=CustomRoot необходимо задать " +
                "MailChecker:Imap:CertificateAuthorityPath.");
        }

        var resolvedPath = ResolvePath(path);
        if (!File.Exists(resolvedPath))
        {
            throw new InvalidOperationException(
                $"Файл корневого сертификата не найден: '{resolvedPath}'.");
        }

        LoadTrustedRoots(resolvedPath);
        if (_trustedRoots.Count == 0)
        {
            throw new InvalidOperationException(
                $"В файле '{path}' не найдено ни одного сертификата.");
        }

        _logger.LogInformation(
            "Доверие IMAP-сертификату: собственный корень '{Path}' ({Count} сертификат(ов)).",
            resolvedPath,
            _trustedRoots.Count);
    }

    /// <summary>
    /// Проверяет, что для режима <see cref="ImapCertificateTrust.CustomRoot"/> задан
    /// существующий файл корневого сертификата.
    /// </summary>
    /// <param name="imap">Параметры IMAP.</param>
    /// <returns><see langword="true"/>, если файл доступен или режим его не требует.</returns>
    public static bool HasTrustedRootFile(ImapOptions imap)
    {
        ArgumentNullException.ThrowIfNull(imap);

        if (imap.CertificateTrust != ImapCertificateTrust.CustomRoot)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(imap.CertificateAuthorityPath)
            && File.Exists(ResolvePath(imap.CertificateAuthorityPath));
    }

    /// <summary>
    /// Разрешает относительный путь к файлу сертификата от каталога приложения.
    /// </summary>
    /// <param name="path">Настроенный путь.</param>
    /// <returns>Абсолютный путь.</returns>
    public static string ResolvePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
    }

    /// <summary>
    /// Возвращает обработчик проверки сертификата для настроенного режима доверия.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> для системного хранилища доверия — MailKit применит проверку
    /// по умолчанию; иначе собственная реализация.
    /// </returns>
    public RemoteCertificateValidationCallback? CreateCallback() => _trust switch
    {
        ImapCertificateTrust.CustomRoot => ValidateAgainstCustomRoot,
        ImapCertificateTrust.AcceptAny => AcceptAnyCertificate,
        _ => null
    };

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var root in _trustedRoots)
        {
            root.Dispose();
        }

        _trustedRoots.Clear();
        _reportedWarnings.Clear();
    }

    // Приём любого сертификата — осознанный выбор пользователя (внутренний сервер, стенд).
    // Это не ошибка конфигурации, поэтому правило подавлено точечно, а не на весь проект.
#pragma warning disable S4830 // Server certificates should be verified during SSL/TLS connections
    private bool AcceptAnyCertificate(
        object? sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        LogCertificate(certificate, sslPolicyErrors, accepted: true);

        var thumbprint = certificate?.GetCertHashString() ?? "(сертификат не предъявлен)";

        WarnOnce(
            "accept-any:" + thumbprint,
            "Проверка сертификата IMAP-сервера отключена (CertificateTrust=AcceptAny): " +
            "соединение уязвимо к подмене сервера. Отпечаток: {Thumbprint}.",
            thumbprint);

        return true;
    }
#pragma warning restore S4830

    private bool ValidateAgainstCustomRoot(
        object? sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null)
        {
            WarnOnce(
                "no-certificate",
                "IMAP-сервер не предъявил сертификат.");

            return false;
        }

        // Имя хоста проверяем по результату стандартной проверки: собственный корень
        // не должен разрешать подключение к чужому серверу.
        var nameErrors = sslPolicyErrors &
            (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable);
        if (nameErrors != SslPolicyErrors.None)
        {
            _logger.LogWarning(
                "Сертификат IMAP-сервера не соответствует имени хоста: {Errors}.",
                nameErrors);
            return false;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var customChain = new X509Chain();
        var policy = customChain.ChainPolicy;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.DisableCertificateDownloads = true;
        policy.CustomTrustStore.AddRange(_trustedRoots);

        // Промежуточные сертификаты, присланные сервером, нужны для достройки цепочки.
        if (chain is not null)
        {
            for (var index = 1; index < chain.ChainElements.Count; index++)
            {
                policy.ExtraStore.Add(chain.ChainElements[index].Certificate);
            }
        }

        if (customChain.Build(leaf))
        {
            LogCertificate(certificate, sslPolicyErrors, accepted: true);
            return true;
        }

        var failures = customChain.ChainStatus
            .Select(status => status.Status)
            .Where(status => status != X509ChainStatusFlags.NoError)
            .Distinct()
            .ToList();

        var errors = failures.Count == 0 ? "нет" : string.Join(", ", failures);
        var thumbprint = certificate.GetCertHashString();

        LogCertificate(certificate, sslPolicyErrors, accepted: false);

        WarnOnce(
            $"custom-root:{thumbprint}:{errors}",
            "Сертификат IMAP-сервера не прошёл проверку по собственному корню. Ошибки: {Errors}.",
            errors);

        return false;
    }

    /// <summary>
    /// Пишет один раз на сертификат, что именно предъявил сервер: subject, издателя,
    /// срок действия и отпечаток. Это нужно, чтобы отличить сертификат Exchange от
    /// подмены на прокси или антивирусе, не открывая отдельный openssl.
    /// </summary>
    /// <param name="certificate">Сертификат сервера.</param>
    /// <param name="sslPolicyErrors">Ошибки системной проверки цепочки.</param>
    /// <param name="accepted">Принят ли сертификат настроенным режимом доверия.</param>
    private void LogCertificate(X509Certificate? certificate, SslPolicyErrors sslPolicyErrors, bool accepted)
    {
        if (certificate is null)
        {
            WarnOnce("no-certificate", "IMAP-сервер не предъявил сертификат.");
            return;
        }

        var thumbprint = certificate.GetCertHashString();
        if (!_reportedWarnings.TryAdd($"certificate:{thumbprint}:{sslPolicyErrors}:{accepted}", true))
        {
            return;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());

        _logger.LogInformation(
            "Сертификат IMAP-сервера: {Subject}; издатель: {Issuer}; действует до {NotAfter:yyyy-MM-dd}; " +
            "отпечаток {Thumbprint}; ошибки системной проверки: {Errors}; режим доверия: {Trust}; принят: {Accepted}.",
            leaf.Subject,
            leaf.Issuer,
            leaf.NotAfter,
            thumbprint,
            sslPolicyErrors == SslPolicyErrors.None ? "нет" : sslPolicyErrors.ToString(),
            _trust,
            accepted ? "да" : "нет");
    }

    /// <summary>
    /// Пишет предупреждение только при первом появлении ключа: повторные вызовы
    /// с тем же сертификатом уходят в отладочный журнал, чтобы не засорять консоль.
    /// </summary>
    /// <param name="key">Ключ дедупликации.</param>
    /// <param name="message">Шаблон сообщения.</param>
    /// <param name="arguments">Аргументы сообщения.</param>
    private void WarnOnce(string key, string message, params object?[] arguments)
    {
        if (_reportedWarnings.TryAdd(key, true))
        {
            _logger.LogWarning(message, arguments);
            return;
        }

        _logger.LogDebug(message, arguments);
    }

    private void LoadTrustedRoots(string path)
    {
        // PEM может содержать несколько блоков -----BEGIN CERTIFICATE-----.
        var text = File.ReadAllText(path);
        if (text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
        {
            _trustedRoots.ImportFromPem(text);
            return;
        }

        // Иначе — один DER-кодированный .cer/.crt.
        _trustedRoots.Add(X509CertificateLoader.LoadCertificateFromFile(path));
    }
}
