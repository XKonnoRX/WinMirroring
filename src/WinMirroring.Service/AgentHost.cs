using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using WinMirroring.Secure;

namespace WinMirroring.Service;

/// <summary>
/// Keeps an agent in the session in front, for as long as an administrator is connected and not a moment longer. The
/// service itself lives in session 0, where there are no desktops to see; the agent is the same exe, with the same
/// SYSTEM rights, started in the other session. They talk over a pipe only SYSTEM can open, and the process at the
/// other end is checked to be the one just started.
/// </summary>
internal sealed class AgentHost(ILogger logger) : ISecureDesktopHost, IDisposable
{
    private const uint TokenAllAccess = 0x000F01FF;
    private const int TokenSessionId = 12;
    private const uint CreateNoWindow = 0x08000000;
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(500);

    private readonly object _gate = new();
    private Attachment? _attachment;

    public IDisposable Attach(Action<SecureMessage, byte[]> send)
    {
        var attachment = new Attachment(this, send);
        Attachment? previous;
        lock (_gate)
        {
            previous = _attachment;
            _attachment = attachment;
        }

        previous?.Dispose();
        attachment.Start();
        return attachment;
    }

    public void Deliver(SecureMessage type, byte[] payload)
    {
        Attachment? attachment;
        lock (_gate)
        {
            attachment = _attachment;
        }

        attachment?.ToAgent(type, payload);
    }

    /// <summary>Works only where Windows allows services to raise it (the SoftwareSASGeneration policy); otherwise it does nothing.</summary>
    public void SecureAttention()
    {
        try
        {
            Native.SendSAS(asUser: false);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            logger.LogWarning("Ctrl+Alt+Del could not be sent: {Reason}", ex.Message);
        }
    }

    public void Dispose()
    {
        Attachment? attachment;
        lock (_gate)
        {
            attachment = _attachment;
            _attachment = null;
        }

        attachment?.Dispose();
    }

    private static Process StartAgent(uint session, string pipe)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no path to this exe");
        nint own = 0, token = 0;
        try
        {
            if (!Native.OpenProcessToken(Native.GetCurrentProcess(), TokenAllAccess, out own)
                || !Native.DuplicateTokenEx(own, TokenAllAccess, 0, impersonation: 2, type: 1, out token)
                || !Native.SetTokenInformation(token, TokenSessionId, ref session, sizeof(uint)))
            {
                throw new Win32Exception();
            }

            var startup = new Native.STARTUPINFO { cb = Marshal.SizeOf<Native.STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            var command = new StringBuilder($"\"{exe}\" --agent {pipe}");
            if (!Native.CreateProcessAsUserW(token, exe, command, 0, 0, false, CreateNoWindow, 0, Path.GetDirectoryName(exe), ref startup, out var created))
            {
                throw new Win32Exception();
            }

            var process = Process.GetProcessById((int)created.dwProcessId);
            Native.CloseHandle(created.hThread);
            Native.CloseHandle(created.hProcess);
            return process;
        }
        finally
        {
            if (token != 0)
            {
                Native.CloseHandle(token);
            }

            if (own != 0)
            {
                Native.CloseHandle(own);
            }
        }
    }

    private static NamedPipeServerStream CreatePipe(string name)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private sealed class Attachment(AgentHost owner, Action<SecureMessage, byte[]> send) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writing = new(1, 1);
        private volatile NamedPipeServerStream? _pipe;
        private byte[] _said = [];

        public void Start() => _ = Task.Run(LoopAsync);

        public void ToAgent(SecureMessage type, byte[] payload) => _ = WriteAsync(type, payload);

        public void Dispose() => _cts.Cancel();

        private async Task LoopAsync()
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (Sessions.InFront() is { } session)
                    {
                        await RunAgentAsync(session, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    owner.Log(ex);
                }

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                Tell(SecureMessage.State, SecureState.Ordinary.Encode());
                try
                {
                    await Task.Delay(Every, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>Passes it on, except a state that is the one said last: with nobody in front there is one twice a second.</summary>
        private void Tell(SecureMessage type, byte[] payload)
        {
            if (type == SecureMessage.State)
            {
                if (payload.AsSpan().SequenceEqual(_said))
                {
                    return;
                }

                _said = payload;
            }

            send(type, payload);
        }

        private async Task RunAgentAsync(uint session, CancellationToken ct)
        {
            var name = "WinMirroring.Secure." + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            await using var pipe = CreatePipe(name);
            using var agent = StartAgent(session, name);
            try
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(20));
                    await pipe.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
                }

                if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid) || pid != agent.Id)
                {
                    throw new InvalidOperationException("something other than the agent connected to its pipe");
                }

                _pipe = pipe;
                using var moved = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var watching = WatchSessionAsync(session, moved);
                try
                {
                    while (await SecureProtocol.ReadAsync(pipe, SecureProtocol.MaxFromDevice, moved.Token).ConfigureAwait(false) is var (type, payload))
                    {
                        if (type is SecureMessage.State or SecureMessage.Frame)
                        {
                            Tell(type, payload);
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Another session came to the front; the next agent is started there.
                }
                finally
                {
                    // Out of the way of writers before it is closed; one already writing finishes first.
                    await _writing.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    _pipe = null;
                    _writing.Release();
                    await moved.CancelAsync().ConfigureAwait(false);
                    await watching.ConfigureAwait(false);
                }
            }
            finally
            {
                // It lifts whatever it holds down when its pipe closes; given a moment for that, then ended.
                await pipe.DisposeAsync().ConfigureAwait(false);
                try
                {
                    if (!agent.WaitForExit(1500))
                    {
                        agent.Kill();
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                }
            }
        }

        private static async Task WatchSessionAsync(uint session, CancellationTokenSource moved)
        {
            try
            {
                while (Sessions.InFront() == session)
                {
                    await Task.Delay(Every, moved.Token).ConfigureAwait(false);
                }

                await moved.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task WriteAsync(SecureMessage type, byte[] payload)
        {
            try
            {
                await _writing.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    if (_pipe is { } pipe)
                    {
                        await SecureProtocol.WriteAsync(pipe, type, payload, _cts.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writing.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // The agent went away; the loop starts another.
            }
        }
    }

    private void Log(Exception ex) => logger.LogWarning("The agent could not run: {Reason}", ex.Message);
}
