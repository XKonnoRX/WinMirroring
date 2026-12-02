namespace WinMirroring.Service;

/// <summary>
/// Moves the calling thread to whichever desktop has the keyboard now, and says which that is. For threads with no
/// windows of their own only (Windows will not move others). The thread keeps the desktop until the process ends.
/// </summary>
internal sealed class InputDesktop
{
    private const uint GenericAll = 0x10000000;
    private const int UoiName = 2;

    private nint _current;
    private string _name = string.Empty;

    /// <summary>The desktop's name, with this thread on it, or null when there is none to be had just now.</summary>
    public string? Follow()
    {
        var desktop = Native.OpenInputDesktop(0, false, GenericAll);
        if (desktop == 0)
        {
            return null;
        }

        var buffer = new char[256];
        if (!Native.GetUserObjectInformationW(desktop, UoiName, buffer, buffer.Length * sizeof(char), out _))
        {
            Native.CloseDesktop(desktop);
            return null;
        }

        var name = new string(buffer, 0, Math.Max(0, Array.IndexOf(buffer, '\0')));
        if (_current != 0 && string.Equals(name, _name, StringComparison.OrdinalIgnoreCase))
        {
            Native.CloseDesktop(desktop);
            return _name;
        }

        if (!Native.SetThreadDesktop(desktop))
        {
            Native.CloseDesktop(desktop);
            return null;
        }

        if (_current != 0)
        {
            Native.CloseDesktop(_current);
        }

        _current = desktop;
        _name = name;
        return name;
    }

    /// <summary>
    /// Whether it is one of the protected desktops. "Default" is where the person works: never shown, never pressed
    /// on. Unknown counts as that, too.
    /// </summary>
    public static bool IsSecure(string? name) =>
        !string.IsNullOrEmpty(name) && !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
}
