using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using QuickDnsSwitcher.Data;
using QuickDnsSwitcher.Helpers;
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

            if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                AttachConsole(-1);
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
                    // Mutex already owned by an elevated instance.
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

            var adapters = NetworkDnsService.GetAdapters(includeVirtual: true);
            Console.WriteLine($"Up adapters detected: {adapters.Count}");
            foreach (var a in adapters)
            {
                Console.WriteLine($"  - {a.DisplayName} | DNS: {a.CurrentDnsSummary}");
            }

            var checks = new List<(string Label, Task<DnsQueryResult> Task)>
            {
                ("Cloudflare UDP (1.1.1.1)", DnsWireClient.QueryUdpAsync("1.1.1.1", "example.com")),
                ("Malw.link UDP (179.254.166.171)", DnsWireClient.QueryUdpAsync("179.254.166.171", "chatgpt.com")),
                ("Comss.one UDP (45.8.146.108)", DnsWireClient.QueryUdpAsync("45.8.146.108", "chatgpt.com")),
                ("Malw.link DoH HTTP/2", DnsWireClient.QueryDohAsync("https://dns.malw.link/dns-query", "chatgpt.com")),
                ("MagicDNS DoH", DnsWireClient.QueryDohAsync("https://dns.magicdns.ru/dns-query", "chatgpt.com")),
                ("Malw.link DoH (gemini)", DnsWireClient.QueryDohAsync("https://dns.malw.link/dns-query", "gemini.google.com")),
                ("MagicDNS DoH (gemini)", DnsWireClient.QueryDohAsync("https://dns.magicdns.ru/dns-query", "gemini.google.com")),
                ("Cloudflare DoH (gemini)", DnsWireClient.QueryDohAsync("https://cloudflare-dns.com/dns-query", "gemini.google.com"))
            };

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

            return allOk ? 0 : 1;
        }
    }
}
