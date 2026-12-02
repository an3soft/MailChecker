using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MailChecker.Tests.Infrastructure;

/// <summary>Письмо, которое отдаёт фейковый IMAP-сервер.</summary>
/// <param name="Uid">UID письма.</param>
/// <param name="FromName">Отображаемое имя отправителя.</param>
/// <param name="FromAddress">Адрес отправителя.</param>
/// <param name="Subject">Тема письма (может быть на русском).</param>
/// <param name="Date">Момент получения письма.</param>
/// <param name="Preview">Краткое содержание письма.</param>
public sealed record FakeImapMessage(
    uint Uid,
    string FromName,
    string FromAddress,
    string Subject,
    DateTimeOffset Date,
    string Preview);

/// <summary>
/// Минимальный IMAP-сервер для тестов: <c>LOGIN</c>, <c>EXAMINE</c>/<c>SELECT</c>,
/// <c>UID SEARCH</c> (с фильтром по дате <c>ON</c>) и <c>UID FETCH</c>
/// (<c>UID ENVELOPE FLAGS INTERNALDATE PREVIEW</c>).
/// </summary>
public sealed class FakeImapServer : IAsyncDisposable
{
    private const string BaseCapabilities = "IMAP4rev1 UIDPLUS";

    private readonly TcpListener _listener;
    private readonly object _sync = new();
    private readonly List<FakeImapMessage> _messages;
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly uint _uidValidity;
    private readonly bool _supportsPreview;

    /// <summary>Создаёт сервер с заданным UIDVALIDITY и набором писем.</summary>
    /// <param name="uidValidity">Значение UIDVALIDITY ящика.</param>
    /// <param name="messages">Начальный набор писем.</param>
    /// <param name="supportsPreview">
    /// <see langword="true"/> — сервер объявляет расширение PREVIEW и отдаёт превью одним запросом;
    /// <see langword="false"/> — MailKit вынужден запрашивать BODYSTRUCTURE и читать начало текстовой части.
    /// </param>
    public FakeImapServer(
        uint uidValidity,
        IEnumerable<FakeImapMessage> messages,
        bool supportsPreview = true)
    {
        ArgumentNullException.ThrowIfNull(messages);

        _supportsPreview = supportsPreview;
        Capabilities = supportsPreview ? BaseCapabilities + " PREVIEW" : BaseCapabilities;
        _uidValidity = uidValidity;
        _messages = messages.OrderBy(message => message.Uid).ToList();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Строка возможностей, объявляемая сервером.</summary>
    public string Capabilities { get; }

    /// <summary>Порт прослушивания.</summary>
    public int Port { get; }

    /// <summary>Добавляет письмо в ящик (имитация только что пришедшего письма).</summary>
    public void AddMessage(FakeImapMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_sync)
        {
            _messages.Add(message);
        }
    }

    /// <summary>Снимок текущего набора писем, упорядоченный по UID.</summary>
    private List<FakeImapMessage> Snapshot()
    {
        lock (_sync)
        {
            return _messages.OrderBy(message => message.Uid).ToList();
        }
    }

    /// <summary>Все полученные командные строки.</summary>
    public IReadOnlyList<string> Commands => _commands.ToArray();

    /// <summary>Команда поиска писем, полученная сервером.</summary>
    public string? SearchCommand => Commands.FirstOrDefault(
        command => command.Contains("SEARCH", StringComparison.OrdinalIgnoreCase));

    /// <summary>Команда выборки заголовков, полученная сервером.</summary>
    public string? FetchCommand => Commands.FirstOrDefault(
        command => command.Contains("FETCH", StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();

        try
        {
            await _acceptLoop;
        }
        catch (OperationCanceledException)
        {
            // Ожидаемое завершение.
        }

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using var clientScope = client;
        client.NoDelay = true;

        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\r\n"
        };

        await writer.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] FakeIMAP ready");

        while (!_cts.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                return;
            }

            if (line is null)
            {
                return;
            }

            if (line.Length == 0)
            {
                continue;
            }

            _commands.Enqueue(line);
            if (!await ExecuteCommandAsync(writer, line))
            {
                return;
            }
        }
    }

    private async Task<bool> ExecuteCommandAsync(StreamWriter writer, string line)
    {
        var (tag, command, rest) = Split(line);

        switch (command)
        {
            case "CAPABILITY":
                await writer.WriteLineAsync($"* CAPABILITY {Capabilities}");
                await OkAsync(writer, tag, "CAPABILITY completed");
                break;

            case "LOGIN":
                await OkAsync(writer, tag, $"[CAPABILITY {Capabilities}] LOGIN completed");
                break;

            case "LIST":
                await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" \"INBOX\"");
                await OkAsync(writer, tag, "LIST completed");
                break;

            case "EXAMINE":
            case "SELECT":
                await WriteFolderStatusAsync(writer);
                await OkAsync(writer, tag, command == "EXAMINE" ? "[READ-ONLY] EXAMINE completed" : "[READ-WRITE] SELECT completed");
                break;

            case "UID":
                await ExecuteUidCommandAsync(writer, tag, rest);
                break;

            case "NOOP":
                await OkAsync(writer, tag, "NOOP completed");
                break;

            case "CLOSE":
                await OkAsync(writer, tag, "CLOSE completed");
                break;

            case "LOGOUT":
                await writer.WriteLineAsync("* BYE Logging out");
                await OkAsync(writer, tag, "LOGOUT completed");
                return false;

            default:
                await OkAsync(writer, tag, $"{command} completed");
                break;
        }

        return true;
    }

    private async Task ExecuteUidCommandAsync(StreamWriter writer, string tag, string rest)
    {
        var space = rest.IndexOf(' ');
        var subCommand = space < 0 ? rest : rest[..space];
        var arguments = space < 0 ? string.Empty : rest[(space + 1)..];

        switch (subCommand.ToUpperInvariant())
        {
            case "SEARCH":
                var snapshot = Snapshot();
                var uids = string.Join(' ', snapshot.Where(MatchesSearch).Select(message => message.Uid));
                await writer.WriteLineAsync($"* SEARCH {uids}".TrimEnd());
                await OkAsync(writer, tag, "UID SEARCH completed");
                break;

            case "FETCH":
                var setEnd = arguments.IndexOf(' ');
                var set = setEnd < 0 ? arguments : arguments[..setEnd];
                var items = setEnd < 0 ? string.Empty : arguments[(setEnd + 1)..];
                var requested = new HashSet<uint>(ExpandUidSet(set));
                var messages = Snapshot();

                for (var index = 0; index < messages.Count; index++)
                {
                    var message = messages[index];
                    if (requested.Contains(message.Uid))
                    {
                        await WriteFetchResponseAsync(writer, index + 1, message, items);
                    }
                }

                await OkAsync(writer, tag, "UID FETCH completed");
                break;

            default:
                await OkAsync(writer, tag, $"UID {subCommand} completed");
                break;
        }
    }

    private bool MatchesSearch(FakeImapMessage message)
    {
        var search = SearchCommand;
        if (search is null)
        {
            return true;
        }

        // Поддерживаем только ключ ON: приложение запрашивает письма за текущее число.
        var marker = search.IndexOf(" ON ", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return true;
        }

        var value = search[(marker + 4)..].Trim().Trim('"');
        var end = value.IndexOf(' ');
        if (end > 0)
        {
            value = value[..end];
        }

        return DateTime.TryParseExact(
            value,
            "d-MMM-yyyy",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date) && message.Date.Date == date.Date;
    }

    private async Task WriteFolderStatusAsync(StreamWriter writer)
    {
        await writer.WriteLineAsync("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)");
        await writer.WriteLineAsync("* OK [PERMANENTFLAGS ()] Read-only mailbox");
        await writer.WriteLineAsync($"* {Snapshot().Count} EXISTS");
        await writer.WriteLineAsync("* 0 RECENT");
        await writer.WriteLineAsync($"* OK [UIDVALIDITY {_uidValidity}] UIDs valid");
        await writer.WriteLineAsync($"* OK [UIDNEXT {Snapshot().Count + 1}] Predicted next UID");
    }

    /// <summary>
    /// Отвечает на FETCH ровно теми элементами, которые запросил клиент: так проверяется,
    /// что приложение не запрашивает тело письма и вложения.
    /// </summary>
    private async Task WriteFetchResponseAsync(
        StreamWriter writer,
        int index,
        FakeImapMessage message,
        string items)
    {
        var tokens = new List<string>();

        if (Contains(items, "UID"))
        {
            tokens.Add(string.Create(CultureInfo.InvariantCulture, $"UID {message.Uid}"));
        }

        if (Contains(items, "ENVELOPE"))
        {
            tokens.Add($"ENVELOPE {FormatEnvelope(message)}");
        }

        if (Contains(items, "FLAGS"))
        {
            tokens.Add("FLAGS (\\Seen)");
        }

        if (Contains(items, "INTERNALDATE"))
        {
            tokens.Add(string.Create(CultureInfo.InvariantCulture, $"INTERNALDATE \"{FormatInternalDate(message.Date)}\""));
        }

        if (Contains(items, "RFC822.SIZE"))
        {
            tokens.Add(string.Create(CultureInfo.InvariantCulture, $"RFC822.SIZE {Encoding.UTF8.GetByteCount(message.Preview)}"));
        }

        if (Contains(items, "BODYSTRUCTURE"))
        {
            var size = Encoding.UTF8.GetByteCount(message.Preview);
            tokens.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"UTF-8\") NIL NIL \"7BIT\" {size} 1 NIL NIL NIL NIL)"));
        }

        if (_supportsPreview && Contains(items, "PREVIEW"))
        {
            tokens.Add($"PREVIEW {Quote(message.Preview)}");
        }

        var part = ExtractBodyPart(items);
        if (part is not null)
        {
            // Частичное чтение текстовой части: тело вложения не запрашивается, только начало текста.
            var bytes = Encoding.UTF8.GetBytes(message.Preview);
            var head = string.Create(
                CultureInfo.InvariantCulture,
                $"* {index} FETCH (BODY[{part}]<0> {{{bytes.Length}}}\r\n");

            await writer.WriteAsync(head);
            await writer.WriteAsync(message.Preview);
            await writer.WriteAsync(")\r\n");
            await writer.FlushAsync();
            return;
        }

        await writer.WriteLineAsync(
            string.Create(CultureInfo.InvariantCulture, $"* {index} FETCH ({string.Join(' ', tokens)})"));
    }

    private static bool Contains(string items, string name) =>
        items.Contains(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Извлекает имя части из <c>BODY.PEEK[1]&lt;0.512&gt;</c>.</summary>
    private static string? ExtractBodyPart(string items)
    {
        const string marker = "BODY.PEEK[";
        var start = items.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = items.IndexOf(']', start);
        return end <= start ? null : items[start..end];
    }

    private static string FormatEnvelope(FakeImapMessage message)
    {
        var address = FormatAddress(message.FromName, message.FromAddress);
        var recipient = FormatAddress("User", "user@example.com");
        var subject = string.IsNullOrEmpty(message.Subject) ? "NIL" : EncodeHeaderValue(message.Subject);
        var date = message.Date.ToString("ddd, d MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"({Quote(date)} {subject} ({address}) ({address}) ({address}) ({recipient}) NIL NIL NIL \"<msg{message.Uid}@example.com>\")");
    }

    private static string FormatAddress(string name, string address)
    {
        var at = address.IndexOf('@');
        var mailbox = at < 0 ? address : address[..at];
        var host = at < 0 ? "example.com" : address[(at + 1)..];
        var encodedName = string.IsNullOrEmpty(name) ? "NIL" : EncodeHeaderValue(name);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"({encodedName} NIL {Quote(mailbox)} {Quote(host)})");
    }

    private static string FormatInternalDate(DateTimeOffset value)
    {
        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var date = value.ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        var zone = string.Create(CultureInfo.InvariantCulture, $"{sign}{Math.Abs(offset.Hours):00}{Math.Abs(offset.Minutes):00}");
        return $"{date} {zone}";
    }

    /// <summary>Кодирует не-ASCII значение как RFC 2047 encoded-word, как это делают реальные серверы.</summary>
    private static string EncodeHeaderValue(string value)
    {
        if (value.All(character => character < 128))
        {
            return Quote(value);
        }

        return Quote("=?utf-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=");
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static async Task OkAsync(StreamWriter writer, string tag, string text) =>
        await writer.WriteLineAsync($"{tag} OK {text}");

    private static (string Tag, string Command, string Arguments) Split(string line)
    {
        var firstSpace = line.IndexOf(' ');
        if (firstSpace < 0)
        {
            return (line, string.Empty, string.Empty);
        }

        var tag = line[..firstSpace];
        var rest = line[(firstSpace + 1)..];
        var secondSpace = rest.IndexOf(' ');

        return secondSpace < 0
            ? (tag, rest.ToUpperInvariant(), string.Empty)
            : (tag, rest[..secondSpace].ToUpperInvariant(), rest[(secondSpace + 1)..]);
    }

    private static IEnumerable<uint> ExpandUidSet(string set)
    {
        foreach (var part in set.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split(':');
            if (range.Length == 1 && uint.TryParse(range[0], CultureInfo.InvariantCulture, out var single))
            {
                yield return single;
                continue;
            }

            if (range.Length != 2 ||
                !uint.TryParse(range[0], CultureInfo.InvariantCulture, out var from))
            {
                continue;
            }

            if (range[1] == "*")
            {
                // Открытый диапазон: сервер вернёт письма начиная с from.
                yield return from;
                continue;
            }

            if (uint.TryParse(range[1], CultureInfo.InvariantCulture, out var to))
            {
                for (var uid = from; uid <= to; uid++)
                {
                    yield return uid;
                }
            }
        }
    }
}
