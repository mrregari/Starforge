using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Starforge.Server.Security;

/// <summary>
/// Держит текущую TLS-идентичность и безопасно переключает новые подключения
/// на новый сертификат после ACME renewal. Старые объекты живут до остановки сервера,
/// поэтому параллельный TLS handshake не получает уже освобождённый сертификат.
/// </summary>
public sealed class TlsServerCertificateProvider : IDisposable
{
    private readonly string _dataDirectory;
    private readonly object _sync = new();
    private readonly List<CertificateSnapshot> _retired = [];
    private CertificateSnapshot _current;
    private bool _disposed;

    public TlsServerCertificateProvider(
        string dataDirectory,
        bool allowExpiredForRenewal = false,
        string? legacyPfxPath = null,
        string? legacyPfxPassword = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);

        X509Certificate2 certificate = File.Exists(TlsServerCertificateStore.GetIdentityPath(_dataDirectory))
            ? TlsServerCertificateStore.LoadExisting(_dataDirectory, allowExpiredForRenewal)
            : TlsServerCertificateStore.LoadOrCreate(
                _dataDirectory, legacyPfxPath, legacyPfxPassword, allowExpiredForRenewal);
        try
        {
            _current = CreateSnapshot(certificate, TlsServerCertificateStore.LoadIntermediates(_dataDirectory));
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    public X509Certificate2 CurrentCertificate
    {
        get
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                return _current.Certificate;
            }
        }
    }

    public SslStreamCertificateContext CurrentContext
    {
        get
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                return _current.Context;
            }
        }
    }

    public void InstallIssued(X509Certificate2 certificate, string fullChainPem, string domain)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        TlsServerCertificateStore.SaveIssued(_dataDirectory, certificate, fullChainPem, domain);

        X509Certificate2 installed = TlsServerCertificateStore.LoadExisting(_dataDirectory);
        CertificateSnapshot next;
        try
        {
            next = CreateSnapshot(installed, TlsServerCertificateStore.LoadIntermediates(_dataDirectory));
        }
        catch
        {
            installed.Dispose();
            throw;
        }

        lock (_sync)
        {
            ThrowIfDisposed();
            _retired.Add(_current);
            _current = next;
        }
    }

    private static CertificateSnapshot CreateSnapshot(
        X509Certificate2 certificate,
        X509Certificate2Collection fullChain)
    {
        var additionalCertificates = new X509Certificate2Collection();
        foreach (X509Certificate2 item in fullChain)
        {
            if (!CryptographicOperations.FixedTimeEquals(item.RawData, certificate.RawData))
                additionalCertificates.Add(item);
        }

        try
        {
            SslStreamCertificateContext context = SslStreamCertificateContext.Create(
                certificate,
                additionalCertificates,
                offline: true);
            return new CertificateSnapshot(certificate, fullChain, context);
        }
        catch
        {
            foreach (X509Certificate2 item in fullChain)
                item.Dispose();
            throw;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _current.Dispose();
            foreach (CertificateSnapshot snapshot in _retired)
                snapshot.Dispose();
            _retired.Clear();
        }
    }

    private sealed class CertificateSnapshot(
        X509Certificate2 certificate,
        X509Certificate2Collection chain,
        SslStreamCertificateContext context) : IDisposable
    {
        public X509Certificate2 Certificate { get; } = certificate;
        public SslStreamCertificateContext Context { get; } = context;

        public void Dispose()
        {
            Certificate.Dispose();
            foreach (X509Certificate2 item in chain)
                item.Dispose();
        }
    }
}
