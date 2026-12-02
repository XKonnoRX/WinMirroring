using System.Diagnostics;
using System.Net;
using System.ServiceProcess;
using Microsoft.Extensions.Logging;
using WinMirroring.Secure;

namespace WinMirroring.Service;

internal sealed class SecureDesktopService : ServiceBase
{
    public const string Name = "WinMirroringService";

    private SecureServer? _server;
    private AgentHost? _host;

    public SecureDesktopService()
    {
        ServiceName = Name;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        var logger = new EventLogLogger(EventLog);
        var certificate = ServiceSettings.LoadOrCreateCertificate();
        _host = new AgentHost(logger);
        _server = new SecureServer(certificate, ServiceSettings.IsTrusted, _host, logger, new IPEndPoint(IPAddress.Any, ServiceSettings.Port));
        _server.Start();
        logger.LogInformation("Listening on port {Port}; {Count} administrator certificate(s) on the list", ServiceSettings.Port, ServiceSettings.Admins().Count);
    }

    protected override void OnStop()
    {
        _server?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        _host?.Dispose();
    }

    protected override void OnShutdown() => OnStop();

    /// <summary>Who came, who was refused and what went wrong, in the Application log under the service's name.</summary>
    private sealed class EventLogLogger(EventLog log) : ILogger
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, long> _lastWarning = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var text = formatter(state, exception) + (exception is null ? string.Empty : Environment.NewLine + exception);

            // Somebody knocking over and over must not push everything else out of the log: one line a minute per
            // address ("Refused 10.0.0.5:51034: …" up to the port).
            if (logLevel == LogLevel.Warning && !IsNews(text.Split(':')[0]))
            {
                return;
            }

            var type = logLevel >= LogLevel.Error ? EventLogEntryType.Error
                : logLevel == LogLevel.Warning ? EventLogEntryType.Warning
                : EventLogEntryType.Information;
            try
            {
                log.WriteEntry(text, type);
            }
            catch (Exception)
            {
                // A log that cannot be written to is no reason to stop.
            }
        }

        private bool IsNews(string key)
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (_lastWarning.TryGetValue(key, out var last) && now - last < 60_000)
                {
                    return false;
                }

                if (_lastWarning.Count > 500)
                {
                    _lastWarning.Clear();
                }

                _lastWarning[key] = now;
                return true;
            }
        }
    }
}
