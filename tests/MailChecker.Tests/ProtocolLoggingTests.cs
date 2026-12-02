using System.Buffers.Binary;
using System.Text;
using MailChecker.Services;
using MailKit.Security;

namespace MailChecker.Tests;

/// <summary>
/// Проверяет, что журнал протокола показывает разбор NTLM (в том числе ушла ли
/// привязка к каналу TLS) и при этом не раскрывает токены, логины и пароли.
/// </summary>
public sealed class ProtocolLoggingTests
{
    [Fact]
    public void NtlmToken_описывает_Type3_с_привязкой_к_каналу()
    {
        var description = NtlmToken.TryDescribe(Convert.ToBase64String(BuildType3(withChannelBinding: true, withMic: true)));

        Assert.NotNull(description);
        Assert.Contains("NTLM тип 3", description, StringComparison.Ordinal);
        Assert.Contains("MIC: есть", description, StringComparison.Ordinal);
        Assert.Contains("привязка к каналу TLS: 32 Б", description, StringComparison.Ordinal);
        Assert.Contains("ChannelBindings", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_описывает_Type3_без_привязки()
    {
        var description = NtlmToken.TryDescribe(Convert.ToBase64String(BuildType3(withChannelBinding: false, withMic: false)));

        Assert.NotNull(description);
        Assert.Contains("привязка к каналу TLS: нет", description, StringComparison.Ordinal);
        Assert.Contains("MIC: нет", description, StringComparison.Ordinal);
        Assert.DoesNotContain("ChannelBindings", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_описывает_Type1()
    {
        var token = new byte[16];
        Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(token, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(12), 0xE2088297);

        var description = NtlmToken.TryDescribe(token);

        Assert.Equal("NTLM тип 1, флаги 0xE2088297", description);
    }

    [Fact]
    public async Task NtlmToken_разбирает_токен_управляемого_NTLM_MailKit()
    {
        // Самый надёжный контроль: токен строит независимая реализация (MailKit),
        // а не наш же код в тесте. Если сместить разбор AV-пар, тест упадёт.
        var mechanism = new SaslMechanismNtlm("EXAMPLE\\user", "Passw0rd!");
        var type1 = await mechanism.ChallengeAsync(null);
        Assert.False(string.IsNullOrEmpty(type1));

        var type3 = await mechanism.ChallengeAsync(BuildType2Challenge());
        var description = NtlmToken.TryDescribe(type3);

        Assert.NotNull(description);
        Assert.Contains("ответ NTLMv2", description, StringComparison.Ordinal);
        Assert.Contains("NbDomainName", description, StringComparison.Ordinal);
        Assert.Contains("Timestamp", description, StringComparison.Ordinal);
        Assert.Contains("привязка к каналу TLS: нулевая заглушка (16 Б)", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_показывает_значение_TargetName()
    {
        var token = BuildType3(withChannelBinding: true, withMic: true, targetName: "IMAP/mail.example.com");
        var description = NtlmToken.TryDescribe(token);

        Assert.NotNull(description);
        Assert.Contains("TargetName=IMAP/mail.example.com", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_показывает_пустой_TargetName()
    {
        var token = BuildType3(withChannelBinding: true, withMic: true, targetName: string.Empty);
        var description = NtlmToken.TryDescribe(token);

        Assert.NotNull(description);
        Assert.Contains("TargetName=(пусто)", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_описывает_Type3_NTLMv1()
    {
        var description = NtlmToken.TryDescribe(BuildType3V1());

        Assert.NotNull(description);
        Assert.Contains("ответ NTLMv1 (24 Б)", description, StringComparison.Ordinal);
        Assert.Contains("привязка к каналу TLS: нет", description, StringComparison.Ordinal);
        Assert.Contains("AV-пары: нет", description, StringComparison.Ordinal);

        // В NTLMv1 поля MIC нет — о нём нельзя утверждать ни «есть», ни «нет».
        Assert.DoesNotContain("MIC", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_описывает_Type3_с_пустым_ответом()
    {
        var token = BuildType3Header(ntResponse: []);
        var description = NtlmToken.TryDescribe(token);

        Assert.NotNull(description);
        Assert.Contains("ответ пустой (0 Б)", description, StringComparison.Ordinal);
        Assert.Contains("привязка к каналу TLS: нет", description, StringComparison.Ordinal);
    }

    [Fact]
    public void NtlmToken_для_посторонних_данных_возвращает_null()
    {
        Assert.Null(NtlmToken.TryDescribe((string?)null));
        Assert.Null(NtlmToken.TryDescribe(string.Empty));
        Assert.Null(NtlmToken.TryDescribe("not-base64!!"));
        Assert.Null(NtlmToken.TryDescribe(Convert.ToBase64String("просто текст"u8.ToArray())));
    }

    [Fact]
    public void Журнал_разбирает_токен_Type3_и_не_пишет_его_целиком()
    {
        var path = CreateTempPath();
        var token = Convert.ToBase64String(BuildType3(withChannelBinding: true, withMic: true));

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: true))
            {
                logger.LogConnect(new Uri("imaps://imap.example.com:993/"));
                WriteClient(logger, "A00000001 AUTHENTICATE NTLM\r\n");
                WriteClient(logger, token + "\r\n");
                WriteServer(logger, "A00000001 NO AUTHENTICATE failed.\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("A00000001 AUTHENTICATE NTLM", log, StringComparison.Ordinal);
            Assert.Contains("C: [NTLM тип 3", log, StringComparison.Ordinal);
            Assert.Contains("привязка к каналу TLS: 32 Б", log, StringComparison.Ordinal);
            Assert.Contains("привязка к каналу TLS (tls-server-end-point) запрошена", log, StringComparison.Ordinal);
            Assert.Contains("A00000001 NO AUTHENTICATE failed.", log, StringComparison.Ordinal);
            Assert.DoesNotContain(token[..24], log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Журнал_разбирает_продолжение_SASL_без_тега()
    {
        var path = CreateTempPath();
        var token = Convert.ToBase64String(BuildType3(withChannelBinding: false, withMic: false));

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: false))
            {
                WriteClient(logger, "A00000001 AUTHENTICATE NTLM\r\n");
                WriteClient(logger, token + "\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("C: [NTLM тип 3", log, StringComparison.Ordinal);
            Assert.DoesNotContain(token[..24], log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Журнал_разбирает_токен_в_самой_команде_AUTHENTICATE()
    {
        var path = CreateTempPath();
        var token = new byte[16];
        Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(token, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(12), 0xE2088297);

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: false))
            {
                WriteClient(logger, $"A00000005 AUTHENTICATE NTLM {Convert.ToBase64String(token)}\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("A00000005 AUTHENTICATE NTLM [NTLM тип 1, флаги 0xE2088297]", log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Журнал_скрывает_пароль_LOGIN()
    {
        var path = CreateTempPath();

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: false))
            {
                WriteClient(logger, "A00000002 LOGIN user s3cret-password\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("A00000002 LOGIN user ********", log, StringComparison.Ordinal);
            Assert.DoesNotContain("s3cret-password", log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Журнал_скрывает_токен_PLAIN()
    {
        var path = CreateTempPath();
        var token = Convert.ToBase64String("\0user\0s3cret-password"u8.ToArray());

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: false))
            {
                WriteClient(logger, $"A00000003 AUTHENTICATE PLAIN {token}\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("A00000003 AUTHENTICATE PLAIN ********", log, StringComparison.Ordinal);
            Assert.DoesNotContain(token, log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Журнал_скрывает_строку_без_тега_вне_аутентификации()
    {
        var path = CreateTempPath();

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: false))
            {
                WriteClient(logger, "s3cret-password\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("C: ********", log, StringComparison.Ordinal);
            Assert.DoesNotContain("s3cret-password", log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Журнал_собирает_строку_из_нескольких_записей()
    {
        var path = CreateTempPath();

        try
        {
            using (var logger = new ImapProtocolLogger(path, append: false, channelBindingRequested: false))
            {
                WriteClient(logger, "A00000004 ");
                WriteClient(logger, "CAPABILITY\r\n");
            }

            var log = File.ReadAllText(path);

            Assert.Contains("C: A00000004 CAPABILITY", log, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string CreateTempPath() =>
        Path.Combine(Path.GetTempPath(), $"mailchecker-protocol-{Guid.NewGuid():N}.log");

    private static void WriteClient(ImapProtocolLogger logger, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        logger.LogClient(bytes, 0, bytes.Length);
    }

    private static void WriteServer(ImapProtocolLogger logger, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        logger.LogServer(bytes, 0, bytes.Length);
    }

    private static string BuildType2Challenge()
    {
        var avPairs = new List<byte>();
        AddAvPair(avPairs, 0x0002, Encoding.Unicode.GetBytes("EXAMPLE"));
        AddAvPair(avPairs, 0x0001, Encoding.Unicode.GetBytes("MAIL"));
        AddAvPair(avPairs, 0x0004, Encoding.Unicode.GetBytes("example.com"));
        AddAvPair(avPairs, 0x0003, Encoding.Unicode.GetBytes("mail.example.com"));
        AddAvPair(avPairs, 0x0005, Encoding.Unicode.GetBytes("example.com"));
        AddAvPair(avPairs, 0x0007, new byte[8]);
        AddAvPair(avPairs, 0x0000, []);

        var token = new byte[56 + avPairs.Count];
        Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(token, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(12), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(14), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(16), 56);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(20), 0xA2898205);
        Encoding.Unicode.GetBytes("EXAMPLE\0").CopyTo(token, 24);
        token[40] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(40), (ushort)avPairs.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(42), (ushort)avPairs.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(44), 56);
        avPairs.CopyTo(token, 56);
        return Convert.ToBase64String(token);
    }

    private static byte[] BuildType3V1() => BuildType3Header(new byte[24]);

    private static byte[] BuildType3Header(byte[] ntResponse)
    {
        var token = new byte[88 + ntResponse.Length];
        Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(token, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(8), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(20), (ushort)ntResponse.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(24), ntResponse.Length == 0 ? 0u : 88u);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(60), 0xA2888205);
        ntResponse.CopyTo(token, 88);
        return token;
    }

    private static byte[] BuildType3(bool withChannelBinding, bool withMic, string? targetName = null)
    {
        var avPairs = new List<byte>();
        AddAvPair(avPairs, 0x0002, Encoding.Unicode.GetBytes("EXAMPLE"));

        if (withChannelBinding)
        {
            AddAvPair(avPairs, 0x000A, Enumerable.Repeat((byte)0x11, 32).ToArray());
        }

        if (targetName is not null)
        {
            AddAvPair(avPairs, 0x0009, Encoding.Unicode.GetBytes(targetName));
        }

        AddAvPair(avPairs, 0x0000, []);

        // NT-ответ NTLMv2: NTProofStr (16 произвольных байт), затем 0x01 0x01, заголовок
        // клиентского challenge (26 байт) и только с 44-го байта — AV-пары.
        var ntResponse = new byte[44 + avPairs.Count];
        ntResponse.AsSpan(0, 16).Fill(0x5A);
        ntResponse[16] = 1;
        ntResponse[17] = 1;
        avPairs.CopyTo(ntResponse, 44);

        var token = new byte[88 + ntResponse.Length];
        Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(token, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(8), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(token.AsSpan(20), (ushort)ntResponse.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(24), 88);
        BinaryPrimitives.WriteUInt32LittleEndian(token.AsSpan(60), 0xE2888235);

        if (withMic)
        {
            token.AsSpan(72, 16).Fill(0xAB);
        }

        ntResponse.CopyTo(token, 88);
        return token;
    }

    private static void AddAvPair(List<byte> buffer, ushort id, byte[] value)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(header, id);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], (ushort)value.Length);
        buffer.AddRange(header.ToArray());
        buffer.AddRange(value);
    }
}
