using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;
using WinMirroring.App.Services;
using WinMirroring.App.ViewModels;
using WinMirroring.App.Views;
using WinMirroring.Core;
using WinMirroring.Core.Pairing;
using WinMirroring.Core.Settings;
using WinMirroring.Audio;
using WinMirroring.Clipboard;
using WinMirroring.Input;
using WinMirroring.Screen;

namespace WinMirroring.App;

public partial class App : Application
{
    private const string MutexName = @"Local\WinMirroring.App.SingleInstance";
    private const string RestartedArgument = "--restarted";

    /// <summary>Set by the update script (or "WinMirroring.exe --exit") to make the running instance exit cleanly.</summary>
    private const string ExitEventName = @"Local\WinMirroring.App.Exit";

    /// <summary>How long one shutdown step may take, and the whole shutdown before the process ends itself.</summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ExitBudget = TimeSpan.FromSeconds(12);

    private readonly ManualResetEventSlim _exitFinished = new(false);
    private EventWaitHandle? _exitSignal;

    private Mutex? _singleInstance;
    private ServiceProvider? _services;
    private TaskbarIcon? _trayIcon;
    private bool _quiet;
    private MainWindow? _mainWindow;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Elevated helper run: add a resolution to the virtual monitor driver, then exit (no UI, no single-instance lock).
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], WinMirroring.Screen.Display.VirtualDisplaySetup.Argument, StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(WinMirroring.Screen.Display.VirtualDisplaySetup.Run(e.Args[1]));
            return;
        }

        // Elevated helper run: install the virtual monitor driver from the package winget unpacked, then exit.
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], WinMirroring.Screen.Display.VirtualDisplaySetup.InstallArgument, StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(WinMirroring.Screen.Display.VirtualDisplaySetup.Install(e.Args[1], e.Args.Length >= 3 ? e.Args[2] : null));
            return;
        }

        // "--exit": ask the running instance to close (used by the update script), nothing else.
        if (e.Args.Contains("--exit", StringComparer.OrdinalIgnoreCase))
        {
            if (EventWaitHandle.TryOpenExisting(ExitEventName, out var running))
            {
                using (running)
                {
                    running.Set();
                }
            }

            Shutdown();
            return;
        }

        // After "restart as administrator" the old instance is still shutting down: wait for it.
        var restarted = e.Args.Contains(RestartedArgument, StringComparer.OrdinalIgnoreCase);
        _singleInstance = new Mutex(initiallyOwned: false, MutexName);
        bool owned;
        try
        {
            owned = _singleInstance.WaitOne(restarted ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            owned = true;
        }

        if (!owned)
        {
            _singleInstance.Dispose();
            _singleInstance = null;
            MessageBox.Show("WinMirroring уже запущен. Ищите значок в области уведомлений.", "WinMirroring", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ConfigureLogging();
        ListenForExitSignal();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Warning(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        _services = BuildServices();

        var node = _services.GetRequiredService<MirroringNode>();
        var health = _services.GetRequiredService<FeatureHealth>();
        var input = _services.GetRequiredService<InputSharingService>();
        var clipboard = _services.GetRequiredService<ClipboardSyncService>();
        var audio = _services.GetRequiredService<AudioService>();
        var screen = _services.GetRequiredService<ScreenStreamingService>();

        // A pairing can now end from the other side — a device that was forgotten over there is forgotten here as
        // soon as it says so, which it does by connecting. That is a thing to be told about rather than to find
        // out later from a device that is suddenly missing from the list.
        node.Sessions.UnpairedByPeer += peer => Dispatcher.BeginInvoke(() => ShowNotification(
            "Сопряжение разорвано",
            $"«{peer}» больше не сопряжено с этим устройством — там его разорвали, поэтому и здесь оно убрано из списка. "
            + "Чтобы снова работать вместе, устройства нужно сопрячь заново."));

        try
        {
            await node.StartAsync();
            health.Set("Сеть", true, "работает");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Node failed to start");
            health.Set("Сеть", false, ex.Message);
        }

        // Every feature starts on its own: one failing must not take the others down.
        health.Start("Общий ввод", () =>
        {
            input.Start();

            // The virtual monitor is two different things and the pointer belongs on only one of them: it is a
            // second screen somebody is looking at on another device, or it is where a window sent away is parked
            // out of sight. Only the screen service knows which, so it is asked.
            WinMirroring.Input.Screen.MonitorCatalog.VirtualMonitorIsHidden = () => screen.ExtendedTo is null;

            // Monitors plugged in, removed or rearranged: the layout's per-monitor cells and edges follow at once.
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => input.RefreshMonitors();
            input.RemoteInputBlocked += (peer, window) => Dispatcher.BeginInvoke(() => ShowNotification(
                $"{peer}: окно администратора не принимает ввод",
                $"«{(window.Length > 0 ? window : "Окно")}» запущено с правами администратора, и Windows не пропускает в него ввод с другого устройства. " +
                $"Курсор можно увести обратно через край или Ctrl+Alt+Home. Чтобы управлять такими окнами, включите на {peer} «Управление окнами администратора» (вкладка «Настройки»)."));
            input.KeyboardLayoutMissing += name => Dispatcher.BeginInvoke(() => ShowNotification(
                "WinMirroring: нет такой раскладки",
                $"На этом устройстве нет раскладки «{name}», поэтому язык ввода не переключился вслед за другим устройством. " +
                "Добавьте этот язык: Параметры → Время и язык → Язык и регион."));
        });

        // Layouts only switch to ones installed here, so the list is worth comparing between devices.
        var layoutNames = WinMirroring.Input.Keyboard.KeyboardLayouts.Installed()
            .Select(WinMirroring.Input.Keyboard.KeyboardLayouts.DisplayName)
            .Distinct()
            .ToList();
        health.Set("Раскладка клавиатуры", true, layoutNames.Count == 0 ? "не удалось прочитать список раскладок" : "здесь: " + string.Join(", ", layoutNames));
        health.Start("Буфер обмена", clipboard.Start);
        clipboard.TransferProgress += p => Dispatcher.BeginInvoke(() => ShowFileTransfer(p));
        health.Start("Файлы и версии устройств", () =>
        {
            _services.GetRequiredService<DeviceInfoService>().Start();
            var peerFiles = _services.GetRequiredService<PeerFilesService>();

            // Files another device sends here are only opened or installed after the user here agrees.
            peerFiles.Confirm = (title, text) => Dispatcher.InvokeAsync(() =>
                MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes).Task;
            peerFiles.Notify = (title, text) => Dispatcher.BeginInvoke(() => ShowNotification(title, text));
            peerFiles.Start();
        });
        health.Start("Выполнение команд", () =>
        {
            var shell = _services.GetRequiredService<WinMirroring.Shell.ShellService>();

            // A console here is never opened behind the user's back: the setting is off until they turn it on, the
            // first one each device asks for is confirmed in front of whoever is sitting here, and both opening and
            // closing one say so on the screen.
            shell.Confirm = (title, text) => Dispatcher.InvokeAsync(() =>
                MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes).Task;
            shell.Notify = (title, text) => Dispatcher.BeginInvoke(() => ShowNotification($"WinMirroring: {title}", text));
            shell.Start();

            // And the other direction: a tool on this machine asks this app to run something on a device, rather
            // than being a device of its own with an identity and pairings of its own. Nothing new is granted —
            // whoever is signed in here can already open a console on any paired device from this app's own
            // window — so the pipe is theirs alone and it is open whenever the app is.
            _services.GetRequiredService<WinMirroring.Shell.Local.LocalShellServer>().Start();
        });
        health.Start("Главное окно", () =>
        {
            var hub = _services.GetRequiredService<HubUi>();
            hub.OpenSettings = ShowMainWindow;
            hub.Register();
            _services.GetRequiredService<SettingsUi>().Register();

            // A text box tapped through a view of this screen brings the viewer's keyboard up.
            _services.GetRequiredService<RemoteKeyboardWatcher>().Start();

            var panel = _services.GetRequiredService<PanelUi>();
            panel.Hide = HideWebPanel;
            panel.IsShown = () => _webPanel is { IsVisible: true };
            panel.OpenHub = ShowHub;
            panel.OpenSettings = ShowMainWindow;
            panel.OpenButtonEditor = ShowButtonEditor;
            panel.HideButton = HideFloatingMenu;
            panel.Register();
            if (!Views.WebWindow.IsAvailable)
            {
                throw new InvalidOperationException($"нет собранного интерфейса в {Views.WebWindow.RootDirectory}");
            }

            // Start the browser runtime now, in the background, so the first window does not wait for it.
            Views.WebWindow.WarmUp();
        });
        health.Start("Перетаскивание файлов", () =>
        {
            // Started regardless: it also hands dragged windows over. Only the file part needs the OLE surface.
            _services.GetRequiredService<DragDropCoordinator>().Start();
            if (clipboard.Drag is null)
            {
                throw new InvalidOperationException("OLE drag and drop is unavailable on this device");
            }
        });
        health.Start("Звук", () =>
        {
            audio.Start();
            input.ControlledByChanged += audio.SetFocusTarget;
            screen.ViewersChanged += audio.SetViewers;
        });
        health.Start("Экран и окна", () =>
        {
            screen.ViewerOpened += viewer => Dispatcher.BeginInvoke(() => OpenViewerWindow(viewer));
            screen.SourcesChanged += () => Dispatcher.BeginInvoke(UpdateKeepAwake);
            screen.Start();
            screen.AttachWindowDrag(input);
        });
        health.Start("Второй монитор", () =>
        {
            screen.AddDisplayModeAsync = (width, height) => Dispatcher.Invoke(() =>
            {
                ShowNotification("WinMirroring: разрешение для второго монитора",
                    $"Добавляю в драйвер виртуального монитора разрешение {width}×{height}. Windows попросит права администратора, мониторы на секунду мигнут. Это нужно один раз.");
                return WinMirroring.Screen.Display.VirtualDisplaySetup.AddModeElevatedAsync(width, height);
            });
            screen.SideOf = peerId => input.SideOf(peerId) ?? "right";
            input.IsCrossingSuppressed = screen.IsExtendedTo;
            screen.ExtendFailed += (peer, reason) => Dispatcher.BeginInvoke(() => ShowNotification($"Второй монитор: {peer}", $"Не получилось: {reason}."));
            screen.ExtendedChanged += peerId => Dispatcher.BeginInvoke(() =>
            {
                if (peerId is not null && _services?.GetService<MainViewModel>() is { } vm)
                {
                    var name = vm.ReadyPeers.FirstOrDefault(p => p.Id == peerId)?.Name ?? peerId;
                    ShowNotification("WinMirroring: второй монитор", $"Рабочий стол расширен на {name}. Окна можно перетаскивать на него или отправлять из панели («Отправить окно»). Выключить — в панели, «Использовать как второй монитор».");
                }
            });
            screen.DetachLeftoverDisplay();
        });
        if (health.Snapshot.Any(f => f.Name == "Второй монитор" && f.Ok))
        {
            health.Set("Второй монитор", true, ScreenStreamingService.IsVirtualDisplayAvailable
                ? "драйвер виртуального монитора найден"
                : "драйвер виртуального монитора не установлен (нужен только устройству, чей экран расширяется)");
        }
        health.Start("Диагностика", _services.GetRequiredService<DiagnosticsService>().Start);

        // Control of administrator windows: a separate elevated helper does the injecting while this app stays normal.
        var adminInjector = _services.GetRequiredService<WinMirroring.Input.Injection.ElevatedInjector>();
        adminInjector.StateChanged += (active, detail) => Dispatcher.BeginInvoke(() =>
        {
            health.Set("Управление окнами администратора", true, active ? detail : $"выключено: {detail}");
            _services?.GetService<MainViewModel>()?.SetAdminControlState(active, detail);
            ShowNotification("WinMirroring: окна администратора", detail);
        });
        if (WinMirroring.Input.Injection.ElevatedInjector.HelperPath is null)
        {
            health.Set("Управление окнами администратора", true, "вспомогательная программа WinMirroring.InputHost.exe не входит в эту сборку");
        }
        else if (node.Settings.Input.ElevatedInjector)
        {
            health.Set("Управление окнами администратора", true, "включаю…");
            _ = adminInjector.EnableAsync();
        }
        else
        {
            health.Set("Управление окнами администратора", true, "выключено (окна администратора не принимают ввод с других устройств)");
        }

        _quiet = node.Settings.QuietMode;
        CreateTrayIcon();
        CreateFloatingMenu(node);
        _services.GetRequiredService<DialogPairingUi>().Notify = ShowNotification;
        if (health.Failures.Any())
        {
            ShowNotification("WinMirroring: не всё запустилось", string.Join("; ", health.Failures.Select(f => $"{f.Name}: {f.Detail}")));
        }

        // Quiet mode means tray-only; "--minimized" is the one-off form of the same thing for a normal start.
        if (!_quiet && !e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
        {
            ShowHub();
        }

        StartUpdateChecks(node);
    }

    private GithubUpdater? _updater;
    private System.Windows.Threading.DispatcherTimer? _updateTimer;
    private bool _updating;
    private string? _pendingUpdateZip;
    private string? _pendingUpdateTag;

    private void StartUpdateChecks(MirroringNode node)
    {
        _updater = _services!.GetRequiredService<GithubUpdater>();
        _updateNode = node;
        var updater = _updater;
        _ = Task.Run(updater.CleanUpLeftovers);

        // The timer runs whether or not updating by itself is switched on, and the switch is read at every tick:
        // it used to be read once, here, so that turning it on or off did nothing until the program was restarted.
        // One check shortly after launch (the app is idle then, so an update installs at once), then every few hours.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8));
            await RunUpdateFlowAsync(manual: false);
        });

        _updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += async (_, _) => await RunUpdateFlowAsync(manual: false);
        _updateTimer.Start();
    }

    public async Task CheckForUpdatesNowAsync() => await RunUpdateFlowAsync(manual: true);

    /// <summary>Next automatic check: soon after a failure (GitHub unreachable), otherwise in a few hours.</summary>
    private void ScheduleNextUpdateCheck(bool failed)
    {
        if (_updateTimer is null)
        {
            return;
        }

        var interval = failed ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(6);
        if (_updateTimer.Interval != interval)
        {
            _updateTimer.Interval = interval;
        }
    }

    private MirroringNode? _updateNode;

    /// <summary>How often a downloaded update that is waiting for the device to be free looks whether it is.</summary>
    private static readonly TimeSpan PendingUpdateLooksEvery = TimeSpan.FromMinutes(1);

    private async Task RunUpdateFlowAsync(bool manual)
    {
        if (_updater is null || _updating || _exiting || (!manual && _updateNode?.Settings.AutoUpdate == false))
        {
            return;
        }

        _updating = true;
        try
        {
            // A previously downloaded update that was waiting for the app to become idle: install it now — or,
            // while the device is still busy, leave it and look again in a minute. (It used to look only at the
            // next check, six hours on, and a tick that found the device busy fetched the whole archive again.)
            if (_pendingUpdateZip is { } pending && File.Exists(pending))
            {
                if (!manual && !IsIdleForUpdate())
                {
                    return;
                }

                Install(pending, _pendingUpdateTag ?? "обновление");
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            var check = await _updater.CheckAsync(cts.Token);
            if (check.Status == UpdateCheckStatus.Failed)
            {
                // Not known whether a newer version exists: say so, and ask again soon rather than in hours.
                ScheduleNextUpdateCheck(failed: true);
                if (manual)
                {
                    var retry = _updateTimer is null ? string.Empty : "; попробую ещё раз через 30 минут";
                    ShowNotification("WinMirroring: обновление", $"Не удалось проверить обновления: {check.Error}. Сейчас установлена {GithubUpdater.CurrentVersion}{retry}.");
                }

                return;
            }

            ScheduleNextUpdateCheck(failed: false);
            if (check.Update is not { } update)
            {
                if (manual)
                {
                    ShowNotification("WinMirroring", $"Установлена последняя версия ({GithubUpdater.CurrentVersion}).");
                }

                return;
            }

            ShowNotification("WinMirroring: обновление", $"Скачиваю версию {update.Tag}…");

            // On the screen rather than only in a notification: the build is seventy megabytes, so this is the part
            // that is actually waited through, and a notification cannot say how far it has got.
            var progress = new Progress<UpdateProgress>(p =>
                ShowProgress($"Обновление {update.Tag}", "Обновление скачано", "Скачиваю с GitHub", p.Done, p.Total, finished: false, ok: true));
            var zip = await _updater.DownloadAsync(update, progress, cts.Token);
            if (zip is null)
            {
                ScheduleNextUpdateCheck(failed: true);
                ShowProgress($"Обновление {update.Tag}", "Обновление не скачалось", "GitHub не отдал файл", 0, 0, finished: true, ok: false);
                ShowNotification("WinMirroring: обновление", $"Не удалось скачать {update.Tag} с GitHub, попробую ещё раз через 30 минут.");
                return;
            }

            if (!manual && !IsIdleForUpdate())
            {
                _pendingUpdateZip = zip;
                _pendingUpdateTag = update.Tag;
                if (_updateTimer is { } timer)
                {
                    timer.Interval = PendingUpdateLooksEvery;
                }

                ShowProgress($"Обновление {update.Tag}", "Обновление готово", "Установится, когда устройство освободится", 1, 1, finished: true, ok: true);
                ShowNotification("WinMirroring: обновление", $"Версия {update.Tag} готова — установится, когда устройство освободится или при следующем запуске.");
                return;
            }

            Install(zip, update.Tag);
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>Hands the archive to the update script, and says so if that could not even be started.</summary>
    private void Install(string zip, string tag)
    {
        Installing(tag);
        if (_updater?.Apply(zip) == true)
        {
            return;
        }

        // Nothing will restart the program now: the indicator must not go on saying that it is being installed.
        _pendingUpdateZip = null;
        ScheduleNextUpdateCheck(failed: true);
        ShowProgress($"Обновление {tag}", "Обновление не установлено", "Не удалось запустить update.ps1", 0, 0, finished: true, ok: false);
        ShowNotification("WinMirroring: обновление", $"Не удалось установить {tag}: рядом с программой нет update.ps1 или его не удалось запустить. Подробности в журнале.");
    }

    private bool IsIdleForUpdate()
    {
        if (_services is null)
        {
            return true;
        }

        var screen = _services.GetService<ScreenStreamingService>();
        var input = _services.GetService<InputSharingService>();
        return (screen is null || !screen.HasActivity) && (input is null || !input.IsBeingControlled);
    }

    /// <summary>The update script sets the event: exit the normal way (speakers unmuted, virtual monitor detached).</summary>
    private void ListenForExitSignal()
    {
        _exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        var signal = _exitSignal;
        new Thread(() =>
        {
            try
            {
                signal.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!_exiting)
            {
                Log.Information("Exit requested from outside (update)");
                Dispatcher.BeginInvoke(() => _ = ExitAsync());
            }
        })
        {
            IsBackground = true,
            Name = "WinMirroring.ExitSignal",
        }.Start();
    }

    private static void ConfigureLogging()
    {
        var logDirectory = Path.Combine(SettingsStore.DefaultDataDirectory, "logs");
        Directory.CreateDirectory(logDirectory);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(logDirectory, "app-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        Log.Information("WinMirroring {Version} starting", typeof(App).Assembly.GetName().Version);
    }

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(new SerilogLoggerFactory(Log.Logger));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<DialogPairingUi>();
        services.AddSingleton<FeatureHealth>();
        services.AddSingleton<DiagnosticsService>();
        services.AddSingleton<IPairingUserInterface>(sp => sp.GetRequiredService<DialogPairingUi>());
        services.AddSingleton(sp => new MirroringNode(
            new NodeOptions(),
            sp.GetRequiredService<IPairingUserInterface>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<InputSharingService>();
        services.AddSingleton<WinMirroring.Input.Injection.ElevatedInjector>();
        services.AddSingleton<ClipboardSyncService>();
        services.AddSingleton<AudioService>();
        services.AddSingleton<DragDropCoordinator>();
        services.AddSingleton<ScreenStreamingService>();
        services.AddSingleton<WinMirroring.Shell.ShellService>();
        services.AddSingleton<WinMirroring.Shell.Local.LocalShellServer>();
        services.AddSingleton<GithubUpdater>();
        services.AddSingleton<ButtonBarService>();
        services.AddSingleton<DeviceInfoService>();
        services.AddSingleton<PeerFilesService>();
        services.AddSingleton<UiBridge>();
        services.AddSingleton<HubUi>();
        services.AddSingleton<SettingsUi>();
        services.AddSingleton<RemoteGuard>();
        services.AddSingleton<SecureDesktopCoordinator>();
        services.AddSingleton<RemoteKeyboardWatcher>();
        services.AddSingleton<IViewerControl>(_ => this);
        services.AddSingleton<PanelUi>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }

    private void CreateTrayIcon()
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) => FillTrayMenu(menu);
        FillTrayMenu(menu);

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = "WinMirroring",
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Assets/app.ico")),
            ContextMenu = menu,
        };
        _trayIcon.TrayLeftMouseUp += (_, _) => ShowHub();
        _trayIcon.ForceCreate();
    }

    /// <summary>Quick actions in the tray menu, rebuilt each time it opens (devices and sound targets change).</summary>
    private void FillTrayMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header = "Открыть WinMirroring", FontWeight = FontWeights.SemiBold, Command = new RelayCommand(ShowMainWindow) });

        if (_services?.GetService<MainViewModel>() is { } vm)
        {
            menu.Items.Add(new MenuItem { Header = "Вернуть курсор", Command = new RelayCommand(() => ShowNotification("WinMirroring", vm.ReturnCursor())) });
            menu.Items.Add(new MenuItem { Header = "Вернуть окна на место", Command = new RelayCommand(() => ShowNotification("WinMirroring", vm.ReturnWindows())) });
            if (!_quiet)
            {
                menu.Items.Add(new MenuItem { Header = "Показать кнопку меню", Command = new RelayCommand(ShowFloatingMenu) });
            }
            menu.Items.Add(new Separator());

            var peers = vm.ReadyPeers;
            var sound = new MenuItem { Header = "Звук этого устройства" };
            sound.Items.Add(CheckItem("Автоматически: за вводом и просмотром", vm.SoundAutomatic, () => vm.SendSoundTo(null)));
            sound.Items.Add(CheckItem("Только здесь", vm.SoundKeptHere, vm.KeepSoundHere));
            foreach (var peer in peers)
            {
                sound.Items.Add(CheckItem($"Всегда на {peer.Name}", vm.IsSoundSentTo(peer.Id), () => vm.SendSoundTo(peer.Id, peer.Name)));
            }

            menu.Items.Add(sound);
            if (peers.Count > 0)
            {
                var listen = new MenuItem { Header = "Слушать здесь звук устройства" };
                var screens = new MenuItem { Header = "Показать экран устройства" };
                var screen = _services.GetRequiredService<ScreenStreamingService>();
                foreach (var peer in peers)
                {
                    listen.Items.Add(CheckItem(peer.Name, vm.IsSoundFrom(peer.Id), () => _ = vm.ToggleSoundHereAsync(peer.Id, peer.Name)));
                    screens.Items.Add(new MenuItem { Header = peer.Name, Command = new RelayCommand(() => _ = screen.RequestScreenAsync(peer.Id)) });
                }

                var extend = new MenuItem { Header = "Использовать как второй монитор" };
                var become = new MenuItem { Header = "Стать вторым монитором для" };
                foreach (var peer in peers)
                {
                    extend.Items.Add(CheckItem(peer.Name, vm.IsSecondMonitor(peer.Id), () => _ = vm.ToggleSecondMonitorAsync(peer.Id, peer.Name)));
                    become.Items.Add(new MenuItem { Header = peer.Name, Command = new RelayCommand(() => _ = vm.BecomeSecondMonitorAsync(peer.Id, peer.Name)) });
                }

                menu.Items.Add(listen);
                menu.Items.Add(screens);
                menu.Items.Add(extend);
                menu.Items.Add(become);
            }
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Выход", Command = new RelayCommand(() => _ = ExitFromMenuAsync()) });
    }

    /// <summary>"Выход" from the tray menu: pressed from another device, it is asked about first.</summary>
    private async Task ExitFromMenuAsync()
    {
        if (_services?.GetService<RemoteGuard>() is { } guard
            && !await guard.ConfirmAsync(
                "Закрыть WinMirroring на этом устройстве?",
                "Связь с ним пропадёт целиком: трансляция, общий ввод, звук. Вернуть её можно будет только запустив приложение здесь, на месте.",
                "Да, закрыть"))
        {
            return;
        }

        await ExitAsync();
    }

    private static MenuItem CheckItem(string header, bool isChecked, Action action) =>
        new() { Header = header, IsChecked = isChecked, Command = new RelayCommand(action) };

    /// <summary>Starts an elevated copy (UAC prompt) and exits this one; false when the user declined.</summary>
    public async Task<bool> RestartElevatedAsync()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, RestartedArgument)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Information("Elevated restart declined: {Message}", ex.Message);
            return false;
        }

        await ExitAsync();
        return true;
    }

    /// <summary>Turns control of administrator windows (the elevated input helper) on or off and remembers the choice.</summary>
    public async Task SetAdminWindowControlAsync(bool enable)
    {
        if (_services is null)
        {
            return;
        }

        var node = _services.GetRequiredService<MirroringNode>();
        node.Settings.Input.ElevatedInjector = enable;
        node.SaveSettings();

        var injector = _services.GetRequiredService<WinMirroring.Input.Injection.ElevatedInjector>();
        if (enable)
        {
            await injector.EnableAsync();
        }
        else
        {
            injector.Disable();
        }
    }


    /// <summary>The settings. The new window when the built interface is there, the old tabbed one otherwise.</summary>
    private void ShowMainWindow()
    {
        if (_services is null)
        {
            return;
        }

        if (Views.WebWindow.IsAvailable)
        {
            // The settings are a tab of the main window rather than a window of their own: one less thing to
            // forget to close, and nothing to load when they are opened.
            ShowHub();
            _services.GetRequiredService<UiBridge>().Push("hub.openSettings");
            return;
        }

        ShowOldSettings();
    }

    /// <summary>The tabbed window: the fallback, and still where the old layout grid lives.</summary>
    private void ShowOldSettings()
    {
        if (_services is null)
        {
            return;
        }

        _mainWindow ??= new MainWindow(_services.GetRequiredService<MainViewModel>());
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void ShowNotification(string title, string message)
    {
        if (_quiet)
        {
            // Tray-only: the person at this device is not to be bothered. It is still worth a line in the log.
            Log.Information("Notification held back (quiet mode): {Title} — {Message}", title, message);
            return;
        }

        try
        {
            _trayIcon?.ShowNotification(title, message);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Notification failed");
        }
    }

    private Views.FileTransferWindow? _fileTransfer;

    private void ShowFileTransfer(WinMirroring.Clipboard.FileTransferProgress p)
    {
        if (Indicator() is { } window)
        {
            window.Update(p);
        }
    }

    /// <summary>The same small indicator, for the update: on the screen rather than only in a notification.</summary>
    private void ShowProgress(string title, string doneTitle, string what, long done, long total, bool finished, bool ok)
    {
        if (Dispatcher.CheckAccess())
        {
            Indicator()?.Report(title, doneTitle, what, done, total, finished, ok);
            return;
        }

        Dispatcher.BeginInvoke(() => Indicator()?.Report(title, doneTitle, what, done, total, finished, ok));
    }

    /// <summary>
    /// What is on the screen while the files are swapped. The app itself closes a moment later, so this is the last
    /// thing it says — and with the updater no longer putting a console window up, it is the only thing that does.
    /// </summary>
    private void Installing(string tag)
    {
        ShowProgress($"Обновление {tag}", $"Обновление {tag}", "Устанавливаю, приложение перезапустится", 0, 0, finished: false, ok: true);
        ShowNotification("WinMirroring: обновление", $"Устанавливаю {tag}. Приложение перезапустится.");
    }

    private Views.FileTransferWindow? Indicator()
    {
        if (_exiting)
        {
            return null;
        }

        if (_fileTransfer is null)
        {
            _fileTransfer = new Views.FileTransferWindow();
            _fileTransfer.Closed += (_, _) => _fileTransfer = null;
        }

        return _fileTransfer;
    }

    private Views.FloatingMenuWindow? _floatingMenu;

    private void CreateFloatingMenu(MirroringNode node)
    {
        _floatingMenu = new Views.FloatingMenuWindow();
        _floatingMenu.Clicked += ToggleControlPanel;
        _floatingMenu.MovedTo += (x, y) =>
        {
            node.Settings.MenuButtonX = x;
            node.Settings.MenuButtonY = y;
            node.SaveSettings();
        };

        PositionFloatingMenu(node.Settings);
        if (!node.Settings.MenuButtonHidden && !node.Settings.QuietMode)
        {
            _floatingMenu.Show();
        }
    }

    /// <summary>
    /// Turns tray-only on or off while the app runs. On: the floating button and the side panel go away (the
    /// window stays, since the tray is how it is reached). Off: the floating button comes back unless it was hidden
    /// on its own. The window shown at startup is settled only at startup.
    /// </summary>
    public void ApplyQuietMode(bool quiet)
    {
        _quiet = quiet;
        if (quiet)
        {
            _controlPanel?.HidePanel();
            HideWebPanel();
            _floatingMenu?.Hide();
            return;
        }

        if (_floatingMenu is not null && _services is not null)
        {
            var node = _services.GetRequiredService<MirroringNode>();
            if (!node.Settings.MenuButtonHidden)
            {
                PositionFloatingMenu(node.Settings);
                _floatingMenu.Show();
            }
        }
    }

    private void PositionFloatingMenu(WinMirroring.Core.Settings.AppSettings settings)
    {
        if (_floatingMenu is null)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        if (settings.MenuButtonX < 0 || settings.MenuButtonY < 0)
        {
            _floatingMenu.Left = work.Right - 72;
            _floatingMenu.Top = work.Top + 90;
        }
        else
        {
            _floatingMenu.Left = Math.Clamp(settings.MenuButtonX, work.Left, Math.Max(work.Left, work.Right - 60));
            _floatingMenu.Top = Math.Clamp(settings.MenuButtonY, work.Top, Math.Max(work.Top, work.Bottom - 60));
        }
    }

    private void ShowFloatingMenu()
    {
        if (_floatingMenu is null || _services is null)
        {
            return;
        }

        var node = _services.GetRequiredService<MirroringNode>();
        if (node.Settings.MenuButtonHidden)
        {
            node.Settings.MenuButtonHidden = false;
            node.SaveSettings();
        }

        PositionFloatingMenu(node.Settings);
        _floatingMenu.Show();
        _floatingMenu.Topmost = true;
    }

    private void HideFloatingMenu()
    {
        if (_floatingMenu is null || _services is null)
        {
            return;
        }

        _controlPanel?.HidePanel();
        HideWebPanel();
        _floatingMenu.Hide();
        var node = _services.GetRequiredService<MirroringNode>();
        node.Settings.MenuButtonHidden = true;
        node.SaveSettings();
    }

    private Views.ControlPanelWindow? _controlPanel;
    private Views.WebWindow? _webPanel;

    /// <summary>The floating button opens (or closes) the side panel.</summary>
    private void ToggleControlPanel()
    {
        if (_services?.GetService<MainViewModel>() is not { } vm)
        {
            return;
        }

        if (Views.WebWindow.IsAvailable)
        {
            if (_webPanel is { IsVisible: true })
            {
                HideWebPanel();
                return;
            }

            _webPanel ??= new Views.WebWindow(_services.GetRequiredService<UiBridge>(), "panel", "WinMirroring", panel: true) { KeepLoaded = true };
            _webPanel.ShowDocked();
            KeepFloatingOnTop();
            return;
        }

        _controlPanel ??= new Views.ControlPanelWindow();
        _controlPanel.Toggle(vm, _services.GetRequiredService<ScreenStreamingService>(), this, _services.GetRequiredService<ButtonBarService>(),
            ShowMainWindow, ShowButtonEditor, HideFloatingMenu);
    }

    private void HideWebPanel() => _webPanel?.Hide();

    /// <summary>The editor of the view's button bar and its presets (one window, brought to the front if open).</summary>
    private void ShowButtonEditor()
    {
        if (_services is null)
        {
            return;
        }

        if (_buttonEditor is { IsLoaded: true } open)
        {
            open.Activate();
            return;
        }

        _buttonEditor = new Views.ButtonPresetsWindow(_services.GetRequiredService<ButtonBarService>())
        {
            // The program in front on the device whose screen is being looked at, for "+ активная сейчас".
            CurrentProgram = () => (FindView(_activeView) ?? _openViewers.FirstOrDefault())?.Viewer.ForegroundProcess,
        };
        _buttonEditor.Closed += (_, _) => _buttonEditor = null;
        _buttonEditor.Show();
        _buttonEditor.Activate();
    }

    private Views.ButtonPresetsWindow? _buttonEditor;

    private Views.WebWindow? _layoutWindow;

    /// <summary>The main window: the devices on a field, what each one can do, and the layout (a React page).</summary>
    public void ShowHub()
    {
        if (_services is null)
        {
            return;
        }

        if (_layoutWindow is { } open)
        {
            // Kept loaded, so this is only putting it back on screen.
            open.Show();
            if (open.WindowState == WindowState.Minimized)
            {
                open.WindowState = WindowState.Normal;
            }

            open.Activate();
            return;
        }

        if (!Views.WebWindow.IsAvailable)
        {
            // The new interface is not next to the app (an older build, or npm never ran): fall back to the old window.
            ShowOldSettings();
            return;
        }

        _layoutWindow = new Views.WebWindow(_services.GetRequiredService<UiBridge>(), "hub", "WinMirroring") { KeepLoaded = true };
        _layoutWindow.Closed += (_, _) => _layoutWindow = null;
        _layoutWindow.Show();
        _layoutWindow.Activate();
    }

    public async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        Log.Information("Shutting down");
        StartExitWatchdog();
        try
        {
            CloseWindows();

            if (_services is { } services)
            {
                // In this order: the screen brings parked windows home and detaches the virtual monitor while the
                // sessions are still up, sound unmutes the speakers, and the node goes last. Each step runs off the UI
                // thread and is given a few seconds, so one that hangs cannot keep the app (and its lock) alive.
                await StopStepAsync("drag and drop", () => services.GetRequiredService<DragDropCoordinator>().Dispose());
                await StopStepAsync("screen streaming", () => services.GetRequiredService<ScreenStreamingService>().DisposeAsync());
                await StopStepAsync("elevated input helper", () => services.GetRequiredService<WinMirroring.Input.Injection.ElevatedInjector>().Dispose());
                await StopStepAsync("input sharing", () => services.GetRequiredService<InputSharingService>().DisposeAsync());
                await StopStepAsync("sound", () => services.GetRequiredService<AudioService>().DisposeAsync());
                await StopStepAsync("clipboard", () => services.GetRequiredService<ClipboardSyncService>().DisposeAsync());
                await StopStepAsync("network", () => services.GetRequiredService<MirroringNode>().DisposeAsync());

                // The container disposes everything it created once more; the services above ignore a second call.
                await StopStepAsync("services", () => services.DisposeAsync());
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Shutdown failed");
        }
        finally
        {
            // Whatever failed above, the app must end: the update script waits for it, and a process left running
            // would keep the single-instance lock, so the app could not be started again.
            Log.Information("WinMirroring exiting");
            await Log.CloseAndFlushAsync();
            try
            {
                _singleInstance?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }

            _exitFinished.Set();
            Shutdown();
            _exitSignal?.Dispose();
        }
    }

    private void CloseWindows()
    {
        // The windows that only hide when closed have to be told that this time it is for good.
        _layoutWindow?.CloseForGood();
        _webPanel?.CloseForGood();

        var windows = new List<Window?> { _fileTransfer, _controlPanel, _floatingMenu, _buttonEditor, _layoutWindow, _webPanel };
        windows.AddRange(_openViewers);
        windows.AddRange(_services?.GetService<SecureDesktopCoordinator>()?.Windows ?? []);
        _mainWindow?.AllowClose();
        windows.Add(_mainWindow);
        foreach (var window in windows)
        {
            try
            {
                window?.Close();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Closing {Window} failed", window?.GetType().Name);
            }
        }

        _trayIcon?.Dispose();
    }

    private static Task StopStepAsync(string name, Action stop) => StopStepAsync(name, () =>
    {
        stop();
        return ValueTask.CompletedTask;
    });

    /// <summary>Runs one shutdown step off the UI thread; logs how long it took, or that it failed or hung.</summary>
    private static async Task StopStepAsync(string name, Func<ValueTask> stop)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var task = Task.Run(async () => await stop().ConfigureAwait(false));
        var finished = await Task.WhenAny(task, Task.Delay(StepTimeout));
        if (finished != task)
        {
            Log.Warning("Shutdown: {Step} did not finish in {Seconds} s; going on without it", name, StepTimeout.TotalSeconds);
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return;
        }

        try
        {
            await task;
            Log.Information("Shutdown: {Step} stopped in {Ms:F0} ms", name, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Shutdown: {Step} failed", name);
        }
    }

    /// <summary>
    /// The last resort: if the orderly shutdown has not ended the process in time (a step hung, or something keeps it
    /// alive after <see cref="Application.Shutdown()"/>), the process ends itself, well before the update script's
    /// own 20-second limit.
    /// </summary>
    private void StartExitWatchdog()
    {
        new Thread(() =>
        {
            if (!_exitFinished.Wait(ExitBudget))
            {
                Log.Warning("Shutdown took longer than {Seconds} s; ending the process", ExitBudget.TotalSeconds);
                Log.CloseAndFlush();
            }
            else
            {
                // Shutdown() was called; the process should be gone in a moment.
                Thread.Sleep(TimeSpan.FromSeconds(3));
            }

            System.Diagnostics.Process.GetCurrentProcess().Kill();
        })
        {
            IsBackground = true,
            Name = "WinMirroring.ExitWatchdog",
        }.Start();
    }

    private bool _errorBoxOpen;
    private bool _restartingAfterDrawingDied;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (DrawingThreadDied(e.Exception))
        {
            RestartAfterDrawingDied(e.Exception);
            return;
        }

        Log.Error(e.Exception, "Unhandled UI exception");
        if (_errorBoxOpen)
        {
            return; // one box at a time: a fault that repeats would otherwise bury the screen in them
        }

        _errorBoxOpen = true;
        try
        {
            MessageBox.Show(e.Exception.Message, "WinMirroring: ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _errorBoxOpen = false;
        }
    }

    /// <summary>
    /// WPF draws on a thread of its own, and when that thread dies — over a graphics card that was reset or went
    /// away under it — every window fails from then on, each time it has something to tell that thread. What it
    /// throws then is "out of memory", whatever the memory, from the call that waits for the thread's answer.
    /// </summary>
    private static bool DrawingThreadDied(Exception exception) =>
        (exception is OutOfMemoryException && exception.StackTrace?.Contains("DUCE.Channel", StringComparison.Ordinal) == true)
        || (exception is System.Runtime.InteropServices.COMException { HResult: unchecked((int)0x88980406) }); // UCEERR_RENDERTHREADFAILURE

    /// <summary>
    /// Nothing in this process can be drawn any more, so it is replaced: a new one is started and this one leaves
    /// the ordinary way (speakers unmuted, virtual monitor detached). It used to stay, showing an error box for
    /// each thing that tried to draw. If pictures were being drawn straight from the graphics card, that is noted
    /// against this version — it is the one thing here that hands WPF's drawing thread something of the card's —
    /// and the new process draws them through memory.
    /// </summary>
    private void RestartAfterDrawingDied(Exception exception)
    {
        if (_restartingAfterDrawingDied || _exiting)
        {
            return;
        }

        _restartingAfterDrawingDied = true;
        Log.Error(exception, "WPF's drawing thread has died; restarting the program");
        try
        {
            if (Views.ScreenViewerWindow.SurfacesWereUsed && _services?.GetService<MirroringNode>() is { } node)
            {
                node.Settings.Screen.DirectPresentBrokeIn = GithubUpdater.CurrentVersion.ToString();
                node.SaveSettings();
                Log.Warning("Pictures were being drawn straight from the graphics card when it happened; in this version they will go through memory from now on");
            }

            if (Environment.ProcessPath is { } path)
            {
                var start = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = false };
                foreach (var argument in Environment.GetCommandLineArgs().Skip(1).Where(a => !string.Equals(a, RestartedArgument, StringComparison.OrdinalIgnoreCase)))
                {
                    start.ArgumentList.Add(argument);
                }

                start.ArgumentList.Add(RestartedArgument);
                System.Diagnostics.Process.Start(start)?.Dispose();
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Could not start the program again");
        }

        _ = ExitAsync();
    }
}
