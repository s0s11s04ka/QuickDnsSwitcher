using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class ProfileStorageService
    {
        private const string AutoStartRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartAppName = "QuickDnsSwitcher";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static string SettingsDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickDnsSwitcher");

        public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");

        public static AppSettings Load()
        {
            var primary = TryLoadFromPath(SettingsFilePath);
            if (primary != null)
            {
                return primary;
            }

            var backup = TryLoadFromPath(SettingsFilePath + ".bak");
            if (backup != null)
            {
                return backup;
            }

            return new AppSettings();
        }

        private static AppSettings? TryLoadFromPath(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        public static void Save(AppSettings settings)
        {
            Directory.CreateDirectory(SettingsDirectory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);

            string tmpPath = SettingsFilePath + ".tmp";
            string bakPath = SettingsFilePath + ".bak";

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(SettingsFilePath))
            {
                try
                {
                    File.Copy(SettingsFilePath, bakPath, overwrite: true);
                }
                catch
                {
                    // Backup failure should not block saving primary settings.
                }
            }

            File.Move(tmpPath, SettingsFilePath, overwrite: true);
        }

        public static void ExportProfiles(string filePath, IEnumerable<DnsProfile> profiles)
        {
            string json = JsonSerializer.Serialize(profiles, JsonOptions);
            File.WriteAllText(filePath, json, Encoding.UTF8);
        }

        public static List<DnsProfile> ImportProfiles(string filePath)
        {
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            var profiles = JsonSerializer.Deserialize<List<DnsProfile>>(json, JsonOptions) ?? new List<DnsProfile>();
            var valid = new List<DnsProfile>();

            foreach (var p in profiles)
            {
                if (!ProfileValidator.ValidateAndNormalizeProfile(p, out _))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(p.Id))
                {
                    p.Id = $"custom-{Guid.NewGuid():N}";
                }
                p.IsCustom = true;
                valid.Add(p);
            }

            if (profiles.Count > 0 && valid.Count == 0)
            {
                throw new InvalidDataException("Файл не содержит корректных DNS-профилей.");
            }

            return valid;
        }

        public static bool IsAutoStartEnabled(bool syncPathIfEnabled = true)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, writable: syncPathIfEnabled);
                if (key == null)
                {
                    return false;
                }

                var rawValue = key.GetValue(AutoStartAppName) as string;
                if (string.IsNullOrWhiteSpace(rawValue))
                {
                    return false;
                }

                if (syncPathIfEnabled)
                {
                    string? exePath = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath))
                    {
                        string expectedValue = $"\"{exePath}\" --minimized";
                        if (!string.Equals(rawValue.Trim(), expectedValue, StringComparison.OrdinalIgnoreCase))
                        {
                            key.SetValue(AutoStartAppName, expectedValue);
                        }
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool SetAutoStart(bool enable)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, writable: true);
                if (key == null)
                {
                    return false;
                }

                if (enable)
                {
                    string? exePath = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(exePath))
                    {
                        return false;
                    }
                    key.SetValue(AutoStartAppName, $"\"{exePath}\" --minimized");
                }
                else
                {
                    key.DeleteValue(AutoStartAppName, throwOnMissingValue: false);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
