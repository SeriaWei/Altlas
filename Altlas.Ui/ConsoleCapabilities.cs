using System.Runtime.InteropServices;

namespace Altlas.Ui;

/// <summary>
/// Describes what the current console can actually display. Every renderer decision
/// (colors, box-drawing glyphs, spinner, interactive input) is gated on this record,
/// so piping output to a file or running under CI produces clean plain text.
/// </summary>
/// <param name="Ansi">ANSI escape sequences are honoured.</param>
/// <param name="Unicode">The console can render box-drawing characters and icons.</param>
/// <param name="Interactive">Standard input is a terminal, so <see cref="Console.ReadKey"/> works.</param>
/// <param name="Width">Usable console width in columns.</param>
/// <param name="Height">Usable console height in rows.</param>
public sealed record ConsoleCapabilities(
    bool Ansi,
    bool Unicode,
    bool Interactive,
    int Width,
    int Height)
{
    /// <summary>Smallest width we ever lay out for.</summary>
    public const int MinWidth = 40;

    /// <summary>Comfortable maximum line length for prose output.</summary>
    public const int PreferredWidth = 100;

    public int ContentWidth => Math.Max(MinWidth, Math.Min(Width, PreferredWidth)) - 2;

    /// <summary>A console that never renders decoration (used for tests and redirected output).</summary>
    public static ConsoleCapabilities Plain { get; } = new(Ansi: false, Unicode: false, Interactive: false, Width: 80, Height: 24);

    /// <summary>
    /// Detects the current console. Called once at startup; also refreshable via <see cref="Detect"/>.
    /// </summary>
    public static ConsoleCapabilities Detect()
    {
        var redirected = Console.IsOutputRedirected;
        var inputRedirected = Console.IsInputRedirected;

        var ansi = ResolveAnsiSupport(redirected);

        // On Windows a legacy console needs ENABLE_VIRTUAL_TERMINAL_PROCESSING before
        // escape sequences mean anything; try to enable it, then trust the result.
        if (ansi && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            ansi = VirtualTerminal.TryEnable();

        var unicode = GetEnv("ALTLAS_NO_UNICODE") is null
                      && CanRenderUnicode();

        var width = SafeWidth();
        var height = SafeHeight();

        return new ConsoleCapabilities(
            Ansi: ansi,
            Unicode: unicode,
            Interactive: !inputRedirected && !redirected,
            Width: width,
            Height: height);
    }

    /// <summary>
    /// Decides whether escape sequences may be emitted.
    /// <c>NO_COLOR</c>/<c>ALTLAS_NO_COLOR</c>/<c>TERM=dumb</c> always win; <c>FORCE_COLOR</c>
    /// overrides redirection detection (useful for logging to a file with colors).
    /// </summary>
    private static bool ResolveAnsiSupport(bool outputRedirected)
    {
        if (GetEnv("NO_COLOR") is not null || GetEnv("ALTLAS_NO_COLOR") is not null)
            return false;

        if (GetEnv("TERM") is "dumb")
            return false;

        if (GetEnv("FORCE_COLOR") is not null)
            return true;

        return !outputRedirected && GetEnv("CI") is null;
    }

    /// <summary>
    /// Prepares the process console. On Windows the output encoding is forced to UTF-8 so
    /// that redirected output (logs, pipes, CI artifacts) is not mangled by a legacy code
    /// page; virtual terminal processing is enabled for interactive runs. Safe to call
    /// multiple times and never throws.
    /// </summary>
    public static void Initialize()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // No BOM: a preamble would show up as stray bytes in redirected output.
                // Interactive consoles go through WriteConsoleW, so this only affects pipes.
                Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            }
        }
        catch (IOException)
        {
            // Console encoding cannot always be changed (e.g. some hosts); ignore.
        }
        catch (PlatformNotSupportedException)
        {
        }
        catch (ArgumentException)
        {
        }
    }

    private static bool CanRenderUnicode()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // After Initialize() the output encoding is UTF-8 on Windows.
                return Console.OutputEncoding.CodePage == 65001;
            }

            var value = GetEnv("LC_ALL") ?? GetEnv("LC_CTYPE") ?? GetEnv("LANG") ?? string.Empty;

            // No locale information: assume a UTF-8 terminal (the common case on
            // macOS/Linux), and only opt out when the locale says otherwise.
            if (value.Length == 0)
                return true;

            if (value.Contains("utf", StringComparison.OrdinalIgnoreCase))
                return true;

            return !value.Contains("ascii", StringComparison.OrdinalIgnoreCase)
                   && !value.Contains("latin", StringComparison.OrdinalIgnoreCase)
                   && !value.Contains("8859", StringComparison.Ordinal)
                   && !value.Contains("cp125", StringComparison.OrdinalIgnoreCase)
                   && value is not ("C" or "POSIX");
        }
        catch (IOException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static int SafeWidth()
    {
        try { return Math.Max(MinWidth, Console.WindowWidth); }
        catch (IOException) { return 80; }
        catch (PlatformNotSupportedException) { return 80; }
    }

    private static int SafeHeight()
    {
        try { return Math.Max(10, Console.WindowHeight); }
        catch (IOException) { return 24; }
        catch (PlatformNotSupportedException) { return 24; }
    }

    private static string? GetEnv(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}

/// <summary>
/// Enables Windows virtual terminal (ANSI) processing on the current output handle.
/// </summary>
internal static class VirtualTerminal
{
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;
    private const uint EnableVirtualTerminalInput = 0x0200;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    public static bool TryEnable()
    {
        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return false;

            if (!GetConsoleMode(handle, out var mode))
                return false;

            return SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Enables VT input on stdin so bracketed paste and SGR mouse reports arrive as escape
    /// sequences through ReadKey instead of being translated into alternate-scroll arrow
    /// keys. Returns the previous mode for restoring on exit.
    /// </summary>
    public static uint? TryEnableInput()
    {
        try
        {
            var handle = GetStdHandle(StdInputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return null;

            if (!GetConsoleMode(handle, out var mode))
                return null;

            return SetConsoleMode(handle, mode | EnableVirtualTerminalInput) ? mode : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static void RestoreInput(uint mode)
    {
        try
        {
            var handle = GetStdHandle(StdInputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return;

            SetConsoleMode(handle, mode);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }
}
