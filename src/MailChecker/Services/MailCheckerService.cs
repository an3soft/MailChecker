using MailChecker.Configuration;
using MailKit;
using MailKit.Net.Imap;
using System.Security.Authentication.ExtendedProtection;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ntfy.Client.Abstractions;
using Ntfy.Client.Models;

namespace MailChecker.Services;

/// <summary>
/// Фоновая служба: периодически подключается к IMAP-серверу, получает заголовки писем
/// за текущее число (краткий просмотр без вложений) и уведомляет о новых письмах через ntfy.
/// </summary>
public sealed class MailCheckerService : BackgroundService
{
    private readonly MailCheckerOptions _options;
    private readonly NtfyNotificationOptions _ntfy;
    private readonly INtfyClient _ntfyClient;
    private readonly SeenStateStore _stateStore;
    private readonly ImapServerCertificateValidator _certificateValidator;
    private readonly ILogger<MailCheckerService> _logger;

    /// <summary>
    /// Создаёт службу проверки почты.
    /// </summary>
    public MailCheckerService(
        IOptions<MailCheckerOptions> options,
        IOptions<NtfyNotificationOptions> ntfy,
        INtfyClient ntfyClient,
        SeenStateStore stateStore,
        ImapServerCertificateValidator certificateValidator,
        ILogger<MailCheckerService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ntfy);
        ArgumentNullException.ThrowIfNull(ntfyClient);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(certificateValidator);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _ntfy = ntfy.Value;
        _ntfyClient = ntfyClient;
        _stateStore = stateStore;
        _certificateValidator = certificateValidator;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "MailChecker запущен; интервал проверки: {Interval}, ящик: {Folder}, подпапки: {IncludeSubfolders}.",
            _options.PollInterval,
            _options.Imap.Folder,
            _options.Imap.IncludeSubfolders ? "да" : "нет");

        using var timer = new PeriodicTimer(_options.PollInterval);
        await CheckOnceAsync(stoppingToken);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CheckOnceAsync(stoppingToken);
        }
    }

    /// <summary>
    /// Выполняет одну проверку почтового ящика (и, если включено, его подпапок): ищет письма
    /// за текущее число, получает их заголовки и отправляет уведомления о письмах, которых ещё не было.
    /// </summary>
    public async Task CheckOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var imap = _options.Imap;
            using var protocolLogger = CreateProtocolLogger(imap);
            using var client = protocolLogger is null ? new ImapClient() : new ImapClient(protocolLogger);

            // Обработчик должен быть установлен до Connect: им проверяется сертификат сервера.
            client.ServerCertificateValidationCallback = _certificateValidator.CreateCallback();

            _logger.LogDebug("Подключение к IMAP-серверу {Host}:{Port}...", imap.Host, imap.Port);
            var socketOptions = imap.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.None;
            await client.ConnectAsync(imap.Host, imap.Port, socketOptions, cancellationToken);

            await AuthenticateAsync(client, imap, cancellationToken);

            var today = GetTodayDate(imap.TimeZoneId);
            var state = await _stateStore.LoadAsync(cancellationToken);

            // Message-Id, о которых уведомили в этом проходе: одно письмо может лежать
            // в нескольких папках (копия, перемещение), уведомление должно быть одно.
            var notifiedMessageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var folder in await ResolveFoldersAsync(client, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    await CheckFolderAsync(folder, today, state, notifiedMessageIds, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Недоступная или невыбираемая папка не должна прерывать проверку остальных.
                    _logger.LogError(ex, "Ошибка при проверке папки '{Folder}'.", folder.FullName);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Штатная остановка службы.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка при проверке почтового ящика.");
        }
    }

    /// <summary>
    /// Аутентифицируется выбранным способом и дополняет ошибку диагностикой:
    /// список механизмов сервера и подсказку, где смотреть обмен.
    /// </summary>
    /// <param name="client">Подключённый клиент.</param>
    /// <param name="imap">Параметры IMAP.</param>
    /// <param name="cancellationToken">Отмена операции.</param>
    /// <exception cref="AuthenticationException">
    /// Сервер отклонил аутентификацию; исходная ошибка вложена.
    /// </exception>
    private async Task AuthenticateAsync(
        ImapClient client,
        ImapOptions imap,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug(
            "Сервер {Host} объявляет механизмы аутентификации: {Mechanisms}.",
            imap.Host,
            FormatMechanisms(client.AuthenticationMechanisms));

        var mechanism = CreateSaslMechanism(imap);
        var credentials = DescribeCredentials(imap);

        try
        {
            if (mechanism is null)
            {
                await client.AuthenticateAsync(imap.Username, imap.Password, cancellationToken);
                return;
            }

            if (!client.AuthenticationMechanisms.Contains(mechanism.MechanismName))
            {
                _logger.LogWarning(
                    "Сервер не объявляет механизм {Mechanism}; доступны: {Mechanisms}. " +
                    "Проверьте MailChecker:Imap:Authentication.",
                    mechanism.MechanismName,
                    FormatMechanisms(client.AuthenticationMechanisms));
            }

            if (string.IsNullOrWhiteSpace(imap.Username) && IsLocalAccount())
            {
                _logger.LogWarning(
                    "Приложение запущено под локальной учётной записью {Identity}: NTLM/Kerberos " +
                    "к доменному серверу, скорее всего, не пройдёт. Укажите " +
                    "MailChecker:Imap:Username в формате ДОМЕН\\пользователь.",
                    credentials);
            }

            if (mechanism is SaslMechanismNegotiateBase negotiate && !string.IsNullOrEmpty(negotiate.ServicePrincipalName))
            {
                _logger.LogInformation(
                    "Участник службы (SPN) в токене: {Spn}; регистрацию проверяет setspn -Q.",
                    negotiate.ServicePrincipalName);
            }

            _logger.LogInformation(
                "Аутентификация по механизму {Mechanism}; учётные данные: {Credentials}; " +
                "привязка к каналу TLS: {ChannelBinding}.",
                mechanism.MechanismName,
                credentials,
                imap.UseTlsChannelBinding ? "да" : "нет");

            await client.AuthenticateAsync(mechanism, cancellationToken);
        }
        catch (AuthenticationException ex)
        {
            var hint = BuildAuthenticationHint(imap.Authentication);

            throw new AuthenticationException(
                $"{ex.Message} Способ входа: {imap.Authentication}. Учётные данные: {credentials}. " +
                $"Механизмы сервера: {FormatMechanisms(client.AuthenticationMechanisms)}.{hint} " +
                "Проверьте учётные данные и права на ящик; подробный обмен — в журнале протокола " +
                "(MailChecker:Imap:ProtocolLogPath).",
                ex);
        }
    }

    /// <summary>
    /// Описывает учётные данные для журнала: явные из настроек либо текущего пользователя
    /// (пароль не выводится никогда).
    /// </summary>
    /// <param name="imap">Параметры IMAP.</param>
    /// <returns>Описание учётных данных.</returns>
    public static string DescribeCredentials(ImapOptions imap)
    {
        ArgumentNullException.ThrowIfNull(imap);

        return string.IsNullOrWhiteSpace(imap.Username)
            ? $"текущего пользователя ({Environment.UserDomainName}\\{Environment.UserName})"
            : $"из настроек ({imap.Username})";
    }

    /// <summary>
    /// Определяет, работает ли приложение под локальной учётной записью (домен совпадает
    /// с именем машины), а не под доменной.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> для локальной учётной записи Windows; в остальных случаях
    /// и на других платформах — <see langword="false"/>.
    /// </returns>
    public static bool IsLocalAccount() =>
        OperatingSystem.IsWindows()
        && IsLocalAccount(Environment.UserDomainName, Environment.MachineName);

    /// <summary>
    /// Определяет, является ли учётная запись локальной по именам домена и машины.
    /// </summary>
    /// <param name="userDomainName">Домен учётной записи (<see cref="Environment.UserDomainName"/>).</param>
    /// <param name="machineName">Имя машины (<see cref="Environment.MachineName"/>).</param>
    /// <returns>
    /// <see langword="true"/>, если домен не пуст и совпадает с именем машины —
    /// типичный признак локальной учётной записи Windows.
    /// </returns>
    public static bool IsLocalAccount(string userDomainName, string machineName)
    {
        ArgumentNullException.ThrowIfNull(userDomainName);
        ArgumentNullException.ThrowIfNull(machineName);

        return userDomainName.Length > 0
            && string.Equals(userDomainName, machineName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Возвращает подсказку к ошибке аутентификации для выбранного способа входа.
    /// </summary>
    /// <param name="authentication">Способ аутентификации.</param>
    /// <returns>Текст подсказки; пустая строка, если подсказки нет.</returns>
    public static string BuildAuthenticationHint(ImapAuthenticationMethod authentication) => authentication switch
    {
        ImapAuthenticationMethod.Ntlm =>
            " Для NTLM логин обычно указывают в формате ДОМЕН\\пользователь. " +
            "Если Kerberos работает, а NTLM нет, учётная запись может входить в группу " +
            "Protected Users: контроллер домена запрещает таким учётным записям NTLM, " +
            "и сервер отвечает общим отказом.",
        ImapAuthenticationMethod.Gssapi =>
            " Для GSSAPI нужен действующий Kerberos-билет (klist) и доменная учётная запись; " +
            "проверьте регистрацию участника службы (setspn -L, klist get) и параметр " +
            "MailChecker:Imap:ServicePrincipalName — при неверном имени Kerberos-билет " +
            "не выдаётся, и Windows сообщает об ошибке так же. " +
            "Под локальной учётной записью укажите Username/Password явно " +
            "или используйте Authentication=Password.",
        _ => string.Empty
    };

    /// <summary>Форматирует список механизмов сервера для журнала.</summary>
    private static string FormatMechanisms(IReadOnlyCollection<string> mechanisms) =>
        mechanisms.Count == 0
            ? "(сервер не объявил ни одного)"
            : string.Join(", ", mechanisms.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Создаёт журнал протокола IMAP, если путь задан в настройках.
    /// </summary>
    /// <param name="imap">Параметры IMAP.</param>
    /// <returns>Журнал или <see langword="null"/>, если запись не настроена.</returns>
    private IProtocolLogger? CreateProtocolLogger(ImapOptions imap)
    {
        if (string.IsNullOrWhiteSpace(imap.ProtocolLogPath))
        {
            return null;
        }

        var path = Path.IsPathRooted(imap.ProtocolLogPath)
            ? imap.ProtocolLogPath
            : Path.Combine(AppContext.BaseDirectory, imap.ProtocolLogPath);

        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _logger.LogInformation(
                "Протокол IMAP пишется в файл {Path}; токены NTLM записываются разбором, без секретов.",
                path);
            return new ImapProtocolLogger(path, append: true, imap.UseTlsChannelBinding);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Не удалось открыть журнал протокола {Path}; продолжаем без него.", path);
            return null;
        }
    }

    /// <summary>
    /// Создаёт механизм SASL для выбранного способа аутентификации.
    /// </summary>
    /// <param name="imap">Параметры IMAP.</param>
    /// <returns>
    /// Механизм для <see cref="ImapAuthenticationMethod.Ntlm"/> и
    /// <see cref="ImapAuthenticationMethod.Gssapi"/>; <see langword="null"/> для
    /// <see cref="ImapAuthenticationMethod.Password"/> — тогда используется
    /// аутентификация по логину и паролю.
    /// </returns>
    public static SaslMechanism? CreateSaslMechanism(ImapOptions imap)
    {
        ArgumentNullException.ThrowIfNull(imap);

        return imap.Authentication switch
        {
            ImapAuthenticationMethod.Ntlm => CreateNtlmMechanism(imap),
            ImapAuthenticationMethod.Gssapi => CreateGssapiMechanism(imap),
            _ => null
        };
    }

    /// <summary>
    /// Создаёт механизм SASL NTLM: с учётными данными текущего пользователя, если логин
    /// не задан, иначе — с парой из настроек.
    /// </summary>
    /// <param name="imap">Параметры IMAP.</param>
    /// <returns>Готовый механизм аутентификации.</returns>
    public static SaslMechanismNtlmNative CreateNtlmMechanism(ImapOptions imap)
    {
        ArgumentNullException.ThrowIfNull(imap);

        var mechanism = string.IsNullOrWhiteSpace(imap.Username)
            ? new SaslMechanismNtlmNative()
            : new SaslMechanismNtlmNative(imap.Username, imap.Password);

        // Имя службы попадает в AV-пару MsvAvTargetName: Exchange с расширенной защитой
        // может сверять его при проверке подлинности.
        if (!string.IsNullOrWhiteSpace(imap.ServicePrincipalName))
        {
            mechanism.ServicePrincipalName = imap.ServicePrincipalName.Trim();
        }

        ApplyChannelBinding(mechanism, imap);

        return mechanism;
    }

    /// <summary>
    /// Создаёт механизм SASL GSSAPI (Kerberos) с именем участника службы <c>IMAP/&lt;хост&gt;</c>.
    /// </summary>
    /// <param name="imap">Параметры IMAP.</param>
    /// <returns>Готовый механизм аутентификации.</returns>
    /// <remarks>
    /// MailKit по умолчанию подставляет SPN <c>SMTPSVC/&lt;хост&gt;</c>, поэтому для IMAP
    /// имя участника задаётся явно.
    /// </remarks>
    public static SaslMechanismGssapi CreateGssapiMechanism(ImapOptions imap)
    {
        ArgumentNullException.ThrowIfNull(imap);

        var mechanism = string.IsNullOrWhiteSpace(imap.Username)
            ? new SaslMechanismGssapi()
            : new SaslMechanismGssapi(imap.Username, imap.Password);

        mechanism.ServicePrincipalName = string.IsNullOrWhiteSpace(imap.ServicePrincipalName)
            ? $"IMAP/{imap.Host}"
            : imap.ServicePrincipalName.Trim();
        ApplyChannelBinding(mechanism, imap);

        return mechanism;
    }

    /// <summary>
    /// Включает привязку к каналу TLS (<c>tls-server-end-point</c>), если она настроена.
    /// </summary>
    /// <param name="mechanism">Механизм SASL.</param>
    /// <param name="imap">Параметры IMAP.</param>
    private static void ApplyChannelBinding(SaslMechanismNegotiateBase mechanism, ImapOptions imap)
    {
        if (imap.UseTlsChannelBinding)
        {
            mechanism.DesiredChannelBinding = ChannelBindingKind.Endpoint;
        }
    }

    /// <summary>
    /// Возвращает корневой ящик и, если включён <see cref="ImapOptions.IncludeSubfolders"/>,
    /// все его подпапки на любую глубину. Невыбираемые и исключённые папки пропускаются.
    /// </summary>
    private async Task<List<IMailFolder>> ResolveFoldersAsync(
        ImapClient client,
        CancellationToken cancellationToken)
    {
        var imap = _options.Imap;
        var root = await client.GetFolderAsync(imap.Folder, cancellationToken);
        var folders = new List<IMailFolder> { root };

        if (imap.IncludeSubfolders)
        {
            await AddSubfoldersAsync(root, folders, cancellationToken);
        }

        return folders
            .Where(folder => !IsExcluded(folder, imap))
            .Where(folder => (folder.Attributes & FolderAttributes.NoSelect) == 0)
            .DistinctBy(folder => folder.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task AddSubfoldersAsync(
        IMailFolder parent,
        List<IMailFolder> folders,
        CancellationToken cancellationToken)
    {
        IList<IMailFolder> children;
        try
        {
            children = await parent.GetSubfoldersAsync(subscribedOnly: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Не удалось получить подпапки '{Folder}'; проверяется только она.",
                parent.FullName);
            return;
        }

        foreach (var child in children)
        {
            folders.Add(child);

            // Вложенность не ограничена: обходим дерево рекурсивно.
            await AddSubfoldersAsync(child, folders, cancellationToken);
        }
    }

    private bool IsExcluded(IMailFolder folder, ImapOptions imap)
    {
        var excluded = imap.ExcludedFolders.Exists(
            name => string.Equals(name?.Trim(), folder.FullName, StringComparison.OrdinalIgnoreCase));

        if (excluded)
        {
            _logger.LogDebug("Папка '{Folder}' исключена настройкой ExcludedFolders.", folder.FullName);
        }

        return excluded;
    }

    private async Task CheckFolderAsync(
        IMailFolder folder,
        DateTime today,
        SeenState state,
        HashSet<string> notifiedMessageIds,
        CancellationToken cancellationToken)
    {
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        try
        {
            // SearchOptions.None: нужны только UID найденных писем. ESEARCH (All/Count/Min/Max)
            // поддерживают не все серверы, а диапазон ограничен текущим числом.
            var results = await folder.SearchAsync(
                SearchOptions.None,
                SearchQuery.DeliveredOn(today),
                cancellationToken);

            _logger.LogDebug(
                "Папка '{Folder}': писем за {Date}: {Count}.",
                folder.FullName,
                today.ToString("yyyy-MM-dd"),
                results.Count);

            if (results.Count == 0)
            {
                return;
            }

            // Краткий просмотр: только заголовки (ENVELOPE), флаги, дата и текст-превью.
            // Полное письмо и вложения не загружаются.
            var request = new FetchRequest(
                MessageSummaryItems.UniqueId |
                MessageSummaryItems.Envelope |
                MessageSummaryItems.Flags |
                MessageSummaryItems.InternalDate |
                MessageSummaryItems.PreviewText);
            var summaries = await folder.FetchAsync(results.UniqueIds, request, cancellationToken);

            var folderState = state.GetOrCreate(
                folder.FullName,
                today.ToString("yyyy-MM-dd"),
                folder.UidValidity);

            var newMessages = summaries
                .Where(summary => summary.UniqueId.IsValid && !folderState.SeenUids.Contains(summary.UniqueId.Id))
                .OrderBy(summary => summary.UniqueId.Id)
                .ToList();

            if (newMessages.Count == 0)
            {
                _logger.LogDebug("Папка '{Folder}': новых писем нет.", folder.FullName);
                return;
            }

            _logger.LogInformation(
                "Папка '{Folder}': обнаружено новых писем: {Count}.",
                folder.FullName,
                newMessages.Count);

            foreach (var summary in newMessages)
            {
                var messageId = summary.Envelope?.MessageId;
                if (!string.IsNullOrWhiteSpace(messageId) && !notifiedMessageIds.Add(messageId))
                {
                    _logger.LogDebug(
                        "Письмо с Message-Id {MessageId} уже обработано в другой папке; пропуск.",
                        messageId);
                    folderState.SeenUids.Add(summary.UniqueId.Id);
                    continue;
                }

                var brief = CreateBrief(summary, folder.FullName);
                await PublishNotificationAsync(brief, cancellationToken);

                // Состояние сохраняется после каждого письма: сбой отправки следующего
                // уведомления не приведёт к повторным уведомлениям об уже отправленных.
                folderState.SeenUids.Add(summary.UniqueId.Id);
                await _stateStore.SaveAsync(state, cancellationToken);
            }
        }
        finally
        {
            // Закрытие без expunge: ящик открыт только на чтение.
            await folder.CloseAsync(expunge: false, cancellationToken);
        }
    }

    private async Task PublishNotificationAsync(EmailBrief brief, CancellationToken cancellationToken)
    {
        var message = new NtfyMessage
        {
            Topic = _ntfy.Topic,
            Title = _ntfy.Title,
            Message = MessageFormatter.ToMarkdown(brief),
            Priority = _ntfy.Priority,
            Tags = _ntfy.Tags.Count > 0 ? _ntfy.Tags : null,
            Markdown = true
        };

        var response = await _ntfyClient.PublishAsync(message, cancellationToken);
        _logger.LogInformation(
            "Уведомление {Id} отправлено в топик '{Topic}'.",
            response.Id,
            response.Topic);
    }

    private static EmailBrief CreateBrief(IMessageSummary summary, string folderName)
    {
        var envelope = summary.Envelope;
        var from = MessageFormatter.FormatSender(envelope?.From);
        var receivedAt = envelope?.Date ?? summary.InternalDate ?? DateTimeOffset.MinValue;

        var subject = envelope?.Subject;
        if (string.IsNullOrWhiteSpace(subject))
        {
            subject = summary.NormalizedSubject;
        }

        if (string.IsNullOrWhiteSpace(subject))
        {
            subject = "(без темы)";
        }

        return new EmailBrief(from, receivedAt, subject, summary.PreviewText, folderName);
    }

    private DateTime GetTodayDate(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return DateTime.Today;
        }

        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone).Date;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // Неизвестный часовой пояс не должен останавливать проверку: используем локальное число.
            _logger.LogWarning(
                ex,
                "Часовой пояс '{TimeZoneId}' не найден; используется локальное число {Date}.",
                timeZoneId,
                DateTime.Today);
            return DateTime.Today;
        }
    }
}
