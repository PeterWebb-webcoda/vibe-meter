using System;
using System.IO;

namespace VibeMeter.Ui.Services;

/// <summary>
/// The one launcher in the per-user Windows Startup folder that starts Vibe Meter at logon.
/// </summary>
/// <remarks>
/// <para>The WPF app has no single-instance guard — only the Avalonia host takes one — so
/// leaving two launchers behind would put two tray icons up at logon. Exactly one is kept:
/// a <c>VibeMeter.lnk</c> by preference (a <c>.bat</c> flashes a console window at logon),
/// and a <c>.bat</c> only when a shortcut cannot be written.</para>
/// <para>Constructed with an explicit folder so tests can point it at a temporary one.
/// <see cref="ForCurrentUser"/> is the only way to reach the real Startup folder, and only
/// the apps call it: a settings test that saved with "Launch at startup" unticked used to
/// delete the real shortcut on every test run on Windows.</para>
/// </remarks>
public sealed class StartupLauncher
{
    public const string ShortcutFileName = "VibeMeter.lnk";
    public const string BatchFileName = "VibeMeter.bat";

    private readonly Func<string, string, bool> _writeShortcut;

    /// <param name="startupFolder">The folder Windows runs at logon. Must be absolute.</param>
    /// <param name="exePath">The executable the launcher starts.</param>
    /// <param name="writeShortcut">
    /// Writes a shortcut at the first path that starts the second; returns false when it
    /// could not. Defaults to the Windows Script Host shortcut object.
    /// </param>
    public StartupLauncher(string startupFolder, string exePath, Func<string, string, bool>? writeShortcut = null)
    {
        if (!Path.IsPathFullyQualified(startupFolder))
            throw new ArgumentException("The Startup folder must be an absolute path.", nameof(startupFolder));

        StartupFolder = startupFolder;
        ExePath = exePath;
        _writeShortcut = writeShortcut ?? WindowsShortcut.TryWrite;
    }

    public string StartupFolder { get; }
    public string ExePath { get; }
    public string ShortcutPath => Path.Combine(StartupFolder, ShortcutFileName);
    public string BatchPath => Path.Combine(StartupFolder, BatchFileName);

    /// <summary>True when either form of launcher is present.</summary>
    public bool IsRegistered => File.Exists(ShortcutPath) || File.Exists(BatchPath);

    /// <summary>
    /// The current user's Startup folder and this process's executable, or null where there
    /// is no Windows Startup folder. <c>SpecialFolder.Startup</c> is "" on Unix, and a
    /// relative path there once wrote (and deleted) a <c>VibeMeter.bat</c> in whatever
    /// directory the app was launched from.
    /// </summary>
    public static StartupLauncher? ForCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) return null;

        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder) || string.IsNullOrEmpty(exe))
            return null;

        return new StartupLauncher(folder, exe);
    }

    /// <summary>
    /// Makes sure exactly one launcher exists. An existing shortcut is kept as it is —
    /// it may be hand-made, pointing at the installed copy — and only a stray <c>.bat</c>
    /// beside it is removed.
    /// </summary>
    public void Enable()
    {
        if (File.Exists(ShortcutPath))
        {
            DeleteIfPresent(BatchPath);
            return;
        }

        Directory.CreateDirectory(StartupFolder);

        if (_writeShortcut(ShortcutPath, ExePath) && File.Exists(ShortcutPath))
        {
            DeleteIfPresent(BatchPath);
            return;
        }

        File.WriteAllText(BatchPath, $"@echo off\r\nstart \"\" \"{ExePath}\"\r\n");
    }

    /// <summary>Removes both forms, so the toggle works whichever one was active.</summary>
    public void Disable()
    {
        DeleteIfPresent(BatchPath);
        DeleteIfPresent(ShortcutPath);
    }

    /// <summary>
    /// Puts a launcher back when "Launch at startup" is on but none exists — something
    /// outside the app removed it — and reports whether it did. Does nothing for a build
    /// run from a <c>bin</c> folder, which would otherwise register a developer's build
    /// to start at logon in place of the installed copy.
    /// </summary>
    public bool RestoreIfMissing()
    {
        if (IsRegistered || IsDevelopmentBuild(ExePath)) return false;

        Enable();
        return IsRegistered;
    }

    /// <summary>True for an executable under a <c>bin\Debug</c> or <c>bin\Release</c> folder.</summary>
    public static bool IsDevelopmentBuild(string exePath)
    {
        var normalised = exePath.Replace('/', '\\');
        return normalised.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
            || normalised.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

/// <summary>Writes a <c>.lnk</c> through the Windows Script Host COM object.</summary>
internal static class WindowsShortcut
{
    public static bool TryWrite(string shortcutPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows()) return false;

        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return false;

            shell = Activator.CreateInstance(shellType);
            if (shell is null) return false;

            dynamic s = shell;
            shortcut = s.CreateShortcut(shortcutPath);
            dynamic link = shortcut!;
            link.TargetPath = targetPath;
            link.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? "";
            link.Description = "Vibe Meter";
            link.Save();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (shortcut is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }
}
