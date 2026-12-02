using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using WinMirroring.Core.Identity;
using WinMirroring.Secure;

namespace WinMirroring.Secure.Tests;

/// <summary>The link between an administrator's device and the service: who gets in, who does not, and what passes.</summary>
public sealed class SecureLinkTests : IAsyncLifetime
{
    private readonly List<DeviceIdentity> _identities = [];
    private readonly FakeHost _host = new();
    private readonly ConcurrentDictionary<string, bool> _trusted = new(StringComparer.OrdinalIgnoreCase);
    private DeviceIdentity _service = null!;
    private SecureServer _server = null!;

    public ValueTask InitializeAsync()
    {
        _service = NewIdentity();
        _server = new SecureServer(_service.Certificate, _trusted.ContainsKey, _host, NullLogger.Instance, new IPEndPoint(IPAddress.Loopback, 0));
        _server.Start();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        foreach (var identity in _identities)
        {
            DeviceIdentityStore.RemoveFromStore(identity.Certificate.Thumbprint);
        }
    }

    [Fact]
    public async Task AnAdministratorOnTheListSeesTheDesktopAndDrivesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = Trusted();
        await using var client = await ConnectAsync(admin);
        var states = new BlockingCollection<SecureState>();
        var frames = new BlockingCollection<byte[]>();
        client.StateChanged += s => states.Add(s);
        client.FrameArrived += f => frames.Add(f);
        client.Start();

        await _host.WaitAttachedAsync(ct);
        var state = new SecureState(true, "uac", -1920, 0, 3840, 1080);
        var picture = RandomNumberGenerator.GetBytes(300_000);
        _host.Send(SecureMessage.State, state.Encode());
        _host.Send(SecureMessage.Frame, picture);
        Assert.True(states.TryTake(out var seen, 5000, ct));
        Assert.Equal(state, seen);
        Assert.True(frames.TryTake(out var got, 5000, ct));
        Assert.Equal(picture, got);

        client.AckFrame();
        client.SendInput([2, 1, 0, 0, 0, 2, 0, 0, 0]);
        client.SendSecureAttention();
        await WaitUntilAsync(() => _host.Delivered.Count >= 2 && _host.Attentions == 1, ct);
        Assert.Equal(SecureMessage.FrameAck, _host.Delivered.ElementAt(0).Type);
        Assert.Equal(new byte[] { 2, 1, 0, 0, 0, 2, 0, 0, 0 }, _host.Delivered.ElementAt(1).Payload);
    }

    [Fact]
    public async Task ADeviceNotOnTheListIsTurnedAwayBeforeAnythingIsShown()
    {
        var refused = await Assert.ThrowsAsync<SecureRefusedException>(() => ConnectAsync(NewIdentity()));
        Assert.Equal("not-trusted", refused.Reason);
        Assert.Equal(0, _host.Attached);
    }

    /// <summary>The certificate alone is public; being on the list takes its key.</summary>
    [Fact]
    public async Task HoldingTheCertificateWithoutItsKeyIsNotEnough()
    {
        var admin = Trusted();
        var thief = NewIdentity();
        var ct = TestContext.Current.CancellationToken;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(_server.EndPoint, ct);
        await using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("x");
        var (_, hello) = (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, ct))!.Value;
        var signature = thief.Sign(SecureProtocol.Challenge(hello.AsSpan(1), _service.Fingerprint, admin.Fingerprint));
        await SecureProtocol.WriteAsync(ssl, SecureMessage.Auth, SecureProtocol.EncodeAuth(admin.Certificate.RawData, signature), ct);
        var (_, result) = (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, ct))!.Value;
        Assert.Equal("not-trusted", System.Text.Encoding.ASCII.GetString(result));
        Assert.Equal(0, _host.Attached);
    }

    /// <summary>
    /// A program on the device that gets the administrator to connect to it and passes everything on: the signature
    /// names the certificate the administrator saw, which is not the service's.
    /// </summary>
    [Fact]
    public async Task ASignatureMeantForAnotherServerDoesNotOpenThisOne()
    {
        var admin = Trusted();
        var middle = NewIdentity();
        var ct = TestContext.Current.CancellationToken;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(_server.EndPoint, ct);
        await using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("x");
        var (_, hello) = (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, ct))!.Value;
        var signature = admin.Sign(SecureProtocol.Challenge(hello.AsSpan(1), middle.Fingerprint, admin.Fingerprint));
        await SecureProtocol.WriteAsync(ssl, SecureMessage.Auth, SecureProtocol.EncodeAuth(admin.Certificate.RawData, signature), ct);
        var (_, result) = (await SecureProtocol.ReadAsync(ssl, SecureProtocol.MaxBeforeAuth, ct))!.Value;
        Assert.Equal("not-trusted", System.Text.Encoding.ASCII.GetString(result));
    }

    [Fact]
    public async Task AServiceThatIsNotTheOneKnownBeforeIsNotSpokenTo()
    {
        var admin = Trusted();
        var refused = await Assert.ThrowsAsync<SecureRefusedException>(() => SecureClient.ConnectAsync(
            "127.0.0.1", _server.EndPoint.Port, admin, NewIdentity().Fingerprint, _ => Task.FromResult(true), TestContext.Current.CancellationToken));
        Assert.Equal("changed", refused.Reason);
    }

    [Fact]
    public async Task AServiceSeenForTheFirstTimeIsAskedAboutAndNoMeansNo()
    {
        var admin = Trusted();
        string? asked = null;
        var refused = await Assert.ThrowsAsync<SecureRefusedException>(() => SecureClient.ConnectAsync(
            "127.0.0.1", _server.EndPoint.Port, admin, null, f => { asked = f; return Task.FromResult(false); }, TestContext.Current.CancellationToken));
        Assert.Equal("declined", refused.Reason);
        Assert.Equal(_service.Fingerprint, asked);
        Assert.Equal(0, _host.Attached);
    }

    [Fact]
    public async Task HoweverLongTheFirstTimeIsThoughtOverItConnectsAfterTheYes()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = Trusted();
        await using var client = await SecureClient.ConnectAsync(
            "127.0.0.1",
            _server.EndPoint.Port,
            admin,
            null,
            async _ =>
            {
                await Task.Delay(SecureProtocol.AuthTimeout + TimeSpan.FromSeconds(2), ct);
                return true;
            },
            ct);
        Assert.Equal(_service.Fingerprint, client.ServerFingerprint);
    }

    [Fact]
    public async Task TakenOffTheListMeansOutEvenWhileConnected()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = Trusted();
        await using var client = await ConnectAsync(admin);
        var closed = new TaskCompletionSource<string?>();
        client.Closed += closed.SetResult;
        client.Start();
        await _host.WaitAttachedAsync(ct);

        _trusted.TryRemove(admin.Fingerprint, out _);
        client.SendInput([2, 1, 0, 0, 0, 2, 0, 0, 0]);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.DoesNotContain(_host.Delivered, d => d.Type == SecureMessage.Input);
    }

    [Fact]
    public async Task TheNextAdministratorTakesOverAndTheFirstIsToldSo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var first = await ConnectAsync(Trusted());
        var closed = new TaskCompletionSource<string?>();
        first.Closed += closed.SetResult;
        first.Start();
        await _host.WaitAttachedAsync(ct);

        await using var second = await ConnectAsync(Trusted());
        second.Start();
        Assert.Equal("replaced", await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Contains(_host.Delivered, d => d.Type == SecureMessage.ReleaseAll);
    }

    [Fact]
    public async Task WhateverIsHeldDownIsLetGoWhenTheLinkIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await ConnectAsync(Trusted());
        client.Start();
        await _host.WaitAttachedAsync(ct);
        await client.DisposeAsync();
        await WaitUntilAsync(() => _host.Delivered.Any(d => d.Type == SecureMessage.ReleaseAll), ct);
    }

    [Fact]
    public void OnlyWholeFingerprintsCountAsAdministrators()
    {
        var one = new string('A', 64);
        var two = new string('b', 64);
        var list = AdminList.Parse([$"{one}; {two}\r\n", "AAAA BBBB", new string('A', 63), new string('G', 64), null, string.Empty]);
        Assert.Equal(2, list.Count);
        Assert.Contains(one.ToLowerInvariant(), list);
        Assert.Contains(two.ToUpperInvariant(), list);
    }

    [Fact]
    public async Task AFrameLargerThanAllowedIsRefusedBeforeItIsRead()
    {
        using var stream = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => SecureProtocol.ReadAsync(stream, SecureProtocol.MaxBeforeAuth, TestContext.Current.CancellationToken));
    }

    private Task<SecureClient> ConnectAsync(DeviceIdentity identity) => SecureClient.ConnectAsync(
        "127.0.0.1", _server.EndPoint.Port, identity, _service.Fingerprint, _ => Task.FromResult(false), TestContext.Current.CancellationToken);

    private DeviceIdentity NewIdentity()
    {
        var id = Guid.NewGuid().ToString("N");
        var identity = new DeviceIdentity(id, "test", DeviceIdentityStore.CreateAndStore(id));
        _identities.Add(identity);
        return identity;
    }

    private DeviceIdentity Trusted()
    {
        var identity = NewIdentity();
        _trusted[identity.Fingerprint] = true;
        return identity;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var until = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < until, "it never happened");
            await Task.Delay(20, ct);
        }
    }

    private sealed class FakeHost : ISecureDesktopHost
    {
        private volatile Action<SecureMessage, byte[]>? _send;
        private int _attached;
        private int _attentions;

        public ConcurrentQueue<(SecureMessage Type, byte[] Payload)> Delivered { get; } = new();

        public int Attached => _attached;

        public int Attentions => _attentions;

        public IDisposable Attach(Action<SecureMessage, byte[]> send)
        {
            _send = send;
            Interlocked.Increment(ref _attached);
            return new Nothing();
        }

        public void Deliver(SecureMessage type, byte[] payload) => Delivered.Enqueue((type, payload));

        public void SecureAttention() => Interlocked.Increment(ref _attentions);

        public void Send(SecureMessage type, byte[] payload) => _send!(type, payload);

        public Task WaitAttachedAsync(CancellationToken ct) => WaitUntilAsync(() => _send is not null, ct);

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
