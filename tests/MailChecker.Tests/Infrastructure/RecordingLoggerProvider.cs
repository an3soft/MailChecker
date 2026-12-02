using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace MailChecker.Tests.Infrastructure;

/// <summary>Запись журнала, перехваченная <see cref="RecordingLoggerProvider"/>.</summary>
/// <param name="Level">Уровень.</param>
/// <param name="Message">Отформатированное сообщение.</param>
/// <param name="Exception">Текст исключения, если оно было передано.</param>
public sealed record RecordedLog(LogLevel Level, string Message, string? Exception);

/// <summary>
/// Провайдер журнала, сохраняющий записи в памяти: позволяет проверять,
/// сколько предупреждений и с каким текстом выводит приложение.
/// </summary>
public sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<RecordedLog> _entries = new();

    /// <summary>Все перехваченные записи в порядке появления.</summary>
    public IReadOnlyList<RecordedLog> Entries => _entries.ToArray();

    /// <summary>Сообщения указанного уровня.</summary>
    /// <param name="level">Уровень.</param>
    public IReadOnlyList<string> Messages(LogLevel level) =>
        Entries.Where(entry => entry.Level == level).Select(entry => entry.Message).ToList();

    /// <summary>
    /// Сообщения указанного уровня вместе с текстом исключения: удобно для проверок,
    /// где важна вложенная диагностика.
    /// </summary>
    /// <param name="level">Уровень.</param>
    public IReadOnlyList<string> MessagesWithExceptions(LogLevel level) =>
        Entries
            .Where(entry => entry.Level == level)
            .Select(entry => entry.Exception is null ? entry.Message : entry.Message + Environment.NewLine + entry.Exception)
            .ToList();

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new RecordingLogger(this);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly RecordingLoggerProvider _owner;

        public RecordingLogger(RecordingLoggerProvider owner) => _owner = owner;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _owner._entries.Enqueue(new RecordedLog(
                logLevel,
                formatter(state, exception),
                exception?.ToString()));
    }
}
