using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using WinMirroring.Input.Injection;
using WinMirroring.Input.Screen;
using WinMirroring.Secure;

namespace WinMirroring.Service;

/// <summary>
/// The part that is in the session: says which desktop has the keyboard, sends pictures of it while it is a protected
/// one, and presses what it is told to press there. On the ordinary desktop it does neither, and the check is made
/// here, next to the act, on the thread that does it: the service being told to is not enough.
/// </summary>
internal static class Agent
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public static int Run(string pipeName)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!identity.IsSystem)
            {
                return 2;
            }
        }

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(15_000);

        using var ending = new CancellationTokenSource();
        var toService = new BlockingCollection<(SecureMessage, byte[])>();
        var input = new BlockingCollection<(SecureMessage Type, byte[] Payload)>();
        var acknowledged = new ManualResetEventSlim(true);

        var writer = new Thread(() => Write(pipe, toService, ending)) { IsBackground = true };
        var presser = new Thread(() => Press(input)) { IsBackground = true };
        var watcher = new Thread(() => Watch(toService, acknowledged, ending.Token)) { IsBackground = true };
        writer.Start();
        presser.Start();
        watcher.Start();

        try
        {
            while (SecureProtocol.ReadAsync(pipe, SecureProtocol.MaxFromAdmin, ending.Token).GetAwaiter().GetResult() is var (type, payload))
            {
                if (type == SecureMessage.FrameAck)
                {
                    acknowledged.Set();
                }
                else
                {
                    input.Add((type, payload));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
        {
        }

        // Nothing may stay pressed on a sign-in screen because a link was lost.
        input.Add((SecureMessage.ReleaseAll, []));
        input.CompleteAdding();
        presser.Join(1000);
        ending.Cancel();
        return 0;
    }

    private static void Write(Stream pipe, BlockingCollection<(SecureMessage Type, byte[] Payload)> queue, CancellationTokenSource ending)
    {
        try
        {
            foreach (var (type, payload) in queue.GetConsumingEnumerable(ending.Token))
            {
                SecureProtocol.WriteAsync(pipe, type, payload, ending.Token).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            ending.Cancel();
        }
    }

    private static void Press(BlockingCollection<(SecureMessage Type, byte[] Payload)> queue)
    {
        var desktop = new InputDesktop();
        var sink = new TrackingInjectionSink(new LocalInjectionSink());
        while (!queue.IsCompleted)
        {
            var has = queue.TryTake(out var item, 200);

            // The key that answers a prompt is still down when the prompt and its desktop go away. Whatever was put
            // down there is lifted here; lifting is the one thing done on the ordinary desktop, and only of those.
            if (!InputDesktop.IsSecure(desktop.Follow()))
            {
                sink.ReleaseAll();
                continue;
            }

            if (!has)
            {
                continue;
            }

            try
            {
                if (item.Type == SecureMessage.ReleaseAll)
                {
                    sink.ReleaseAll();
                }
                else if (item.Type == SecureMessage.Input)
                {
                    InjectionCodec.Apply(item.Payload, sink);
                }
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                // Not a message this version knows how to read: nothing is pressed.
            }
        }
    }

    private static void Watch(BlockingCollection<(SecureMessage, byte[])> toService, ManualResetEventSlim acknowledged, CancellationToken ct)
    {
        var desktop = new InputDesktop();
        using var self = Process.GetCurrentProcess();
        var session = (uint)self.SessionId;
        SecureState? last = null;
        var kindAt = 0L;
        byte[] shown = [];
        while (!ct.WaitHandle.WaitOne(Tick))
        {
            try
            {
                var secure = InputDesktop.IsSecure(desktop.Follow());
                var state = SecureState.Ordinary;
                if (secure)
                {
                    // Looked up when the desktop changes hands, and again now and then: a prompt can follow a lock.
                    var kind = last is { Secure: true } && Environment.TickCount64 - kindAt < 1000 ? last.Kind : null;
                    if (kind is null)
                    {
                        kind = KindOf(session);
                        kindAt = Environment.TickCount64;
                    }

                    var area = VirtualScreen.Current;
                    state = new SecureState(true, kind, area.Left, area.Top, area.Width, area.Height);
                }

                if (state != last)
                {
                    toService.Add((SecureMessage.State, state.Encode()), ct);
                    shown = []; // whatever is on a newly shown desktop is news
                    last = state;
                }

                if (!secure || !acknowledged.IsSet)
                {
                    continue;
                }

                if (Capture(new Rectangle(state.Left, state.Top, state.Width, state.Height), ref shown) is { } picture)
                {
                    acknowledged.Reset();
                    toService.Add((SecureMessage.Frame, picture), ct);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ExternalException or ArgumentException)
            {
                // The desktop changed under the picture being taken; the next look is at the new one.
            }
        }
    }

    private static string KindOf(uint session) =>
        Sessions.Runs("LogonUI", session) ? Sessions.HasUser(session) ? "lock" : "logon"
        : Sessions.Runs("consent", session) ? "uac"
        : "secure";

    /// <summary>The whole desktop as a JPEG, or null when it looks exactly as it did last time.</summary>
    private static byte[]? Capture(Rectangle screen, ref byte[] shown)
    {
        using var bitmap = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(screen.Location, Point.Empty, screen.Size, CopyPixelOperation.SourceCopy);
        }

        var data = bitmap.LockBits(new Rectangle(Point.Empty, screen.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var length = data.Stride * data.Height;
            unsafe
            {
                var pixels = new ReadOnlySpan<byte>((void*)data.Scan0, length);
                if (pixels.SequenceEqual(shown))
                {
                    return null;
                }

                if (shown.Length != length)
                {
                    shown = new byte[length];
                }

                pixels.CopyTo(shown);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        using var stream = new MemoryStream();
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, 80L);
        bitmap.Save(stream, Jpeg, parameters);
        return stream.ToArray();
    }
}
