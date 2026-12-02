using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.Logging;
using WinMirroring.App.Views;
using WinMirroring.Core;
using WinMirroring.Core.Settings;
using WinMirroring.Secure;

namespace WinMirroring.App.Services;

/// <summary>
/// The UAC prompt, the lock screen and the sign-in screen of other devices, as shown by the service installed there
/// (a program of its own, see docs/features). Opened by hand for a device, and by itself while that device's screen
/// is being watched: the window appears with the prompt and goes with it. Everything here runs on the window thread.
/// </summary>
public sealed class SecureDesktopCoordinator
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);
    private readonly Dictionary<string, Link> _links = [];
    private readonly MirroringNode _node;
    private readonly ILogger<SecureDesktopCoordinator> _logger;

    public SecureDesktopCoordinator(MirroringNode node, ILogger<SecureDesktopCoordinator> logger)
    {
        _node = node;
        _logger = logger;
    }

    /// <summary>This device's whole fingerprint: what goes on the list of a service for it to let this device in.</summary>
    public string OwnFingerprint => _node.Identity.Fingerprint;

    public string InstallCommand => $"msiexec /i WinMirroring-service-x64.msi /qn /norestart ADMINS={OwnFingerprint}";

    /// <summary>The windows that are open, to be closed with the app.</summary>
    public IEnumerable<Window> Windows => _links.Values.Select(l => l.Window).OfType<Window>().ToList();

    /// <summary>Opens the window for a device, or brings it forward. False when the device is not paired.</summary>
    public bool Open(string peerId)
    {
        if (LinkTo(peerId) is not { } link)
        {
            return false;
        }

        link.Manual = true;
        link.ShowWindow();
        link.Run();
        return true;
    }

    /// <summary>A view of the device's screen was opened here. A service seen before is listened to from now on.</summary>
    public void Watch(string peerId)
    {
        if (string.IsNullOrEmpty(_node.Settings.FindPairedById(peerId)?.ServiceFingerprint) || LinkTo(peerId) is not { } link)
        {
            return;
        }

        link.Watched = true;
        link.Run();
    }

    /// <summary>The last view of the device's screen was closed.</summary>
    public void Unwatch(string peerId)
    {
        if (_links.TryGetValue(peerId, out var link))
        {
            link.Watched = false;
            link.StopIfIdle();
        }
    }

    private Link? LinkTo(string peerId)
    {
        if (_links.TryGetValue(peerId, out var link))
        {
            return link;
        }

        return _node.Settings.FindPairedById(peerId) is { } record ? _links[peerId] = new Link(this, peerId, record.Name) : null;
    }

    private IReadOnlyList<string> HostsOf(string peerId)
    {
        var hosts = new List<string>();
        if (_node.Peers.TryGet(peerId, out var info) && info.TransportEndPoint?.Address is { } address)
        {
            hosts.Add(address.ToString());
        }

        hosts.AddRange(_node.Settings.FindPairedById(peerId)?.LastKnownAddresses ?? []);
        return hosts.Where(h => h.Length > 0).Distinct().ToList();
    }

    /// <summary>One device: its connection, kept up while anybody here wants it, and its window.</summary>
    internal sealed class Link(SecureDesktopCoordinator owner, string peerId, string name)
    {
        private CancellationTokenSource? _running;
        private SecureClient? _client;
        private bool _connecting;
        private bool _dismissed;

        public string Name => name;

        public SecureDesktopCoordinator Owner => owner;

        public SecureDesktopWindow? Window { get; private set; }

        public SecureState State { get; private set; } = SecureState.Ordinary;

        public bool Watched { get; set; }

        public bool Manual { get; set; }

        public SecureClient? Client => _client;

        private PairedPeer? Record => owner._node.Settings.FindPairedById(peerId);

        public void ShowWindow()
        {
            if (Window is null)
            {
                Window = new SecureDesktopWindow(this);
                Window.Closed += (_, _) =>
                {
                    Window = null;
                    Manual = false;
                    _dismissed = State.Secure; // closed over a prompt: not shown again until the next one
                    StopIfIdle();
                };
                Window.Show();
                _client?.ReleaseAll();
            }

            Window.BringForward();
        }

        /// <summary>Connects, unless it is or is just about to be: whatever ended it before is forgotten and it is tried at once.</summary>
        public void Run()
        {
            if (_running is not null && (_connecting || _client is not null))
            {
                return;
            }

            _running?.Cancel();
            _running = new CancellationTokenSource();
            _ = LoopAsync(_running.Token);
        }

        public void ForgetService()
        {
            if (Record is { } record)
            {
                record.ServiceFingerprint = string.Empty;
                owner._node.SaveSettings();
            }

            Run();
        }

        public void StopIfIdle()
        {
            if (Watched || Manual || Window is not null)
            {
                return;
            }

            _running?.Cancel();
            _running = null;
            owner._links.Remove(peerId);
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var ended = await OnceAsync(ct).ConfigureAwait(true);
                    State = SecureState.Ordinary;
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    Window?.ShowEnded(ended);
                    if (ended is "replaced" or "not-trusted" or "changed" or "declined" or "protocol")
                    {
                        // Not something that passes by itself: the next try is a person's to make.
                        if (!Manual)
                        {
                            Window?.Close();
                        }

                        return;
                    }

                    await Task.Delay(RetryAfter, ct).ConfigureAwait(true);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (_running?.Token == ct)
                {
                    _running = null;
                }
            }
        }

        /// <summary>One connection from beginning to end; says how it ended.</summary>
        private async Task<string> OnceAsync(CancellationToken ct)
        {
            var hosts = owner.HostsOf(peerId);
            if (hosts.Count == 0)
            {
                return "no-address";
            }

            Window?.ShowConnecting();
            var (client, failure) = await ConnectAsync(hosts, ct).ConfigureAwait(true);
            if (client is null)
            {
                return failure;
            }

            if (Record is { } record && record.ServiceFingerprint != client.ServerFingerprint)
            {
                record.ServiceFingerprint = client.ServerFingerprint;
                owner._node.SaveSettings();
            }

            owner._logger.LogInformation("Connected to the service on {Peer}", name);
            var closed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (client)
            {
                var dispatcher = Application.Current.Dispatcher;
                client.Closed += reason => closed.TrySetResult(reason ?? "lost");
                client.StateChanged += state => dispatcher.BeginInvoke(() => OnState(client, state));
                client.FrameArrived += jpeg =>
                {
                    var picture = SecureDesktopWindow.Decode(jpeg);
                    dispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(_client, client) && picture is not null)
                        {
                            Window?.ShowFrame(picture);
                        }

                        client.AckFrame();
                    });
                };
                using var stop = ct.Register(() => closed.TrySetResult("cancelled"));
                _client = client;
                Window?.ShowState(State);
                client.Start();
                var reason = await closed.Task.ConfigureAwait(true);
                if (ReferenceEquals(_client, client))
                {
                    _client = null;
                }

                owner._logger.LogInformation("The link to the service on {Peer} ended: {Reason}", name, reason);
                return reason;
            }
        }

        /// <summary>Tries the addresses in turn. A service that answered and said no is an answer; the rest are not tried.</summary>
        private async Task<(SecureClient? Client, string Failure)> ConnectAsync(IReadOnlyList<string> hosts, CancellationToken ct)
        {
            var failure = string.Empty;
            _connecting = true;
            try
            {
                foreach (var host in hosts)
                {
                    try
                    {
                        return (await SecureClient.ConnectAsync(
                            host, SecureProtocol.DefaultPort, owner._node.Identity, Record?.ServiceFingerprint, AcceptNewAsync, ct).ConfigureAwait(true), string.Empty);
                    }
                    catch (SecureRefusedException ex)
                    {
                        owner._logger.LogInformation("The service on {Peer} ({Host}): {Reason}", name, host, ex.Reason);
                        return (null, ex.Reason);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return (null, "cancelled");
                    }
                    catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
                    {
                        failure = ex is OperationCanceledException ? "не отвечает" : ex.Message;
                    }
                }
            }
            finally
            {
                _connecting = false;
            }

            return (null, "unreachable:" + failure);
        }

        private void OnState(SecureClient client, SecureState state)
        {
            if (!ReferenceEquals(_client, client))
            {
                return;
            }

            State = state;
            if (!state.Secure)
            {
                _dismissed = false;
                if (Window is not null && !Manual)
                {
                    Window.Close();
                    return;
                }
            }
            else if (Window is null && Watched && !_dismissed)
            {
                ShowWindow();
            }

            Window?.ShowState(state);
        }

        private Task<bool> AcceptNewAsync(string fingerprint) => Application.Current.Dispatcher.InvokeAsync(() =>
            Window is not null && MessageBox.Show(
                Window,
                $"На «{name}» отвечает служба WinMirroring, с которой это устройство ещё не соединялось.\n\n"
                + $"Её отпечаток:\n{string.Join(" ", fingerprint.Chunk(8).Select(c => new string(c)))}\n\n"
                + @"Он же записан на том компьютере в HKLM\SOFTWARE\WinMirroring\Service, значение Fingerprint."
                + "\n\nПароль, набранный на экране входа, увидит тот, кто отвечает под этим отпечатком. Доверять?",
                "Служба WinMirroring",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes).Task;
    }
}
