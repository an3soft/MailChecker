using System.Buffers.Binary;
using System.Globalization;

namespace MailChecker.Services;

/// <summary>
/// Разбирает токены NTLM из SASL-обмена и составляет их описание без секретов:
/// тип сообщения, флаги, наличие MIC и привязки к каналу TLS.
/// </summary>
internal static class NtlmToken
{
    private const uint Type1 = 1;
    private const uint Type3 = 3;
    private const int TypeOffset = 8;
    private const int Type1FlagsOffset = 12;
    private const int Type3FlagsOffset = 60;
    private const int Type3MicOffset = 72;
    private const int Type3MicLength = 16;
    private const int NtResponseLengthOffset = 20;
    private const int NtResponseOffsetOffset = 24;
    private const int NtlmV1ResponseLength = 24;
    private const int NtlmV2ProofLength = 16;
    private const int NtlmV2VersionOffset = NtlmV2ProofLength;

    // NTProofStr (16) + RespType, HiRespType, Z6, метка времени, client challenge, Z4 = 28 байт.
    private const int NtlmV2AvPairsOffset = NtlmV2ProofLength + 28;
    private const ushort AvIdTargetName = 0x0009;
    private const ushort AvIdChannelBindings = 0x000A;

    /// <summary>
    /// Возвращает описание base64-токена NTLM либо <see langword="null"/>, если строка
    /// не является таким токеном.
    /// </summary>
    /// <param name="base64">Токен в base64, как он передан в SASL.</param>
    /// <returns>Описание без учётных данных или <see langword="null"/>.</returns>
    internal static string? TryDescribe(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return null;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }

        return TryDescribe(raw.AsSpan());
    }

    /// <summary>
    /// Возвращает описание двоичного токена NTLM либо <see langword="null"/>, если это не NTLM.
    /// </summary>
    /// <param name="token">Двоичный токен.</param>
    /// <returns>Описание без учётных данных или <see langword="null"/>.</returns>
    internal static string? TryDescribe(ReadOnlySpan<byte> token)
    {
        if (token.Length < TypeOffset + sizeof(uint) || !token[..8].SequenceEqual("NTLMSSP\0"u8))
        {
            return null;
        }

        var type = BinaryPrimitives.ReadUInt32LittleEndian(token[TypeOffset..]);

        return type switch
        {
            Type1 when token.Length >= Type1FlagsOffset + sizeof(uint) => DescribeType1(token),
            Type3 when token.Length >= Type3FlagsOffset + sizeof(uint) => DescribeType3(token),
            _ => string.Create(CultureInfo.InvariantCulture, $"NTLM тип {type}"),
        };
    }

    private static string DescribeType1(ReadOnlySpan<byte> token)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(token[Type1FlagsOffset..]);

        return string.Create(CultureInfo.InvariantCulture, $"NTLM тип 1, флаги 0x{flags:X8}");
    }

    private static string DescribeType3(ReadOnlySpan<byte> token)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(token[Type3FlagsOffset..]);
        var response = ReadNtResponse(token);
        var parts = new List<string>
        {
            string.Create(
                CultureInfo.InvariantCulture,
                $"NTLM тип 3, флаги 0x{flags:X8}, токен {token.Length} Б, ответ {response.Kind} ({response.Length} Б)"),
        };

        // Поле MIC есть только у NTLMv2: в NTLMv1 на его месте уже идёт полезная нагрузка.
        if (response.Kind == "NTLMv2")
        {
            parts.Add("MIC: " + DescribeMic(token));
        }

        parts.Add(DescribeChannelBinding(response));
        parts.Add(response.AvPairs.Count == 0 ? "AV-пары: нет" : "AV-пары: " + string.Join(", ", response.AvPairs));

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Описывает AV-пару с привязкой к каналу TLS: отсутствие, нулевую заглушку (Z16)
    /// или реальное значение. Нулевая заглушка означает, что привязка не использовалась.
    /// </summary>
    private static string DescribeChannelBinding(NtResponseInfo response)
    {
        if (response.ChannelBindingLength == 0)
        {
            return "привязка к каналу TLS: нет";
        }

        return response.ChannelBindingIsZero
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"привязка к каналу TLS: нулевая заглушка ({response.ChannelBindingLength} Б)")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"привязка к каналу TLS: {response.ChannelBindingLength} Б");
    }

    private static string DescribeMic(ReadOnlySpan<byte> token)
    {
        if (token.Length < Type3MicOffset + Type3MicLength)
        {
            return "нет";
        }

        return token.Slice(Type3MicOffset, Type3MicLength).IndexOfAnyExcept((byte)0) < 0 ? "нет" : "есть";
    }

    /// <summary>
    /// Разбирает поле NT-ответа: версию (NTLMv1/NTLMv2), его длину, привязку к каналу TLS
    /// и список AV-пар. У NTLMv1 AV-пар нет вовсе, поэтому и привязки в нём быть не может.
    /// </summary>
    private static NtResponseInfo ReadNtResponse(ReadOnlySpan<byte> token)
    {
        if (token.Length < NtResponseOffsetOffset + sizeof(uint))
        {
            return new NtResponseInfo("неизвестный", 0, 0, false, []);
        }

        var length = BinaryPrimitives.ReadUInt16LittleEndian(token[NtResponseLengthOffset..]);
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(token[NtResponseOffsetOffset..]);

        if (length == 0)
        {
            return new NtResponseInfo("пустой", 0, 0, false, []);
        }

        if (offset <= 0 || offset + length > token.Length)
        {
            return new NtResponseInfo("неизвестный", length, 0, false, []);
        }

        if (length == NtlmV1ResponseLength)
        {
            return new NtResponseInfo("NTLMv1", length, 0, false, []);
        }

        var blob = token.Slice(offset, length);

        // NT-ответ NTLMv2 = NTProofStr (16 байт) + NTLMv2 Client Challenge. Признак версии
        // 0x01 0x01 лежит только с 16-го байта, а AV-пары начинаются после 28 байт заголовка
        // клиентского challenge, то есть с 44-го байта ответа.
        if (length <= NtlmV2AvPairsOffset
            || blob[NtlmV2VersionOffset] != 1
            || blob[NtlmV2VersionOffset + 1] != 1)
        {
            return new NtResponseInfo("неизвестный", length, 0, false, []);
        }

        var pairs = new List<string>();
        var channelBindingLength = 0;
        var channelBindingIsZero = false;

        for (var index = NtlmV2AvPairsOffset; index + 4 <= blob.Length;)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(blob[index..]);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(blob[(index + 2)..]);
            index += 4;

            if (id == 0 || index + size > blob.Length)
            {
                break;
            }

            if (id == AvIdTargetName)
            {
                pairs.Add("TargetName=" + DescribeTargetName(blob.Slice(index, size)));
            }
            else
            {
                pairs.Add(AvName(id));
            }

            if (id == AvIdChannelBindings)
            {
                channelBindingLength = size;
                channelBindingIsZero = blob.Slice(index, size).IndexOfAnyExcept((byte)0) < 0;
            }

            index += size;
        }

        return new NtResponseInfo("NTLMv2", length, channelBindingLength, channelBindingIsZero, pairs);
    }

    /// <summary>
    /// Декодирует значение AV-пары MsvAvTargetName. Расширенная защита Exchange может
    /// сверять это имя службы со своим, поэтому в журнал пишется само значение,
    /// а не только факт наличия пары.
    /// </summary>
    private static string DescribeTargetName(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return "(пусто)";
        }

        var text = System.Text.Encoding.Unicode.GetString(value).TrimEnd('\0');
        if (text.Length == 0)
        {
            return "(пусто)";
        }

        return text.Length <= 64 ? text : text[..64] + "…";
    }

    private static string AvName(ushort id) => id switch
    {
        0x0001 => "NbComputerName",
        0x0002 => "NbDomainName",
        0x0003 => "DnsComputerName",
        0x0004 => "DnsDomainName",
        0x0005 => "DnsTreeName",
        0x0006 => "Flags",
        0x0007 => "Timestamp",
        0x0008 => "SingleHost",
        AvIdChannelBindings => "ChannelBindings",
        _ => string.Create(CultureInfo.InvariantCulture, $"AV 0x{id:X4}"),
    };

    /// <summary>Разбор поля NT-ответа в токене NTLM типа 3.</summary>
    /// <param name="Kind">Версия ответа: NTLMv1, NTLMv2, пустой или неизвестный.</param>
    /// <param name="Length">Длина ответа в байтах.</param>
    /// <param name="ChannelBindingLength">Длина привязки к каналу TLS, 0 — привязки нет.</param>
    /// <param name="ChannelBindingIsZero">Привязка present, но состоит из нулей (заглушка Z16).</param>
    /// <param name="AvPairs">Имена AV-пар из ответа.</param>
    private sealed record NtResponseInfo(
        string Kind,
        int Length,
        int ChannelBindingLength,
        bool ChannelBindingIsZero,
        List<string> AvPairs);
}
