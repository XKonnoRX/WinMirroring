using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinMirroring.App.Services;
using WinMirroring.Input.Injection;
using WinMirroring.Secure;
using MouseButton = WinMirroring.Input.Protocol.MouseButton;

namespace WinMirroring.App.Views;

/// <summary>
/// The protected desktop of another device: its UAC prompt, its lock screen, its sign-in screen. What it shows comes
/// from the service there, which sends nothing while the ordinary desktop is in front; this window says so then.
/// </summary>
public partial class SecureDesktopWindow : Window
{
    private readonly SecureDesktopCoordinator.Link _link;
    private SecureState _state = SecureState.Ordinary;

    internal SecureDesktopWindow(SecureDesktopCoordinator.Link link)
    {
        InitializeComponent();
        _link = link;
        Title = $"{link.Name}: экран UAC и входа";
        InputMethod.SetIsInputMethodEnabled(Surface, false);

        Surface.MouseMove += (_, e) => MoveTo(e);
        Surface.MouseDown += OnMouseButton;
        Surface.MouseUp += OnMouseButton;
        Surface.MouseWheel += (_, e) =>
        {
            MoveTo(e);
            Send(InjectionCodec.Wheel(e.Delta, horizontal: false));
        };
        Surface.PreviewKeyDown += OnKeyDown;
        Surface.PreviewKeyUp += (_, e) => e.Handled = !IsLocal(e);
        Surface.PreviewTextInput += OnText;
        Deactivated += (_, _) => ReleaseAll();
        if (link.Client is not null)
        {
            ShowState(link.State);
        }
        else
        {
            ShowConnecting();
        }
    }

    /// <summary>The picture off the wire, made where it arrived and not on the window thread. Null when it is not one.</summary>
    internal static BitmapSource? Decode(byte[] jpeg)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or COMException or OverflowException)
        {
            return null;
        }
    }

    internal void BringForward()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // Come by itself, it goes over the view of the same device, which is full screen.
        Topmost = !_link.Manual;
        Activate();
        Surface.Focus();
    }

    internal void ShowConnecting() => ShowNote("Соединяюсь…", $"Служба WinMirroring на «{_link.Name}».", buttons: false);

    internal void ShowState(SecureState state)
    {
        _state = state;
        StateText.Text = state.Secure
            ? state.Kind switch
            {
                "uac" => "Запрос UAC",
                "lock" => "Экран блокировки",
                "logon" => "Экран входа",
                _ => "Защищённый экран",
            }
            : "Соединение есть";
        SasButton.IsEnabled = true;
        TypeButton.IsEnabled = TypeText.IsEnabled = state.Secure;
        if (state.Secure)
        {
            Note.Visibility = Visibility.Collapsed;
            Picture.Visibility = Visibility.Visible;
            Surface.Focus();
            return;
        }

        ShowNote(
            "Сейчас там обычный рабочий стол",
            "Здесь появится запрос UAC, экран блокировки или входа, когда он откроется. Обычный рабочий стол служба не показывает — для него есть «Показать экран».",
            buttons: false);
    }

    internal void ShowFrame(BitmapSource picture)
    {
        if (_state.Secure)
        {
            Picture.Source = picture;
        }
    }

    internal void ShowEnded(string reason)
    {
        _state = SecureState.Ordinary;
        SasButton.IsEnabled = TypeButton.IsEnabled = TypeText.IsEnabled = false;
        StateText.Text = string.Empty;
        ForgetButton.Visibility = reason == "changed" ? Visibility.Visible : Visibility.Collapsed;
        var (title, text) = reason switch
        {
            "not-trusted" => ("Служба не пускает это устройство",
                $"Отпечатка этого устройства нет в списке администраторов на «{_link.Name}». Добавьте его: при установке службы, в реестре (HKLM\\SOFTWARE\\WinMirroring\\Service, значение Admins) или групповой политикой. Домен не обязателен."),
            "changed" => ("Служба там не та, что раньше",
                "Отпечаток службы изменился. Так бывает после переустановки Windows — или когда вместо неё отвечает кто-то другой. Пароль туда вводить нельзя, пока вы не выяснили причину."),
            "declined" => ("Соединение отклонено", "Отпечаток службы не подтверждён."),
            "replaced" => ("Подключился другой администратор", "Служба показывает защищённый экран одному администратору за раз — последнему подключившемуся."),
            "protocol" => ("Служба там другой версии", "Обновите WinMirroring здесь или службу там."),
            "no-address" => ("Адрес устройства неизвестен", $"С «{_link.Name}» ещё не было соединения. Пробую снова каждые 10 секунд."),
            "lost" => ("Соединение потеряно", "Пробую снова каждые 10 секунд."),
            _ => ("Служба не отвечает",
                $"На {_link.Name} не установлена служба WinMirroring, компьютер выключен или порт {SecureProtocol.DefaultPort} закрыт (в сети с профилем «Общедоступная» он закрыт по умолчанию). Пробую снова каждые 10 секунд.\n\nЧтобы установить: запустите там WinMirroring-service-x64.msi и вставьте отпечаток этого устройства, или выполните команду установки."),
        };
        ShowNote(title, text, buttons: true);
    }

    private void ShowNote(string title, string text, bool buttons)
    {
        Picture.Visibility = Visibility.Collapsed;
        Picture.Source = null; // what was on the protected screen is not kept behind a note
        NoteTitle.Text = title;
        NoteText.Text = text;
        NoteButtons.Visibility = buttons ? Visibility.Visible : Visibility.Collapsed;
        Note.Visibility = Visibility.Visible;
    }

    // ---- what is done here is done there ------------------------------------------------------------------

    private void Send(byte[] message)
    {
        if (_state.Secure)
        {
            _link.Client?.SendInput(message);
        }
    }

    private void ReleaseAll() => _link.Client?.ReleaseAll();

    private void MoveTo(MouseEventArgs e)
    {
        if (!_state.Secure || Picture.ActualWidth < 1 || Picture.ActualHeight < 1)
        {
            return;
        }

        var at = e.GetPosition(Picture);
        var x = Math.Clamp(at.X / Picture.ActualWidth, 0, 1);
        var y = Math.Clamp(at.Y / Picture.ActualHeight, 0, 1);
        Send(InjectionCodec.MoveAbsolute(
            _state.Left + (int)Math.Min(x * _state.Width, _state.Width - 1),
            _state.Top + (int)Math.Min(y * _state.Height, _state.Height - 1)));
    }

    private void OnMouseButton(object sender, MouseButtonEventArgs e)
    {
        var button = e.ChangedButton switch
        {
            System.Windows.Input.MouseButton.Left => MouseButton.Left,
            System.Windows.Input.MouseButton.Right => MouseButton.Right,
            System.Windows.Input.MouseButton.Middle => MouseButton.Middle,
            _ => MouseButton.None,
        };
        if (button == MouseButton.None || !_state.Secure)
        {
            return;
        }

        var down = e.ButtonState == MouseButtonState.Pressed;
        if (down)
        {
            Surface.Focus();
            Surface.CaptureMouse();
        }
        else if (Surface.IsMouseCaptured && e.LeftButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released)
        {
            Surface.ReleaseMouseCapture();
        }

        MoveTo(e);
        Send(InjectionCodec.Button(button, down));
        e.Handled = true;
    }

    /// <summary>Keys that stay this window's own.</summary>
    private static bool IsLocal(KeyEventArgs e) => e.Key == Key.System && e.SystemKey == Key.F4;

    /// <summary>
    /// Letters, digits and signs are left to come as text, so that what is typed there is what this keyboard's layout
    /// says and not what that device's does. The rest goes as keys, with the modifiers put down around each: none is
    /// held there between two keys, so none can be left held.
    /// </summary>
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!_state.Secure || IsLocal(e))
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.CapsLock or Key.NumLock or Key.Scroll or Key.None or Key.DeadCharProcessed or Key.ImeProcessed)
        {
            e.Handled = key is Key.LeftAlt or Key.RightAlt && !Keyboard.IsKeyDown(Key.RightAlt); // or it would open a menu here
            return;
        }

        var modifiers = Keyboard.Modifiers;
        var altGr = Keyboard.IsKeyDown(Key.RightAlt) && modifiers.HasFlag(ModifierKeys.Control);
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        var isText = (MapVirtualKeyW(vk, MapVkToChar) & 0x7FFFFFFF) >= 0x20;
        if (isText && (altGr || !modifiers.HasFlag(ModifierKeys.Control)) && (altGr || !modifiers.HasFlag(ModifierKeys.Alt)))
        {
            return;
        }

        e.Handled = true;
        Modifier(ModifierKeys.Control, 0xA2, up: false);
        Modifier(ModifierKeys.Alt, 0xA4, up: false);
        Modifier(ModifierKeys.Shift, 0xA0, up: false);
        Press(vk, up: false);
        Press(vk, up: true);
        Modifier(ModifierKeys.Shift, 0xA0, up: true);
        Modifier(ModifierKeys.Alt, 0xA4, up: true);
        Modifier(ModifierKeys.Control, 0xA2, up: true);

        void Modifier(ModifierKeys which, ushort code, bool up)
        {
            if (modifiers.HasFlag(which))
            {
                Press(code, up);
            }
        }
    }

    private void Press(ushort vk, bool up) =>
        Send(InjectionCodec.Key(vk, (ushort)MapVirtualKeyW(vk, MapVkToScan), up, IsExtended(vk)));

    /// <summary>Page up to down, the arrows, Insert and Delete, the numpad's divide, the menu key.</summary>
    private static bool IsExtended(ushort vk) => vk is (>= 0x21 and <= 0x28) or 0x2D or 0x2E or 0x6F or 0x5D;

    private void OnText(object sender, TextCompositionEventArgs e)
    {
        e.Handled = true;
        TypeThere(e.Text);
    }

    private void TypeThere(string text)
    {
        foreach (var ch in text)
        {
            if (!char.IsControl(ch))
            {
                Send(InjectionCodec.Unicode(ch, up: false));
                Send(InjectionCodec.Unicode(ch, up: true));
            }
        }
    }

    private void OnType(object sender, RoutedEventArgs e)
    {
        TypeThere(TypeText.Password);
        TypeText.Clear();
        Surface.Focus();
    }

    private void OnTypeKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnType(sender, e);
        }
    }

    private void OnSecureAttention(object sender, RoutedEventArgs e)
    {
        _link.Client?.SendSecureAttention();
        Surface.Focus();
    }

    // ---- the notes' buttons -------------------------------------------------------------------------------

    private void OnRetry(object sender, RoutedEventArgs e) => _link.Run();

    private void OnForget(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                this,
                $"Забыть прежний отпечаток службы на «{_link.Name}»? При следующем соединении новый отпечаток будет показан для подтверждения.",
                "Служба WinMirroring",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            _link.ForgetService();
        }
    }

    private void OnCopyFingerprint(object sender, RoutedEventArgs e) => Copy(_link.Owner.OwnFingerprint, "Отпечаток этого устройства скопирован");

    private void OnCopyCommand(object sender, RoutedEventArgs e) => Copy(_link.Owner.InstallCommand, "Команда установки скопирована");

    private void Copy(string text, string done)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            StateText.Text = done;
        }
        catch (ExternalException ex)
        {
            StateText.Text = $"Буфер обмена занят: {ex.Message}";
        }
    }

    private const uint MapVkToScan = 0;
    private const uint MapVkToChar = 2;

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint type);
}
