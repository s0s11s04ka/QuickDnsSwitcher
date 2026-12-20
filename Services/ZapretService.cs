using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public sealed class ZapretService
    {
        private const string IpsetRemoteUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";
        private const string HostsRemoteUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/hosts";
        internal const string HostsBlockBegin = "# >>> QuickDnsSwitcher Zapret Hosts >>>";
        internal const string HostsBlockEnd = "# <<< QuickDnsSwitcher Zapret Hosts <<<";

        private static readonly HashSet<string> AllowedUserLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "list-general-user.txt",
            "list-exclude-user.txt",
            "ipset-exclude-user.txt"
        };

        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        static ZapretService()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd($"QuickDnsSwitcher/{UpdateService.GetCurrentVersionDisplay()}");
        }

        private Process? _managedProcess;

        public int? ManagedProcessId
        {
            get
            {
                try
                {
                    if (_managedProcess != null && !_managedProcess.HasExited)
                    {
                        return _managedProcess.Id;
                    }
                }
                catch
                {
                    // Process exited or invalid handle.
                }
                return null;
            }
        }

        // ==================== STRATEGIES & PARSER ====================

        public static List<ZapretStrategyInfo> GetStrategies(string? zapretDir)
        {
            var result = new List<ZapretStrategyInfo>();
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return result;
            }

            try
            {
                var files = Directory.EnumerateFiles(zapretDir, "*.bat", SearchOption.TopDirectoryOnly)
                    .Where(f => !Path.GetFileName(f).StartsWith("service", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => NaturalSortKey(Path.GetFileName(f)), StringComparer.OrdinalIgnoreCase);

                foreach (string file in files)
                {
                    string fileName = Path.GetFileName(file);
                    result.Add(new ZapretStrategyInfo
                    {
                        FileName = fileName,
                        DisplayName = Path.GetFileNameWithoutExtension(file),
                        FullPath = file
                    });
                }
            }
            catch
            {
                // Ignore directory scan failure.
            }

            return result;
        }

        internal static string NaturalSortKey(string name)
        {
            return Regex.Replace(name, @"\d+", m => m.Value.PadLeft(8, '0'));
        }

        internal static string ParseStrategyArguments(
            string batContent,
            ZapretGameFilterConfig gameFilter,
            ZapretYoutubeWsMode youtubeWsMode,
            bool forWindowsService,
            string? zapretDir = null)
        {
            if (string.IsNullOrWhiteSpace(batContent))
            {
                throw new InvalidOperationException("Файл стратегии пустой.");
            }

            string gfTcp = gameFilter.Mode is ZapretGameFilterMode.All or ZapretGameFilterMode.Tcp
                ? (ValidatePortRange(gameFilter.TcpRange) ?? "1024-65535")
                : "12";
            string gfUdp = gameFilter.Mode is ZapretGameFilterMode.All or ZapretGameFilterMode.Udp
                ? (ValidatePortRange(gameFilter.UdpRange) ?? "1024-65535")
                : "12";
            string gfLegacy = gameFilter.Mode switch
            {
                ZapretGameFilterMode.All or ZapretGameFilterMode.Tcp => gfTcp,
                ZapretGameFilterMode.Udp => gfUdp,
                _ => "12"
            };

            (string ytOptions, string ytProfile) = GetYoutubeWsExpansion(youtubeWsMode, zapretDir);

            var argsParts = new List<string>();
            bool isV2 = true;
            string binReplacement = @".\";
            string listsReplacement = @"..\lists\";
            string luaReplacement = @"..\lua\";

            int capture = 0;
            string[] lines = batContent.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            foreach (string raw in lines)
            {
                string line = raw.Trim();

                // Critical: Flowseal general*.bat puts empty lines immediately after '^' continuations.
                // Skip blank lines without stopping capture (matching cmd's `for /f`).
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (capture == 0)
                {
                    if (!line.StartsWith("start ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string? matchedToken = null;
                    foreach (string candidateToken in new[] { "winws2.exe\"", "winws2.exe", "winws.exe\"", "winws.exe" })
                    {
                        int idx = line.IndexOf(candidateToken, StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            matchedToken = candidateToken;
                            isV2 = candidateToken.StartsWith("winws2", StringComparison.OrdinalIgnoreCase);
                            line = line.Substring(idx + candidateToken.Length).Trim();
                            break;
                        }
                    }

                    if (matchedToken == null)
                    {
                        continue;
                    }

                    if (isV2 && forWindowsService)
                    {
                        argsParts.Add("--chdir");
                    }
                    else if (!isV2 && !string.IsNullOrWhiteSpace(zapretDir))
                    {
                        string fullRoot = Path.GetFullPath(zapretDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        binReplacement = Path.Combine(fullRoot, "bin") + Path.DirectorySeparatorChar;
                        listsReplacement = Path.Combine(fullRoot, "lists") + Path.DirectorySeparatorChar;
                        luaReplacement = Path.Combine(fullRoot, "lua") + Path.DirectorySeparatorChar;
                    }

                    capture = 1;
                }

                if (capture == 1)
                {
                    bool hasContinuation = line.EndsWith("^", StringComparison.Ordinal);
                    if (hasContinuation)
                    {
                        line = line.Substring(0, line.Length - 1).Trim();
                    }
                    else
                    {
                        capture = 2;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        if (capture == 2)
                        {
                            break;
                        }
                        continue;
                    }

                    string expanded = ReplaceTokenIgnoreCase(line, "%BIN%", binReplacement);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%LISTS%", listsReplacement);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%LUA%", luaReplacement);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%GameFilterTCP%", gfTcp);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%GameFilterUDP%", gfUdp);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%GameFilter%", gfLegacy);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%YoutubeWSOptions%", ytOptions);
                    expanded = ReplaceTokenIgnoreCase(expanded, "%YoutubeWSProfile%", ytProfile);
                    expanded = expanded.Trim();

                    if (!string.IsNullOrWhiteSpace(expanded))
                    {
                        argsParts.Add(expanded);
                    }

                    if (capture == 2)
                    {
                        break;
                    }
                }
            }

            if (capture != 2)
            {
                throw new InvalidOperationException("Не удалось разобрать команду winws2.exe / winws.exe из файла стратегии.");
            }

            return string.Join(" ", argsParts);
        }

        internal static (string Options, string Profile) GetYoutubeWsExpansion(ZapretYoutubeWsMode mode, string? zapretDir = null)
        {
            if (mode == ZapretYoutubeWsMode.Disabled)
            {
                return (string.Empty, string.Empty);
            }

            bool useWssizeFixer = false;
            if (!string.IsNullOrWhiteSpace(zapretDir))
            {
                string luaDir = Path.Combine(zapretDir, "lua");
                if (Directory.Exists(luaDir) && !File.Exists(Path.Combine(luaDir, "wssize-compensate.lua")))
                {
                    useWssizeFixer = true;
                }
            }

            string baseOptions = useWssizeFixer
                ? "--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"..\\lua\\wssize-retry.lua\""
                : "--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"..\\lua\\wssize-compensate.lua\" --lua-init=@\"..\\lua\\wssize-retry.lua\"";
            string actions = mode switch
            {
                ZapretYoutubeWsMode.WsFake => "--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero",
                ZapretYoutubeWsMode.WsDisorder => "--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero",
                ZapretYoutubeWsMode.WsDisorder2 => "--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero",
                _ => string.Empty
            };

            string options = mode == ZapretYoutubeWsMode.WsFake
                ? $"{baseOptions} --blob=gz:0x00000000"
                : baseOptions;

            string profile = useWssizeFixer
                ? $"--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --lua-desync=wssize_first_retry --lua-desync=wssize_fixer:wsize=1:scale=1 --payload=tls_client_hello {actions} --new"
                : $"--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello {actions} --new";

            return (options, profile);
        }

        private static string ReplaceTokenIgnoreCase(string input, string token, string replacement)
        {
            return Regex.Replace(
                input,
                Regex.Escape(token),
                _ => replacement,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // ==================== SETTINGS FILES (service.bat compatible) ====================

        public static void EnsureUserListsExist(string zapretDir)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return;
            }

            string listsDir = Path.Combine(zapretDir, "lists");
            Directory.CreateDirectory(listsDir);

            string ipsetExclude = Path.Combine(listsDir, "ipset-exclude-user.txt");
            if (!File.Exists(ipsetExclude))
            {
                File.WriteAllText(ipsetExclude, "203.0.113.113/32" + Environment.NewLine, new UTF8Encoding(false));
            }

            string genUser = Path.Combine(listsDir, "list-general-user.txt");
            if (!File.Exists(genUser))
            {
                File.WriteAllText(
                    genUser,
                    "# Never leave this file empty" + Environment.NewLine + "domain.example.abc" + Environment.NewLine,
                    new UTF8Encoding(false));
            }

            string exclUser = Path.Combine(listsDir, "list-exclude-user.txt");
            if (!File.Exists(exclUser))
            {
                File.WriteAllText(exclUser, "domain.example.abc" + Environment.NewLine, new UTF8Encoding(false));
            }
        }

        public static ZapretGameFilterConfig GetGameFilterConfig(string? zapretDir)
        {
            var cfg = new ZapretGameFilterConfig();
            if (string.IsNullOrWhiteSpace(zapretDir))
            {
                return cfg;
            }

            string flagFile = Path.Combine(zapretDir, "utils", "game_filter.enabled");
            if (!File.Exists(flagFile))
            {
                return cfg;
            }

            try
            {
                foreach (string raw in File.ReadAllLines(flagFile))
                {
                    string line = raw.Trim();
                    if (string.IsNullOrEmpty(line))
                    {
                        continue;
                    }

                    int eq = line.IndexOf('=');
                    string key = eq >= 0 ? line.Substring(0, eq).Trim().ToLowerInvariant() : line.ToLowerInvariant();
                    string val = eq >= 0 ? line.Substring(eq + 1).Trim() : string.Empty;

                    if (key == "mode")
                    {
                        cfg.Mode = val.ToLowerInvariant() switch
                        {
                            "all" => ZapretGameFilterMode.All,
                            "tcp" => ZapretGameFilterMode.Tcp,
                            "udp" => ZapretGameFilterMode.Udp,
                            _ => ZapretGameFilterMode.Disabled
                        };
                    }
                    else if (key == "all")
                    {
                        cfg.Mode = ZapretGameFilterMode.All;
                    }
                    else if (key == "tcp")
                    {
                        if (string.IsNullOrEmpty(val))
                        {
                            cfg.Mode = ZapretGameFilterMode.Tcp;
                        }
                        else if (ValidatePortRange(val) is string validTcp)
                        {
                            cfg.TcpRange = validTcp;
                        }
                    }
                    else if (key == "udp")
                    {
                        if (string.IsNullOrEmpty(val))
                        {
                            cfg.Mode = ZapretGameFilterMode.Udp;
                        }
                        else if (ValidatePortRange(val) is string validUdp)
                        {
                            cfg.UdpRange = validUdp;
                        }
                    }
                }
            }
            catch
            {
                // Return defaults if unreadable.
            }

            return cfg;
        }

        public static (bool Success, string Message) SaveGameFilterConfig(string zapretDir, ZapretGameFilterConfig config)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return (false, "Папка Zapret не найдена.");
            }

            string? validTcp = ValidatePortRange(config.TcpRange);
            string? validUdp = ValidatePortRange(config.UdpRange);
            if (validTcp == null || validUdp == null)
            {
                return (false, "Неверный формат диапазона портов (пример: 1024-65535 или 1024-1934,1936-65535).");
            }

            config.TcpRange = validTcp;
            config.UdpRange = validUdp;

            string utilsDir = Path.Combine(zapretDir, "utils");
            Directory.CreateDirectory(utilsDir);
            string flagFile = Path.Combine(utilsDir, "game_filter.enabled");

            string modeStr = config.Mode switch
            {
                ZapretGameFilterMode.All => "all",
                ZapretGameFilterMode.Tcp => "tcp",
                ZapretGameFilterMode.Udp => "udp",
                _ => "disabled"
            };

            string content =
                $"mode={modeStr}{Environment.NewLine}" +
                $"tcp={validTcp}{Environment.NewLine}" +
                $"udp={validUdp}{Environment.NewLine}";

            File.WriteAllText(flagFile, content, new UTF8Encoding(false));
            return (true, $"Game Filter сохранён ({config.ModeDisplay}). Перезапустите Zapret для применения.");
        }

        internal static string? ValidatePortRange(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return null;
            }

            string clean = Regex.Replace(input, @"\s+", string.Empty);
            if (string.IsNullOrEmpty(clean))
            {
                return null;
            }

            string[] items = clean.Split(',', StringSplitOptions.None);
            foreach (string item in items)
            {
                if (!Regex.IsMatch(item, @"^([1-9][0-9]*)(-[1-9][0-9]*)?$"))
                {
                    return null;
                }

                string[] bounds = item.Split('-');
                if (bounds[0].Length > 5 || !int.TryParse(bounds[0], out int start) || start < 1 || start > 65535)
                {
                    return null;
                }

                int end = start;
                if (bounds.Length == 2)
                {
                    if (bounds[1].Length > 5 || !int.TryParse(bounds[1], out end) || end < 1 || end > 65535)
                    {
                        return null;
                    }
                }

                if (start > end)
                {
                    return null;
                }
            }

            return clean;
        }

        public static ZapretIpsetMode GetIpsetMode(string? zapretDir)
        {
            if (string.IsNullOrWhiteSpace(zapretDir))
            {
                return ZapretIpsetMode.None;
            }

            string listFile = Path.Combine(zapretDir, "lists", "ipset-all.txt");
            if (!File.Exists(listFile))
            {
                return ZapretIpsetMode.Any;
            }

            try
            {
                string raw = File.ReadAllText(listFile);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return ZapretIpsetMode.Any;
                }

                if (raw.Contains("203.0.113.113/32", StringComparison.OrdinalIgnoreCase))
                {
                    return ZapretIpsetMode.None;
                }

                return ZapretIpsetMode.Loaded;
            }
            catch
            {
                return ZapretIpsetMode.None;
            }
        }

        public static (bool Success, string Message) SetIpsetMode(string zapretDir, ZapretIpsetMode targetMode)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return (false, "Папка Zapret не найдена.");
            }

            string listsDir = Path.Combine(zapretDir, "lists");
            Directory.CreateDirectory(listsDir);
            string listFile = Path.Combine(listsDir, "ipset-all.txt");
            string backupFile = Path.Combine(listsDir, "ipset-all.txt.backup");
            ZapretIpsetMode current = GetIpsetMode(zapretDir);

            if (current == targetMode)
            {
                return (true, $"Режим IPSet уже установлен: {targetMode}.");
            }

            // Preserve loaded IPSet into .backup when switching away from Loaded.
            if (current == ZapretIpsetMode.Loaded && File.Exists(listFile))
            {
                File.Copy(listFile, backupFile, overwrite: true);
            }

            switch (targetMode)
            {
                case ZapretIpsetMode.None:
                    File.WriteAllText(listFile, "203.0.113.113/32" + Environment.NewLine, new UTF8Encoding(false));
                    return (true, "IPSet фильтр переведён в режим 'none' (203.0.113.113/32).");

                case ZapretIpsetMode.Any:
                    File.WriteAllText(listFile, string.Empty, new UTF8Encoding(false));
                    return (true, "IPSet фильтр переведён в режим 'any' (все IP).");

                case ZapretIpsetMode.Loaded:
                    if (!File.Exists(backupFile))
                    {
                        return (false, "Нет резервной копии ipset-all.txt.backup — нажмите «Обновить IPSet».");
                    }
                    File.Copy(backupFile, listFile, overwrite: true);
                    File.Delete(backupFile);
                    return (true, "IPSet фильтр переведён в режим 'loaded' (восстановлен из резервной копии).");

                default:
                    return (false, "Неизвестный режим IPSet.");
            }
        }

        public static ZapretYoutubeWsMode GetYoutubeWsMode(string? zapretDir)
        {
            if (string.IsNullOrWhiteSpace(zapretDir))
            {
                return ZapretYoutubeWsMode.WsDisorder;
            }

            string file = Path.Combine(zapretDir, "utils", "youtube_ws.enabled");
            if (!File.Exists(file))
            {
                // service.bat defaults to ws-disorder if file does not exist.
                return ZapretYoutubeWsMode.WsDisorder;
            }

            try
            {
                foreach (string raw in File.ReadAllLines(file))
                {
                    var match = Regex.Match(raw.Trim(), @"^mode=([a-z0-9-]+)$", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        return match.Groups[1].Value.ToLowerInvariant() switch
                        {
                            "disabled" => ZapretYoutubeWsMode.Disabled,
                            "ws-fake" => ZapretYoutubeWsMode.WsFake,
                            "ws-disorder" => ZapretYoutubeWsMode.WsDisorder,
                            "ws-disorder2" => ZapretYoutubeWsMode.WsDisorder2,
                            _ => ZapretYoutubeWsMode.WsDisorder
                        };
                    }
                }
            }
            catch
            {
                // Default fallback
            }

            return ZapretYoutubeWsMode.WsDisorder;
        }

        public static (bool Success, string Message) SaveYoutubeWsMode(string zapretDir, ZapretYoutubeWsMode mode)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return (false, "Папка Zapret не найдена.");
            }

            string utilsDir = Path.Combine(zapretDir, "utils");
            Directory.CreateDirectory(utilsDir);
            string file = Path.Combine(utilsDir, "youtube_ws.enabled");

            string modeStr = mode switch
            {
                ZapretYoutubeWsMode.Disabled => "disabled",
                ZapretYoutubeWsMode.WsFake => "ws-fake",
                ZapretYoutubeWsMode.WsDisorder => "ws-disorder",
                ZapretYoutubeWsMode.WsDisorder2 => "ws-disorder2",
                _ => "ws-disorder"
            };

            File.WriteAllText(file, $"mode={modeStr}{Environment.NewLine}", new UTF8Encoding(false));
            return (true, $"YouTube WS режим сохранён: {modeStr}. Перезапустите Zapret для применения.");
        }

        public static bool GetCheckUpdatesFlag(string? zapretDir)
        {
            if (string.IsNullOrWhiteSpace(zapretDir))
            {
                return false;
            }

            return File.Exists(Path.Combine(zapretDir, "utils", "check_updates.enabled"));
        }

        public static void SetCheckUpdatesFlag(string zapretDir, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return;
            }

            string utilsDir = Path.Combine(zapretDir, "utils");
            Directory.CreateDirectory(utilsDir);
            string flag = Path.Combine(utilsDir, "check_updates.enabled");

            if (enabled)
            {
                File.WriteAllText(flag, "ENABLED" + Environment.NewLine, new UTF8Encoding(false));
            }
            else if (File.Exists(flag))
            {
                File.Delete(flag);
            }
        }

        public static ZapretActiveFakesInfo GetActiveFakesInfo(string? zapretDir)
        {
            var info = new ZapretActiveFakesInfo();
            if (string.IsNullOrWhiteSpace(zapretDir))
            {
                return info;
            }

            string binDir = Path.Combine(zapretDir, "bin");
            if (!Directory.Exists(binDir))
            {
                return info;
            }

            try
            {
                string discordFile = Path.Combine(binDir, "ACTIVE_DISCORD_UDP.bin");
                string gameFile = Path.Combine(binDir, "ACTIVE_GAME_UDP.bin");
                string? discordHash = File.Exists(discordFile) ? ComputeSha256(discordFile) : null;
                string? gameHash = File.Exists(gameFile) ? ComputeSha256(gameFile) : null;

                foreach (string file in Directory.EnumerateFiles(binDir, "*.bin", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
                {
                    string baseName = Path.GetFileNameWithoutExtension(file);
                    if (baseName.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    info.AvailableFakes.Add(baseName);
                    string hash = ComputeSha256(file);
                    if (discordHash != null && string.Equals(hash, discordHash, StringComparison.OrdinalIgnoreCase))
                    {
                        info.CurrentDiscordFake = baseName;
                    }
                    if (gameHash != null && string.Equals(hash, gameHash, StringComparison.OrdinalIgnoreCase))
                    {
                        info.CurrentGameFake = baseName;
                    }
                }
            }
            catch
            {
                // Ignore read error.
            }

            return info;
        }

        public static (bool Success, string Message) ReplaceActiveFake(
            string zapretDir,
            bool isDiscordFake,
            string sourceBaseName)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) ||
                string.IsNullOrWhiteSpace(sourceBaseName) ||
                sourceBaseName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                sourceBaseName.Contains('\\') ||
                sourceBaseName.Contains('/'))
            {
                return (false, "Некорректное имя fake-файла.");
            }

            string binDir = Path.Combine(zapretDir, "bin");
            string src = Path.Combine(binDir, sourceBaseName + ".bin");
            if (!File.Exists(src))
            {
                return (false, $"Файл {sourceBaseName}.bin не найден в папке bin.");
            }

            string destName = isDiscordFake ? "ACTIVE_DISCORD_UDP.bin" : "ACTIVE_GAME_UDP.bin";
            string dest = Path.Combine(binDir, destName);
            File.Copy(src, dest, overwrite: true);
            return (true, $"{destName} заменён на {sourceBaseName}. Перезапустите Zapret для применения.");
        }

        public static string ReadUserList(string zapretDir, string fileName)
        {
            if (!AllowedUserLists.Contains(fileName))
            {
                return string.Empty;
            }

            EnsureUserListsExist(zapretDir);
            string path = Path.Combine(zapretDir, "lists", fileName);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;
        }

        public static (bool Success, string Message) SaveUserList(string zapretDir, string fileName, string content)
        {
            if (!AllowedUserLists.Contains(fileName))
            {
                return (false, "Недопустимое имя пользовательского списка.");
            }

            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return (false, "Папка Zapret не найдена.");
            }

            string listsDir = Path.Combine(zapretDir, "lists");
            Directory.CreateDirectory(listsDir);
            string path = Path.Combine(listsDir, fileName);
            string normalized = (content ?? string.Empty).Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            File.WriteAllText(path, normalized, new UTF8Encoding(false));
            return (true, $"Список {fileName} сохранён ({normalized.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length} строк).");
        }

        private static string ComputeSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            return Convert.ToHexString(sha.ComputeHash(fs));
        }

        // ==================== STATUS & PROCESS/SERVICE CONTROL ====================

        public ZapretRuntimeStatus GetRuntimeStatus(ZapretSettings settings)
        {
            string activeDir = ZapretBundleService.ResolveActiveDirectory(settings);
            bool isInstalled = ZapretBundleService.IsValidZapretDirectory(activeDir);
            string? externalDir = ZapretBundleService.DetectExternalZapretDirectory(isInstalled ? activeDir : null);

            var status = new ZapretRuntimeStatus
            {
                IsInstalled = isInstalled,
                ZapretMajorVersion = isInstalled ? ZapretBundleService.GetZapretMajorVersion(activeDir) : 0,
                ActiveDirectory = activeDir,
                DetectedExternalDirectory = externalDir,
                LocalVersion = isInstalled ? ZapretBundleService.GetLocalVersion(activeDir) : string.Empty,
                ZapretServiceState = QueryServiceState("zapret"),
                WinDivertState = QueryServiceState("WinDivert"),
                HasWinDivertSys = isInstalled && Directory.EnumerateFiles(Path.Combine(activeDir, "bin"), "*.sys").Any()
            };

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\zapret");
                status.InstalledServiceStrategy = key?.GetValue("zapret-discord-youtube")?.ToString() ?? string.Empty;
            }
            catch
            {
                // Ignore registry error.
            }

            var allWinws = new List<Process>();
            allWinws.AddRange(Process.GetProcessesByName("winws2"));
            allWinws.AddRange(Process.GetProcessesByName("winws"));
            try
            {
                if (allWinws.Count > 0)
                {
                    var activeProc = allWinws[0];
                    status.IsWinwsRunning = true;
                    status.RunningWinwsPid = activeProc.Id;
                    status.RunningWinwsName = activeProc.ProcessName + ".exe";
                    try
                    {
                        status.RunningWinwsPath = activeProc.MainModule?.FileName;
                    }
                    catch
                    {
                        // Ignore elevation mismatch on MainModule.
                    }

                    int? managed = ManagedProcessId;
                    status.IsManagedProcessRunning = managed.HasValue && allWinws.Any(p => p.Id == managed.Value);
                }
            }
            finally
            {
                foreach (var p in allWinws)
                {
                    p.Dispose();
                }
            }

            return status;
        }

        internal static ZapretServiceState QueryServiceState(string serviceName)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = $"query \"{serviceName}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return ZapretServiceState.Other;
                }

                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(3000);

                return ParseScQueryOutput(output, proc.ExitCode);
            }
            catch
            {
                return ZapretServiceState.NotInstalled;
            }
        }

        internal static ZapretServiceState ParseScQueryOutput(string output, int exitCode)
        {
            if (exitCode == 1060 || output.Contains("1060", StringComparison.Ordinal))
            {
                return ZapretServiceState.NotInstalled;
            }

            var match = Regex.Match(output, @":\s*([1-7])\s+([A-Z_]+)", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return exitCode == 0 ? ZapretServiceState.Other : ZapretServiceState.NotInstalled;
            }

            string code = match.Groups[1].Value;
            string token = match.Groups[2].Value.ToUpperInvariant();
            return token switch
            {
                "RUNNING" => ZapretServiceState.Running,
                "STOPPED" => ZapretServiceState.Stopped,
                "STOP_PENDING" => ZapretServiceState.StopPending,
                "START_PENDING" => ZapretServiceState.StartPending,
                _ => code switch
                {
                    "4" => ZapretServiceState.Running,
                    "1" => ZapretServiceState.Stopped,
                    "3" => ZapretServiceState.StopPending,
                    "2" => ZapretServiceState.StartPending,
                    _ => ZapretServiceState.Other
                }
            };
        }

        private static bool IsAnyWinwsProcessRunning()
        {
            foreach (string name in new[] { "winws2", "winws" })
            {
                var procs = Process.GetProcessesByName(name);
                bool any = procs.Length > 0;
                foreach (var p in procs)
                {
                    p.Dispose();
                }
                if (any)
                {
                    return true;
                }
            }
            return false;
        }

        public async Task<(bool Success, string Message)> StartStandaloneAsync(string zapretDir, string strategyFileName)
        {
            if (!ZapretBundleService.IsValidZapretDirectory(zapretDir))
            {
                return (false, "Папка Zapret не настроена.");
            }

            ZapretServiceState svcState = QueryServiceState("zapret");
            if (svcState is ZapretServiceState.Running or ZapretServiceState.StartPending)
            {
                return (false, "Служба Windows «zapret» уже запущена. Удалите/остановите службу или нажмите «Переустановить службу» с выбранной стратегией.");
            }

            if (IsAnyWinwsProcessRunning())
            {
                return (false, "Процесс winws2.exe / winws.exe уже запущен. Сначала остановите его.");
            }

            string strategyPath = Path.Combine(zapretDir, strategyFileName);
            if (!File.Exists(strategyPath))
            {
                return (false, $"Файл стратегии не найден: {strategyFileName}");
            }

            EnsureUserListsExist(zapretDir);
            var gf = GetGameFilterConfig(zapretDir);
            var yt = GetYoutubeWsMode(zapretDir);
            string batText = await File.ReadAllTextAsync(strategyPath, Encoding.UTF8).ConfigureAwait(false);
            string args = ParseStrategyArguments(batText, gf, yt, forWindowsService: false, zapretDir: zapretDir);

            string binDir = Path.Combine(zapretDir, "bin");
            string? winwsExe = ZapretBundleService.GetWinwsExecutablePath(zapretDir);
            if (string.IsNullOrWhiteSpace(winwsExe))
            {
                return (false, "Не найден исполняемый файл winws2.exe или winws.exe в папке bin.");
            }
            string winwsExeName = Path.GetFileName(winwsExe);

            try
            {
                // Ensure TCP timestamps are enabled when already admin.
                if (NetworkDnsService.IsRunningAsAdministrator())
                {
                    try
                    {
                        using var tsProc = Process.Start(new ProcessStartInfo
                        {
                            FileName = "netsh",
                            Arguments = "interface tcp set global timestamps=enabled",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (tsProc != null)
                        {
                            await tsProc.WaitForExitAsync().ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // Non-fatal
                    }
                }

                bool isAdmin = NetworkDnsService.IsRunningAsAdministrator();
                var psi = new ProcessStartInfo
                {
                    FileName = winwsExe,
                    Arguments = args,
                    WorkingDirectory = binDir,
                    UseShellExecute = !isAdmin,
                    Verb = isAdmin ? string.Empty : "runas",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                var proc = Process.Start(psi);
                if (proc == null)
                {
                    return (false, $"Не удалось запустить {winwsExeName}.");
                }

                await Task.Delay(500).ConfigureAwait(false);
                if (proc.HasExited)
                {
                    int code = proc.ExitCode;
                    proc.Dispose();
                    return (false, $"{winwsExeName} завершился сразу после запуска (код {code}). Проверьте диагностику.");
                }

                _managedProcess?.Dispose();
                _managedProcess = proc;
                string dispName = Path.GetFileNameWithoutExtension(strategyFileName);
                return (true, $"Zapret запущен в фоне ({dispName}, PID {proc.Id})");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "Запуск Zapret отменён (UAC).");
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка запуска Zapret: {ex.Message}");
            }
        }

        public async Task<(bool Success, string Message)> StopStandaloneAsync()
        {
            if (_managedProcess != null)
            {
                try
                {
                    if (!_managedProcess.HasExited)
                    {
                        _managedProcess.Kill(entireProcessTree: true);
                        await _managedProcess.WaitForExitAsync().ConfigureAwait(false);
                    }
                    _managedProcess.Dispose();
                    _managedProcess = null;
                    return (true, "Фоновый процесс Zapret остановлен.");
                }
                catch
                {
                    // Fall through to elevated stop if needed.
                }
            }

            if (!IsAnyWinwsProcessRunning())
            {
                return (true, "Процесс winws2.exe / winws.exe не запущен.");
            }

            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildStopStandaloneProcessScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, "Процесс Zapret остановлен.")
                : (false, err);
        }

        public async Task<(bool Success, string Message)> InstallOrReinstallServiceAsync(string zapretDir, string strategyFileName)
        {
            if (!ZapretBundleService.IsValidZapretDirectory(zapretDir))
            {
                return (false, "Папка Zapret не настроена.");
            }

            string strategyPath = Path.Combine(zapretDir, strategyFileName);
            if (!File.Exists(strategyPath))
            {
                return (false, $"Файл стратегии не найден: {strategyFileName}");
            }

            EnsureUserListsExist(zapretDir);
            var gf = GetGameFilterConfig(zapretDir);
            var yt = GetYoutubeWsMode(zapretDir);
            string batText = await File.ReadAllTextAsync(strategyPath, Encoding.UTF8).ConfigureAwait(false);
            string args = ParseStrategyArguments(batText, gf, yt, forWindowsService: true, zapretDir: zapretDir);

            string? winwsExe = ZapretBundleService.GetWinwsExecutablePath(zapretDir);
            if (string.IsNullOrWhiteSpace(winwsExe))
            {
                return (false, "Не найден исполняемый файл winws2.exe или winws.exe в папке bin.");
            }
            string strategyDisplay = Path.GetFileNameWithoutExtension(strategyFileName);
            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildInstallServiceScript(winwsExe, args, strategyDisplay, errFile);

            _managedProcess?.Dispose();
            _managedProcess = null;
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, $"Служба «zapret» установлена и запущена ({strategyDisplay}).")
                : (false, err);
        }

        public async Task<(bool Success, string Message)> StartServiceAsync()
        {
            if (QueryServiceState("zapret") == ZapretServiceState.NotInstalled)
            {
                return (false, "Служба «zapret» ещё не установлена.");
            }

            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildStartExistingServiceScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, "Служба «zapret» запущена.")
                : (false, err);
        }

        public async Task<(bool Success, string Message)> StopServiceOnlyAsync()
        {
            if (QueryServiceState("zapret") == ZapretServiceState.NotInstalled)
            {
                return (true, "Служба «zapret» не установлена.");
            }

            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildStopExistingServiceScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, "Служба «zapret» остановлена.")
                : (false, err);
        }

        public async Task<(bool Success, string Message)> RemoveServicesAsync()
        {
            _managedProcess?.Dispose();
            _managedProcess = null;
            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildRemoveServicesScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, "Службы zapret и WinDivert остановлены и удалены.")
                : (false, err);
        }

        // ==================== ELEVATED POWERSHELL SCRIPTS ====================

        internal static string BuildStopStandaloneProcessScript(string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine("try {");
            sb.AppendLine("  Get-Process -Name 'winws2','winws' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string BuildInstallServiceScript(
            string winwsExePath,
            string winwsArgs,
            string strategyDisplayName,
            string errFile)
        {
            string escExe = NetworkDnsService.EscapePowerShellSingleQuote(winwsExePath);
            string escArgs = NetworkDnsService.EscapePowerShellSingleQuote(winwsArgs);
            string escStrat = NetworkDnsService.EscapePowerShellSingleQuote(strategyDisplayName);
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine($"$exePath = '{escExe}'");
            sb.AppendLine($"$argsRaw = '{escArgs}'");
            sb.AppendLine($"$strategyName = '{escStrat}'");
            sb.AppendLine("try {");
            sb.AppendLine("  & netsh interface tcp set global timestamps=enabled *> $null");
            sb.AppendLine("  $q = (& sc.exe query 'zapret' 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -eq 0) {");
            sb.AppendLine("    & sc.exe stop 'zapret' *> $null");
            sb.AppendLine("    Start-Sleep -Milliseconds 700");
            sb.AppendLine("    & sc.exe delete 'zapret' *> $null");
            sb.AppendLine("    Start-Sleep -Milliseconds 400");
            sb.AppendLine("  }");
            sb.AppendLine("  Get-Process -Name 'winws2','winws' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  Start-Sleep -Milliseconds 250");
            sb.AppendLine("  $createOut = (& sc.exe create 'zapret' 'binPath= placeholder.exe' 'DisplayName= zapret' 'start= auto' 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -ne 0) { throw \"sc create завершился с кодом ${LASTEXITCODE}: $($createOut.Trim())\" }");
            sb.AppendLine("  & sc.exe description 'zapret' 'Zapret DPI bypass software' *> $null");
            sb.AppendLine("  $regPath = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\zapret'");
            sb.AppendLine("  $fullImagePath = '\"' + $exePath + '\" ' + $argsRaw");
            sb.AppendLine("  Set-ItemProperty -LiteralPath $regPath -Name 'ImagePath' -Value $fullImagePath -Type ExpandString");
            sb.AppendLine("  Set-ItemProperty -LiteralPath $regPath -Name 'zapret-discord-youtube' -Value $strategyName -Type String");
            sb.AppendLine("  $startOut = (& sc.exe start 'zapret' 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -ne 0) { throw \"sc start завершился с кодом ${LASTEXITCODE}: $($startOut.Trim())\" }");
            sb.AppendLine("  $ready = $false");
            sb.AppendLine("  for ($i = 0; $i -lt 15; $i++) {");
            sb.AppendLine("    $st = (& sc.exe query 'zapret' 2>&1 | Out-String)");
            sb.AppendLine("    if ($st -match 'RUNNING') { $ready = $true; break }");
            sb.AppendLine("    Start-Sleep -Milliseconds 300");
            sb.AppendLine("  }");
            sb.AppendLine("  if (-not $ready) { throw 'Служба zapret создана, но не перешла в состояние RUNNING.' }");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string BuildStartExistingServiceScript(string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine("try {");
            sb.AppendLine("  & netsh interface tcp set global timestamps=enabled *> $null");
            sb.AppendLine("  Get-Process -Name 'winws2','winws' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  $out = (& sc.exe start 'zapret' 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -ne 0 -and $out -notmatch '1056') { throw \"sc start завершился с кодом ${LASTEXITCODE}: $($out.Trim())\" }");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string BuildStopExistingServiceScript(string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine("try {");
            sb.AppendLine("  $q = (& sc.exe query 'zapret' 2>&1 | Out-String)");
            sb.AppendLine("  if ($LASTEXITCODE -eq 0) {");
            sb.AppendLine("    & sc.exe stop 'zapret' *> $null");
            sb.AppendLine("    Start-Sleep -Milliseconds 600");
            sb.AppendLine("  }");
            sb.AppendLine("  Get-Process -Name 'winws2','winws' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  & sc.exe stop 'WinDivert' *> $null");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static string BuildRemoveServicesScript(string errFile)
        {
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine("try {");
            sb.AppendLine("  foreach ($svc in @('zapret', 'WinDivert', 'WinDivert14')) {");
            sb.AppendLine("    $q = (& sc.exe query $svc 2>&1 | Out-String)");
            sb.AppendLine("    if ($LASTEXITCODE -eq 0) {");
            sb.AppendLine("      & sc.exe stop $svc *> $null");
            sb.AppendLine("      Start-Sleep -Milliseconds 400");
            sb.AppendLine("      & sc.exe delete $svc *> $null");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  Get-Process -Name 'winws2','winws' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  $msg = $_.Exception.Message");
            sb.AppendLine("  try { Set-Content -LiteralPath $errFile -Value $msg -Encoding UTF8 } catch {}");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        // ==================== ONLINE UPDATES: IPSET & HOSTS ====================

        public static async Task<(bool Success, string Message)> UpdateIpsetListAsync(
            string zapretDir,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(zapretDir) || !Directory.Exists(zapretDir))
            {
                return (false, "Папка Zapret не найдена.");
            }

            try
            {
                string content = await Http.GetStringAsync(IpsetRemoteUrl, ct).ConfigureAwait(false);
                var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 10)
                {
                    return (false, "Загруженный ipset-список слишком мал или повреждён.");
                }

                string listsDir = Path.Combine(zapretDir, "lists");
                Directory.CreateDirectory(listsDir);
                string listFile = Path.Combine(listsDir, "ipset-all.txt");
                string backupFile = Path.Combine(listsDir, "ipset-all.txt.backup");

                await File.WriteAllTextAsync(listFile, content.TrimEnd() + Environment.NewLine, new UTF8Encoding(false), ct)
                    .ConfigureAwait(false);
                if (File.Exists(backupFile))
                {
                    File.Delete(backupFile);
                }

                return (true, $"Список ipset-all.txt обновлён ({lines.Length} записей, режим: loaded).");
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка обновления IPSet: {ex.Message}");
            }
        }

        public static async Task<(bool Success, bool HasChanges, int AddedCount, string MergedContent, string Message)> CheckAndPrepareHostsUpdateAsync(
            CancellationToken ct = default)
        {
            try
            {
                string url = $"{HostsRemoteUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
                string remote = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(remote))
                {
                    return (false, false, 0, string.Empty, "Удалённый файл hosts пустой.");
                }

                string hostsPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "drivers", "etc", "hosts");
                string existing = File.Exists(hostsPath)
                    ? await File.ReadAllTextAsync(hostsPath, Encoding.UTF8, ct).ConfigureAwait(false)
                    : string.Empty;

                var (merged, added, hasChanges) = MergeHostsContent(existing, remote);
                string msg = hasChanges
                    ? $"Доступно обновление hosts (записей для добавления/обновления: {added})."
                    : "Файл hosts уже содержит все актуальные записи Zapret.";
                return (true, hasChanges, added, merged, msg);
            }
            catch (Exception ex)
            {
                return (false, false, 0, string.Empty, $"Ошибка проверки hosts: {ex.Message}");
            }
        }

        internal static (string MergedContent, int AddedCount, bool HasChanges) MergeHostsContent(
            string existingHosts,
            string remoteHostsBlock)
        {
            string withoutBlock = RemoveZapretHostsBlock(existingHosts);
            var existingNonBlockEntries = new HashSet<string>(
                withoutBlock
                    .Replace("\r\n", "\n")
                    .Split('\n')
                    .Select(NormalizeHostsEntryLine)
                    .Where(l => !string.IsNullOrEmpty(l)),
                StringComparer.OrdinalIgnoreCase);

            var remoteLines = remoteHostsBlock
                .Replace("\r\n", "\n")
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
                .ToList();

            var toInclude = new List<string>();
            foreach (string line in remoteLines)
            {
                string norm = NormalizeHostsEntryLine(line);
                if (!string.IsNullOrEmpty(norm) && !existingNonBlockEntries.Contains(norm))
                {
                    toInclude.Add(line);
                }
            }

            if (toInclude.Count == 0)
            {
                string cleaned = withoutBlock.TrimEnd() + Environment.NewLine;
                bool hadOldBlock = !string.Equals(
                    existingHosts.Replace("\r\n", "\n").TrimEnd(),
                    withoutBlock.Replace("\r\n", "\n").TrimEnd(),
                    StringComparison.Ordinal);
                return (cleaned, 0, hadOldBlock);
            }

            var sb = new StringBuilder();
            string trimmedBase = withoutBlock.TrimEnd();
            if (!string.IsNullOrEmpty(trimmedBase))
            {
                sb.AppendLine(trimmedBase);
                sb.AppendLine();
            }

            sb.AppendLine(HostsBlockBegin);
            foreach (string line in toInclude)
            {
                sb.AppendLine(line);
            }
            sb.AppendLine(HostsBlockEnd);

            string result = sb.ToString();
            bool changed = !string.Equals(
                existingHosts.Replace("\r\n", "\n").TrimEnd(),
                result.Replace("\r\n", "\n").TrimEnd(),
                StringComparison.Ordinal);

            return (result, toInclude.Count, changed);
        }

        internal static string RemoveZapretHostsBlock(string existingHosts)
        {
            if (string.IsNullOrEmpty(existingHosts))
            {
                return string.Empty;
            }

            var lines = existingHosts.Replace("\r\n", "\n").Split('\n');
            var kept = new List<string>(lines.Length);
            bool inside = false;
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed == HostsBlockBegin)
                {
                    inside = true;
                    continue;
                }
                if (trimmed == HostsBlockEnd)
                {
                    inside = false;
                    continue;
                }
                if (!inside)
                {
                    kept.Add(line);
                }
            }

            return string.Join(Environment.NewLine, kept).TrimEnd();
        }

        private static string NormalizeHostsEntryLine(string line)
        {
            string noComment = line;
            int hashIdx = noComment.IndexOf('#');
            if (hashIdx >= 0)
            {
                noComment = noComment.Substring(0, hashIdx);
            }
            noComment = Regex.Replace(noComment.Trim(), @"\s+", " ");
            return noComment;
        }

        public static async Task<(bool Success, string Message)> ApplyHostsContentAsync(string newContent)
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDnsSwitcher");
            Directory.CreateDirectory(appData);
            string tempHosts = Path.Combine(appData, $"hosts_staged_{Guid.NewGuid():N}.txt");
            string errFile = NetworkDnsService.CreateTempErrorFilePath();

            try
            {
                await File.WriteAllTextAsync(tempHosts, newContent, new UTF8Encoding(false)).ConfigureAwait(false);
                string hostsPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "drivers", "etc", "hosts");
                string script = BuildWriteHostsScript(tempHosts, hostsPath, errFile);
                var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
                return ok
                    ? (true, "Системный файл hosts обновлён (резервная копия: hosts.qds.bak).")
                    : (false, err);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempHosts))
                    {
                        File.Delete(tempHosts);
                    }
                }
                catch
                {
                    // Ignore cleanup error.
                }
            }
        }

        public static async Task<(bool Success, string Message)> RemoveHostsBlockAsync()
        {
            string hostsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "drivers", "etc", "hosts");
            if (!File.Exists(hostsPath))
            {
                return (true, "Файл hosts не найден.");
            }

            string existing = await File.ReadAllTextAsync(hostsPath, Encoding.UTF8).ConfigureAwait(false);
            string stripped = RemoveZapretHostsBlock(existing);
            if (string.Equals(
                existing.Replace("\r\n", "\n").TrimEnd(),
                stripped.Replace("\r\n", "\n").TrimEnd(),
                StringComparison.Ordinal))
            {
                return (true, "В hosts нет блока QuickDnsSwitcher Zapret.");
            }

            string finalContent = string.IsNullOrWhiteSpace(stripped) ? string.Empty : stripped + Environment.NewLine;
            var (ok, msg) = await ApplyHostsContentAsync(finalContent).ConfigureAwait(false);
            return ok ? (true, "Блок Zapret удалён из hosts.") : (false, msg);
        }

        internal static string BuildWriteHostsScript(string stagedFile, string hostsPath, string errFile)
        {
            string escStaged = NetworkDnsService.EscapePowerShellSingleQuote(stagedFile);
            string escHosts = NetworkDnsService.EscapePowerShellSingleQuote(hostsPath);
            string escErr = NetworkDnsService.EscapePowerShellSingleQuote(errFile);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$errFile = '{escErr}'");
            sb.AppendLine($"$staged = '{escStaged}'");
            sb.AppendLine($"$hosts = '{escHosts}'");
            sb.AppendLine("try {");
            sb.AppendLine("  $bak = $hosts + '.qds.bak'");
            sb.AppendLine("  if ((Test-Path -LiteralPath $hosts) -and -not (Test-Path -LiteralPath $bak)) {");
            sb.AppendLine("    Copy-Item -LiteralPath $hosts -Destination $bak -Force");
            sb.AppendLine("  }");
            sb.AppendLine("  $content = Get-Content -LiteralPath $staged -Raw -Encoding UTF8");
            sb.AppendLine("  [System.IO.File]::WriteAllText($hosts, $content, (New-Object System.Text.UTF8Encoding($false)))");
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
