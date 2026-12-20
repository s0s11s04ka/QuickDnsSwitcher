using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class NetworkDnsService
    {
        private static readonly string[] VirtualKeywords =
        {
            "ZeroTier",
            "Radmin",
            "Tailscale",
            "WireGuard",
            "TAP-",
            "TUN",
            "Hyper-V",
            "vEthernet",
            "VirtualBox",
            "VMware",
            "Wintun",
            "Hamachi",
            "OpenVPN",
            "Loopback"
        };

        public static bool IsWindows11OrNewer() => Environment.OSVersion.Version.Build >= 22000;

        public static bool IsValidIpv4(string? ip) => ProfileValidator.IsValidIpv4(ip);

        public static bool IsValidIpv6(string? ip) => ProfileValidator.IsValidIpv6(ip);

        public static bool IsValidDohUrl(string? url) => ProfileValidator.IsValidDohUrl(url);

        public static bool IsRunningAsAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static bool RelaunchAsAdministrator()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--wait-mutex",
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception)
            {
                return false;
            }
        }

        public static List<NetworkAdapterInfo> GetAdapters(bool includeVirtual)
        {
            var list = new List<NetworkAdapterInfo>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Unknown)
                {
                    continue;
                }

                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                bool isVirtual = VirtualKeywords.Any(k =>
                    nic.Name.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                    nic.Description.Contains(k, StringComparison.OrdinalIgnoreCase));

                if (isVirtual && !includeVirtual)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                var v4Dns = props.DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .ToList();

                var v6Dns = props.DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !IsWindowsDefaultSiteLocalIpv6(a.ToString()))
                    .Select(a => a.ToString())
                    .ToList();

                bool isDhcp = IsAdapterDnsDhcp(nic.Id);
                string? primaryV4 = v4Dns.FirstOrDefault();
                bool isDohActive = !isDhcp && !string.IsNullOrWhiteSpace(primaryV4) && IsInterfaceDohEnabled(nic.Id, primaryV4);

                list.Add(new NetworkAdapterInfo
                {
                    Name = nic.Name,
                    Description = nic.Description,
                    Id = nic.Id,
                    IsUp = true,
                    IsVirtual = isVirtual,
                    CurrentIpv4Dns = v4Dns,
                    CurrentIpv6Dns = v6Dns,
                    IsDhcpDns = isDhcp,
                    IsDohActive = isDohActive
                });
            }

            return list
                .OrderBy(a => a.IsVirtual)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool IsWindowsDefaultSiteLocalIpv6(string ip)
        {
            return ip.StartsWith("fec0:", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAdapterDnsDhcp(string adapterGuid)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{adapterGuid}");
                if (key == null)
                {
                    return true;
                }

                var nameServer = key.GetValue("NameServer") as string;
                return string.IsNullOrWhiteSpace(nameServer);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsInterfaceDohEnabled(string adapterGuid, string dnsIp)
        {
            if (!IsWindows11OrNewer())
            {
                return false;
            }

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\{adapterGuid}\DohInterfaceSettings\Doh\{dnsIp}");
                if (key == null)
                {
                    return false;
                }

                object? val = key.GetValue("DohFlags");
                if (val == null)
                {
                    return false;
                }

                return Convert.ToInt64(val) > 0;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<(bool Success, string Message)> ApplyDnsProfileAsync(
            string adapterName,
            string adapterGuid,
            DnsProfile profile,
            bool enableWindowsDoh,
            bool strictDohNoUdpFallback = true)
        {
            if (string.IsNullOrWhiteSpace(adapterName) ||
                adapterName.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
            {
                return (false, "Некорректное имя сетевого адаптера.");
            }

            if (!Guid.TryParse(adapterGuid, out var parsedGuid))
            {
                return (false, "Некорректный GUID сетевого адаптера.");
            }

            if (!IsValidIpv4(profile.PrimaryIpv4))
            {
                return (false, "У профиля некорректный основной IPv4-адрес.");
            }

            string primaryV4 = IPAddress.Parse(profile.PrimaryIpv4.Trim()).ToString();

            string? secondaryV4 = null;
            if (!string.IsNullOrWhiteSpace(profile.SecondaryIpv4))
            {
                if (!IsValidIpv4(profile.SecondaryIpv4))
                {
                    return (false, "У профиля некорректный резервный IPv4-адрес.");
                }
                secondaryV4 = IPAddress.Parse(profile.SecondaryIpv4.Trim()).ToString();
            }

            string? primaryV6 = null;
            if (!string.IsNullOrWhiteSpace(profile.PrimaryIpv6))
            {
                if (!IsValidIpv6(profile.PrimaryIpv6))
                {
                    return (false, "У профиля некорректный основной IPv6-адрес.");
                }
                primaryV6 = IPAddress.Parse(profile.PrimaryIpv6.Trim()).ToString();
            }

            string? secondaryV6 = null;
            if (!string.IsNullOrWhiteSpace(profile.SecondaryIpv6))
            {
                if (!IsValidIpv6(profile.SecondaryIpv6))
                {
                    return (false, "У профиля некорректный резервный IPv6-адрес.");
                }
                secondaryV6 = IPAddress.Parse(profile.SecondaryIpv6.Trim()).ToString();
            }

            string? validDohUrl = null;
            if (enableWindowsDoh && IsWindows11OrNewer() && !string.IsNullOrWhiteSpace(profile.DohUrl))
            {
                if (!IsValidDohUrl(profile.DohUrl))
                {
                    return (false, "Некорректный DoH URL (требуется https://).");
                }
                validDohUrl = new Uri(profile.DohUrl.Trim(), UriKind.Absolute).AbsoluteUri;
            }

            string guidBrace = parsedGuid.ToString("B").ToUpperInvariant();
            string errFile = CreateTempErrorFilePath();
            string script = BuildApplyDnsScript(
                adapterName,
                guidBrace,
                primaryV4,
                secondaryV4,
                primaryV6,
                secondaryV6,
                validDohUrl,
                strictDohNoUdpFallback || profile.PreferDoH,
                IsWindows11OrNewer(),
                errFile);

            var (ok, err) = await RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, $"Применён {profile.Name} ({adapterName})")
                : (false, err);
        }

        public static async Task<(bool Success, string Message)> ResetToDhcpAsync(string adapterName, string adapterGuid)
        {
            if (string.IsNullOrWhiteSpace(adapterName) ||
                adapterName.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
            {
                return (false, "Некорректное имя сетевого адаптера.");
            }

            if (!Guid.TryParse(adapterGuid, out var parsedGuid))
            {
                return (false, "Некорректный GUID сетевого адаптера.");
            }

            string guidBrace = parsedGuid.ToString("B").ToUpperInvariant();
            string errFile = CreateTempErrorFilePath();
            string script = BuildResetDhcpScript(adapterName, guidBrace, IsWindows11OrNewer(), errFile);

            var (ok, err) = await RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, $"DNS сброшен на DHCP ({adapterName})")
                : (false, err);
        }

        internal static string BuildApplyDnsScript(
            string adapterName,
            string guidBrace,
            string primaryV4,
            string? secondaryV4,
            string? primaryV6,
            string? secondaryV6,
            string? validDohUrl,
            bool strictDoh,
            bool isWindows11,
            string errFile)
        {
            string escAdapter = EscapePowerShellSingleQuote(adapterName);
            string escErrFile = EscapePowerShellSingleQuote(errFile);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine($"$adapter = '{escAdapter}'");
            sb.AppendLine($"$errFile = '{escErrFile}'");
            sb.AppendLine($"$dohBase = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Dnscache\\InterfaceSpecificParameters\\{guidBrace}\\DohInterfaceSettings'");
            sb.AppendLine("try {");

            if (isWindows11)
            {
                sb.AppendLine("  Remove-Item \"$dohBase\\Doh\\*\" -Recurse -Force -ErrorAction SilentlyContinue");
                sb.AppendLine("  Remove-Item \"$dohBase\\Doh6\\*\" -Recurse -Force -ErrorAction SilentlyContinue");
            }

            if (!string.IsNullOrWhiteSpace(validDohUrl))
            {
                string escDoh = EscapePowerShellSingleQuote(validDohUrl);
                string udpFallback = strictDoh ? "no" : "yes";
                int dohFlags = strictDoh ? 2 : 6;

                var v4Ips = new List<string> { primaryV4 };
                if (!string.IsNullOrWhiteSpace(secondaryV4))
                {
                    v4Ips.Add(secondaryV4);
                }

                var v6Ips = new List<string>();
                if (!string.IsNullOrWhiteSpace(primaryV6))
                {
                    v6Ips.Add(primaryV6);
                }
                if (!string.IsNullOrWhiteSpace(secondaryV6))
                {
                    v6Ips.Add(secondaryV6);
                }

                foreach (var ip in v4Ips.Concat(v6Ips))
                {
                    sb.AppendLine($"  netsh dns delete encryption server={ip} 2>$null | Out-Null");
                    sb.AppendLine($"  netsh dns add encryption server={ip} dohtemplate='{escDoh}' autoupgrade=yes udpfallback={udpFallback} 2>$null | Out-Null");
                }

                foreach (var ip in v4Ips)
                {
                    sb.AppendLine($"  $k = \"$dohBase\\Doh\\{ip}\"; New-Item -Path $k -Force -ErrorAction Stop | Out-Null; New-ItemProperty -Path $k -Name 'DohFlags' -Value {dohFlags} -PropertyType QWord -Force -ErrorAction Stop | Out-Null; New-ItemProperty -Path $k -Name 'DohTemplate' -Value '{escDoh}' -PropertyType String -Force -ErrorAction Stop | Out-Null");
                }

                foreach (var ip in v6Ips)
                {
                    sb.AppendLine($"  $k = \"$dohBase\\Doh6\\{ip}\"; New-Item -Path $k -Force -ErrorAction Stop | Out-Null; New-ItemProperty -Path $k -Name 'DohFlags' -Value {dohFlags} -PropertyType QWord -Force -ErrorAction Stop | Out-Null; New-ItemProperty -Path $k -Name 'DohTemplate' -Value '{escDoh}' -PropertyType String -Force -ErrorAction Stop | Out-Null");
                }
            }

            AppendCheckedNetshCommand(sb, $"netsh interface ipv4 set dnsservers name=\"$adapter\" static {primaryV4} primary validate=no");

            if (!string.IsNullOrWhiteSpace(secondaryV4))
            {
                AppendCheckedNetshCommand(sb, $"netsh interface ipv4 add dnsservers name=\"$adapter\" {secondaryV4} index=2 validate=no");
            }

            if (!string.IsNullOrWhiteSpace(primaryV6))
            {
                AppendCheckedNetshCommand(sb, $"netsh interface ipv6 set dnsservers name=\"$adapter\" static {primaryV6} primary validate=no");
                if (!string.IsNullOrWhiteSpace(secondaryV6))
                {
                    AppendCheckedNetshCommand(sb, $"netsh interface ipv6 add dnsservers name=\"$adapter\" {secondaryV6} index=2 validate=no");
                }
            }
            else
            {
                sb.AppendLine("  netsh interface ipv6 set dnsservers name=\"$adapter\" dhcp 2>$null | Out-Null");
            }

            sb.AppendLine("  ipconfig /flushdns | Out-Null");
            sb.AppendLine("} catch {");
            sb.AppendLine("  Set-Content -LiteralPath $errFile -Value $_.Exception.Message -Encoding UTF8 -ErrorAction SilentlyContinue");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");

            return sb.ToString();
        }

        internal static string BuildResetDhcpScript(string adapterName, string guidBrace, bool isWindows11, string errFile)
        {
            string escAdapter = EscapePowerShellSingleQuote(adapterName);
            string escErrFile = EscapePowerShellSingleQuote(errFile);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine($"$adapter = '{escAdapter}'");
            sb.AppendLine($"$errFile = '{escErrFile}'");
            sb.AppendLine("try {");

            if (isWindows11)
            {
                sb.AppendLine($"  $dohBase = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Dnscache\\InterfaceSpecificParameters\\{guidBrace}\\DohInterfaceSettings'");
                sb.AppendLine("  Remove-Item \"$dohBase\\Doh\\*\" -Recurse -Force -ErrorAction SilentlyContinue");
                sb.AppendLine("  Remove-Item \"$dohBase\\Doh6\\*\" -Recurse -Force -ErrorAction SilentlyContinue");
            }

            AppendCheckedNetshCommand(sb, "netsh interface ipv4 set dnsservers name=\"$adapter\" dhcp");
            sb.AppendLine("  netsh interface ipv6 set dnsservers name=\"$adapter\" dhcp 2>$null | Out-Null");
            sb.AppendLine("  ipconfig /flushdns | Out-Null");
            sb.AppendLine("} catch {");
            sb.AppendLine("  Set-Content -LiteralPath $errFile -Value $_.Exception.Message -Encoding UTF8 -ErrorAction SilentlyContinue");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");

            return sb.ToString();
        }

        public static async Task<(bool Success, string Message)> FlushDnsCacheAsync()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ipconfig.exe",
                    Arguments = "/flushdns",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return (false, "Не удалось запустить ipconfig.");
                }

                await proc.WaitForExitAsync().ConfigureAwait(false);
                return proc.ExitCode == 0
                    ? (true, "Кэш DNS очищен")
                    : (false, $"ipconfig завершился с кодом {proc.ExitCode}.");
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка очистки кэша: {ex.Message}");
            }
        }

        private static void AppendCheckedNetshCommand(StringBuilder sb, string netshCmd)
        {
            sb.AppendLine($"  $out = (& {netshCmd} 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -ne 0) { throw \"netsh завершился с кодом ${LASTEXITCODE}: $($out.Trim())\" }");
        }

        internal static string CleanPowerShellError(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string text = raw.Trim();
            if (text.StartsWith("#< CLIXML", StringComparison.OrdinalIgnoreCase))
            {
                int firstTag = text.IndexOf('<', 9);
                if (firstTag >= 0)
                {
                    text = text.Substring(firstTag);
                }
                text = Regex.Replace(text, "<[^>]+>", " ");
                text = WebUtility.HtmlDecode(text);
                text = text.Replace("_x000D__x000A_", "\n")
                           .Replace("_x000A_", "\n")
                           .Replace("_x000D_", "");
                text = Regex.Replace(text, @"[ \t]{2,}", " ");
                text = Regex.Replace(text, @"\n{2,}", "\n");
            }

            return text.Trim();
        }

        internal static string CreateTempErrorFilePath()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDnsSwitcher");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"netsh_err_{Guid.NewGuid():N}.txt");
        }

        internal static string EscapePowerShellSingleQuote(string value)
        {
            return value.Replace("'", "''");
        }

        internal static string BuildEncodedLoaderCommand(string scriptFilePath)
        {
            string escPath = EscapePowerShellSingleQuote(scriptFilePath);
            string loader = $"& ([scriptblock]::Create((Get-Content -LiteralPath '{escPath}' -Raw -Encoding UTF8)))";
            return Convert.ToBase64String(Encoding.Unicode.GetBytes(loader));
        }

        internal static async Task<(bool Success, string Error)> RunElevatedPowerShellAsync(string script, string errFile)
        {
            string dir = Path.GetDirectoryName(errFile) ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDnsSwitcher");
            Directory.CreateDirectory(dir);
            string scriptFile = Path.Combine(dir, $"qds_ps_{Guid.NewGuid():N}.ps1");
            bool isAdmin = IsRunningAsAdministrator();

            try
            {
                await File.WriteAllTextAsync(scriptFile, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
                    .ConfigureAwait(false);
                string encoded = BuildEncodedLoaderCommand(scriptFile);

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -OutputFormat Text -WindowStyle Hidden -EncodedCommand {encoded}",
                    UseShellExecute = !isAdmin,
                    Verb = isAdmin ? string.Empty : "runas",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                if (isAdmin)
                {
                    psi.RedirectStandardError = true;
                    psi.RedirectStandardOutput = true;
                }

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return (false, "Не удалось запустить PowerShell.");
                }

                Task<string> stdoutTask = isAdmin
                    ? proc.StandardOutput.ReadToEndAsync()
                    : Task.FromResult(string.Empty);
                Task<string> stderrTask = isAdmin
                    ? proc.StandardError.ReadToEndAsync()
                    : Task.FromResult(string.Empty);

                await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync()).ConfigureAwait(false);
                string stderr = stderrTask.Result;

                if (proc.ExitCode == 0)
                {
                    return (true, string.Empty);
                }

                string? fileErr = null;
                if (File.Exists(errFile))
                {
                    fileErr = (await File.ReadAllTextAsync(errFile).ConfigureAwait(false)).Trim();
                }

                string details = !string.IsNullOrWhiteSpace(fileErr)
                    ? CleanPowerShellError(fileErr)
                    : (!string.IsNullOrWhiteSpace(stderr) ? CleanPowerShellError(stderr) : $"Команда завершилась с кодом {proc.ExitCode}.");

                return (false, details);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "Отменено пользователем (UAC)");
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (File.Exists(scriptFile))
                    {
                        File.Delete(scriptFile);
                    }
                }
                catch
                {
                    // Ignore temp script cleanup failure.
                }

                try
                {
                    if (File.Exists(errFile))
                    {
                        File.Delete(errFile);
                    }
                }
                catch
                {
                    // Ignore temp error file cleanup failure.
                }
            }
        }
    }
}
