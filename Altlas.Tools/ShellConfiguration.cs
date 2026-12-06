using System.Diagnostics;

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
    /// </summary>
    public static void Configure(ProcessStartInfo psi, string command)
    {
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = ResolveShell();

            // EncodedCommand carries the command as base64 UTF-16LE, which sidesteps
            // every quoting problem (nested quotes, $variables, backticks).
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command));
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
