using MailChecker.Configuration;
using MailKit;
using MailKit.Net.Imap;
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
    private readonly ILogger<MailCheckerService> _logger;

    /// <summary>
    /// Создаёт службу проверки почты.
    /// </summary>
    public MailCheckerService(
        IOptions<MailCheckerOptions> options,
        IOptions<NtfyNotificationOptions> ntfy,
        INtfyClient ntfyClient,
        SeenStateStore stateStore,
        ILogger<MailCheckerService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ntfy);
        ArgumentNullException.ThrowIfNull(ntfyClient);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _ntfy = ntfy.Value;
        _ntfyClient = ntfyClient;
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "MailChecker запущен; интервал проверки: {Interval}, ящик: {Folder}.",
            _options.PollInterval,
            _options.Imap.Folder);

        using var timer = new PeriodicTimer(_options.PollInterval);
        await CheckOnceAsync(stoppingToken);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CheckOnceAsync(stoppingToken);
        }
    }

    /// <summary>
    /// Выполняет одну проверку почтового ящика: ищет письма за текущее число,
    /// получает их заголовки и отправляет уведомления о письмах, которых ещё не было.
    /// </summary>
    public async Task CheckOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var imap = _options.Imap;
            using var client = new ImapClient();

            _logger.LogDebug("Подключение к IMAP-серверу {Host}:{Port}...", imap.Host, imap.Port);
            var socketOptions = imap.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.None;
            await client.ConnectAsync(imap.Host, imap.Port, socketOptions, cancellationToken);
            await client.AuthenticateAsync(imap.Username, imap.Password, cancellationToken);

            var folder = await client.GetFolderAsync(imap.Folder, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

            var today = GetTodayDate(imap.TimeZoneId);

            // SearchOptions.None: нужны только UID найденных писем. ESEARCH (All/Count/Min/Max)
            // поддерживают не все серверы, а диапазон ограничен текущим числом.
            var results = await folder.SearchAsync(
                SearchOptions.None,
                SearchQuery.DeliveredOn(today),
                cancellationToken);

            _logger.LogDebug(
                "Писем за {Date}: {Count}.",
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

            var state = await _stateStore.LoadAsync(cancellationToken);
            var todayText = today.ToString("yyyy-MM-dd");
            if (state.Date != todayText || state.UidValidity != folder.UidValidity)
            {
                state = new SeenState { Date = todayText, UidValidity = folder.UidValidity };
            }

            var newMessages = summaries
                .Where(s => s.UniqueId.IsValid && !state.SeenUids.Contains(s.UniqueId.Id))
                .OrderBy(s => s.UniqueId.Id)
                .ToList();

            if (newMessages.Count == 0)
            {
                _logger.LogDebug("Новых писем нет.");
                return;
            }

            _logger.LogInformation("Обнаружено новых писем: {Count}.", newMessages.Count);
            foreach (var summary in newMessages)
            {
                var brief = CreateBrief(summary);
                await PublishNotificationAsync(brief, cancellationToken);

                // Состояние сохраняется после каждого письма: сбой отправки следующего
                // уведомления не приведёт к повторным уведомлениям об уже отправленных.
                state.SeenUids.Add(summary.UniqueId.Id);
                await _stateStore.SaveAsync(state, cancellationToken);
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

    private static EmailBrief CreateBrief(IMessageSummary summary)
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

        return new EmailBrief(from, receivedAt, subject, summary.PreviewText);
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
