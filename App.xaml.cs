using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using QuickDnsSwitcher.Data;
using QuickDnsSwitcher.Services;
using QuickDnsSwitcher.Views;

namespace QuickDnsSwitcher
{
    public partial class App : Application
    {
        private const string MutexName = @"Local\QuickDnsSwitcher_SingleInstance_v1";
        private const string ShowEventName = @"Local\QuickDnsSwitcher_ShowWindow_v1";

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        private Mutex? _instanceMutex;
        private EventWaitHandle? _showWindowEvent;
        private CancellationTokenSource? _ipcCts;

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

            _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
                    existingEvent.Set();
                }
                catch
                {
                    // Existing instance may be closing or elevating.
                }

                _instanceMutex.Dispose();
                _instanceMutex = null;
                Shutdown(0);
                return;
            }

            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _ipcCts = new CancellationTokenSource();

            bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            var mainWindow = new MainWindow(startMinimized);
            MainWindow = mainWindow;

            StartShowWindowListener(mainWindow, _ipcCts.Token);

            if (!startMinimized)
            {
                mainWindow.Show();
            }
        }

        private void StartShowWindowListener(MainWindow mainWindow, CancellationToken ct)
        {
            var listenerThread = new Thread(() =>
            {
                WaitHandle[] handles = { _showWindowEvent!, ct.WaitHandle };
                while (!ct.IsCancellationRequested)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0 && !ct.IsCancellationRequested)
                    {
                        mainWindow.ShowAndActivateWindow();
                    }
                    else
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "QuickDnsSwitcher_ShowListener"
            };
            listenerThread.Start();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _ipcCts?.Cancel();
            _ipcCts?.Dispose();
            _showWindowEvent?.Dispose();

            if (_instanceMutex != null)
            {
                try
                {
                    _instanceMutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore if not owned.
                }
                _instanceMutex.Dispose();
            }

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
            Console.WriteLine("=== QuickDnsSwitcher Self-Test ===");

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

            return allOk ? 0 : 1;
        }
    }
}
