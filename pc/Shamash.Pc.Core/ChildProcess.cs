using System.Diagnostics;

namespace Shamash.Pc;

/// <summary>
/// Starts programs and documents on the user's behalf. Every child gets an explicit working directory (the user's
/// profile unless the caller names one): a child that inherited ours would sit in the install folder and block the
/// Velopack installer and updater from renaming it (seen on the VM on 2026-12-01: Outlook started by open_program
/// made the next install fail with "Access is denied").
/// </summary>
public static class ChildProcess
{
    public static string DefaultWorkingDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? home : Path.GetTempPath();

    public static Process? Start(ProcessStartInfo psi)
    {
        if (string.IsNullOrEmpty(psi.WorkingDirectory)) psi.WorkingDirectory = DefaultWorkingDirectory;
        return Process.Start(psi);
    }
}
