using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MailChecker.Tests.Infrastructure;

/// <summary>Запрос публикации, полученный фейковым сервером ntfy.</summary>
/// <param name="Method">HTTP-метод.</param>
/// <param name="Path">Путь запроса.</param>
/// <param name="Authorization">Заголовок Authorization.</param>
/// <param name="Body">Тело запроса.</param>
public sealed record NtfyRequest(string Method, string Path, string? Authorization, string Body);

/// <summary>
/// Минимальный HTTP-сервер ntfy: принимает публикации и возвращает ответ в формате ntfy.
/// </summary>
public sealed class FakeNtfyServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<NtfyRequest> _requests = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Task _loop;

    /// <summary>Запускает сервер на свободном порту localhost.</summary>
    public FakeNtfyServer()
    {
        Port = GetFreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Порт прослушивания.</summary>
    public int Port { get; }

    /// <summary>Базовый URL сервера ntfy.</summary>
    public Uri BaseUrl => new($"http://127.0.0.1:{Port}/");

    /// <summary>Все полученные запросы публикации.</summary>
    public IReadOnlyList<NtfyRequest> Requests => _requests.ToArray();

    /// <summary>
    /// Ожидает появления запроса с указанным индексом.
    /// </summary>
    public async Task<NtfyRequest> WaitForRequestAsync(int index, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var requests = Requests;
            if (requests.Count > index)
            {
                return requests[index];
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            await _signal.WaitAsync(remaining);
        }

        throw new TimeoutException($"Запрос ntfy №{index} не получен за {timeout}.");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();

        try
        {
            await _loop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
        {
            // Ожидаемое завершение.
        }

        _listener.Close();
        _cts.Dispose();
        _signal.Dispose();
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            await HandleAsync(context);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        string body;
        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync();
        }

        var topic = ReadTopic(body);
        _requests.Enqueue(new NtfyRequest(
            request.HttpMethod,
            request.Url?.AbsolutePath ?? "/",
            request.Headers["Authorization"],
            body));
        _signal.Release();

        var response = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $$"""{"id":"fake-id","time":1700000000,"expires":1700086400,"event":"message","topic":"{{topic}}","message":"ok","priority":3,"tags":[]}""");

        var bytes = Encoding.UTF8.GetBytes(response);
        context.Response.StatusCode = (int)HttpStatusCode.OK;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private static string ReadTopic(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("topic", out var topic) && topic.ValueKind == JsonValueKind.String
                ? topic.GetString() ?? "unknown"
                : "unknown";
        }
        catch (JsonException)
        {
            return "unknown";
        }
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
