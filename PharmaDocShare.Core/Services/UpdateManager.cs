using System.Diagnostics;
using System.IO;
using System.Reflection;
using Serilog;

namespace PharmaDocShare.Core.Services;

/// <summary>
/// Handles silent auto-updates, rollback snapshots, and seamless binary replacement on restart.
/// Protects database and user files during all update operations.
/// </summary>
public static class UpdateManager
{
    public static Version CurrentVersion { get; } =
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 1, 0, 0);

    public static string AppDataRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");

    public static string UpdatesDir => Path.Combine(AppDataRoot, "Updates");
    public static string PendingDir => Path.Combine(UpdatesDir, "pending");
    public static string RollbackDir => Path.Combine(UpdatesDir, "rollback");

    /// <summary>
    /// Checks whether an update has been staged and is ready to apply on restart.
    /// </summary>
    public static bool HasPendingUpdate()
    {
        string pendingExe = Path.Combine(PendingDir, "PharmaDocShare.exe");
        return File.Exists(pendingExe);
    }

    /// <summary>
    /// Checks whether a previous rollback backup is available.
    /// </summary>
    public static bool HasRollbackBackup(out string? previousVersion)
    {
        previousVersion = null;
        if (!Directory.Exists(RollbackDir)) return false;

        var dirs = Directory.GetDirectories(RollbackDir)
            .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
            .ToList();

        if (dirs.Count > 0)
        {
            string latest = dirs[0];
            string exe = Path.Combine(latest, "PharmaDocShare.exe");
            if (File.Exists(exe))
            {
                previousVersion = Path.GetFileName(latest);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Stages a new update binary: backs up current executable to rollback archive,
    /// then saves the new executable to pending directory.
    /// </summary>
    public static void StageUpdate(string sourceExePath, string newVersion)
    {
        Directory.CreateDirectory(PendingDir);
        Directory.CreateDirectory(RollbackDir);

        // 1. Create rollback snapshot of current running executable
        string currentExe = Process.GetCurrentProcess().MainModule?.FileName
            ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PharmaDocShare.exe");

        if (File.Exists(currentExe))
        {
            string rollbackVersionDir = Path.Combine(RollbackDir, $"v{CurrentVersion.ToString(3)}");
            Directory.CreateDirectory(rollbackVersionDir);
            string rollbackTarget = Path.Combine(rollbackVersionDir, "PharmaDocShare.exe");
            File.Copy(currentExe, rollbackTarget, overwrite: true);
            Log.Information("Rollback snapshot created for v{Version} at {Path}", CurrentVersion, rollbackTarget);
        }

        // 2. Stage new executable
        string pendingExe = Path.Combine(PendingDir, "PharmaDocShare.exe");
        File.Copy(sourceExePath, pendingExe, overwrite: true);
        File.WriteAllText(Path.Combine(PendingDir, "version.txt"), newVersion);
        Log.Information("Update v{Version} successfully staged for silent install", newVersion);
    }

    /// <summary>
    /// Silently swaps the current executable with the staged update binary and restarts the application.
    /// </summary>
    public static void ApplyUpdateAndRestart()
    {
        string currentExe = Process.GetCurrentProcess().MainModule?.FileName
            ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PharmaDocShare.exe");
        string pendingExe = Path.Combine(PendingDir, "PharmaDocShare.exe");

        if (!File.Exists(pendingExe))
        {
            throw new FileNotFoundException("Pending update binary not found.");
        }

        string batScript = Path.Combine(UpdatesDir, "apply_update.bat");
        string currentPid = Environment.ProcessId.ToString();

        string scriptContent = $"""
            @echo off
            chcp 65001 > nul
            :wait_process
            tasklist /fi "pid eq {currentPid}" 2>nul | find /i "{currentPid}" >nul
            if not errorlevel 1 (
                timeout /t 1 /nobreak > nul
                goto wait_process
            )
            timeout /t 1 /nobreak > nul
            copy /y "{pendingExe}" "{currentExe}" > nul
            del "{pendingExe}" 2>nul
            start "" "{currentExe}" --updated
            del "%~f0" 2>nul
            exit
            """;

        File.WriteAllText(batScript, scriptContent);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{batScript}\"",
            CreateNoWindow = true,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        Log.Information("Launching update script and shutting down application for upgrade...");
        Process.Start(psi);
        Environment.Exit(0);
    }

    /// <summary>
    /// Restores the most recent rollback version and restarts the application.
    /// Database and user data remain completely untouched.
    /// </summary>
    public static bool RollbackAndRestart()
    {
        if (!HasRollbackBackup(out string? prevVer) || prevVer == null)
        {
            return false;
        }

        string rollbackSource = Path.Combine(RollbackDir, prevVer, "PharmaDocShare.exe");
        if (!File.Exists(rollbackSource)) return false;

        string currentExe = Process.GetCurrentProcess().MainModule?.FileName
            ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PharmaDocShare.exe");

        string batScript = Path.Combine(UpdatesDir, "rollback.bat");
        string currentPid = Environment.ProcessId.ToString();

        string scriptContent = $"""
            @echo off
            chcp 65001 > nul
            :wait_process
            tasklist /fi "pid eq {currentPid}" 2>nul | find /i "{currentPid}" >nul
            if not errorlevel 1 (
                timeout /t 1 /nobreak > nul
                goto wait_process
            )
            timeout /t 1 /nobreak > nul
            copy /y "{rollbackSource}" "{currentExe}" > nul
            start "" "{currentExe}" --rolled-back
            del "%~f0" 2>nul
            exit
            """;

        File.WriteAllText(batScript, scriptContent);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{batScript}\"",
            CreateNoWindow = true,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        Log.Information("Initiating rollback to {Version} and restarting...", prevVer);
        Process.Start(psi);
        Environment.Exit(0);
        return true;
    }
}
