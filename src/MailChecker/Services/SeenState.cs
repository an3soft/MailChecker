namespace MailChecker.Services;

/// <summary>
/// Состояние уже обработанных писем: за какое число, с каким значением UIDVALIDITY
/// и какие UID писем уже получили уведомление.
/// </summary>
public sealed class SeenState
{
    /// <summary>Дата («текущее число») в формате <c>yyyy-MM-dd</c>, к которой относится набор UID.</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>Значение UIDVALIDITY почтового ящика на момент проверки.</summary>
    public uint UidValidity { get; set; }

    /// <summary>UID писем, о которых уже отправлены уведомления.</summary>
    public List<uint> SeenUids { get; set; } = [];
}
