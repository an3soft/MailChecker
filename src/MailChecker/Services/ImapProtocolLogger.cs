using System.Globalization;
using System.Text;
using MailKit;

namespace MailChecker.Services;

/// <summary>
/// Журнал протокола IMAP. В отличие от <see cref="ProtocolLogger"/>, не скрывает
/// SASL-обмен целиком: токены NTLM записываются разбором (тип, флаги, MIC,
/// привязка к каналу TLS), а пароли и прочие секреты не попадают в файл вообще.
/// </summary>
internal sealed class ImapProtocolLogger : IProtocolLogger
{
    private const string ClientPrefix = "C: ";
    private const string ServerPrefix = "S: ";
    private const string Redacted = "********";
    private const int MaxBufferedBytes = 64 * 1024;

    private readonly StreamWriter _writer;
    private readonly bool _channelBindingRequested;
    private readonly List<byte> _clientBuffer = new();
    private readonly List<byte> _serverBuffer = new();
    private string? _authenticateTag;
    private string? _authenticateMechanism;
    private bool _disposed;

    /// <summary>
    /// Создаёт журнал, который дописывает строки в файл по указанному пути.
    /// </summary>
    /// <param name="path">Путь к файлу журнала.</param>
    /// <param name="append">Дописывать файл вместо перезаписи.</param>
    /// <param name="channelBindingRequested">Запрошена ли привязка к каналу TLS.</param>
    public ImapProtocolLogger(string path, bool append, bool channelBindingRequested)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var mode = append ? FileMode.Append : FileMode.Create;
        var stream = new FileStream(path, mode, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
        _channelBindingRequested = channelBindingRequested;
    }

    /// <summary>
    /// Определитель секретов, который назначает MailKit; используется только для
    /// совместимости с <see cref="IProtocolLogger"/> — маскирование выполняет сам журнал.
    /// </summary>
    public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }

    /// <inheritdoc/>
    public void LogConnect(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        WriteLine(string.Empty, "Connected to " + uri);

        if (_channelBindingRequested)
        {
            WriteLine("# ", "привязка к каналу TLS (tls-server-end-point) запрошена");
        }
    }

    /// <inheritdoc/>
    public void LogClient(byte[] buffer, int offset, int count)
    {
        Append(_clientBuffer, buffer, offset, count, ProcessClientLine);
    }

    /// <inheritdoc/>
    public void LogServer(byte[] buffer, int offset, int count)
    {
        Append(_serverBuffer, buffer, offset, count, ProcessServerLine);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FlushRemaining(_clientBuffer, ProcessClientLine);
        FlushRemaining(_serverBuffer, ProcessServerLine);
        _writer.Dispose();
    }

    private static bool TrySplitCommand(string line, out string tag, out string verb, out string arguments)
    {
        tag = string.Empty;
        verb = string.Empty;
        arguments = string.Empty;

        var first = line.IndexOf(' ');
        if (first <= 0)
        {
            return false;
        }

        var second = line.IndexOf(' ', first + 1);
        tag = line[..first];

        if (second < 0)
        {
            verb = line[(first + 1)..];
            return true;
        }

        verb = line[(first + 1)..second];
        arguments = line[(second + 1)..];
        return true;
    }

    private static string? DescribeSasl(string mechanism, string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        if (mechanism.Equals("NTLM", StringComparison.OrdinalIgnoreCase))
        {
            var description = NtlmToken.TryDescribe(payload);
            return description is null ? Redacted : "[" + description + "]";
        }

        var upper = mechanism.ToUpperInvariant();
        return upper is "GSSAPI" or "KERBEROS" or "NEGOTIATE"
            ? string.Create(CultureInfo.InvariantCulture, $"[{mechanism}: токен {payload.Length} символов base64, содержимое скрыто]")
            : Redacted;
    }

    private void ProcessClientLine(string line)
    {
        if (!TrySplitCommand(line, out var tag, out var verb, out var arguments))
        {
            // Строка без тега: продолжение SASL-обмена или данные литерала.
            WriteLine(ClientPrefix, _authenticateMechanism is null
                ? Redacted
                : DescribeSasl(_authenticateMechanism, line) ?? Redacted);
            return;
        }

        if (verb.Equals("AUTHENTICATE", StringComparison.OrdinalIgnoreCase))
        {
            var space = arguments.IndexOf(' ');
            _authenticateMechanism = space < 0 ? arguments : arguments[..space];
            _authenticateTag = tag;
            var payload = space < 0 ? null : arguments[(space + 1)..];
            var description = DescribeSasl(_authenticateMechanism, payload);

            WriteLine(ClientPrefix, description is null
                ? $"{tag} AUTHENTICATE {_authenticateMechanism}"
                : $"{tag} AUTHENTICATE {_authenticateMechanism} {description}");
            return;
        }

        if (verb.Equals("LOGIN", StringComparison.OrdinalIgnoreCase))
        {
            var space = arguments.IndexOf(' ');
            var user = space < 0 ? arguments : arguments[..space];
            WriteLine(ClientPrefix, $"{tag} LOGIN {user} {Redacted}");
            return;
        }

        WriteLine(ClientPrefix, line);
    }

    private void ProcessServerLine(string line)
    {
        WriteLine(ServerPrefix, line);

        if (_authenticateTag is null || !line.StartsWith(_authenticateTag + " ", StringComparison.Ordinal))
        {
            return;
        }

        var rest = line[(_authenticateTag.Length + 1)..];
        if (rest.StartsWith("OK", StringComparison.Ordinal)
            || rest.StartsWith("NO", StringComparison.Ordinal)
            || rest.StartsWith("BAD", StringComparison.Ordinal))
        {
            _authenticateTag = null;
            _authenticateMechanism = null;
        }
    }

    private void Append(List<byte> buffer, byte[] data, int offset, int count, Action<string> process)
    {
        ArgumentNullException.ThrowIfNull(data);
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (var index = 0; index < count; index++)
        {
            buffer.Add(data[offset + index]);
        }

        Drain(buffer, process);
    }

    private static void Drain(List<byte> buffer, Action<string> process)
    {
        var start = 0;

        for (var index = 0; index < buffer.Count; index++)
        {
            if (buffer[index] != (byte)'\n')
            {
                continue;
            }

            process(Decode(buffer, start, index));
            start = index + 1;
        }

        if (start > 0)
        {
            buffer.RemoveRange(0, start);
        }

        if (buffer.Count > MaxBufferedBytes)
        {
            buffer.Clear();
        }
    }

    private static void FlushRemaining(List<byte> buffer, Action<string> process)
    {
        if (buffer.Count == 0)
        {
            return;
        }

        process(Decode(buffer, 0, buffer.Count));
        buffer.Clear();
    }

    private static string Decode(List<byte> buffer, int start, int end)
    {
        var line = Encoding.UTF8.GetString(buffer.GetRange(start, end - start).ToArray());
        return line.TrimEnd('\r');
    }

    private void WriteLine(string prefix, string text)
    {
        _writer.Write(prefix);
        _writer.Write(text);
        _writer.Write("\r\n");
    }
}
