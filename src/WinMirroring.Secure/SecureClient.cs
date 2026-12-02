using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WinMirroring.Core.Identity;
using WinMirroring.Core.Protocol;

namespace WinMirroring.Secure;

/// <summary>Why a connection to a service did not come about, in a form the window can say something sensible about.</summary>
public sealed class SecureRefusedException(string reason) : Exception(reason)
{
    /// <summary>"not-trusted" (this device is not on its list), "changed" (not the service known before), "declined", "protocol".</summary>
    public string Reason { get; } = reason;
}

/// <summary>The administrator's side of the link to one service.</summary>
public sealed class SecureClient : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _closed;

    private SecureClient(TcpClient tcp, SslStream ssl, string serverFingerprint)
    {
        _tcp = tcp;
        _ssl = ssl;
        ServerFingerprint = serverFingerprint;
    }

    public string ServerFingerprint { get; }

    public event Action<SecureState>? StateChanged;

    /// <summary>A JPEG of the whole protected desktop. Answer with <see cref="AckFrame"/> once it is shown; the next one waits for that.</summary>
    public event Action<byte[]>? FrameArrived;

    /// <summary>Raised once, with "replaced" when another administrator took over, otherwise null.</summary>
    public event Action<string?>? Closed;

    /// <param name="expectedFingerprint">The service's certificate as known from before, or null the first time.</param>
    /// <param name="acceptNew">Asked the first time only, with the certificate's fingerprint, before anything is sent.</param>
    public static async Task<SecureClient> ConnectAsync(
        string host,
        int port,
        DeviceIdentity identity,
        string? expectedFingerprint,
        Func<string, Task<bool>> acceptNew,
        CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        SslStream? ssl = null;
        try
        {
            string? seen = null;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(SecureProtocol.AuthTimeout);
                await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
                ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsClientAsync(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = ProtocolConstants.TlsTargetHost,
                            EnabledSslProtocols = SslProtocols.None,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                            EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                            {
                                seen = certificate is null ? null : CertificateFingerprint.Compute(certificate.GetRawCertData());
                                return seen is not null && (string.IsNullOrEmpty(expectedFingerprint) || CertificateFingerprint.AreEqual(seen, expectedFingerprint));
                            },
                        },
                        timeout.Token).ConfigureAwait(false);
                }
                catch (AuthenticationException) when (seen is not null)
                {
                    throw new SecureRefusedException("changed");
                }
            }

            if (string.IsNullOrEmpty(expectedFingerprint))
            {
                // A person compares fingerprints for longer than the service waits for an answer: the connection is
                // not kept for it, and the one made after the yes has to be to the very certificate that was shown.
                await ssl.DisposeAsync().ConfigureAwait(false);
                tcp.Dispose();
                return await acceptNew(seen!).ConfigureAwait(false)
                    ? await ConnectAsync(host, port, identity, seen, acceptNew, ct).ConfigureAwait(false)
                    : throw new SecureRefusedException("declined");
            }

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(SecureProtocol.AuthTimeout);
                if (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, timeout.Token).ConfigureAwait(false) is not (SecureMessage.Hello, { Length: 1 + SecureProtocol.NonceLength } hello)
                    || hello[0] != SecureProtocol.Version)
                {
                    throw new SecureRefusedException("protocol");
                }

                var signature = identity.Sign(SecureProtocol.Challenge(hello.AsSpan(1), seen!, identity.Fingerprint));
                await SecureProtocol.WriteAsync(ssl, SecureMessage.Auth, SecureProtocol.EncodeAuth(identity.Certificate.RawData, signature), timeout.Token).ConfigureAwait(false);
                if (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, timeout.Token).ConfigureAwait(false) is not (SecureMessage.AuthResult, var result))
                {
                    throw new SecureRefusedException("protocol");
                }

                var text = Encoding.ASCII.GetString(result);
                if (text != "ok")
                {
                    throw new SecureRefusedException(text);
                }
            }

            return new SecureClient(tcp, ssl, seen!);
        }
        catch
        {
            ssl?.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>Starts reading; separate from connecting so that the handlers are in place before the first message.</summary>
    public void Start()
    {
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(PingLoopAsync);
    }

    public void SendInput(byte[] message) => _ = SendAsync(SecureMessage.Input, message);

    public void AckFrame() => _ = SendAsync(SecureMessage.FrameAck, []);

    public void ReleaseAll() => _ = SendAsync(SecureMessage.ReleaseAll, []);

    public void SendSecureAttention() => _ = SendAsync(SecureMessage.SecureAttention, []);

    public async ValueTask DisposeAsync()
    {
        Finish(null);
        await _cts.CancelAsync().ConfigureAwait(false);
        await _ssl.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        string? reason = null;
        try
        {
            while (true)
            {
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                silence.CancelAfter(SecureProtocol.SilenceLimit);
                if (await SecureProtocol.ReadAsync(_ssl, SecureProtocol.MaxFromDevice, silence.Token).ConfigureAwait(false) is not var (type, payload))
                {
                    break;
                }

                switch (type)
                {
                    case SecureMessage.State:
                        StateChanged?.Invoke(SecureState.Decode(payload));
                        break;
                    case SecureMessage.Frame:
                        FrameArrived?.Invoke(payload);
                        break;
                    case SecureMessage.Closing:
                        reason = Encoding.ASCII.GetString(payload);
                        break;
                }
            }
        }
        catch (Exception)
        {
            // Whatever broke it, the link is over; that is all the window needs to know.
        }

        Finish(reason);
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(SecureProtocol.PingEvery, _cts.Token).ConfigureAwait(false);
                await SendAsync(SecureMessage.Ping, []).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendAsync(SecureMessage type, byte[] payload)
    {
        try
        {
            await _writing.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                await SecureProtocol.WriteAsync(_ssl, type, payload, _cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _writing.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            Finish(null);
        }
    }

    private void Finish(string? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            Closed?.Invoke(reason);
        }
    }
}
