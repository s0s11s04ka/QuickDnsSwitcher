using System;
using System.Collections.Generic;
using System.IO;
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
            try
            {
                if (!File.Exists(SettingsFilePath))
                {
                    return new AppSettings();
                }

                string json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                return loaded ?? new AppSettings();
            }
            catch
            {
                return new AppSettings();
            }
        }

        public static void Save(AppSettings settings)
        {
            Directory.CreateDirectory(SettingsDirectory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsFilePath, json);
        }

        public static void ExportProfiles(string filePath, IEnumerable<DnsProfile> profiles)
        {
            string json = JsonSerializer.Serialize(profiles, JsonOptions);
            File.WriteAllText(filePath, json);
        }

        public static List<DnsProfile> ImportProfiles(string filePath)
        {
            string json = File.ReadAllText(filePath);
            var profiles = JsonSerializer.Deserialize<List<DnsProfile>>(json, JsonOptions) ?? new List<DnsProfile>();
            var valid = new List<DnsProfile>();

            foreach (var p in profiles)
            {
                if (string.IsNullOrWhiteSpace(p.Name) || !NetworkDnsService.IsValidIpv4(p.PrimaryIpv4))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(p.SecondaryIpv4) && !NetworkDnsService.IsValidIpv4(p.SecondaryIpv4))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(p.PrimaryIpv6) && !NetworkDnsService.IsValidIpv6(p.PrimaryIpv6))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(p.SecondaryIpv6) && !NetworkDnsService.IsValidIpv6(p.SecondaryIpv6))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(p.DohUrl) && !NetworkDnsService.IsValidDohUrl(p.DohUrl))
                {
                    continue;
                }

                p.Name = p.Name.Trim();
                p.PrimaryIpv4 = p.PrimaryIpv4.Trim();
                p.SecondaryIpv4 = p.SecondaryIpv4?.Trim() ?? string.Empty;
                p.PrimaryIpv6 = p.PrimaryIpv6?.Trim() ?? string.Empty;
                p.SecondaryIpv6 = p.SecondaryIpv6?.Trim() ?? string.Empty;
                p.DohUrl = p.DohUrl?.Trim() ?? string.Empty;
                p.DotHost = p.DotHost?.Trim() ?? string.Empty;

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
