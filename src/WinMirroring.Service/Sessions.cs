using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinMirroring.Service;

internal static class Sessions
{
    /// <summary>
    /// The session a person would be looking at: the console when it is in use, otherwise the first one that is
    /// active (a remote desktop), otherwise the console with its sign-in screen, or a remote desktop with one. Null when there is none yet.
    /// </summary>
    public static uint? InFront()
    {
        var console = Native.WTSGetActiveConsoleSessionId();
        var sessions = All();
        if (console != Native.NoSession && sessions.TryGetValue(console, out var state) && state == Native.WtsActive)
        {
            return console;
        }

        foreach (var (id, other) in sessions)
        {
            if (id != 0 && other == Native.WtsActive)
            {
                return id;
            }
        }

        if (console is not Native.NoSession and not 0)
        {
            return console;
        }

        // No console at all (some virtual machines): a remote desktop that has connected and not signed in yet.
        foreach (var (id, other) in sessions)
        {
            if (id != 0 && other == Native.WtsConnected)
            {
                return id;
            }
        }

        return null;
    }

    public static bool HasUser(uint session)
    {
        if (!Native.WTSQuerySessionInformationW(0, session, Native.WtsUserName, out var buffer, out _))
        {
            return false;
        }

        try
        {
            return !string.IsNullOrEmpty(Marshal.PtrToStringUni(buffer));
        }
        finally
        {
            Native.WTSFreeMemory(buffer);
        }
    }

    public static bool Runs(string process, uint session)
    {
        var found = false;
        foreach (var one in Process.GetProcessesByName(process))
        {
            using (one)
            {
                try
                {
                    found |= (uint)one.SessionId == session;
                }
                catch (InvalidOperationException)
                {
                    // Ended between being listed and being asked.
                }
            }
        }

        return found;
    }

    private static Dictionary<uint, int> All()
    {
        var result = new Dictionary<uint, int>();
        if (!Native.WTSEnumerateSessionsW(0, 0, 1, out var buffer, out var count))
        {
            return result;
        }

        try
        {
            var size = Marshal.SizeOf<Native.WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<Native.WTS_SESSION_INFO>(buffer + (i * size));
                result[info.SessionId] = info.State;
            }
        }
        finally
        {
            Native.WTSFreeMemory(buffer);
        }

        return result;
    }
}
