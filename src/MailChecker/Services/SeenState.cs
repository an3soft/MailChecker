namespace MailChecker.Services;

/// <summary>
/// Состояние уже обработанных писем по одной папке: за какое число, с каким значением
/// UIDVALIDITY и какие UID писем уже получили уведомление.
/// </summary>
public sealed class FolderState
{
    /// <summary>Полное имя папки, например <c>INBOX</c> или <c>INBOX/Проекты</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Дата («текущее число») в формате <c>yyyy-MM-dd</c>, к которой относится набор UID.</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>Значение UIDVALIDITY папки на момент проверки.</summary>
    public uint UidValidity { get; set; }

    /// <summary>UID писем, о которых уже отправлены уведомления.</summary>
    public List<uint> SeenUids { get; set; } = [];
}

/// <summary>
/// Состояние уже обработанных писем по всем проверяемым папкам.
/// </summary>
public sealed class SeenState
{
    /// <summary>Состояния папок; папка, которой нет в списке, считается непроверенной.</summary>
    public List<FolderState> Folders { get; set; } = [];

    /// <summary>
    /// Возвращает состояние папки для текущего числа и UIDVALIDITY. Если дата или
    /// UIDVALIDITY изменились, набор обработанных UID сбрасывается.
    /// </summary>
    /// <param name="folderName">Полное имя папки.</param>
    /// <param name="today">Текущее число в формате <c>yyyy-MM-dd</c>.</param>
    /// <param name="uidValidity">Текущее значение UIDVALIDITY папки.</param>
    public FolderState GetOrCreate(string folderName, string today, uint uidValidity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderName);
        ArgumentException.ThrowIfNullOrWhiteSpace(today);

        var state = Folders.Find(
            folder => string.Equals(folder.Name, folderName, StringComparison.OrdinalIgnoreCase));

        if (state is null)
        {
            state = new FolderState { Name = folderName, Date = today, UidValidity = uidValidity };
            Folders.Add(state);
            return state;
        }

        if (state.Date != today || state.UidValidity != uidValidity)
        {
            state.Date = today;
            state.UidValidity = uidValidity;
            state.SeenUids.Clear();
        }
        else
        {
            state.Name = folderName;
        }

        return state;
    }
}
