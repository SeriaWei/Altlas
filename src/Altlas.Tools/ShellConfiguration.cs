using System.Diagnostics;
using System.Text;

namespace Altlas.Tools;

/// <summary>
/// Shared shell launch configuration for tools that execute commands.
/// Both ExecuteCommandTool and BackgroundCommandManager use this to avoid
/// duplicating PowerShell resolution and encoded-command setup.
/// </summary>
internal static class ShellConfiguration
{
    private static string? _cachedShell;

    /// <summary>
    /// Encoding both streams are read with. Child shells are told to emit UTF-8 (see
    /// <see cref="Configure"/>), so decoding must not depend on the console code page:
    /// a windowless child gets its own console with the system default code page, which
    /// differs from the UTF-8 the parent forces for its own output.
    /// </summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Resolves the PowerShell executable once per process: prefers pwsh 7,
    /// falls back to Windows PowerShell.
    /// </summary>
    public static string ResolveShell()
    {
        if (_cachedShell is not null)
            return _cachedShell;

        _cachedShell = "powershell.exe";

        try
        {
            var probe = new ProcessStartInfo
            {
                FileName = "pwsh.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            probe.ArgumentList.Add("-NoProfile");
            probe.ArgumentList.Add("-NonInteractive");
            probe.ArgumentList.Add("-Command");
            probe.ArgumentList.Add("$host.Version.Major");

            using var probeProcess = Process.Start(probe);
            if (probeProcess is not null && probeProcess.WaitForExit(3000) && probeProcess.ExitCode == 0)
                _cachedShell = "pwsh.exe";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // pwsh not on PATH: keep Windows PowerShell.
        }

        return _cachedShell;
    }

    /// <summary>
    /// Configures ProcessStartInfo to run a shell command on the current platform.
    /// Windows uses -EncodedCommand (base64 UTF-16LE) to sidestep quoting issues.
    /// Both platforms emit UTF-8 on the redirected streams and are read back as UTF-8,
    /// so non-ASCII command output (e.g. localized build messages) is never decoded with
    /// the wrong code page.
    /// </summary>
    public static void Configure(ProcessStartInfo psi, string command)
    {
        psi.StandardOutputEncoding = Utf8NoBom;
        psi.StandardErrorEncoding = Utf8NoBom;

        if (OperatingSystem.IsWindows())
        {
            psi.FileName = ResolveShell();

            // A redirected child runs with its own console, whose code page is the system
            // default rather than the parent's; Windows PowerShell and pwsh then write
            // their output in that code page. Set the shell's output encoding to UTF-8
            // before the command runs so both the shell's own output and native commands
            // it launches use UTF-8. No BOM: it would leak into the first output line.
            var utf8Prelude =
                "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); " +
                "$OutputEncoding = [Console]::OutputEncoding; ";

            // EncodedCommand carries the command as base64 UTF-16LE, which sidesteps
            // every quoting problem (nested quotes, $variables, backticks).
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(utf8Prelude + command));
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encoded);
        }
        else
        {
            psi.FileName = "/bin/bash";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
    }
}
