using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MailChecker.Tests.Infrastructure;

/// <summary>
/// Тестовая PKI: корневой сертификат (CA) и подписанный им серверный сертификат для
/// <c>localhost</c>. Корневой сертификат выгружается в PEM-файл и используется как
/// доверенный в режиме <c>CustomRoot</c>.
/// </summary>
public sealed class TestCertificateAuthority : IDisposable
{
    private readonly X509Certificate2 _authority;

    private TestCertificateAuthority(X509Certificate2 authority, X509Certificate2 server, string pemPath)
    {
        _authority = authority;
        ServerCertificate = server;
        CaPemPath = pemPath;
    }

    /// <summary>Серверный сертификат с закрытым ключом для <see cref="SslStream"/>.</summary>
    public X509Certificate2 ServerCertificate { get; }

    /// <summary>Путь к PEM-файлу корневого сертификата.</summary>
    public string CaPemPath { get; }

    /// <summary>Создаёт независимую тестовую PKI с серверным сертификатом для <c>localhost</c>.</summary>
    /// <param name="commonName">CN корневого сертификата.</param>
    public static TestCertificateAuthority Create(string commonName = "MailChecker Test CA")
    {
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(30);

        using var authorityKey = RSA.Create(2048);
        var authorityRequest = new CertificateRequest(
            $"CN={commonName}",
            authorityKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authorityRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
                critical: true));
        authorityRequest.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(authorityRequest.PublicKey, false));

        var authority = authorityRequest.CreateSelfSigned(notBefore, notAfter);

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest(
            "CN=localhost",
            serverKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));
        serverRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());

        using var issued = serverRequest.Create(
            authority,
            notBefore,
            notAfter,
            RandomNumberGenerator.GetBytes(16));
        using var withKey = issued.CopyWithPrivateKey(serverKey);

        // Переимпорт из PKCS#12 гарантирует, что закрытый ключ доступен для SslStream.
        var server = X509CertificateLoader.LoadPkcs12(
            withKey.Export(X509ContentType.Pkcs12),
            password: null,
            X509KeyStorageFlags.Exportable);

        var directory = Path.Combine(Path.GetTempPath(), "mailchecker-certs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var pemPath = Path.Combine(directory, "root-ca.pem");
        File.WriteAllText(pemPath, authority.ExportCertificatePem());

        return new TestCertificateAuthority(authority, server, pemPath);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ServerCertificate.Dispose();
        _authority.Dispose();

        var directory = Path.GetDirectoryName(CaPemPath);
        if (directory is not null && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

/// <summary>
/// IMAPS-сервер для тестов: выполняет TLS-согласование с заданным сертификатом
/// и передаёт трафик обычному <see cref="FakeImapServer"/>.
/// </summary>
public sealed class TlsImapServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly FakeImapServer _inner;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    /// <summary>Создаёт IMAPS-сервер с указанным сертификатом.</summary>
    /// <param name="certificate">Серверный сертификат с закрытым ключом.</param>
    /// <param name="uidValidity">Значение UIDVALIDITY ящика.</param>
    /// <param name="messages">Набор писем.</param>
    public TlsImapServer(
        X509Certificate2 certificate,
        uint uidValidity,
        IEnumerable<FakeImapMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(messages);

        _certificate = certificate;
        _inner = new FakeImapServer(uidValidity, messages);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Порт прослушивания.</summary>
    public int Port { get; }

    /// <summary>Команды, полученные внутренним IMAP-сервером.</summary>
    public IReadOnlyList<string> Commands => _inner.Commands;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();

        try
        {
            await _acceptLoop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Ожидаемое завершение.
        }

        await _inner.DisposeAsync();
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

        await using var network = client.GetStream();
        await using var ssl = new SslStream(network, leaveInnerStreamOpen: false);

        try
        {
            await ssl.AuthenticateAsServerAsync(
                _certificate,
                clientCertificateRequired: false,
                checkCertificateRevocation: false);

            await _inner.ServeConnectionAsync(ssl, _cts.Token);
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException)
        {
            // Клиент отверг сертификат или закрыл соединение.
        }
    }
}
