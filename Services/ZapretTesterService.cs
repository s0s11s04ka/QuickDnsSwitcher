using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class ZapretTesterService
    {
        private const string DefaultTargetsFallback = @"
DiscordMain           = ""https://discord.com""
DiscordGateway        = ""https://gateway.discord.gg""
DiscordCDN            = ""https://cdn.discordapp.com""
DiscordUpdates        = ""https://updates.discord.com""
DiscordMedia          = ""https://media.discordapp.net""
TelegramWeb           = ""https://telegram.org""
TelegramWebApp        = ""https://web.telegram.org""
YouTubeWeb            = ""https://www.youtube.com""
YouTubeShort          = ""https://youtu.be""
YouTubeImage          = ""https://i.ytimg.com""
YouTubeVideoRedirect  = ""https://redirector.googlevideo.com""
GoogleMain            = ""https://www.google.com""
GoogleGstatic         = ""https://www.gstatic.com""
CloudflareWeb         = ""https://www.cloudflare.com""
CloudflareDNS1111     = ""PING:1.1.1.1""
GoogleDNS8888         = ""PING:8.8.8.8""
";

        private static HttpClient CreateProbeHttpClient(out SocketsHttpHandler handler)
        {
            handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseProxy = true,
                PooledConnectionLifetime = TimeSpan.Zero,
                ConnectTimeout = TimeSpan.FromSeconds(3)
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(4)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"QuickDnsSwitcher/{UpdateService.GetCurrentVersionDisplay()}");
            return client;
        }

        public static List<ZapretTestTarget> LoadTargets(string? zapretDir)
        {
            if (!string.IsNullOrWhiteSpace(zapretDir))
            {
                string targetsPath = Path.Combine(zapretDir, "utils", "targets.txt");
                if (File.Exists(targetsPath))
                {
                    try
                    {
                        var parsed = ParseTargetsFile(File.ReadAllText(targetsPath, Encoding.UTF8));
                        if (parsed.Count > 0)
                        {
                            return parsed;
                        }
                    }
                    catch
                    {
                        // Fallback below.
                    }
                }
            }

            return ParseTargetsFile(DefaultTargetsFallback);
        }

        internal static List<ZapretTestTarget> ParseTargetsFile(string content)
        {
            var list = new List<ZapretTestTarget>();
            if (string.IsNullOrWhiteSpace(content))
            {
                return list;
            }

            foreach (string raw in content.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                {
                    continue;
                }

                var match = Regex.Match(line, @"^([A-Za-z0-9_]+)\s*=\s*""([^""]+)""\s*$");
                if (!match.Success)
                {
                    continue;
                }

                string name = match.Groups[1].Value;
                string value = match.Groups[2].Value.Trim();
                if (value.StartsWith("PING:", StringComparison.OrdinalIgnoreCase))
                {
                    string pingHost = value.Substring("PING:".Length).Trim();
                    if (!string.IsNullOrEmpty(pingHost))
                    {
                        list.Add(new ZapretTestTarget
                        {
                            Name = name,
                            Url = null,
                            PingTarget = pingHost
                        });
                    }
                }
                else if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
                {
                    list.Add(new ZapretTestTarget
                    {
                        Name = name,
                        Url = value,
                        PingTarget = uri.Host
                    });
                }
            }

            return list;
        }

        public static async Task<ZapretStrategyTestResult> TestCurrentConnectivityAsync(
            string strategyFile,
            string strategyName,
            IReadOnlyList<ZapretTestTarget> targets,
            CancellationToken ct = default)
        {
            using var http = CreateProbeHttpClient(out var handler);
            using var _ = handler;
            using var semaphore = new SemaphoreSlim(8, 8);
            var tasks = targets.Select(async target =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await ProbeSingleTargetAsync(http, target, ct).ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            var results = (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
            return BuildAggregateResult(strategyFile, strategyName, results, failedToStart: false);
        }

        private static async Task<ZapretTargetTestResult> ProbeSingleTargetAsync(
            HttpClient http,
            ZapretTestTarget target,
            CancellationToken ct)
        {
            bool httpOk = false;
            string httpSummary = "—";

            if (!target.IsPingOnly && !string.IsNullOrEmpty(target.Url))
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, target.Url);
                    req.Headers.ConnectionClose = true;
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    int code = (int)resp.StatusCode;
                    httpOk = code >= 100 && code <= 599;
                    httpSummary = $"HTTP {code}";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (TaskCanceledException)
                {
                    httpSummary = "Таймаут";
                }
                catch (Exception ex)
                {
                    httpSummary = ex.InnerException != null ? ex.InnerException.GetType().Name : ex.GetType().Name;
                }
            }

            bool pingOk = false;
            long? pingMs = null;
            string pingSummary = "—";

            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(target.PingTarget, 2000).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    pingOk = true;
                    pingMs = reply.RoundtripTime;
                    pingSummary = $"{reply.RoundtripTime} ms";
                }
                else
                {
                    pingSummary = reply.Status.ToString();
                }
            }
            catch
            {
                pingSummary = "Ошибка";
            }

            return new ZapretTargetTestResult
            {
                Name = target.Name,
                IsPingOnly = target.IsPingOnly,
                HttpOk = httpOk,
                HttpSummary = httpSummary,
                PingOk = pingOk,
                PingMs = pingMs,
                PingSummary = pingSummary
            };
        }

        internal static ZapretStrategyTestResult BuildAggregateResult(
            string strategyFile,
            string strategyName,
            List<ZapretTargetTestResult> results,
            bool failedToStart)
        {
            int httpTotal = results.Count(r => !r.IsPingOnly);
            int httpOk = results.Count(r => !r.IsPingOnly && r.HttpOk);
            int pingTotal = results.Count;
            int pingOk = results.Count(r => r.PingOk);
            var latencies = results.Where(r => r.PingOk && r.PingMs.HasValue).Select(r => (double)r.PingMs!.Value).ToList();
            double? avgPing = latencies.Count > 0 ? latencies.Average() : null;

            string workedSummary = string.Empty;
            string failedSummary = string.Empty;

            if (!failedToStart && results.Count > 0)
            {
                var groups = results
                    .GroupBy(ClassifyServiceGroup)
                    .Select(g =>
                    {
                        int ok = g.Count(r => r.OverallOk);
                        int tot = g.Count();
                        return $"{g.Key} {ok}/{tot}";
                    })
                    .ToList();

                workedSummary = "Сервисы: " + string.Join(" · ", groups);

                var failedTargets = results
                    .Where(r => !r.OverallOk)
                    .Select(r => $"{r.Name} ({(r.IsPingOnly ? r.PingSummary : r.HttpSummary)})")
                    .ToList();

                failedSummary = failedTargets.Count > 0
                    ? "Не работает: " + string.Join(", ", failedTargets)
                    : "Не работает: ничего (все узлы доступны)";
            }

            return new ZapretStrategyTestResult
            {
                StrategyFile = strategyFile,
                StrategyName = strategyName,
                HttpOkCount = httpOk,
                HttpTotalCount = httpTotal,
                PingOkCount = pingOk,
                PingTotalCount = pingTotal,
                AvgPingMs = avgPing,
                FailedToStart = failedToStart,
                Summary = failedToStart
                    ? "Не удалось запустить"
                    : $"HTTP {httpOk}/{httpTotal}, Ping {pingOk}/{pingTotal}" + (avgPing.HasValue ? $" ({avgPing.Value:F0} ms)" : string.Empty),
                WorkedSummary = workedSummary,
                FailedSummary = failedSummary,
                TargetResults = results
            };
        }

        private static string ClassifyServiceGroup(ZapretTargetTestResult target)
        {
            string n = target.Name;
            if (n.StartsWith("Discord", StringComparison.OrdinalIgnoreCase)) return "Discord";
            if (n.StartsWith("Telegram", StringComparison.OrdinalIgnoreCase)) return "Telegram";
            if (n.StartsWith("YouTube", StringComparison.OrdinalIgnoreCase)) return "YouTube";
            if (n.StartsWith("GoogleDNS", StringComparison.OrdinalIgnoreCase) || n.Contains("DNS", StringComparison.OrdinalIgnoreCase)) return "DNS";
            if (n.StartsWith("Google", StringComparison.OrdinalIgnoreCase)) return "Google";
            if (n.StartsWith("Cloudflare", StringComparison.OrdinalIgnoreCase)) return "Cloudflare";
            return n;
        }

        public static async Task<List<ZapretStrategyTestResult>> RunAutoSelectAsync(
            string zapretDir,
            IReadOnlyList<ZapretStrategyInfo> strategies,
            IReadOnlyList<ZapretTestTarget> targets,
            ZapretGameFilterConfig gameFilter,
            ZapretYoutubeWsMode youtubeWsMode,
            IProgress<(int Current, int Total, string Message, ZapretStrategyTestResult? Latest)> progress,
            CancellationToken ct)
        {
            if (!NetworkDnsService.IsRunningAsAdministrator())
            {
                throw new InvalidOperationException("Для пакетного перебора стратегий требуются права администратора (нажмите кнопку «Админ» вверху).");
            }

            var serviceStateBefore = ZapretService.QueryServiceState("zapret");
            bool serviceWasRunning = serviceStateBefore == ZapretServiceState.Running;

            // Stop active service or winws2 processes before testing strategies
            await StopServiceOrProcessesSilentlyAsync(serviceWasRunning).ConfigureAwait(false);

            var results = new List<ZapretStrategyTestResult>();
            string binDir = Path.Combine(zapretDir, "bin");
            string? winwsExe = ZapretBundleService.GetWinwsExecutablePath(zapretDir);
            if (string.IsNullOrWhiteSpace(winwsExe))
            {
                throw new InvalidOperationException("В папке Zapret не найден bin\\winws2.exe или bin\\winws.exe.");
            }

            try
            {
                for (int i = 0; i < strategies.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var strat = strategies[i];
                    progress.Report((i + 1, strategies.Count, $"Тест [{i + 1}/{strategies.Count}]: {strat.DisplayName}...", null));

                    ZapretStrategyTestResult itemResult;
                    Process? testProc = null;

                    try
                    {
                        string batText = await File.ReadAllTextAsync(strat.FullPath, Encoding.UTF8, ct).ConfigureAwait(false);
                        string args = ZapretService.ParseStrategyArguments(batText, gameFilter, youtubeWsMode, forWindowsService: false, zapretDir: zapretDir);

                        testProc = Process.Start(new ProcessStartInfo
                        {
                            FileName = winwsExe,
                            Arguments = args,
                            WorkingDirectory = binDir,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WindowStyle = ProcessWindowStyle.Hidden
                        });

                        if (testProc == null)
                        {
                            itemResult = BuildAggregateResult(strat.FileName, strat.DisplayName, new List<ZapretTargetTestResult>(), failedToStart: true);
                        }
                        else
                        {
                            await Task.Delay(1200, ct).ConfigureAwait(false);
                            if (testProc.HasExited)
                            {
                                itemResult = BuildAggregateResult(strat.FileName, strat.DisplayName, new List<ZapretTargetTestResult>(), failedToStart: true);
                            }
                            else
                            {
                                itemResult = await TestCurrentConnectivityAsync(strat.FileName, strat.DisplayName, targets, ct)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        itemResult = BuildAggregateResult(strat.FileName, strat.DisplayName, new List<ZapretTargetTestResult>(), failedToStart: true);
                    }
                    finally
                    {
                        if (testProc != null)
                        {
                            try
                            {
                                if (!testProc.HasExited)
                                {
                                    testProc.Kill(entireProcessTree: true);
                                    testProc.WaitForExit(2000);
                                }
                            }
                            catch
                            {
                                // Ignore
                            }
                            finally
                            {
                                testProc.Dispose();
                            }
                        }

                        KillStrayWinwsSync();
                        await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
                    }

                    results.Add(itemResult);
                    progress.Report((i + 1, strategies.Count, $"Готово [{i + 1}/{strategies.Count}]: {strat.DisplayName} — {itemResult.MetricsText}", itemResult));
                }
            }
            finally
            {
                KillStrayWinwsSync();
                if (serviceWasRunning)
                {
                    try
                    {
                        using var startProc = Process.Start(new ProcessStartInfo
                        {
                            FileName = "sc.exe",
                            Arguments = "start zapret",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        startProc?.WaitForExit(4000);
                    }
                    catch
                    {
                        // Ignore restore error.
                    }
                }
            }

            var ranked = results
                .OrderByDescending(r => !r.FailedToStart)
                .ThenByDescending(r => r.HttpOkCount)
                .ThenByDescending(r => r.PingOkCount)
                .ThenBy(r => r.AvgPingMs ?? double.MaxValue)
                .ToList();

            if (ranked.Count > 0 && !ranked[0].FailedToStart)
            {
                ranked[0].IsBest = true;
            }

            return ranked;
        }

        private static async Task StopServiceOrProcessesSilentlyAsync(bool serviceWasRunning)
        {
            if (serviceWasRunning)
            {
                try
                {
                    using var stopProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "sc.exe",
                        Arguments = "stop zapret",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (stopProc != null)
                    {
                        await stopProc.WaitForExitAsync().ConfigureAwait(false);
                    }
                    await Task.Delay(600).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore
                }
            }

            KillStrayWinwsSync();
        }

        private static void KillStrayWinwsSync()
        {
            foreach (string name in new[] { "winws2", "winws" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(1500);
                    }
                    catch
                    {
                        // Ignore
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
        }
    }
}
