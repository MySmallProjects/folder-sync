using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace FolderSyncEr.Client.Platform;

public interface IAutoStartService
{
    bool IsSupported { get; }
    bool IsEnabled();
    bool SetEnabled(bool enabled, out string? errorMessage);
}

/// <summary>
/// Cross-platform per-user system startup registration:
/// - Linux:   ~/.config/autostart/foldersyncer.desktop (XDG Autostart)
/// - Windows: HKCU\Software\Microsoft\Windows\CurrentVersion\Run ("FolderSyncEr")
/// - macOS:   ~/Library/LaunchAgents/com.foldersyncer.client.plist
/// </summary>
public sealed class AutoStartService : IAutoStartService
{
    private const string AppName = "FolderSyncEr";
    private const string LinuxDesktopFileName = "foldersyncer.desktop";
    private const string MacPlistFileName = "com.foldersyncer.client.plist";
    private const string MacBundleId = "com.foldersyncer.client";
    private const string WindowsRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly Func<string?> _processPathProvider;
    private readonly Func<string?> _entryAssemblyPathProvider;
    private readonly string? _customLinuxAutostartDir;
    private readonly string? _customMacLaunchAgentsDir;

    public bool IsSupported =>
        OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public AutoStartService(
        Func<string?>? processPathProvider = null,
        Func<string?>? entryAssemblyPathProvider = null,
        string? customLinuxAutostartDir = null,
        string? customMacLaunchAgentsDir = null)
    {
        _processPathProvider = processPathProvider ?? (() => Environment.ProcessPath);
        _entryAssemblyPathProvider = entryAssemblyPathProvider ?? (() => Assembly.GetEntryAssembly()?.Location);
        _customLinuxAutostartDir = customLinuxAutostartDir;
        _customMacLaunchAgentsDir = customMacLaunchAgentsDir;
    }

    public bool IsEnabled()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return File.Exists(GetLinuxDesktopFilePath());
            }

            if (OperatingSystem.IsMacOS())
            {
                return File.Exists(GetMacPlistFilePath());
            }

            if (OperatingSystem.IsWindows())
            {
                return IsWindowsRegistryEntryPresent();
            }
        }
        catch
        {
            // Treat unreadable state as disabled
        }

        return false;
    }

    public bool SetEnabled(bool enabled, out string? errorMessage)
    {
        errorMessage = null;

        if (!IsSupported)
        {
            errorMessage = "Start on system startup is not supported on this operating system.";
            return false;
        }

        if (PrivilegeDetector.IsRunningAsRoot() || PrivilegeDetector.IsInvokedViaSudo())
        {
            errorMessage = "Cannot modify startup settings while running with elevated/root privileges.";
            return false;
        }

        try
        {
            if (OperatingSystem.IsLinux())
            {
                return SetLinuxAutoStart(enabled, out errorMessage);
            }

            if (OperatingSystem.IsMacOS())
            {
                return SetMacAutoStart(enabled, out errorMessage);
            }

            if (OperatingSystem.IsWindows())
            {
                return SetWindowsAutoStart(enabled, out errorMessage);
            }

            errorMessage = "Unsupported operating system.";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to update startup setting: {ex.Message}";
            return false;
        }
    }

    public (string Executable, string? Argument) ResolveLaunchCommand()
    {
        var processPath = _processPathProvider();
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new InvalidOperationException("Could not determine the application executable path.");
        }

        var fileName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = _entryAssemblyPathProvider();
            if (!string.IsNullOrWhiteSpace(entryDll) && entryDll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                return (processPath, entryDll);
            }
        }

        return (processPath, null);
    }

    private string GetLinuxDesktopFilePath()
    {
        if (!string.IsNullOrWhiteSpace(_customLinuxAutostartDir))
        {
            return Path.Combine(_customLinuxAutostartDir, LinuxDesktopFileName);
        }

        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var configBase = !string.IsNullOrWhiteSpace(xdgConfig)
            ? xdgConfig
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

        return Path.Combine(configBase, "autostart", LinuxDesktopFileName);
    }

    private bool SetLinuxAutoStart(bool enabled, out string? errorMessage)
    {
        errorMessage = null;
        var desktopPath = GetLinuxDesktopFilePath();

        if (!enabled)
        {
            if (File.Exists(desktopPath))
            {
                File.Delete(desktopPath);
            }
            return true;
        }

        var (exe, arg) = ResolveLaunchCommand();
        var execLine = string.IsNullOrWhiteSpace(arg)
            ? $"\"{exe}\""
            : $"\"{exe}\" \"{arg}\"";

        var dir = Path.GetDirectoryName(desktopPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var content = new StringBuilder()
            .AppendLine("[Desktop Entry]")
            .AppendLine("Type=Application")
            .AppendLine("Version=1.0")
            .AppendLine($"Name={AppName}")
            .AppendLine("Comment=Cross-Device File Synchronization Client")
            .AppendLine($"Exec={execLine}")
            .AppendLine("Icon=foldersyncer")
            .AppendLine("Terminal=false")
            .AppendLine("Categories=Utility;Network;")
            .AppendLine("X-GNOME-Autostart-enabled=true")
            .ToString();

        File.WriteAllText(desktopPath, content, Encoding.UTF8);
        return true;
    }

    private string GetMacPlistFilePath()
    {
        if (!string.IsNullOrWhiteSpace(_customMacLaunchAgentsDir))
        {
            return Path.Combine(_customMacLaunchAgentsDir, MacPlistFileName);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "LaunchAgents", MacPlistFileName);
    }

    private bool SetMacAutoStart(bool enabled, out string? errorMessage)
    {
        errorMessage = null;
        var plistPath = GetMacPlistFilePath();

        if (!enabled)
        {
            if (File.Exists(plistPath))
            {
                File.Delete(plistPath);
            }
            return true;
        }

        var (exe, arg) = ResolveLaunchCommand();
        var argsList = new List<string> { exe };
        if (!string.IsNullOrWhiteSpace(arg))
        {
            argsList.Add(arg);
        }

        var dir = Path.GetDirectoryName(plistPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">");
        sb.AppendLine("<plist version=\"1.0\">");
        sb.AppendLine("<dict>");
        sb.AppendLine("    <key>Label</key>");
        sb.AppendLine($"    <string>{MacBundleId}</string>");
        sb.AppendLine("    <key>ProgramArguments</key>");
        sb.AppendLine("    <array>");
        foreach (var item in argsList)
        {
            sb.AppendLine($"        <string>{SecurityElement.Escape(item)}</string>");
        }
        sb.AppendLine("    </array>");
        sb.AppendLine("    <key>RunAtLoad</key>");
        sb.AppendLine("    <true/>");
        sb.AppendLine("</dict>");
        sb.AppendLine("</plist>");

        File.WriteAllText(plistPath, sb.ToString(), Encoding.UTF8);
        return true;
    }

    // Windows Registry P/Invoke (HKCU\Software\Microsoft\Windows\CurrentVersion\Run)
    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const int KEY_QUERY_VALUE = 0x0001;
    private const int KEY_SET_VALUE = 0x0002;
    private const int REG_SZ = 1;
    private const int ERROR_SUCCESS = 0;
    private const int ERROR_FILE_NOT_FOUND = 2;

    private bool IsWindowsRegistryEntryPresent()
    {
        if (RegOpenKeyExW(HKEY_CURRENT_USER, WindowsRunSubKey, 0, KEY_QUERY_VALUE, out var hKey) != ERROR_SUCCESS)
        {
            return false;
        }

        try
        {
            uint type = 0;
            uint size = 0;
            var res = RegQueryValueExW(hKey, AppName, IntPtr.Zero, ref type, IntPtr.Zero, ref size);
            return res == ERROR_SUCCESS && size > 0;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private bool SetWindowsAutoStart(bool enabled, out string? errorMessage)
    {
        errorMessage = null;

        if (!enabled)
        {
            if (RegOpenKeyExW(HKEY_CURRENT_USER, WindowsRunSubKey, 0, KEY_SET_VALUE, out var hOpenKey) != ERROR_SUCCESS)
            {
                return true;
            }
            try
            {
                var delRes = RegDeleteValueW(hOpenKey, AppName);
                if (delRes != ERROR_SUCCESS && delRes != ERROR_FILE_NOT_FOUND)
                {
                    errorMessage = $"Windows Registry error (code {delRes}) while removing startup entry.";
                    return false;
                }
                return true;
            }
            finally
            {
                RegCloseKey(hOpenKey);
            }
        }

        var (exe, arg) = ResolveLaunchCommand();
        var command = string.IsNullOrWhiteSpace(arg)
            ? $"\"{exe}\""
            : $"\"{exe}\" \"{arg}\"";

        var createRes = RegCreateKeyExW(
            HKEY_CURRENT_USER,
            WindowsRunSubKey,
            0,
            null,
            0,
            KEY_SET_VALUE,
            IntPtr.Zero,
            out var hKey,
            out _);

        if (createRes != ERROR_SUCCESS)
        {
            errorMessage = $"Windows Registry error (code {createRes}) while opening Run key.";
            return false;
        }

        try
        {
            var bytes = Encoding.Unicode.GetBytes(command + "\0");
            var setRes = RegSetValueExW(hKey, AppName, 0, REG_SZ, bytes, (uint)bytes.Length);
            if (setRes != ERROR_SUCCESS)
            {
                errorMessage = $"Windows Registry error (code {setRes}) while writing startup entry.";
                return false;
            }
            return true;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        int samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        int samDesired,
        IntPtr lpSecurityAttributes,
        out IntPtr phkResult,
        out uint lpdwDisposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        ref uint lpType,
        IntPtr lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(
        IntPtr hKey,
        string lpValueName,
        uint reserved,
        int dwType,
        byte[] lpData,
        uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(
        IntPtr hKey,
        string lpValueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);
}
