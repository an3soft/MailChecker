using System.Text.Json;
using MailChecker.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailChecker.Services;

/// <summary>
/// Хранит состояние обработанных писем в JSON-файле, чтобы не уведомлять о письмах повторно.
/// </summary>
public sealed class SeenStateStore
{
    private readonly string _filePath;
    private readonly ILogger<SeenStateStore> _logger;

    /// <summary>
    /// Создаёт хранилище состояния с путём из <see cref="MailCheckerOptions.StateFilePath"/>
    /// либо по умолчанию — <c>mailchecker-state.json</c> рядом с исполняемым файлом.
    /// </summary>
    public SeenStateStore(IOptions<MailCheckerOptions> options, ILogger<SeenStateStore> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        var configured = options.Value.StateFilePath;
        if (string.IsNullOrWhiteSpace(configured))
        {
            _filePath = Path.Combine(AppContext.BaseDirectory, "mailchecker-state.json");
        }
        else
        {
            _filePath = Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(AppContext.BaseDirectory, configured);
        }

        _logger = logger;
    }

    /// <summary>Путь к файлу состояния.</summary>
    public string FilePath => _filePath;

    /// <summary>
    /// Загружает состояние; при отсутствии или повреждении файла возвращает пустое состояние.
    /// </summary>
    public async Task<SeenState> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            return new SeenState();
        }

        try
        {
            await using var stream = File.OpenRead(_filePath);
            var state = await JsonSerializer.DeserializeAsync<SeenState>(stream, cancellationToken: cancellationToken);
            return state ?? new SeenState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Не удалось прочитать файл состояния {Path}; начинаем с чистого состояния.", _filePath);
            return new SeenState();
        }
    }

    /// <summary>
    /// Сохраняет состояние, атомарно перезаписывая файл через временный файл.
    /// </summary>
    public async Task SaveAsync(SeenState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, state, cancellationToken: cancellationToken);
        }

        File.Move(tempPath, _filePath, overwrite: true);
    }
}
