using System.ServiceProcess;

namespace WinMirroring.Service;

/// <summary>
/// Two programs in one exe, so that there is one file in Program Files to trust: the service, started by Windows with
/// no arguments, and the agent it starts in the session in front ("--agent" and a pipe name). Started by anybody else
/// neither does anything: a service outside the service manager fails at once, and an agent that is not SYSTEM ends.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--agent", var pipe])
        {
            return Agent.Run(pipe);
        }

        ServiceBase.Run(new SecureDesktopService());
        return 0;
    }
}
