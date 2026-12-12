using Microsoft.Win32;

namespace LightRouter.Hosting;

/// <summary>HKCU Run key autostart (no admin rights required).</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LightRouter";

    public static string ExecutablePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LightRouter.exe");

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        var value = key?.GetValue(ValueName) as string;
        return !string.IsNullOrWhiteSpace(value) &&
               value.Contains("LightRouter.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        var exe = ExecutablePath;
        if (!Path.GetFileName(exe).Equals("LightRouter.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Autostart can only be configured from the published LightRouter.exe.");

        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled)
            key.SetValue(ValueName, $"\"{exe}\" --tray --autostart", RegistryValueKind.String);
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
