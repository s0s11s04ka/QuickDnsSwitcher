using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class ZapretDiagnosticsService
    {
        private static readonly HashSet<string> AllowedConflictServiceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "GoodbyeDPI",
            "discordfix_zapret",
            "winws1",
            "winws2"
        };

        public static async Task<ZapretDiagReport> RunDiagnosticsAsync(
            string? zapretDir,
            CancellationToken ct = default)
        {
            return await Task.Run(() => RunDiagnosticsSync(zapretDir, ct), ct).ConfigureAwait(false);
        }

        private static ZapretDiagReport RunDiagnosticsSync(string? zapretDir, CancellationToken ct)
        {
            var report = new ZapretDiagReport();

            // 1. Zapret directory & Cyrillic / OneDrive / WinDivert64.sys
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                report.Items.Add(new ZapretDiagItem
                {
                    Title = "Папка Zapret",
                    StatusText = "Не установлена",
                    Details = "Скачайте Zapret или выберите существующую папку.",
                    Severity = ZapretDiagSeverity.Error
                });
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                bool hasCyrillic = Regex.IsMatch(zapretDir, @"[\u0430-\u044F\u0410-\u042F\u0451\u0401]");
                report.Items.Add(hasCyrillic
                    ? new ZapretDiagItem
                    {
                        Title = "Путь без кириллицы",
                        StatusText = "Предупреждение",
                        Details = $"Путь '{zapretDir}' содержит кириллицу — возможны проблемы с WinDivert/winws2.",
                        Severity = ZapretDiagSeverity.Warning
                    }
                    : new ZapretDiagItem
                    {
                        Title = "Путь без кириллицы",
                        StatusText = "OK",
                        Details = zapretDir,
                        Severity = ZapretDiagSeverity.Ok
                    });

                string? oneDrive = Environment.GetEnvironmentVariable("OneDrive");
                bool inOneDrive = !string.IsNullOrWhiteSpace(oneDrive) &&
                                  (zapretDir.TrimEnd('\\') + "\\")
                                  .StartsWith(oneDrive.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
                report.Items.Add(inOneDrive
                    ? new ZapretDiagItem
                    {
                        Title = "Проверка OneDrive",
                        StatusText = "Ошибка",
                        Details = "Zapret находится внутри папки OneDrive — переместите в локальную папку.",
                        Severity = ZapretDiagSeverity.Error
                    }
                    : new ZapretDiagItem
                    {
                        Title = "Проверка OneDrive",
                        StatusText = "OK",
                        Details = "Не в папке OneDrive",
                        Severity = ZapretDiagSeverity.Ok
                    });

                string binDir = Path.Combine(zapretDir, "bin");
                bool hasSys = Directory.Exists(binDir) && Directory.EnumerateFiles(binDir, "*.sys").Any();
                report.Items.Add(hasSys
                    ? new ZapretDiagItem
                    {
                        Title = "Драйвер WinDivert64.sys",
                        StatusText = "OK",
                        Details = "Файл драйвера найден в bin\\",
                        Severity = ZapretDiagSeverity.Ok
                    }
                    : new ZapretDiagItem
                    {
                        Title = "Драйвер WinDivert64.sys",
                        StatusText = "Не найден",
                        Details = "Отсутствует *.sys в папке bin\\. Возможна блокировка антивирусом.",
                        Severity = ZapretDiagSeverity.Error
                    });
            }

            ct.ThrowIfCancellationRequested();

            // 2. Base Filtering Engine (BFE)
            var bfeState = ZapretService.QueryServiceState("BFE");
            report.Items.Add(bfeState == ZapretServiceState.Running
                ? new ZapretDiagItem
                {
                    Title = "Служба BFE (Base Filtering Engine)",
                    StatusText = "OK",
                    Details = "Запущена",
                    Severity = ZapretDiagSeverity.Ok
                }
                : new ZapretDiagItem
                {
                    Title = "Служба BFE (Base Filtering Engine)",
                    StatusText = "Не запущена",
                    Details = "Служба BFE обязательна для работы WinDivert / Zapret.",
                    Severity = ZapretDiagSeverity.Error
                });

            // 3. System Proxy check
            bool proxyEnabled = false;
            string proxyServer = string.Empty;
            try
            {
                using var inetKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                if (inetKey?.GetValue("ProxyEnable") is int pe && pe == 1)
                {
                    proxyEnabled = true;
                    proxyServer = inetKey.GetValue("ProxyServer")?.ToString() ?? string.Empty;
                }
            }
            catch
            {
                // Ignore registry failure.
            }

            report.Items.Add(proxyEnabled
                ? new ZapretDiagItem
                {
                    Title = "Системный прокси Windows",
                    StatusText = "Включён",
                    Details = $"Активен прокси: {proxyServer}. Убедитесь, что он работает или выключите его.",
                    Severity = ZapretDiagSeverity.Warning
                }
                : new ZapretDiagItem
                {
                    Title = "Системный прокси Windows",
                    StatusText = "OK",
                    Details = "Отключён",
                    Severity = ZapretDiagSeverity.Ok
                });

            // 4. TCP Timestamps
            ct.ThrowIfCancellationRequested();
            bool tcpTimestampsOk = CheckTcpTimestampsEnabled();
            report.NeedsTcpTimestamps = !tcpTimestampsOk;
            report.Items.Add(tcpTimestampsOk
                ? new ZapretDiagItem
                {
                    Title = "TCP Timestamps",
                    StatusText = "OK",
                    Details = "Включены",
                    Severity = ZapretDiagSeverity.Ok
                }
                : new ZapretDiagItem
                {
                    Title = "TCP Timestamps",
                    StatusText = "Отключены",
                    Details = "Рекомендуется включить для корректной работы стратегий fakedsplit/tcp_ts.",
                    Severity = ZapretDiagSeverity.Warning,
                    FixActionId = "tcp_timestamps"
                });

            // 5. All installed Windows services scan (Killer, Intel, Check Point, SmartByte, VPN, conflicting bypasses)
            ct.ThrowIfCancellationRequested();
            var serviceList = EnumerateAllServices();

            // Adguard process
            var adguardProcs = Process.GetProcessesByName("AdguardSvc");
            bool hasAdguard = adguardProcs.Length > 0;
            foreach (var p in adguardProcs) p.Dispose();
            report.Items.Add(hasAdguard
                ? new ZapretDiagItem
                {
                    Title = "AdguardSvc.exe",
                    StatusText = "Конфликт",
                    Details = "Обнаружен процесс AdguardSvc.exe — может нарушать работу Discord с Zapret.",
                    Severity = ZapretDiagSeverity.Error
                }
                : new ZapretDiagItem
                {
                    Title = "AdguardSvc.exe",
                    StatusText = "OK",
                    Details = "Не обнаружен",
                    Severity = ZapretDiagSeverity.Ok
                });

            var killerMatches = serviceList.Where(s => s.Contains("Killer", StringComparison.OrdinalIgnoreCase)).ToList();
            report.Items.Add(killerMatches.Count > 0
                ? new ZapretDiagItem
                {
                    Title = "Службы Killer",
                    StatusText = "Конфликт",
                    Details = $"Найдено: {string.Join(", ", killerMatches)}",
                    Severity = ZapretDiagSeverity.Error
                }
                : new ZapretDiagItem { Title = "Службы Killer", StatusText = "OK", Details = "Не найдены", Severity = ZapretDiagSeverity.Ok });

            var intelMatches = serviceList.Where(s =>
                s.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
                s.Contains("Connectivity", StringComparison.OrdinalIgnoreCase) &&
                s.Contains("Network", StringComparison.OrdinalIgnoreCase)).ToList();
            report.Items.Add(intelMatches.Count > 0
                ? new ZapretDiagItem
                {
                    Title = "Intel Connectivity Network Service",
                    StatusText = "Конфликт",
                    Details = $"Найдено: {string.Join(", ", intelMatches)}",
                    Severity = ZapretDiagSeverity.Error
                }
                : new ZapretDiagItem { Title = "Intel Connectivity Network", StatusText = "OK", Details = "Не найдена", Severity = ZapretDiagSeverity.Ok });

            bool hasCheckPoint = serviceList.Any(s =>
                s.Contains("TracSrvWrapper", StringComparison.OrdinalIgnoreCase) ||
                s.Contains("EPWD", StringComparison.OrdinalIgnoreCase));
            report.Items.Add(hasCheckPoint
                ? new ZapretDiagItem
                {
                    Title = "Check Point VPN/Endpoint",
                    StatusText = "Конфликт",
                    Details = "Найдены службы TracSrvWrapper/EPWD — конфликтуют с WinDivert.",
                    Severity = ZapretDiagSeverity.Error
                }
                : new ZapretDiagItem { Title = "Check Point", StatusText = "OK", Details = "Не найден", Severity = ZapretDiagSeverity.Ok });

            var smartByteMatches = serviceList.Where(s => s.Contains("SmartByte", StringComparison.OrdinalIgnoreCase)).ToList();
            report.Items.Add(smartByteMatches.Count > 0
                ? new ZapretDiagItem
                {
                    Title = "Службы SmartByte",
                    StatusText = "Конфликт",
                    Details = $"Найдено: {string.Join(", ", smartByteMatches)}",
                    Severity = ZapretDiagSeverity.Error
                }
                : new ZapretDiagItem { Title = "Службы SmartByte", StatusText = "OK", Details = "Не найдены", Severity = ZapretDiagSeverity.Ok });

            var vpnMatches = serviceList.Where(s =>
                s.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                s.Contains("HappService", StringComparison.OrdinalIgnoreCase)).Take(5).ToList();
            report.Items.Add(vpnMatches.Count > 0
                ? new ZapretDiagItem
                {
                    Title = "Сторонние VPN-службы",
                    StatusText = "Внимание",
                    Details = $"Найдено: {string.Join(", ", vpnMatches)}. Активный VPN может конфликтовать с Zapret.",
                    Severity = ZapretDiagSeverity.Warning
                }
                : new ZapretDiagItem { Title = "Сторонние VPN-службы", StatusText = "OK", Details = "Не найдены", Severity = ZapretDiagSeverity.Ok });

            // 6. Conflicting bypass services
            foreach (string svcName in AllowedConflictServiceNames)
            {
                var st = ZapretService.QueryServiceState(svcName);
                if (st != ZapretServiceState.NotInstalled)
                {
                    report.ConflictingBypassServices.Add(svcName);
                }
            }

            report.Items.Add(report.ConflictingBypassServices.Count > 0
                ? new ZapretDiagItem
                {
                    Title = "Конфликтующие службы обхода",
                    StatusText = "Конфликт",
                    Details = $"Найдены: {string.Join(", ", report.ConflictingBypassServices)}",
                    Severity = ZapretDiagSeverity.Error,
                    FixActionId = "remove_conflicts"
                }
                : new ZapretDiagItem
                {
                    Title = "Конфликтующие службы обхода",
                    StatusText = "OK",
                    Details = "Не найдены (GoodbyeDPI / winws1 / старые zapret)",
                    Severity = ZapretDiagSeverity.Ok
                });

            // 7. Orphaned WinDivert check
            var winws2 = Process.GetProcessesByName("winws2");
            var winws1 = Process.GetProcessesByName("winws");
            bool winws2Running = winws2.Length > 0;
            bool winws1Running = winws1.Length > 0;
            bool anyWinwsRunning = winws2Running || winws1Running;
            foreach (var p in winws2) p.Dispose();
            foreach (var p in winws1) p.Dispose();
            var wdState = ZapretService.QueryServiceState("WinDivert");
            if (!anyWinwsRunning && (wdState == ZapretServiceState.Running || wdState == ZapretServiceState.StopPending))
            {
                report.HasOrphanedWinDivert = true;
                report.Items.Add(new ZapretDiagItem
                {
                    Title = "Зависшая служба WinDivert",
                    StatusText = wdState.ToString(),
                    Details = "winws2.exe / winws.exe не запущен, но служба WinDivert остаётся активной — можно очистить.",
                    Severity = ZapretDiagSeverity.Warning,
                    FixActionId = "cleanup_windivert"
                });
            }
            else
            {
                string activeProc = winws2Running ? "winws2.exe" : "winws.exe";
                report.Items.Add(new ZapretDiagItem
                {
                    Title = "Состояние WinDivert",
                    StatusText = "OK",
                    Details = anyWinwsRunning ? $"Активен вместе с {activeProc}" : "Не запущен / не мешает",
                    Severity = ZapretDiagSeverity.Ok
                });
            }

            // 8. Windows Secure DNS (DoH) check
            bool dohEnabled = HasAnyInterfaceDohEnabled();
            bool splitDnsActive = !dohEnabled && NrptService.GetInventory().OwnedRules.Count > 0;

            report.Items.Add(dohEnabled
                ? new ZapretDiagItem
                {
                    Title = "Шифрованный DNS (DoH в Windows)",
                    StatusText = "OK",
                    Details = "Настроен на интерфейсе (или используйте Split-DNS/профили слева)",
                    Severity = ZapretDiagSeverity.Ok
                }
                : splitDnsActive
                    ? new ZapretDiagItem
                    {
                        Title = "Шифрованный DNS (DoH в Windows)",
                        StatusText = "OK (Split-DNS)",
                        Details = "Шифрованный DoH активен через локальный Split-DNS релей",
                        Severity = ZapretDiagSeverity.Ok
                    }
                    : new ZapretDiagItem
                    {
                        Title = "Шифрованный DNS (DoH)",
                        StatusText = "Не включён в ОС",
                        Details = "Рекомендуется включить DoH или Split-DNS в программе/браузере.",
                        Severity = ZapretDiagSeverity.Warning
                    });

            // 9. Hosts file YouTube check
            string hostsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "drivers", "etc", "hosts");
            bool ytInHosts = false;
            try
            {
                if (File.Exists(hostsPath))
                {
                    foreach (string raw in File.ReadLines(hostsPath))
                    {
                        string trimmed = raw.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                        {
                            continue;
                        }
                        if (trimmed.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            trimmed.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                        {
                            ytInHosts = true;
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Ignore read failure.
            }

            report.Items.Add(ytInHosts
                ? new ZapretDiagItem
                {
                    Title = "Записи YouTube в hosts",
                    StatusText = "Внимание",
                    Details = "В файле hosts найдены youtube.com / youtu.be — это может мешать доступу к YouTube.",
                    Severity = ZapretDiagSeverity.Warning
                }
                : new ZapretDiagItem
                {
                    Title = "Файл hosts (YouTube)",
                    StatusText = "OK",
                    Details = "Конфликтующих записей не найдено",
                    Severity = ZapretDiagSeverity.Ok
                });

            return report;
        }

        internal static bool HasAnyInterfaceDohEnabled()
        {
            try
            {
                using var paramsKey = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters");
                if (paramsKey == null)
                {
                    return false;
                }

                foreach (string guidName in paramsKey.GetSubKeyNames())
                {
                    using var guidKey = paramsKey.OpenSubKey(guidName);
                    using var dohSettingsKey = guidKey?.OpenSubKey("DohInterfaceSettings");
                    if (dohSettingsKey == null)
                    {
                        continue;
                    }

                    foreach (string family in new[] { "Doh", "Doh6" })
                    {
                        using var familyKey = dohSettingsKey.OpenSubKey(family);
                        if (familyKey == null)
                        {
                            continue;
                        }

                        foreach (string ipName in familyKey.GetSubKeyNames())
                        {
                            using var ipKey = familyKey.OpenSubKey(ipName);
                            object? val = ipKey?.GetValue("DohFlags");
                            if (val != null)
                            {
                                try
                                {
                                    if (Convert.ToInt64(val) > 0)
                                    {
                                        return true;
                                    }
                                }
                                catch
                                {
                                    // Ignore malformed DohFlags value.
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore registry error.
            }

            return false;
        }

        private static bool CheckTcpTimestampsEnabled()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = "interface tcp show global",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    string outText = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(3000);
                    foreach (string line in outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.Contains("timestamps", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("меток времени", StringComparison.OrdinalIgnoreCase))
                        {
                            return line.Contains("enabled", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("включено", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
            }
            catch
            {
                // Fallback below.
            }

            try
            {
                var ps = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -Command \"(Get-NetTCPSetting -SettingName Internet -ErrorAction SilentlyContinue).Timestamps\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(ps);
                if (proc != null)
                {
                    string text = proc.StandardOutput.ReadToEnd().Trim();
                    proc.WaitForExit(4000);
                    if (text.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                        text.Equals("True", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Ignore
            }

            return false;
        }

        private static List<string> EnumerateAllServices()
        {
            var names = new List<string>();
            try
            {
                using var servicesKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
                if (servicesKey != null)
                {
                    foreach (string keyName in servicesKey.GetSubKeyNames())
                    {
                        names.Add(keyName);
                        try
                        {
                            using var sub = servicesKey.OpenSubKey(keyName);
                            string? disp = sub?.GetValue("DisplayName")?.ToString();
                            if (!string.IsNullOrWhiteSpace(disp) &&
                                !string.Equals(disp, keyName, StringComparison.OrdinalIgnoreCase))
                            {
                                names.Add(disp);
                            }
                        }
                        catch
                        {
                            // Ignore per-key permission errors.
                        }
                    }
                }
            }
            catch
            {
                // Ignore registry enumeration error.
            }

            return names;
        }

        // ==================== FIX ACTIONS ====================

        public static async Task<(bool Success, string Message)> EnableTcpTimestampsAsync()
        {
            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildEnableTcpTimestampsScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok ? (true, "TCP Timestamps включены.") : (false, err);
        }

        public static async Task<(bool Success, string Message)> CleanupWinDivertAsync()
        {
            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildCleanupWinDivertScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok ? (true, "Служба WinDivert остановлена и удалена.") : (false, err);
        }

        public static async Task<(bool Success, string Message)> RemoveConflictingServicesAsync(
            IReadOnlyList<string> detectedNames)
        {
            var sanitized = detectedNames
                .Where(n => AllowedConflictServiceNames.Contains(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sanitized.Count == 0)
            {
                return (true, "Конфликтующие службы не обнаружены.");
            }

            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildRemoveConflictingServicesScript(sanitized, errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, $"Удалены конфликтующие службы: {string.Join(", ", sanitized)}")
                : (false, err);
        }

        public static async Task<(bool Success, string Message)> ClearDiscordCacheAsync()
        {
            return await Task.Run(() =>
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                var variants = new (string ProcessName, string Label, string DirName)[]
                {
                    ("Discord", "Discord", "discord"),
                    ("DiscordPTB", "Discord PTB", "discordptb"),
                    ("DiscordCanary", "Discord Canary", "discordcanary"),
                    ("DiscordDevelopment", "Discord Development", "discorddevelopment")
                };

                int foundDirs = 0;
                int clearedDirs = 0;
                var failedLabels = new List<string>();

                foreach (var (procName, label, dirName) in variants)
                {
                    string baseDir = Path.Combine(appData, dirName);
                    if (!Directory.Exists(baseDir))
                    {
                        continue;
                    }

                    foundDirs++;
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(3000);
                        }
                        catch
                        {
                            // Best effort close before cache clear.
                        }
                        finally
                        {
                            p.Dispose();
                        }
                    }

                    foreach (string sub in new[] { "Cache", "Code Cache", "GPUCache" })
                    {
                        string path = Path.Combine(baseDir, sub);
                        if (!Directory.Exists(path))
                        {
                            continue;
                        }

                        try
                        {
                            Directory.Delete(path, recursive: true);
                            clearedDirs++;
                        }
                        catch
                        {
                            failedLabels.Add($"{label}\\{sub}");
                        }
                    }
                }

                if (foundDirs == 0)
                {
                    return (false, "Клиенты Discord не найдены в %APPDATA%.");
                }

                if (failedLabels.Count > 0)
                {
                    return (false, $"Очищено папок: {clearedDirs}. Не удалось удалить (занято?): {string.Join(", ", failedLabels)}");
                }

                return (true, $"Кэш Discord очищен (клиентов: {foundDirs}, папок кэша: {clearedDirs}).");
            }).ConfigureAwait(false);
        }

        internal static string BuildEnableTcpTimestampsScript(string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine("try {");
            sb.AppendLine("  $out = (& netsh interface tcp set global timestamps=enabled 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -ne 0) { throw \"netsh завершился с кодом ${LASTEXITCODE}: $($out.Trim())\" }");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string BuildCleanupWinDivertScript(string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine("try {");
            sb.AppendLine("  foreach ($svc in @('WinDivert', 'WinDivert14')) {");
            sb.AppendLine("    $q = (& sc.exe query $svc 2>&1 | Out-String)");
            sb.AppendLine("    if ($LASTEXITCODE -eq 0) {");
            sb.AppendLine("      & sc.exe stop $svc *> $null");
            sb.AppendLine("      Start-Sleep -Milliseconds 400");
            sb.AppendLine("      & sc.exe delete $svc *> $null");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string BuildRemoveConflictingServicesScript(
            IReadOnlyList<string> serviceNames,
            string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var listItems = serviceNames
                .Select(s => $"'{NetworkDnsService.EscapePowerShellSingleQuote(s)}'")
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine($"$services = @({string.Join(", ", listItems)})");
            sb.AppendLine("try {");
            sb.AppendLine("  foreach ($svc in $services) {");
            sb.AppendLine("    $q = (& sc.exe query $svc 2>&1 | Out-String)");
            sb.AppendLine("    if ($LASTEXITCODE -eq 0) {");
            sb.AppendLine("      & sc.exe stop $svc *> $null");
            sb.AppendLine("      Start-Sleep -Milliseconds 400");
            sb.AppendLine("      & sc.exe delete $svc *> $null");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  foreach ($wd in @('WinDivert', 'WinDivert14')) {");
            sb.AppendLine("    $q = (& sc.exe query $wd 2>&1 | Out-String)");
            sb.AppendLine("    if ($LASTEXITCODE -eq 0) {");
            sb.AppendLine("      & sc.exe stop $wd *> $null");
            sb.AppendLine("      Start-Sleep -Milliseconds 300");
            sb.AppendLine("      & sc.exe delete $wd *> $null");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
