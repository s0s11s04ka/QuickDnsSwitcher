using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using QuickDnsSwitcher.Data;
using QuickDnsSwitcher.Helpers;
using QuickDnsSwitcher.Models;
using QuickDnsSwitcher.Services;
using QuickDnsSwitcher.Views;

namespace QuickDnsSwitcher
{
    public partial class App : Application
    {
        private const string MutexName = @"Local\QuickDnsSwitcher_SingleInstance_v1";

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        private Mutex? _instanceMutex;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

            int applyIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--apply-update", StringComparison.OrdinalIgnoreCase));
            if (applyIdx >= 0)
            {
                if (applyIdx + 2 >= e.Args.Length || !int.TryParse(e.Args[applyIdx + 1], out int parentPid))
                {
                    MessageBox.Show("Некорректные аргументы обновления.", "QuickDnsSwitcher", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown(1);
                    return;
                }

                string targetExe = e.Args[applyIdx + 2];
                var (ok, err) = UpdateService.ApplyStagedUpdate(parentPid, targetExe);
                if (!ok)
                {
                    MessageBox.Show($"Не удалось применить обновление:\n{err}", "QuickDnsSwitcher", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown(1);
                    return;
                }

                Shutdown(0);
                return;
            }

            if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                if (!Console.IsOutputRedirected)
                {
                    AttachConsole(-1);
                }
                int code = await RunSelfTestAsync();
                Shutdown(code);
                return;
            }

            bool waitPrevious = e.Args.Any(a => string.Equals(a, "--wait-mutex", StringComparison.OrdinalIgnoreCase));
            if (!TryAcquireSingleInstanceMutex(waitPrevious))
            {
                SingleInstanceHelper.NotifyExistingInstance();
                Shutdown(0);
                return;
            }

            int cleanupIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--cleanup-update", StringComparison.OrdinalIgnoreCase));
            if (cleanupIdx >= 0)
            {
                string? stagingDir = cleanupIdx + 1 < e.Args.Length ? e.Args[cleanupIdx + 1] : null;
                UpdateService.CleanupStagedUpdate(stagingDir);
            }

            bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            var mainWindow = new MainWindow(startMinimized);
            MainWindow = mainWindow;

            if (!startMinimized)
            {
                mainWindow.Show();
            }
        }

        private bool TryAcquireSingleInstanceMutex(bool waitPrevious)
        {
            int attempts = waitPrevious ? 50 : 1;

            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
                    if (createdNew)
                    {
                        _instanceMutex = mutex;
                        return true;
                    }

                    mutex.Dispose();
                }
                catch (UnauthorizedAccessException)
                {
                    if (!waitPrevious)
                    {
                        return false;
                    }
                }
                catch (AbandonedMutexException)
                {
                    // Previous instance exited abruptly; retry immediately.
                }

                if (i + 1 < attempts)
                {
                    Thread.Sleep(100);
                }
            }

            return false;
        }

        public void ReleaseSingleInstanceMutex()
        {
            if (_instanceMutex == null)
            {
                return;
            }

            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if not currently owned.
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        public bool TryReacquireSingleInstanceMutex()
        {
            return _instanceMutex != null || TryAcquireSingleInstanceMutex(waitPrevious: false);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            ReleaseSingleInstanceMutex();
            base.OnExit(e);
        }

        private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show(
                $"Произошла ошибка: {e.Exception.Message}",
                "QuickDnsSwitcher",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            e.Handled = true;
        }

        private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                MessageBox.Show(
                    $"Критическая ошибка: {ex.Message}",
                    "QuickDnsSwitcher",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private static async Task<int> RunSelfTestAsync()
        {
            Console.WriteLine($"=== QuickDnsSwitcher Self-Test ({UpdateService.GetCurrentVersionDisplay()}) ===");

            var presets = PresetCatalog.GetDefaultPresets();
            Console.WriteLine($"Presets loaded: {presets.Count}");

            var byId = presets.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var adapters = NetworkDnsService.GetAdapters(includeVirtual: true);
            Console.WriteLine($"Up adapters detected: {adapters.Count}");
            foreach (var a in adapters)
            {
                Console.WriteLine($"  - {a.DisplayName} | DNS: {a.CurrentDnsSummary}");
            }

            var checks = new List<(string Label, Task<DnsQueryResult> Task)>();

            if (byId.TryGetValue("pereval-top", out var pereval))
            {
                checks.Add(($"{pereval.Name} DoH (chatgpt)", DnsWireClient.QueryDohAsync(pereval.DohUrl, "chatgpt.com")));
                checks.Add(($"{pereval.Name} DoH (gemini)", DnsWireClient.QueryDohAsync(pereval.DohUrl, "gemini.google.com")));
            }
            if (byId.TryGetValue("cloudflare", out var cf))
            {
                checks.Add(($"{cf.Name} UDP ({cf.PrimaryIpv4})", QueryUdpWithRetryAsync(cf.PrimaryIpv4, "example.com")));
                checks.Add(($"{cf.Name} DoH (gemini)", DnsWireClient.QueryDohAsync(cf.DohUrl, "gemini.google.com")));
            }
            if (byId.TryGetValue("malw-link", out var malw))
            {
                checks.Add(($"{malw.Name} UDP/DoH (chatgpt)", QueryUdpOrDohAsync(malw.PrimaryIpv4, malw.DohUrl, "chatgpt.com")));
                checks.Add(($"{malw.Name} DoH HTTP/2", DnsWireClient.QueryDohAsync(malw.DohUrl, "chatgpt.com")));
                checks.Add(($"{malw.Name} DoH (gemini)", DnsWireClient.QueryDohAsync(malw.DohUrl, "gemini.google.com")));
            }
            if (byId.TryGetValue("comss-one", out var comss))
            {
                checks.Add(($"{comss.Name} UDP/DoH (chatgpt)", QueryUdpOrDohAsync(comss.PrimaryIpv4, comss.DohUrl, "chatgpt.com")));
            }
            if (byId.TryGetValue("magic-dns", out var magic))
            {
                checks.Add(($"{magic.Name} DoH", DnsWireClient.QueryDohAsync(magic.DohUrl, "chatgpt.com")));
                checks.Add(($"{magic.Name} DoH (gemini)", DnsWireClient.QueryDohAsync(magic.DohUrl, "gemini.google.com")));
            }

            bool allOk = true;
            foreach (var (label, task) in checks)
            {
                var res = await task;
                string addrs = res.Addresses.Count > 0 ? string.Join(", ", res.Addresses) : (res.Error ?? "no data");
                Console.WriteLine($"  {(res.Success ? "PASS" : "FAIL")} {label,-34} {res.LatencyMs,4}ms [{res.Transport}] -> {addrs}");
                if (!res.Success)
                {
                    allOk = false;
                }
            }

            var update = await UpdateService.CheckForUpdateAsync();
            Console.WriteLine(update != null
                ? $"Update available: {update.TagName} ({update.ExeDownloadUrl})"
                : "Update check: up to date");

            // Verify Split-DNS local relay + bootstrap-IP DoH + SmartRelayResolver end-to-end.
            using var relayResolver = new SmartRelayResolver();
            var pool = new[] { "pereval-top", "magic-dns", "malw-link" }
                .Where(byId.ContainsKey)
                .Select(id => byId[id])
                .ToList();
            relayResolver.Configure(
                SplitUpstreamMode.AutoPool,
                pool,
                null,
                suppressIpv6AndHttps: true,
                verifyTcp443Liveness: true,
                preferSubstitutedOverPassthrough: true);

            using var relayServer = new LocalDnsRelayServer();
            if (relayServer.Start(relayResolver))
            {
                Console.WriteLine($"Split-DNS Relay bind PASS: {relayServer.ListenIp}:{relayServer.ListenPort}");
                var relayBindIp = IPAddress.Parse(relayServer.ListenIp!);
                foreach (var target in new[] { "chatgpt.com", "claude.ai" })
                {
                    byte[] rawQ = DnsWireClient.BuildQueryPacket(target, (ushort)Random.Shared.Next(1, 65535), 1);
                    var (udpOk, rawResp, ms, udpErr) = await DnsWireClient.SendRawUdpAsync(relayBindIp, rawQ, 4500);
                    var resolved = udpOk && rawResp != null ? DnsWireClient.ParseIpv4Addresses(rawResp) : new List<IPAddress>();
                    bool pass = udpOk && resolved.Count > 0;
                    if (!pass)
                    {
                        allOk = false;
                    }
                    Console.WriteLine($"  {(pass ? "PASS" : "FAIL")} Relay ({target,-12}) {ms,4}ms -> {(resolved.Count > 0 ? string.Join(", ", resolved) : (udpErr ?? "no data"))}");
                }
                relayServer.Stop();
            }
            else
            {
                Console.WriteLine($"FAIL Split-DNS Relay bind: {relayServer.LastError}");
                allOk = false;
            }

            return allOk ? 0 : 1;
        }

        private static async Task<DnsQueryResult> QueryUdpWithRetryAsync(string serverIp, string domain)
        {
            var first = await DnsWireClient.QueryUdpAsync(serverIp, domain, 2500);
            return first.Success ? first : await DnsWireClient.QueryUdpAsync(serverIp, domain, 2500);
        }

        private static async Task<DnsQueryResult> QueryUdpOrDohAsync(string serverIp, string dohUrl, string domain)
        {
            var udp = await DnsWireClient.QueryUdpAsync(serverIp, domain, 2200);
            if (udp.Success)
            {
                return udp;
            }
            return await DnsWireClient.QueryDohAsync(dohUrl, domain, 4000);
        }
    }
}
