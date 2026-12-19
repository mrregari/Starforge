using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Starforge.Server.Security;

/// <summary>
/// Временный HTTP-01 endpoint. Отдаёт только активные случайные ACME-токены
/// для одного заранее настроенного DNS-имени. Можно заменить внешним webroot.
/// </summary>
public sealed class AcmeHttpChallengeServer : IDisposable, IAsyncDisposable
{
    private const string ChallengePrefix = "/.well-known/acme-challenge/";
    private readonly string _domain;
    private readonly string? _webRoot;
    private readonly ConcurrentDictionary<string, string> _responses = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _disposed;

    public AcmeHttpChallengeServer(string domain, string? webRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        _domain = domain.Trim().TrimEnd('.').ToLowerInvariant();
        _webRoot = string.IsNullOrWhiteSpace(webRoot) ? null : Path.GetFullPath(webRoot);
    }

    public void Start()
    {
        if (_webRoot is not null)
        {
            Directory.CreateDirectory(Path.Combine(_webRoot, ".well-known", "acme-challenge"));
            return;
        }

        if (_listener is not null)
            throw new InvalidOperationException("ACME HTTP challenge listener уже запущен.");

        try
        {
            _listener = new TcpListener(IPAddress.IPv6Any, 80);
            _listener.Server.DualMode = true;
            _listener.Start(32);
            _acceptTask = AcceptLoopAsync(_shutdown.Token);
            Console.WriteLine("ACME HTTP-01 listener слушает TCP порт 80.");
        }
        catch (SocketException exception)
        {
            _listener?.Stop();
            _listener = null;
            throw new InvalidOperationException(
                "Не удалось открыть TCP порт 80 для ACME HTTP-01. " +
                "Проверь firewall, проброс порта и права CAP_NET_BIND_SERVICE/администратора, " +
                "либо настрой STARFORGE_ACME_WEBROOT для уже работающего HTTP reverse proxy.",
                exception);
        }
    }

    public IDisposable Publish(string token, string keyAuthorization)
    {
        if (!IsSafeToken(token))
            throw new ArgumentException("ACME token содержит недопустимые символы.", nameof(token));
        ArgumentException.ThrowIfNullOrWhiteSpace(keyAuthorization);

        if (_webRoot is null)
        {
            if (!_responses.TryAdd(token, keyAuthorization))
                throw new InvalidOperationException("Повторился активный ACME token.");
            return new ChallengeLease(() => _responses.TryRemove(token, out _));
        }

        string directory = Path.GetFullPath(Path.Combine(_webRoot, ".well-known", "acme-challenge"));
        string path = Path.GetFullPath(Path.Combine(directory, token));
        if (!string.Equals(Path.GetDirectoryName(path), directory, PathComparison))
            throw new InvalidOperationException("Недопустимый путь ACME challenge.");

        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(keyAuthorization);
            stream.Write(bytes);
        }

        return new ChallengeLease(() =>
        {
            try { File.Delete(path); }
            catch (FileNotFoundException) { }
        });
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            using (client)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await HandleRequestAsync(client, timeout.Token);
                }
                catch (Exception exception) when (
                    exception is IOException or SocketException or OperationCanceledException
                    or InvalidDataException)
                {
                    // Случайные сканеры и неполные HTTP-запросы не должны останавливать listener.
                }
            }
        }
    }

    private async Task HandleRequestAsync(TcpClient client, CancellationToken cancellationToken)
    {
        await using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);

        string? requestLine = await reader.ReadLineAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(requestLine) || requestLine.Length > 2048)
        {
            await WriteResponseAsync(stream, 400, "Bad Request", "", cancellationToken);
            return;
        }

        string? hostHeader = null;
        int headerBytes = requestLine.Length;
        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
                throw new InvalidDataException("HTTP заголовки завершились неожиданно.");
            headerBytes += line.Length;
            if (headerBytes > 8192)
                throw new InvalidDataException("HTTP заголовки слишком большие.");
            if (line.Length == 0)
                break;

            int separator = line.IndexOf(':');
            if (separator > 0 && line[..separator].Equals("Host", StringComparison.OrdinalIgnoreCase))
                hostHeader = line[(separator + 1)..].Trim();
        }

        string[] requestParts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestParts.Length != 3 || !requestParts[0].Equals("GET", StringComparison.Ordinal))
        {
            await WriteResponseAsync(stream, 405, "Method Not Allowed", "", cancellationToken);
            return;
        }

        if (!IsExpectedHost(hostHeader))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "", cancellationToken);
            return;
        }

        string path = requestParts[1];
        if (!path.StartsWith(ChallengePrefix, StringComparison.Ordinal))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "", cancellationToken);
            return;
        }

        string token = path[ChallengePrefix.Length..];
        if (token.Length == 0 || token.Contains('/') || token.Contains('?') || !IsSafeToken(token)
            || !_responses.TryGetValue(token, out string? response))
        {
            await WriteResponseAsync(stream, 404, "Not Found", "", cancellationToken);
            return;
        }

        await WriteResponseAsync(stream, 200, "OK", response, cancellationToken);
    }

    private bool IsExpectedHost(string? hostHeader)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;
        string host = hostHeader;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && host[(colon + 1)..] == "80")
            host = host[..colon];
        return host.Equals(_domain, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeToken(string token) =>
        token.Length is >= 16 and <= 256
        && token.All(static character =>
            character is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or >= '0' and <= '9'
            or '-' or '_');

    private static async Task WriteResponseAsync(
        Stream stream,
        int status,
        string reason,
        string body,
        CancellationToken cancellationToken)
    {
        byte[] bodyBytes = Encoding.ASCII.GetBytes(body);
        string headers =
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: text/plain; charset=us-ascii\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancellationToken);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _shutdown.Cancel();
        _listener?.Stop();
        if (_acceptTask is not null)
        {
            try { await _acceptTask; }
            catch (OperationCanceledException) { }
        }
        _shutdown.Dispose();
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed class ChallengeLease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
