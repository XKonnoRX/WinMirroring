using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using WinMirroring.Core.Identity;

namespace WinMirroring.Secure;

/// <summary>What the server shows and drives: the agent in the session in front, or a stand-in in a test.</summary>
public interface ISecureDesktopHost
{
    /// <summary>An administrator is connected: <paramref name="send"/> takes what the desktop has to say until the result is disposed.</summary>
    IDisposable Attach(Action<SecureMessage, byte[]> send);

    /// <summary>Input, acknowledgements and releases, as the administrator's device sent them.</summary>
    void Deliver(SecureMessage type, byte[] payload);

    void SecureAttention();
}

/// <summary>
/// The service's side. It trusts nothing that runs as the person signed in: not the app, not its settings, not its
/// word. Whoever connects must hold the key of a certificate on the list, and the list is where only administrators
/// of the computer can write. Anything less would be a way for any program on the device to press "Yes" for itself.
///
/// One administrator at a time; the newest one takes over, so that a connection nobody is at any more cannot keep the
/// next one out.
/// </summary>
public sealed class SecureServer : IAsyncDisposable
{
    private const int MaxUnproved = 8;

    private readonly X509Certificate2 _certificate;
    private readonly string _fingerprint;
    private readonly Func<string, bool> _isTrusted;
    private readonly ISecureDesktopHost _host;
    private readonly ILogger _logger;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _unproved = new(MaxUnproved);
    private readonly object _gate = new();
    private Session? _current;
    private Task? _accept;

    public SecureServer(X509Certificate2 certificate, Func<string, bool> isTrusted, ISecureDesktopHost host, ILogger logger, IPEndPoint endPoint)
    {
        _certificate = certificate;
        _fingerprint = CertificateFingerprint.Compute(certificate);
        _isTrusted = isTrusted;
        _host = host;
        _logger = logger;
        _listener = new TcpListener(endPoint);
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public void Start()
    {
        _listener.Start();
        _accept = Task.Run(AcceptLoopAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        if (_accept is not null)
        {
            await _accept.ConfigureAwait(false);
        }

        Session? current;
        lock (_gate)
        {
            current = _current;
        }

        current?.Cancel();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            if (!_unproved.Wait(0))
            {
                client.Dispose(); // too many who have not said who they are yet
                continue;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var holding = true;
        void Release()
        {
            if (holding)
            {
                holding = false;
                _unproved.Release();
            }
        }

        try
        {
            using var _ = client;
            client.NoDelay = true;
            await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            string admin;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                timeout.CancelAfter(SecureProtocol.AuthTimeout);
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ClientCertificateRequired = false,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                    },
                    timeout.Token).ConfigureAwait(false);

                var proved = await ProveAsync(ssl, timeout.Token).ConfigureAwait(false);
                if (proved is null)
                {
                    _logger.LogWarning("Refused {Remote}: its certificate is not on the list of administrators", remote);
                    await SecureProtocol.WriteAsync(ssl, SecureMessage.AuthResult, "not-trusted"u8.ToArray(), timeout.Token).ConfigureAwait(false);
                    return;
                }

                admin = proved;
            }

            Release();
            await RunSessionAsync(ssl, admin, remote).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Connection from {Remote} ended", remote);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>The fingerprint the other side proved it holds the key of and that is on the list, or null.</summary>
    private async Task<string?> ProveAsync(SslStream ssl, CancellationToken ct)
    {
        var nonce = RandomNumberGenerator.GetBytes(SecureProtocol.NonceLength);
        await SecureProtocol.WriteAsync(ssl, SecureMessage.Hello, (byte[])[SecureProtocol.Version, .. nonce], ct).ConfigureAwait(false);
        if (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, ct).ConfigureAwait(false) is not (SecureMessage.Auth, var payload))
        {
            return null;
        }

        var (der, signature) = SecureProtocol.DecodeAuth(payload);
        var fingerprint = CertificateFingerprint.Compute(der);
        if (!_isTrusted(fingerprint))
        {
            return null;
        }

        using var certificate = X509CertificateLoader.LoadCertificate(der);
        return DeviceIdentity.Verify(certificate, SecureProtocol.Challenge(nonce, _fingerprint, fingerprint), signature) ? fingerprint : null;
    }

    private async Task RunSessionAsync(SslStream ssl, string admin, string remote)
    {
        using var session = new Session(_cts.Token);
        lock (_gate)
        {
            _current?.Replace();
            _current = session;
        }

        _logger.LogInformation("Administrator {Admin} connected from {Remote}", CertificateFingerprint.ToDisplay(admin), remote);
        using var writing = new SemaphoreSlim(1, 1);
        var ct = session.Token;

        async Task SendAsync(SecureMessage type, byte[] payload)
        {
            try
            {
                await writing.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await SecureProtocol.WriteAsync(ssl, type, payload, ct).ConfigureAwait(false);
                }
                finally
                {
                    writing.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                session.Cancel();
            }
        }

        try
        {
            await SendAsync(SecureMessage.AuthResult, "ok"u8.ToArray()).ConfigureAwait(false);
            using var attached = _host.Attach((type, payload) => _ = SendAsync(type, payload));
            while (!ct.IsCancellationRequested)
            {
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                silence.CancelAfter(SecureProtocol.SilenceLimit);
                if (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxFromAdmin, silence.Token).ConfigureAwait(false) is not var (type, payload))
                {
                    break;
                }

                // Taken off the list while connected: out, at the next thing it sends (it sends at least a ping).
                if (!_isTrusted(admin))
                {
                    _logger.LogWarning("Administrator {Admin} is no longer on the list; disconnected", CertificateFingerprint.ToDisplay(admin));
                    break;
                }

                switch (type)
                {
                    case SecureMessage.Ping:
                        _ = SendAsync(SecureMessage.Ping, []);
                        break;
                    case SecureMessage.Input or SecureMessage.FrameAck or SecureMessage.ReleaseAll:
                        _host.Deliver(type, payload);
                        break;
                    case SecureMessage.SecureAttention:
                        _logger.LogInformation("Administrator {Admin} sent Ctrl+Alt+Del", CertificateFingerprint.ToDisplay(admin));
                        _host.SecureAttention();
                        break;
                }
            }
        }
        finally
        {
            _host.Deliver(SecureMessage.ReleaseAll, []);
            if (session.Replaced)
            {
                try
                {
                    using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await writing.WaitAsync(brief.Token).ConfigureAwait(false);
                    await SecureProtocol.WriteAsync(ssl, SecureMessage.Closing, "replaced"u8.ToArray(), brief.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // It is being closed either way.
                }
            }

            lock (_gate)
            {
                if (ReferenceEquals(_current, session))
                {
                    _current = null;
                }
            }

            _logger.LogInformation("Administrator {Admin} disconnected", CertificateFingerprint.ToDisplay(admin));
        }
    }

    private sealed class Session(CancellationToken outer) : IDisposable
    {
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);

        public CancellationToken Token => _cts.Token;

        public bool Replaced { get; private set; }

        public void Replace()
        {
            Replaced = true;
            Cancel();
        }

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose() => _cts.Dispose();
    }
}
