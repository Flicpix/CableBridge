using System.Text.Json;
using Microsoft.Win32;

namespace CableBridge;

public sealed class AppSettings
{
    public bool AutoStartBridge { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = true;
    public bool BluetoothEnabled { get; set; } = true;

    private static string FilePath => Path.Combine(AppLog.DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                if (s != null) return s;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось прочитать настройки: " + ex.Message);
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppLog.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось сохранить настройки: " + ex.Message);
        }
    }

    public void ApplyWindowsAutostart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            const string name = "CableBridge";
            if (StartWithWindows)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    key.SetValue(name, StartMinimized ? $"\"{exe}\" --minimized" : $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось изменить автозапуск: " + ex.Message);
        }
    }
}
