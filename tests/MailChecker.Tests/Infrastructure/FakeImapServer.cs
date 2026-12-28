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
/// <param name="MessageId">Значение заголовка Message-Id (для проверки дедупликации между папками).</param>
/// <param name="Charset">
/// Кодировка темы, имени отправителя и текста письма, которую сервер объявляет в
/// <c>BODYSTRUCTURE</c> и RFC 2047; по умолчанию <c>utf-8</c>.
/// </param>
public sealed record FakeImapMessage(
    uint Uid,
    string FromName,
    string FromAddress,
    string Subject,
    DateTimeOffset Date,
    string Preview,
    string? MessageId = null,
    string Charset = "utf-8");

/// <summary>Папка фейкового IMAP-сервера.</summary>
/// <param name="Name">Полное имя папки, например <c>INBOX</c> или <c>INBOX/Проекты</c>.</param>
/// <param name="UidValidity">Значение UIDVALIDITY папки.</param>
/// <param name="Selectable">
/// <see langword="false"/> — папка объявляется в LIST как <c>\Noselect</c> и не выбирается
/// командой EXAMINE (так серверы представляют узлы иерархии).
/// </param>
/// <param name="Broken">
/// <see langword="true"/> — сервер отвечает отказом на EXAMINE, имитируя недоступную папку.
/// </param>
public sealed record FakeFolder(
    string Name,
    uint UidValidity,
    bool Selectable = true,
    bool Broken = false);

/// <summary>
/// Минимальный IMAP-сервер для тестов: <c>LOGIN</c>, <c>LIST</c> (с шаблонами),
/// <c>EXAMINE</c>/<c>SELECT</c>, <c>UID SEARCH</c> (ключ <c>ON</c>) и <c>UID FETCH</c>
/// (<c>UID ENVELOPE FLAGS INTERNALDATE PREVIEW</c>), по нескольким папкам.
/// </summary>
public sealed class FakeImapServer : IAsyncDisposable
{
    private const string BaseCapabilities = "IMAP4rev1 UIDPLUS";
    private const char Delimiter = '/';

    private readonly object _sync = new();
    private readonly TcpListener _listener;
    private readonly Dictionary<string, FolderBox> _folders;
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly bool _supportsPreview;
    private readonly bool _supportsNtlm;
    private readonly bool _supportsGssapi;
    private readonly bool _rejectsAuthentication;

    /// <summary>Создаёт сервер с одним ящиком INBOX.</summary>
    /// <param name="uidValidity">Значение UIDVALIDITY ящика.</param>
    /// <param name="messages">Начальный набор писем.</param>
    /// <param name="supportsPreview">
    /// <see langword="true"/> — сервер объявляет расширение PREVIEW и отдаёт превью одним запросом;
    /// <see langword="false"/> — MailKit вынужден запрашивать BODYSTRUCTURE и читать начало текстовой части.
    /// </param>
    /// <param name="supportsNtlm">
    /// <see langword="true"/> — сервер объявляет <c>AUTH=NTLM</c> и обслуживает
    /// <c>AUTHENTICATE NTLM</c> минимальным challenge-сообщением.
    /// </param>
    /// <param name="supportsGssapi">
    /// <see langword="true"/> — сервер объявляет <c>AUTH=GSSAPI</c> и обслуживает
    /// <c>AUTHENTICATE GSSAPI</c>.
    /// </param>
    /// <param name="rejectsAuthentication">
    /// <see langword="true"/> — сервер отвергает SASL-аутентификацию ответом
    /// <c>NO [AUTHENTICATIONFAILED]</c> (проверка диагностики при неверных учётных данных).
    /// </param>
    public FakeImapServer(
        uint uidValidity,
        IEnumerable<FakeImapMessage> messages,
        bool supportsPreview = true,
        bool supportsNtlm = false,
        bool supportsGssapi = false,
        bool rejectsAuthentication = false)
        : this(
            [new FakeFolder("INBOX", uidValidity)],
            messages,
            supportsPreview,
            supportsNtlm,
            supportsGssapi,
            rejectsAuthentication)
    {
    }

    private FakeImapServer(
        IEnumerable<FakeFolder> folderDefinitions,
        IEnumerable<FakeImapMessage> inboxMessages,
        bool supportsPreview,
        bool supportsNtlm = false,
        bool supportsGssapi = false,
        bool rejectsAuthentication = false)
    {
        ArgumentNullException.ThrowIfNull(folderDefinitions);
        ArgumentNullException.ThrowIfNull(inboxMessages);

        _supportsPreview = supportsPreview;
        _supportsNtlm = supportsNtlm;
        _supportsGssapi = supportsGssapi;
        _rejectsAuthentication = rejectsAuthentication;

        var capabilities = supportsPreview ? BaseCapabilities + " PREVIEW" : BaseCapabilities;
        if (supportsNtlm)
        {
            capabilities += " AUTH=NTLM";
        }

        if (supportsGssapi)
        {
            capabilities += " AUTH=GSSAPI";
        }

        Capabilities = capabilities;
        _folders = new Dictionary<string, FolderBox>(StringComparer.OrdinalIgnoreCase);

        foreach (var definition in folderDefinitions)
        {
            _folders[definition.Name] = new FolderBox(definition, []);
        }

        if (!_folders.ContainsKey("INBOX"))
        {
            _folders["INBOX"] = new FolderBox(new FakeFolder("INBOX", 1), []);
        }

        _folders["INBOX"].Messages.AddRange(inboxMessages);

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Строка возможностей, объявляемая сервером.</summary>
    public string Capabilities { get; }

    /// <summary>Порт прослушивания.</summary>
    public int Port { get; }

    /// <summary>Все полученные командные строки.</summary>
    public IReadOnlyList<string> Commands => _commands.ToArray();

    /// <summary>Первая команда поиска писем, полученная сервером.</summary>
    public string? SearchCommand => Commands.FirstOrDefault(
        command => command.Contains("SEARCH", StringComparison.OrdinalIgnoreCase));

    /// <summary>Первая команда выборки заголовков, полученная сервером.</summary>
    public string? FetchCommand => Commands.FirstOrDefault(
        command => command.Contains("FETCH", StringComparison.OrdinalIgnoreCase));

    /// <summary>Создаёт сервер с несколькими папками.</summary>
    /// <param name="folders">Описание папок.</param>
    /// <param name="supportsPreview">Объявлять ли расширение PREVIEW.</param>
    public static FakeImapServer WithFolders(
        IEnumerable<FakeFolder> folders,
        bool supportsPreview = true,
        bool supportsNtlm = false,
        bool supportsGssapi = false,
        bool rejectsAuthentication = false)
    {
        ArgumentNullException.ThrowIfNull(folders);

        return new FakeImapServer(folders, [], supportsPreview, supportsNtlm, supportsGssapi, rejectsAuthentication);
    }

    /// <summary>Добавляет письмо в INBOX (имитация только что пришедшего письма).</summary>
    public void AddMessage(FakeImapMessage message) => AddMessage("INBOX", message);

    /// <summary>Добавляет письмо в указанную папку.</summary>
    /// <param name="folderName">Полное имя папки.</param>
    /// <param name="message">Письмо.</param>
    public void AddMessage(string folderName, FakeImapMessage message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderName);
        ArgumentNullException.ThrowIfNull(message);

        lock (_sync)
        {
            _folders[folderName].Messages.Add(message);
        }
    }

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

    /// <summary>
    /// Обслуживает уже установленное соединение: используется и для открытого TCP,
    /// и для TLS-прослойки в <see cref="TlsImapServer"/>.
    /// </summary>
    /// <param name="stream">Поток соединения.</param>
    /// <param name="cancellationToken">Отмена обслуживания.</param>
    public async Task ServeConnectionAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\r\n"
        };

        await writer.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] FakeIMAP ready");

        var session = new ConnectionSession();

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await ReadLineAsync(stream, cancellationToken);
                if (line is not null)
                {
                    line = await ReadLiteralAsync(stream, writer, line, cancellationToken);
                }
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
            if (!await ExecuteCommandAsync(stream, writer, session, line, cancellationToken))
            {
                return;
            }
        }
    }

    /// <summary>Читает строку команды побайтово, чтобы корректно обрабатывать литералы.</summary>
    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(128);
        var single = new byte[1];

        while (true)
        {
            var read = await stream.ReadAsync(single, cancellationToken);
            if (read == 0)
            {
                return buffer.Count == 0 ? null : Encoding.UTF8.GetString([.. buffer]);
            }

            if (single[0] == (byte)'\n')
            {
                return Encoding.UTF8.GetString([.. buffer]);
            }

            if (single[0] != (byte)'\r')
            {
                buffer.Add(single[0]);
            }
        }
    }

    /// <summary>
    /// Дополняет команду литералом <c>{N}</c>: сервер подтверждает приём символом продолжения
    /// <c>+</c>, читает ровно N байт и передаёт их дальше как строку в кавычках.
    /// </summary>
    private static async Task<string> ReadLiteralAsync(
        Stream stream,
        StreamWriter writer,
        string line,
        CancellationToken cancellationToken)
    {
        if (!line.EndsWith('}'))
        {
            return line;
        }

        var open = line.LastIndexOf('{');
        if (open < 0 || !int.TryParse(line[(open + 1)..^1], CultureInfo.InvariantCulture, out var length))
        {
            return line;
        }

        // Синхронизирующий литерал: без продолжения клиент не пришлёт данные.
        await writer.WriteLineAsync("+ Ready for literal data");

        var data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);

        // Литерал в IMAP — это UTF-8 (в том числе modified UTF-7 для имён папок).
        return line[..open].TrimEnd() + " " + Quote(Encoding.UTF8.GetString(data));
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
        await ServeConnectionAsync(stream, _cts.Token);
    }

    private async Task<bool> ExecuteCommandAsync(
        Stream stream,
        StreamWriter writer,
        ConnectionSession session,
        string line,
        CancellationToken cancellationToken)
    {
        var (tag, command, arguments) = Split(line);

        switch (command)
        {
            case "CAPABILITY":
                await writer.WriteLineAsync($"* CAPABILITY {Capabilities}");
                await OkAsync(writer, tag, "CAPABILITY completed");
                break;

            case "LOGIN":
                await OkAsync(writer, tag, $"[CAPABILITY {Capabilities}] LOGIN completed");
                break;

            case "AUTHENTICATE":
                await AuthenticateAsync(stream, writer, tag, arguments, cancellationToken);
                break;

            case "LIST":
                await WriteListAsync(writer, arguments);
                await OkAsync(writer, tag, "LIST completed");
                break;

            case "EXAMINE":
            case "SELECT":
                await SelectAsync(writer, session, tag, command, arguments);
                break;

            case "UID":
                await ExecuteUidCommandAsync(writer, session, tag, arguments);
                break;

            case "NOOP":
                await OkAsync(writer, tag, "NOOP completed");
                break;

            case "CLOSE":
                session.SelectedFolder = null;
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

    /// <summary>
    /// Обслуживает <c>AUTHENTICATE NTLM</c> и <c>AUTHENTICATE GSSAPI</c>: отправляет
    /// challenge, читает ответ клиента и подтверждает аутентификацию.
    /// </summary>
    private async Task AuthenticateAsync(
        Stream stream,
        StreamWriter writer,
        string tag,
        string arguments,
        CancellationToken cancellationToken)
    {
        var mechanism = arguments.Trim().ToUpperInvariant();
        var challenge = mechanism switch
        {
            "NTLM" when _supportsNtlm => CreateNtlmChallenge(),
            "GSSAPI" when _supportsGssapi => Encoding.UTF8.GetBytes("gssapi-challenge"),
            _ => null
        };

        if (challenge is null)
        {
            await writer.WriteLineAsync($"{tag} NO [CANNOT] Unsupported authentication mechanism");
            return;
        }

        await writer.WriteLineAsync("+ " + Convert.ToBase64String(challenge));

        // Клиент присылает свой токен (Type 3 для NTLM или GSS-токен) следующей строкой.
        _ = await ReadLineAsync(stream, cancellationToken);

        if (_rejectsAuthentication)
        {
            await writer.WriteLineAsync($"{tag} NO [AUTHENTICATIONFAILED] Invalid credentials");
            return;
        }

        await OkAsync(writer, tag, "AUTHENTICATE completed");
    }

    /// <summary>Минимальное корректное NTLM Type 2 (challenge) сообщение.</summary>
    private static byte[] CreateNtlmChallenge()
    {
        var challenge = new byte[48];

        Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(challenge, 0);
        BitConverter.TryWriteBytes(challenge.AsSpan(8), 2);       // тип сообщения
        BitConverter.TryWriteBytes(challenge.AsSpan(12), 0);      // длина имени домена
        BitConverter.TryWriteBytes(challenge.AsSpan(16), 0);      // максимум имени домена
        BitConverter.TryWriteBytes(challenge.AsSpan(20), 48);     // смещение имени домена
        BitConverter.TryWriteBytes(challenge.AsSpan(24), 0x00000201); // флаги: Unicode + NTLM
        Random.Shared.NextBytes(challenge.AsSpan(32, 8));         // случайный challenge
        BitConverter.TryWriteBytes(challenge.AsSpan(40), 0);      // длина TargetInfo
        BitConverter.TryWriteBytes(challenge.AsSpan(44), 0);      // максимум TargetInfo

        return challenge;
    }

    private async Task WriteListAsync(StreamWriter writer, string arguments)
    {
        var patterns = ReadQuotedArguments(arguments);

        // LIST "" "" — запрос разделителя иерархии.
        if (patterns.Count > 0 && patterns[^1].Length == 0)
        {
            await writer.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"* LIST (\\Noselect) \"{Delimiter}\" \"\""));
            return;
        }

        var pattern = DecodeMailboxName(patterns.Count > 0 ? patterns[^1] : "*");
        var matches = Snapshot()
            .Where(folder => MatchesPattern(folder.Name, pattern))
            .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var folder in matches)
        {
            var attributes = new List<string>();
            if (!folder.Selectable)
            {
                attributes.Add("\\Noselect");
            }

            var hasChildren = Snapshot().Any(other => other.Name.StartsWith(folder.Name + Delimiter, StringComparison.OrdinalIgnoreCase));
            attributes.Add(hasChildren ? "\\HasChildren" : "\\HasNoChildren");

            await writer.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"* LIST ({string.Join(' ', attributes)}) \"{Delimiter}\" {Quote(EncodeMailboxName(folder.Name))}"));
        }
    }

    private async Task SelectAsync(
        StreamWriter writer,
        ConnectionSession session,
        string tag,
        string command,
        string arguments)
    {
        var name = DecodeMailboxName(ReadQuotedArguments(arguments).FirstOrDefault() ?? arguments.Trim());
        var folder = Snapshot().Find(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));

        if (folder is null)
        {
            await writer.WriteLineAsync($"{tag} NO [NONEXISTENT] Mailbox does not exist");
            return;
        }

        if (!folder.Selectable)
        {
            await writer.WriteLineAsync($"{tag} NO [NONEXISTENT] Mailbox is not selectable");
            return;
        }

        if (folder.Broken)
        {
            await writer.WriteLineAsync($"{tag} NO [SERVERBUG] Mailbox is temporarily unavailable");
            return;
        }

        session.SelectedFolder = folder.Name;

        await writer.WriteLineAsync("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)");
        await writer.WriteLineAsync("* OK [PERMANENTFLAGS ()] Read-only mailbox");
        await writer.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"* {folder.Messages.Count} EXISTS"));
        await writer.WriteLineAsync("* 0 RECENT");
        await writer.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"* OK [UIDVALIDITY {folder.UidValidity}] UIDs valid"));
        await writer.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"* OK [UIDNEXT {folder.Messages.Count + 1}] Predicted next UID"));

        await OkAsync(writer, tag, command == "EXAMINE" ? "[READ-ONLY] EXAMINE completed" : "[READ-WRITE] SELECT completed");
    }

    private async Task ExecuteUidCommandAsync(
        StreamWriter writer,
        ConnectionSession session,
        string tag,
        string rest)
    {
        var space = rest.IndexOf(' ');
        var subCommand = space < 0 ? rest : rest[..space];
        var arguments = space < 0 ? string.Empty : rest[(space + 1)..];

        var folder = session.SelectedFolder is null ? null : FindFolder(session.SelectedFolder);
        if (folder is null)
        {
            await writer.WriteLineAsync($"{tag} BAD No mailbox selected");
            return;
        }

        switch (subCommand.ToUpperInvariant())
        {
            case "SEARCH":
                var uids = string.Join(' ', folder.Messages.Where(message => MatchesSearch(message, arguments)).Select(message => message.Uid));
                await writer.WriteLineAsync($"* SEARCH {uids}".TrimEnd());
                await OkAsync(writer, tag, "UID SEARCH completed");
                break;

            case "FETCH":
                var setEnd = arguments.IndexOf(' ');
                var set = setEnd < 0 ? arguments : arguments[..setEnd];
                var items = setEnd < 0 ? string.Empty : arguments[(setEnd + 1)..];
                var requested = new HashSet<uint>(ExpandUidSet(set));
                var messages = folder.Messages.ToList();

                for (var index = 0; index < messages.Count; index++)
                {
                    if (requested.Contains(messages[index].Uid))
                    {
                        await WriteFetchResponseAsync(writer, index + 1, messages[index], items);
                    }
                }

                await OkAsync(writer, tag, "UID FETCH completed");
                break;

            default:
                await OkAsync(writer, tag, $"UID {subCommand} completed");
                break;
        }
    }

    private static bool MatchesSearch(FakeImapMessage message, string arguments)
    {
        // Поддерживаем только ключ ON: приложение запрашивает письма за текущее число.
        var marker = arguments.IndexOf("ON ", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return true;
        }

        var value = arguments[(marker + 3)..].Trim().Trim('"');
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
        var bodyEncoding = Encoding.GetEncoding(message.Charset);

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
            tokens.Add(string.Create(CultureInfo.InvariantCulture, $"RFC822.SIZE {bodyEncoding.GetByteCount(message.Preview)}"));
        }

        if (Contains(items, "BODYSTRUCTURE"))
        {
            var size = bodyEncoding.GetByteCount(message.Preview);
            tokens.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"{message.Charset.ToUpperInvariant()}\") NIL NIL \"8BIT\" {size} 1 NIL NIL NIL NIL)"));
        }

        if (_supportsPreview && Contains(items, "PREVIEW"))
        {
            tokens.Add($"PREVIEW {Quote(message.Preview)}");
        }

        var part = ExtractBodyPart(items);
        if (part is not null)
        {
            // Частичное чтение текстовой части: тело вложения не запрашивается, только начало текста.
            var bytes = bodyEncoding.GetBytes(message.Preview);
            var head = string.Create(
                CultureInfo.InvariantCulture,
                $"* {index} FETCH (BODY[{part}]<0> {{{bytes.Length}}}\r\n");

            await writer.WriteAsync(head);
            await writer.FlushAsync();
            await writer.BaseStream.WriteAsync(bytes);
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
        var address = FormatAddress(message.FromName, message.FromAddress, message.Charset);
        var recipient = FormatAddress("User", "user@example.com");
        var subject = string.IsNullOrEmpty(message.Subject) ? "NIL" : EncodeHeaderValue(message.Subject, message.Charset);
        var date = message.Date.ToString("ddd, d MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture);
        var messageId = message.MessageId ?? $"<msg{message.Uid}@example.com>";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"({Quote(date)} {subject} ({address}) ({address}) ({address}) ({recipient}) NIL NIL NIL {Quote(messageId)})");
    }

    private static string FormatAddress(string name, string address, string charset = "utf-8")
    {
        var at = address.IndexOf('@');
        var mailbox = at < 0 ? address : address[..at];
        var host = at < 0 ? "example.com" : address[(at + 1)..];
        var encodedName = string.IsNullOrEmpty(name) ? "NIL" : EncodeHeaderValue(name, charset);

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
    private static string EncodeHeaderValue(string value, string charset)
    {
        if (value.All(character => character < 128))
        {
            return Quote(value);
        }

        var encoding = Encoding.GetEncoding(charset);
        return Quote($"=?{charset}?B?{Convert.ToBase64String(encoding.GetBytes(value))}?=");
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

    private static List<string> ReadQuotedArguments(string arguments)
    {
        var values = new List<string>();
        var index = 0;

        while (index < arguments.Length)
        {
            var character = arguments[index];
            if (character == ' ' || character == '\t')
            {
                index++;
                continue;
            }

            if (character != '"')
            {
                var start = index;
                while (index < arguments.Length && arguments[index] != ' ')
                {
                    index++;
                }

                values.Add(arguments[start..index]);
                continue;
            }

            index++;
            var builder = new StringBuilder();
            while (index < arguments.Length && arguments[index] != '"')
            {
                if (arguments[index] == '\\' && index + 1 < arguments.Length)
                {
                    index++;
                }

                builder.Append(arguments[index]);
                index++;
            }

            index++;
            values.Add(builder.ToString());
        }

        return values;
    }

    /// <summary>
    /// Кодирует имя папки в modified UTF-7 (RFC 3501, раздел 5.1.3), как это делают
    /// реальные серверы для не-ASCII имён.
    /// </summary>
    private static string EncodeMailboxName(string name)
    {
        var builder = new StringBuilder(name.Length);
        var index = 0;

        while (index < name.Length)
        {
            var character = name[index];
            if (character is >= (char)0x20 and <= (char)0x7E)
            {
                builder.Append(character == '&' ? "&-" : character.ToString());
                index++;
                continue;
            }

            var start = index;
            while (index < name.Length && name[index] is < (char)0x20 or > (char)0x7E)
            {
                index++;
            }

            var encoded = Convert.ToBase64String(Encoding.BigEndianUnicode.GetBytes(name[start..index]))
                .TrimEnd('=')
                .Replace('/', ',');

            builder.Append('&').Append(encoded).Append('-');
        }

        return builder.ToString();
    }

    /// <summary>Декодирует modified UTF-7 из команды клиента в обычное имя папки.</summary>
    private static string DecodeMailboxName(string name)
    {
        var builder = new StringBuilder(name.Length);
        var index = 0;

        while (index < name.Length)
        {
            if (name[index] != '&')
            {
                builder.Append(name[index]);
                index++;
                continue;
            }

            var end = name.IndexOf('-', index + 1);
            if (end < 0)
            {
                builder.Append(name[index..]);
                break;
            }

            if (end == index + 1)
            {
                builder.Append('&');
                index = end + 1;
                continue;
            }

            var payload = name[(index + 1)..end].Replace(',', '/');
            var padded = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');

            try
            {
                builder.Append(Encoding.BigEndianUnicode.GetString(Convert.FromBase64String(padded)));
            }
            catch (FormatException)
            {
                builder.Append(name, index, end - index + 1);
            }

            index = end + 1;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Сопоставление имени папки с шаблоном IMAP: <c>*</c> — любые символы,
    /// <c>%</c> — любые символы кроме разделителя иерархии.
    /// </summary>
    private static bool MatchesPattern(string name, string pattern) =>
        MatchesPattern(name, 0, pattern, 0);

    private static bool MatchesPattern(string name, int nameIndex, string pattern, int patternIndex)
    {
        while (patternIndex < pattern.Length)
        {
            var token = pattern[patternIndex];

            if (token == '*')
            {
                for (var skip = nameIndex; skip <= name.Length; skip++)
                {
                    if (MatchesPattern(name, skip, pattern, patternIndex + 1))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (token == '%')
            {
                for (var skip = nameIndex; skip <= name.Length; skip++)
                {
                    if (skip > nameIndex && name[skip - 1] == Delimiter)
                    {
                        break;
                    }

                    if (MatchesPattern(name, skip, pattern, patternIndex + 1))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (nameIndex >= name.Length ||
                char.ToUpperInvariant(name[nameIndex]) != char.ToUpperInvariant(token))
            {
                return false;
            }

            nameIndex++;
            patternIndex++;
        }

        return nameIndex == name.Length;
    }

    private FolderBox FindFolder(string name)
    {
        lock (_sync)
        {
            return _folders.TryGetValue(name, out var folder)
                ? folder
                : throw new InvalidOperationException($"Папка '{name}' не найдена в фейковом сервере.");
        }
    }

    private List<FolderBox> Snapshot()
    {
        lock (_sync)
        {
            return _folders.Values
                .Select(folder => new FolderBox(folder.Definition, [.. folder.Messages]))
                .ToList();
        }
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

    private sealed class FolderBox
    {
        public FolderBox(FakeFolder definition, List<FakeImapMessage> messages)
        {
            Definition = definition;
            Messages = messages;
        }

        public FakeFolder Definition { get; }

        public string Name => Definition.Name;

        public uint UidValidity => Definition.UidValidity;

        public bool Selectable => Definition.Selectable;

        public bool Broken => Definition.Broken;

        public List<FakeImapMessage> Messages { get; }
    }

    private sealed class ConnectionSession
    {
        public string? SelectedFolder { get; set; }
    }
}
