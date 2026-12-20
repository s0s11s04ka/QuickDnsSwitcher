using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QuickDnsSwitcher.Helpers;
using QuickDnsSwitcher.Models;
using QuickDnsSwitcher.Services;
using QuickDnsSwitcher.ViewModels;

namespace QuickDnsSwitcher.Views
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _vm;
        private readonly TrayIconService _trayService;
        private readonly SmartRelayResolver _relayResolver;
        private readonly LocalDnsRelayServer _relayServer;
        private readonly ZapretService _zapretService;
        private readonly TelegramProxyService _telegramProxy;
        private readonly DispatcherTimer _telegramStatsTimer;
        private readonly SemaphoreSlim _dnsOperationLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _zapretOpLock = new SemaphoreSlim(1, 1);
        private bool _isInitializing = true;
        private bool _isUpdatingZapretControls;
        private bool _forceExit;
        private bool _isStatusExpanded;
        private bool _isRelayLogExpanded;
        private string _fullStatusMessage = string.Empty;
        private CancellationTokenSource? _testAllCts;
        private CancellationTokenSource? _zapretTestCts;
        private UpdateInfo? _pendingUpdate;
        private ZapretBundleUpdateInfo? _pendingZapretUpdate;
        private List<ZapretStrategyInfo> _zapretStrategies = new List<ZapretStrategyInfo>();
        private ZapretRuntimeStatus _zapretStatus = new ZapretRuntimeStatus();
        private ZapretDiagReport? _lastZapretDiag;
        private string? _bestTestedStrategyFile;

        private sealed record ZapretChoice<T>(T Value, string Label)
        {
            public override string ToString() => Label;
        }

        public MainWindow(bool startMinimized = false)
        {
            InitializeComponent();
            DarkTitleBarHelper.ApplyDarkTitleBar(this);
            Title = $"QuickDnsSwitcher {UpdateService.GetCurrentVersionDisplay()}";

            _vm = new MainViewModel();
            ProfilesItemsControl.ItemsSource = _vm.FilteredProfiles;

            _relayResolver = new SmartRelayResolver();
            _relayServer = new LocalDnsRelayServer();
            _relayResolver.LogUpdated += () => Dispatcher.BeginInvoke(RefreshSplitRelayLogUi);

            _zapretService = new ZapretService();
            _telegramProxy = new TelegramProxyService();
            _telegramProxy.LogUpdated += () => Dispatcher.BeginInvoke(RefreshTelegramLogUi);
            _telegramStatsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _telegramStatsTimer.Tick += (_, _) =>
            {
                if (IsVisible && CatTelegram?.IsChecked == true && _telegramProxy.IsRunning)
                {
                    UpdateTelegramUiState();
                }
            };
            _telegramStatsTimer.Start();

            _trayService = new TrayIconService();
            _trayService.ShowWindowRequested += ShowAndActivateWindow;
            _trayService.ApplyProfileRequested += p => Dispatcher.InvokeAsync(() => ApplyProfileAsync(p));
            _trayService.ToggleSplitDnsRequested += () => Dispatcher.InvokeAsync(ToggleSplitDnsFromTrayAsync);
            _trayService.ToggleZapretRequested += () => Dispatcher.InvokeAsync(ToggleZapretFromTrayAsync);
            _trayService.ToggleTelegramProxyRequested += () => Dispatcher.InvokeAsync(ToggleTelegramFromTrayAsync);
            _trayService.SwitchZapretStrategyRequested += f => Dispatcher.InvokeAsync(() => SwitchZapretStrategyFromTrayAsync(f));
            _trayService.ResetDhcpRequested += () => Dispatcher.InvokeAsync(ResetDhcpAsync);
            _trayService.FlushDnsRequested += () => Dispatcher.InvokeAsync(FlushDnsAsync);
            _trayService.ExitRequested += () => Dispatcher.InvokeAsync(RequestUserExitAsync);

            LoadSettingsToUi();
            InitializeSplitDnsOnStartup();
            InitializeZapretOnStartup();
            InitializeTelegramProxyOnStartup();
            UpdateCategoryCounts();
            UpdateAdminBadge();
            RefreshAdapters();
            ApplyFilters();

            _isInitializing = false;

            if (startMinimized)
            {
                Hide();
            }

            Loaded += (_, _) =>
            {
                _ = CheckForUpdateInBackgroundAsync();
                _ = CheckZapretBundleUpdateInBackgroundAsync();
            };
        }

        private void LoadSettingsToUi()
        {
            bool isWin11 = NetworkDnsService.IsWindows11OrNewer();
            EnableDohCheck.IsEnabled = isWin11;
            if (!isWin11)
            {
                EnableDohCheck.IsChecked = false;
                EnableDohCheck.ToolTip = "Нативный DoH поддерживается только в Windows 11";
                StrictDohCheck.IsChecked = false;
                StrictDohCheck.IsEnabled = false;
            }
            else
            {
                EnableDohCheck.IsChecked = _vm.Settings.EnableWindowsDoh;
                StrictDohCheck.IsChecked = _vm.Settings.StrictDohNoUdpFallback;
            }

            MinimizeToTrayCheck.IsChecked = _vm.Settings.MinimizeToTray;

            bool actualAutoStart = ProfileStorageService.IsAutoStartEnabled(syncPathIfEnabled: true);
            _vm.Settings.AutoStartWithWindows = actualAutoStart;
            AutoStartCheck.IsChecked = actualAutoStart;

            ShowVirtualCheck.IsChecked = _vm.Settings.ShowVirtualAdapters;
        }

        private void UpdateAdminBadge()
        {
            if (NetworkDnsService.IsRunningAsAdministrator())
            {
                AdminButton.Content = "Админ ✓";
                AdminButton.Foreground = new SolidColorBrush(Color.FromRgb(234, 234, 234));
                AdminButton.BorderBrush = new SolidColorBrush(Color.FromRgb(74, 74, 74));
                AdminButton.ToolTip = "Запущено от имени администратора";
            }
        }

        private void RefreshAdapters()
        {
            var prevName = (AdapterComboBox.SelectedItem as NetworkAdapterInfo)?.Name ?? _vm.Settings.LastSelectedAdapter;
            var adapters = NetworkDnsService.GetAdapters(_vm.Settings.ShowVirtualAdapters);

            AdapterComboBox.ItemsSource = adapters;
            if (adapters.Count > 0)
            {
                var match = adapters.FirstOrDefault(a => string.Equals(a.Name, prevName, StringComparison.OrdinalIgnoreCase))
                            ?? adapters[0];
                AdapterComboBox.SelectedItem = match;
            }
            else
            {
                UpdateActiveDnsState();
            }
        }

        private NetworkAdapterInfo? SelectedAdapter => AdapterComboBox.SelectedItem as NetworkAdapterInfo;

        private void UpdateActiveDnsState()
        {
            var adapter = SelectedAdapter;
            foreach (var p in _vm.AllProfiles)
            {
                p.IsActive = false;
            }

            var nrptInventory = NrptService.GetInventory();
            bool hasOwnedNrpt = nrptInventory.OwnedRules.Count > 0;
            bool splitActive = _relayServer.IsRunning && hasOwnedNrpt;
            int enabledServices = _vm.SplitServices.Count(s => s.IsEnabled);

            _zapretStatus = _zapretService.GetRuntimeStatus(_vm.Settings.Zapret);
            bool zapretActive = _zapretStatus.IsActive;
            string zapretActiveStratName = !string.IsNullOrWhiteSpace(_zapretStatus.InstalledServiceStrategy) && _zapretStatus.IsServiceRunning
                ? _zapretStatus.InstalledServiceStrategy
                : Path.GetFileNameWithoutExtension(_vm.Settings.Zapret.SelectedStrategyFile ?? string.Empty);
            bool tgActive = _telegramProxy.IsRunning;
            int tgPort = _vm.Settings.TelegramProxy.Port;

            if (adapter == null)
            {
                string noAdapterExtra = (splitActive ? $" · Split-DNS ({_relayServer.ListenIp})" : string.Empty) +
                                        (zapretActive ? $" · Zapret ({zapretActiveStratName})" : string.Empty) +
                                        (tgActive ? $" · TG (:{tgPort})" : string.Empty);
                ActiveDnsText.Text = string.IsNullOrEmpty(noAdapterExtra)
                    ? "Нет активных адаптеров"
                    : "Нет адаптеров" + noAdapterExtra;
                ActiveDnsText.ToolTip = null;
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                _trayService.RebuildMenu(
                    _vm.AllProfiles,
                    "Нет адаптера",
                    (splitActive || zapretActive || tgActive) ? TrayBadgeState.SmartAi : TrayBadgeState.Dhcp,
                    splitActive,
                    enabledServices,
                    _zapretStatus.IsInstalled,
                    zapretActive,
                    zapretActiveStratName,
                    _zapretStrategies,
                    tgActive,
                    tgPort);
                UpdateSplitDnsUiState(nrptInventory);
                UpdateZapretUiState(_zapretStatus);
                UpdateTelegramUiState();
                return;
            }

            string currentPrimary = adapter.CurrentIpv4Dns.FirstOrDefault() ?? string.Empty;
            DnsProfile? activeProfile = null;

            if (!adapter.IsDhcpDns && !string.IsNullOrWhiteSpace(currentPrimary))
            {
                activeProfile = _vm.AllProfiles.FirstOrDefault(p =>
                    string.Equals(p.PrimaryIpv4, currentPrimary, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.SecondaryIpv4, currentPrimary, StringComparison.OrdinalIgnoreCase));
            }

            TrayBadgeState badgeState;
            string trayStatus;

            string dohTag = adapter.IsDhcpDns
                ? string.Empty
                : (adapter.IsDohActive ? " · DoH" : " · UDP");

            bool ipv6LeakRisk = activeProfile != null &&
                                string.IsNullOrWhiteSpace(activeProfile.PrimaryIpv6) &&
                                adapter.HasActiveIpv6Dns;

            string ipv6WarningTag = ipv6LeakRisk ? " · ⚠ IPv6 DNS" : string.Empty;
            string splitTag = splitActive ? $" · Split ({enabledServices})" : (hasOwnedNrpt ? " · Split (релей ост.)" : string.Empty);
            string zapretTag = zapretActive ? $" · Zapret ({zapretActiveStratName})" : string.Empty;
            string tgTag = tgActive ? $" · TG (:{tgPort})" : string.Empty;

            if (activeProfile != null)
            {
                activeProfile.IsActive = true;
                ActiveDnsText.Text = $"{activeProfile.Name} · {adapter.CurrentDnsSummary}{dohTag}{ipv6WarningTag}{splitTag}{zapretTag}{tgTag}";

                if (ipv6LeakRisk)
                {
                    ActiveDnsText.ToolTip = $"Внимание: на адаптере активен IPv6 DNS ({adapter.Ipv6DnsSummary}) — запросы могут обходить IPv4-профиль.";
                    ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                }
                else
                {
                    ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                    ActiveStatusDot.Fill = (activeProfile.Category == DnsCategory.SmartAi || splitActive || zapretActive || tgActive)
                        ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                        : new SolidColorBrush(Color.FromRgb(229, 229, 229));
                }

                badgeState = (activeProfile.Category == DnsCategory.SmartAi || splitActive || zapretActive || tgActive)
                    ? TrayBadgeState.SmartAi
                    : TrayBadgeState.Public;

                trayStatus = $"{activeProfile.Name} ({currentPrimary}){dohTag}{splitTag}{zapretTag}{tgTag}";
            }
            else if (adapter.IsDhcpDns)
            {
                ActiveDnsText.Text = $"{adapter.CurrentDnsSummary}{splitTag}{zapretTag}{tgTag}";
                ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                ActiveStatusDot.Fill = (splitActive || zapretActive || tgActive)
                    ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                    : new SolidColorBrush(Color.FromRgb(102, 102, 102));
                badgeState = (splitActive || zapretActive || tgActive) ? TrayBadgeState.SmartAi : TrayBadgeState.Dhcp;
                trayStatus = $"DHCP{splitTag}{zapretTag}{tgTag}";
            }
            else
            {
                ActiveDnsText.Text = $"{adapter.CurrentDnsSummary}{dohTag}{splitTag}{zapretTag}{tgTag}";
                ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                ActiveStatusDot.Fill = (splitActive || zapretActive || tgActive)
                    ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                    : new SolidColorBrush(Color.FromRgb(229, 229, 229));
                badgeState = (splitActive || zapretActive || tgActive) ? TrayBadgeState.SmartAi : TrayBadgeState.Public;
                trayStatus = $"{currentPrimary}{dohTag}{splitTag}{zapretTag}{tgTag}";
            }

            _trayService.RebuildMenu(
                _vm.AllProfiles,
                trayStatus,
                badgeState,
                splitActive,
                enabledServices,
                _zapretStatus.IsInstalled,
                zapretActive,
                zapretActiveStratName,
                _zapretStrategies,
                tgActive,
                tgPort);
            UpdateSplitDnsUiState(nrptInventory);
            UpdateZapretUiState(_zapretStatus);
            UpdateTelegramUiState();
        }

        private void UpdateCategoryCounts()
        {
            var (all, fav, smart, pub, priv, custom) = _vm.GetCategoryCounts();
            CatAllText.Text = $"Все ({all})";
            CatFavoritesText.Text = $"Избранное ({fav})";
            CatSmartAiText.Text = $"Smart DNS ({smart})";
            CatPublicText.Text = $"Публичные ({pub})";
            CatPrivacyText.Text = $"AdBlock ({priv})";
            CatCustomText.Text = $"Мои профили ({custom})";
            UpdateSplitSidebarLabel();
        }

        private void UpdateSplitSidebarLabel()
        {
            if (CatSplitDnsText == null)
            {
                return;
            }
            int enabledCount = _vm.SplitServices.Count(s => s.IsEnabled);
            CatSplitDnsText.Text = $"Split-DNS ({enabledCount})";
        }

        private void ApplyFilters()
        {
            if (_vm == null)
            {
                return;
            }

            bool isSplitView = CatSplitDns?.IsChecked == true;
            bool isZapretView = CatZapret?.IsChecked == true;
            bool isTelegramView = CatTelegram?.IsChecked == true;

            if (ProfilesScrollViewer != null && SplitDnsScrollViewer != null && ZapretScrollViewer != null && TelegramScrollViewer != null)
            {
                SplitDnsScrollViewer.Visibility = isSplitView ? Visibility.Visible : Visibility.Collapsed;
                ZapretScrollViewer.Visibility = isZapretView ? Visibility.Visible : Visibility.Collapsed;
                TelegramScrollViewer.Visibility = isTelegramView ? Visibility.Visible : Visibility.Collapsed;
                ProfilesScrollViewer.Visibility = (!isSplitView && !isZapretView && !isTelegramView) ? Visibility.Visible : Visibility.Collapsed;
            }

            if (isSplitView)
            {
                UpdateSplitDnsUiState(NrptService.GetInventory());
                RefreshSplitRelayLogUi();
                return;
            }

            if (isZapretView)
            {
                RefreshZapretFullState();
                return;
            }

            if (isTelegramView)
            {
                UpdateTelegramUiState();
                RefreshTelegramLogUi();
                return;
            }

            _vm.ActiveCategory = CatFavorites.IsChecked == true ? ProfileFilterCategory.Favorites
                : CatSmartAi.IsChecked == true ? ProfileFilterCategory.SmartAi
                : CatPublic.IsChecked == true ? ProfileFilterCategory.Public
                : CatPrivacy.IsChecked == true ? ProfileFilterCategory.PrivacyAdBlock
                : CatCustom.IsChecked == true ? ProfileFilterCategory.Custom
                : ProfileFilterCategory.All;

            _vm.SearchQuery = SearchBox?.Text ?? string.Empty;
            _vm.ApplyFilters();

            EmptyPlaceholder.Visibility = _vm.FilteredProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task ApplyProfileAsync(DnsProfile profile)
        {
            if (!await _dnsOperationLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения текущей операции DNS...");
                return;
            }

            try
            {
                var adapter = SelectedAdapter;
                if (adapter == null)
                {
                    SetStatus("Нет активного сетевого адаптера", isError: true);
                    return;
                }

                SetStatus($"Применяю {profile.Name}...");
                var (ok, msg) = await NetworkDnsService.ApplyDnsProfileAsync(
                    adapter.Name,
                    adapter.Id,
                    profile,
                    _vm.Settings.EnableWindowsDoh,
                    _vm.Settings.StrictDohNoUdpFallback);

                SetStatus(msg, isError: !ok);
                RefreshAdapters();

                if (ok && !IsVisible)
                {
                    _trayService.ShowNotification("DNS переключён", $"{profile.Name} ({profile.PrimaryIpv4})");
                }
            }
            finally
            {
                _dnsOperationLock.Release();
            }
        }

        private async Task ResetDhcpAsync()
        {
            if (!await _dnsOperationLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения текущей операции DNS...");
                return;
            }

            try
            {
                var adapter = SelectedAdapter;
                if (adapter == null)
                {
                    SetStatus("Нет активного сетевого адаптера", isError: true);
                    return;
                }

                SetStatus($"Сброс DNS на DHCP ({adapter.Name})...");
                var (ok, msg) = await NetworkDnsService.ResetToDhcpAsync(adapter.Name, adapter.Id);
                SetStatus(msg, isError: !ok);
                RefreshAdapters();

                if (ok && !IsVisible)
                {
                    _trayService.ShowNotification("DNS сброшен", $"Включён DHCP для {adapter.Name}");
                }
            }
            finally
            {
                _dnsOperationLock.Release();
            }
        }

        private async Task FlushDnsAsync()
        {
            if (!await _dnsOperationLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения текущей операции DNS...");
                return;
            }

            try
            {
                var (ok, msg) = await NetworkDnsService.FlushDnsCacheAsync();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                _dnsOperationLock.Release();
            }
        }

        private void SetStatus(string message, bool isError = false)
        {
            _fullStatusMessage = message ?? string.Empty;
            string singleLine = _fullStatusMessage.Replace("\r", " ").Replace("\n", " ").Trim();

            StatusToastText.Text = singleLine;
            StatusToastText.ToolTip = _fullStatusMessage;
            StatusToastText.Foreground = isError
                ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
                : new SolidColorBrush(Color.FromRgb(180, 180, 180));

            StatusDetailBox.Text = _fullStatusMessage;
            StatusDetailBox.Foreground = isError
                ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
                : new SolidColorBrush(Color.FromRgb(212, 212, 212));

            bool hasDetails = isError || _fullStatusMessage.Length > 60 || _fullStatusMessage.Contains('\n');
            ExpandStatusButton.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;

            if (!hasDetails && _isStatusExpanded)
            {
                SetStatusDetailExpanded(false);
            }
        }

        private void SetStatusDetailExpanded(bool expanded)
        {
            _isStatusExpanded = expanded;
            StatusDetailPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            ExpandStatusChevron.Data = Geometry.Parse(expanded
                ? "M 1 2.5 L 4.5 6 L 8 2.5"
                : "M 1 6 L 4.5 2.5 L 8 6");
        }

        private void ToggleStatusDetail_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_fullStatusMessage))
            {
                return;
            }

            if (ExpandStatusButton.Visibility != Visibility.Visible && !_isStatusExpanded)
            {
                return;
            }

            SetStatusDetailExpanded(!_isStatusExpanded);
        }

        private static bool TrySetClipboardText(string text)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(text, copy: true);
                    return true;
                }
                catch
                {
                    if (attempt < 2)
                    {
                        Thread.Sleep(30);
                    }
                }
            }
            return false;
        }

        private void CopyStatusDetail_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_fullStatusMessage))
            {
                TrySetClipboardText(_fullStatusMessage);
            }
        }

        // ==================== UI EVENT HANDLERS ====================

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Clear();
                e.Handled = true;
            }
            else if (e.Key == Key.F5)
            {
                RefreshAdapters();
                SetStatus("Список адаптеров обновлён");
                e.Handled = true;
            }
        }

        private void AdapterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SelectedAdapter != null && !_isInitializing)
            {
                _vm.Settings.LastSelectedAdapter = SelectedAdapter.Name;
                ProfileStorageService.Save(_vm.Settings);
            }
            UpdateActiveDnsState();
        }

        private void RefreshAdapters_Click(object sender, RoutedEventArgs e)
        {
            RefreshAdapters();
            SetStatus("Список адаптеров обновлён");
        }

        private async void ResetDhcp_Click(object sender, RoutedEventArgs e) => await ResetDhcpAsync();

        private async void FlushDns_Click(object sender, RoutedEventArgs e) => await FlushDnsAsync();

        private async void TestAll_Click(object sender, RoutedEventArgs e)
        {
            if (_testAllCts != null)
            {
                TestAllButton.IsEnabled = false;
                _testAllCts.Cancel();
                SetStatus("Останавливаю проверку...");
                return;
            }

            _testAllCts = new CancellationTokenSource();
            var token = _testAllCts.Token;
            TestAllButton.Content = "Стоп";

            var targets = _vm.FilteredProfiles.ToList();
            SetStatus($"Проверка {targets.Count} серверов...");

            try
            {
                using var semaphore = new SemaphoreSlim(6);
                await Task.WhenAll(targets.Select(async p =>
                {
                    await semaphore.WaitAsync(token);
                    try
                    {
                        await DnsWireClient.TestProfileAsync(p, token);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }));

                int okCount = targets.Count(p => p.TestState is DnsTestState.Good or DnsTestState.Medium);
                SetStatus($"Доступно {okCount} из {targets.Count}");

                if (_vm.SortByPing)
                {
                    ApplyFilters();
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus("Проверка остановлена");
            }
            finally
            {
                TestAllButton.Content = "Тест";
                TestAllButton.IsEnabled = true;
                _testAllCts?.Dispose();
                _testAllCts = null;
            }
        }

        private void SortByPing_Click(object sender, RoutedEventArgs e)
        {
            _vm.SortByPing = !_vm.SortByPing;
            SortPingButton.Background = new SolidColorBrush(_vm.SortByPing
                ? Color.FromRgb(42, 42, 42)
                : Color.FromRgb(30, 30, 30));
            SortPingButton.BorderBrush = new SolidColorBrush(_vm.SortByPing
                ? Color.FromRgb(90, 90, 90)
                : Color.FromRgb(46, 46, 46));
            ApplyFilters();
            SetStatus(_vm.SortByPing ? "Сортировка по пингу включена" : "Стандартный порядок");
        }

        private async void RefreshSmartIps_Click(object sender, RoutedEventArgs e)
        {
            RefreshIpsButton.IsEnabled = false;
            SetStatus("Обновляю IP для Smart DNS...");

            try
            {
                var (count, names) = await SmartDnsRefresher.RefreshSmartDnsIpsAsync(_vm.AllProfiles, _vm.Settings);
                if (count > 0)
                {
                    ProfileStorageService.Save(_vm.Settings);
                    if (_relayServer.IsRunning)
                    {
                        ConfigureRelayFromSettings();
                    }
                    UpdateActiveDnsState();
                    SetStatus($"Обновлены IP ({count}): {string.Join(", ", names)}");
                }
                else
                {
                    SetStatus("Все IP-адреса актуальны");
                }
            }
            finally
            {
                RefreshIpsButton.IsEnabled = true;
            }
        }

        private void ResetIpOverrides_Click(object sender, RoutedEventArgs e)
        {
            int count = _vm.ResetIpOverrides();
            if (count > 0)
            {
                if (_relayServer.IsRunning)
                {
                    ConfigureRelayFromSettings();
                }
                UpdateActiveDnsState();
                SetStatus($"Сброшены переопределения IP ({count}) к заводским");
            }
            else
            {
                SetStatus("Переопределения IP не заданы");
            }
        }

        private void AdminButton_Click(object sender, RoutedEventArgs e)
        {
            if (NetworkDnsService.IsRunningAsAdministrator())
            {
                SetStatus("Уже запущено с правами администратора");
                return;
            }

            var app = Application.Current as App;
            bool wasTgRunning = _telegramProxy.IsRunning;
            app?.ReleaseSingleInstanceMutex();
            _relayServer.Stop();
            _telegramProxy.Stop();

            if (NetworkDnsService.RelaunchAsAdministrator())
            {
                ExitApplication(skipSplitDnsPrompt: true);
            }
            else
            {
                if (_vm.Settings.SplitDns.Enabled || NrptService.GetInventory().OwnedRules.Count > 0)
                {
                    _relayServer.Start(_relayResolver);
                }
                if (wasTgRunning)
                {
                    _telegramProxy.Start(_vm.Settings.TelegramProxy);
                }
                app?.TryReacquireSingleInstanceMutex();
                UpdateActiveDnsState();
                SetStatus("Повышение прав отменено", isError: true);
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilters();

        private void Category_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isInitializing)
            {
                ApplyFilters();
            }
        }

        private void DohSettingCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            _vm.Settings.EnableWindowsDoh = EnableDohCheck.IsChecked == true;
            _vm.Settings.StrictDohNoUdpFallback = StrictDohCheck.IsChecked == true;
            ProfileStorageService.Save(_vm.Settings);
            SetStatus("Настройка сохранена — примените профиль повторно для обновления DoH");
        }

        private void SettingCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            _vm.Settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
            ProfileStorageService.Save(_vm.Settings);
        }

        private void AutoStartCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            bool enable = AutoStartCheck.IsChecked == true;
            if (!ProfileStorageService.SetAutoStart(enable))
            {
                _isInitializing = true;
                AutoStartCheck.IsChecked = !enable;
                _isInitializing = false;
                SetStatus("Не удалось изменить автозапуск в реестре", isError: true);
                return;
            }

            _vm.Settings.AutoStartWithWindows = enable;
            ProfileStorageService.Save(_vm.Settings);
            SetStatus(enable ? "Автозапуск включён" : "Автозапуск отключён");
        }

        private void ShowVirtualCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            _vm.Settings.ShowVirtualAdapters = ShowVirtualCheck.IsChecked == true;
            ProfileStorageService.Save(_vm.Settings);
            RefreshAdapters();
        }

        private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is DnsProfile profile)
            {
                _vm.ToggleFavorite(profile);
                UpdateCategoryCounts();
                UpdateActiveDnsState();
                if (CatFavorites.IsChecked == true)
                {
                    ApplyFilters();
                }
            }
        }

        private void CopyText_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string text && !string.IsNullOrWhiteSpace(text))
            {
                SetStatus(TrySetClipboardText(text)
                    ? $"Скопировано: {text}"
                    : "Буфер обмена занят другим приложением",
                    isError: false);
            }
        }

        private async void TestProfile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is DnsProfile profile)
            {
                await DnsWireClient.TestProfileAsync(profile);
                if (_vm.SortByPing)
                {
                    ApplyFilters();
                }
            }
        }

        private async void ApplyProfile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is DnsProfile profile)
            {
                await ApplyProfileAsync(profile);
            }
        }

        private async void ProfileCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2 && (sender as FrameworkElement)?.DataContext is DnsProfile profile)
            {
                await ApplyProfileAsync(profile);
            }
        }

        // ==================== ROW CONTEXT MENU ====================

        private static DnsProfile? GetProfileFromContextMenuItem(object sender)
        {
            if (sender is MenuItem item &&
                item.Parent is ContextMenu cm &&
                cm.PlacementTarget is FrameworkElement fe &&
                fe.DataContext is DnsProfile profile)
            {
                return profile;
            }
            return null;
        }

        private void RowContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu cm ||
                cm.PlacementTarget is not FrameworkElement fe ||
                fe.DataContext is not DnsProfile profile)
            {
                return;
            }

            foreach (var item in cm.Items.OfType<MenuItem>())
            {
                switch (item.Name)
                {
                    case "CtxCopySecondary":
                        item.IsEnabled = profile.HasSecondaryIpv4;
                        break;
                    case "CtxCopyDoh":
                        item.IsEnabled = profile.HasDoh;
                        break;
                    case "CtxCopyDot":
                        item.IsEnabled = profile.HasDot;
                        break;
                    case "CtxOpenWebsite":
                        item.IsEnabled = profile.HasWebsiteUrl;
                        break;
                }
            }
        }

        private async void CtxApply_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile)
            {
                await ApplyProfileAsync(profile);
            }
        }

        private void CtxUseForSplitDns_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is not DnsProfile profile)
            {
                return;
            }

            _isInitializing = true;
            _vm.Settings.SplitDns.UpstreamMode = SplitUpstreamMode.SingleProfile;
            _vm.Settings.SplitDns.SingleProfileId = profile.Id;
            RefreshSplitSingleComboItems();
            SplitModeSingle.IsChecked = true;
            SplitModeAutoPool.IsChecked = false;
            SplitPoolPanel.Visibility = Visibility.Collapsed;
            SplitSingleProfileCombo.IsEnabled = true;
            _isInitializing = false;

            ProfileStorageService.Save(_vm.Settings);
            CatSplitDns.IsChecked = true;

            if (_vm.Settings.SplitDns.Enabled || NrptService.GetInventory().OwnedRules.Count > 0)
            {
                ConfigureRelayFromSettings();
                _ = NetworkDnsService.FlushDnsCacheAsync();
                SetStatus($"Источник Split-DNS переключён на {profile.Name}");
                UpdateActiveDnsState();
            }
            else
            {
                SetStatus($"Выбран {profile.Name} для Split-DNS — нажмите «Включить»");
            }
        }

        private async void CtxTest_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile)
            {
                await DnsWireClient.TestProfileAsync(profile);
                if (_vm.SortByPing)
                {
                    ApplyFilters();
                }
            }
        }

        private void CtxCopyPrimary_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && !string.IsNullOrWhiteSpace(profile.PrimaryIpv4))
            {
                SetStatus(TrySetClipboardText(profile.PrimaryIpv4)
                    ? $"Скопировано: {profile.PrimaryIpv4}"
                    : "Буфер обмена занят другим приложением");
            }
        }

        private void CtxCopySecondary_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasSecondaryIpv4)
            {
                SetStatus(TrySetClipboardText(profile.SecondaryIpv4)
                    ? $"Скопировано: {profile.SecondaryIpv4}"
                    : "Буфер обмена занят другим приложением");
            }
        }

        private void CtxCopyDoh_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasDoh)
            {
                SetStatus(TrySetClipboardText(profile.DohUrl)
                    ? $"Скопировано: {profile.DohUrl}"
                    : "Буфер обмена занят другим приложением");
            }
        }

        private void CtxCopyDot_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasDot)
            {
                SetStatus(TrySetClipboardText(profile.DotHost)
                    ? $"Скопировано: {profile.DotHost}"
                    : "Буфер обмена занят другим приложением");
            }
        }

        private void CtxClone_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is not DnsProfile profile)
            {
                return;
            }

            var dlg = new EditProfileDialog(profile, isClone: true) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultProfile != null)
            {
                _vm.AddCustomProfile(dlg.ResultProfile);
                RefreshSplitSingleComboItems();
                UpdateCategoryCounts();
                ApplyFilters();
                UpdateActiveDnsState();
                SetStatus($"Клонирован {dlg.ResultProfile.Name}");
            }
        }

        private void CtxOpenWebsite_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasWebsiteUrl)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(profile.WebsiteUrl) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    SetStatus($"Не удалось открыть ссылку: {ex.Message}", isError: true);
                }
            }
        }

        // ==================== CUSTOM PROFILES & IO ====================

        private void AddProfile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new EditProfileDialog { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultProfile != null)
            {
                _vm.AddCustomProfile(dlg.ResultProfile);
                RefreshSplitSingleComboItems();
                UpdateCategoryCounts();
                ApplyFilters();
                UpdateActiveDnsState();
                SetStatus($"Добавлен {dlg.ResultProfile.Name}");
            }
        }

        private void EditCustomProfile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not DnsProfile profile)
            {
                return;
            }

            var dlg = new EditProfileDialog(profile) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultProfile != null)
            {
                _vm.UpdateCustomProfile(profile, dlg.ResultProfile);
                RefreshSplitSingleComboItems();
                UpdateCategoryCounts();
                ApplyFilters();
                UpdateActiveDnsState();
                SetStatus($"Обновлён {dlg.ResultProfile.Name}");
            }
        }

        private void DeleteCustomProfile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not DnsProfile profile)
            {
                return;
            }

            var answer = MessageBox.Show(
                $"Удалить профиль «{profile.Name}»?",
                "Подтверждение",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer == MessageBoxResult.Yes)
            {
                _vm.DeleteCustomProfile(profile);
                RefreshSplitSingleComboItems();
                UpdateCategoryCounts();
                ApplyFilters();
                UpdateActiveDnsState();
                SetStatus($"Удалён {profile.Name}");
            }
        }

        private void ImportProfiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "JSON файлы (*.json)|*.json|Все файлы (*.*)|*.*",
                Title = "Импорт DNS-профилей"
            };

            if (dlg.ShowDialog() == true)
            {
                try
                {
                    var imported = ProfileStorageService.ImportProfiles(dlg.FileName);
                    int added = _vm.ImportCustomProfiles(imported);
                    RefreshSplitSingleComboItems();
                    UpdateCategoryCounts();
                    ApplyFilters();
                    UpdateActiveDnsState();
                    SetStatus($"Импортировано: {added}");
                }
                catch (Exception ex)
                {
                    SetStatus($"Ошибка импорта: {ex.Message}", isError: true);
                }
            }
        }

        private void ExportProfiles_Click(object sender, RoutedEventArgs e)
        {
            var custom = _vm.AllProfiles.Where(p => p.IsCustom).ToList();
            if (custom.Count == 0)
            {
                SetStatus("Нет пользовательских профилей для экспорта", isError: true);
                return;
            }

            var dlg = new SaveFileDialog
            {
                Filter = "JSON файлы (*.json)|*.json",
                FileName = "custom-dns-profiles.json",
                Title = "Экспорт пользовательских DNS-профилей"
            };

            if (dlg.ShowDialog() == true)
            {
                try
                {
                    ProfileStorageService.ExportProfiles(dlg.FileName, custom);
                    SetStatus($"Экспортировано: {custom.Count}");
                }
                catch (Exception ex)
                {
                    SetStatus($"Ошибка экспорта: {ex.Message}", isError: true);
                }
            }
        }

        private async void CheckAi_Click(object sender, RoutedEventArgs e)
        {
            CheckAiButton.IsEnabled = false;
            AiDiagResultText.Text = "Проверка системного DNS...";

            try
            {
                var items = await DnsWireClient.CheckSystemAiResolutionAsync();
                AiDiagResultText.Text = string.Join("  |  ", items.Select(i =>
                    i.Success
                        ? $"{i.Domain}: {i.Addresses.FirstOrDefault()} ({i.LatencyMs}ms)"
                        : $"{i.Domain}: ERR"));
            }
            finally
            {
                CheckAiButton.IsEnabled = true;
            }
        }

        private void AiDiagResultText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(AiDiagResultText.Text))
            {
                SetStatus(TrySetClipboardText(AiDiagResultText.Text)
                    ? "Результат диагностики ИИ скопирован"
                    : "Буфер обмена занят другим приложением");
            }
        }

        // ==================== GITHUB AUTO-UPDATER ====================

        private async Task CheckForUpdateInBackgroundAsync()
        {
            try
            {
                await Task.Delay(1500);
                var update = await UpdateService.CheckForUpdateAsync();
                if (update == null)
                {
                    return;
                }

                _pendingUpdate = update;
                UpdateButton.Content = $"Обновить до {update.TagName}?";
                UpdateButton.ToolTip = $"Доступна новая версия {update.TagName}. Нажмите, чтобы скачать и установить.";
                UpdateButton.Visibility = Visibility.Visible;
            }
            catch
            {
                // Silent background check
            }
        }

        private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingUpdate == null)
            {
                return;
            }

            var answer = MessageBox.Show(
                $"Доступна новая версия {_pendingUpdate.TagName} (установлена {UpdateService.GetCurrentVersionDisplay()}).\n\nСкачать и установить обновление с GitHub?",
                "Обновление QuickDnsSwitcher",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            UpdateButton.IsEnabled = false;
            UpdateButton.Content = "Загрузка...";
            SetStatus($"Скачиваю {_pendingUpdate.TagName}...");

            var progress = new Progress<int>(pct =>
            {
                UpdateButton.Content = $"Загрузка {pct}%";
            });

            bool wasTgRunning = _telegramProxy.IsRunning;
            _relayServer.Stop();
            _telegramProxy.Stop();
            var (ok, shouldExit, msg) = await UpdateService.DownloadAndInstallUpdateAsync(_pendingUpdate, progress);
            SetStatus(msg, isError: !ok);

            if (ok && shouldExit)
            {
                (Application.Current as App)?.ReleaseSingleInstanceMutex();
                ExitApplication(skipSplitDnsPrompt: true);
                return;
            }

            if (_vm.Settings.SplitDns.Enabled || NrptService.GetInventory().OwnedRules.Count > 0)
            {
                _relayServer.Start(_relayResolver);
            }
            if (wasTgRunning)
            {
                _telegramProxy.Start(_vm.Settings.TelegramProxy);
            }
            UpdateActiveDnsState();

            UpdateButton.Content = $"Обновить до {_pendingUpdate.TagName}?";
            UpdateButton.IsEnabled = true;
        }

        // ==================== SPLIT-DNS & LOCAL RELAY ====================

        private void InitializeSplitDnsOnStartup()
        {
            SplitServicesControl.ItemsSource = _vm.SplitServices;
            SplitPoolProvidersControl.ItemsSource = _vm.SplitPoolProviders;

            var split = _vm.Settings.SplitDns;
            bool isAutoPool = split.UpstreamMode == SplitUpstreamMode.AutoPool;
            SplitModeAutoPool.IsChecked = isAutoPool;
            SplitModeSingle.IsChecked = !isAutoPool;
            SplitPoolPanel.Visibility = isAutoPool ? Visibility.Visible : Visibility.Collapsed;
            SplitSingleProfileCombo.IsEnabled = !isAutoPool;
            SplitSuppressIpv6Check.IsChecked = split.SuppressIpv6AndHttpsRecords;
            SplitVerifyLivenessCheck.IsChecked = split.VerifyTcp443Liveness;
            SplitTakeOverWebCheck.IsChecked = split.TakeOverConflictingWebRules;
            SplitCustomDomainsBox.Text = string.Join(Environment.NewLine, split.CustomDomains ?? new List<string>());

            RefreshSplitSingleComboItems();
            ConfigureRelayFromSettings();

            var inventory = NrptService.GetInventory();
            if (split.Enabled || inventory.OwnedRules.Count > 0)
            {
                string? existingIp = inventory.OwnedRules
                    .Select(r => r.GenericDnsServers)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

                if (_relayServer.Start(_relayResolver, existingIp))
                {
                    if (!split.Enabled && inventory.OwnedRules.Count > 0)
                    {
                        split.Enabled = true;
                        ProfileStorageService.Save(_vm.Settings);
                    }
                    else if (split.Enabled && inventory.OwnedRules.Count == 0 && NetworkDnsService.IsRunningAsAdministrator())
                    {
                        var plan = NrptService.BuildCompatibilityPlan(inventory, _vm.CollectRequestedSplitNamespaces(), split.TakeOverConflictingWebRules);
                        if (plan.PlannedNamespaces.Count > 0)
                        {
                            _ = SyncStartupNrptRulesAsync(plan.PlannedNamespaces, _relayServer.ListenIp!, plan.ForeignRulesToTakeOver);
                        }
                    }
                    else if (inventory.OwnedRules.Count > 0 &&
                             !string.IsNullOrWhiteSpace(existingIp) &&
                             !string.Equals(existingIp, _relayServer.ListenIp, StringComparison.Ordinal) &&
                             NetworkDnsService.IsRunningAsAdministrator())
                    {
                        var plan = NrptService.BuildCompatibilityPlan(inventory, _vm.CollectRequestedSplitNamespaces(), split.TakeOverConflictingWebRules);
                        if (plan.PlannedNamespaces.Count > 0)
                        {
                            _ = SyncStartupNrptRulesAsync(plan.PlannedNamespaces, _relayServer.ListenIp!, plan.ForeignRulesToTakeOver);
                        }
                    }
                }
                else
                {
                    SetStatus(_relayServer.LastError ?? "Не удалось запустить локальный DNS-релей", isError: true);
                }
            }
        }

        private async Task SyncStartupNrptRulesAsync(
            IReadOnlyList<string> namespaces,
            string listenIp,
            IReadOnlyList<NrptRuleInfo> takeOver)
        {
            var (ok, msg) = await NrptService.ApplyRulesAsync(namespaces, listenIp, takeOver).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                UpdateActiveDnsState();
                if (!ok)
                {
                    SetStatus(msg, isError: true);
                }
            });
        }

        private void RefreshSplitSingleComboItems()
        {
            var candidates = _vm.GetAllSplitUpstreamCandidates();
            SplitSingleProfileCombo.ItemsSource = candidates;

            string? targetId = _vm.Settings.SplitDns.SingleProfileId;
            var selected = candidates.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase))
                           ?? candidates.FirstOrDefault();
            SplitSingleProfileCombo.SelectedItem = selected;
            if (selected != null)
            {
                _vm.Settings.SplitDns.SingleProfileId = selected.Id;
            }
        }

        private void ConfigureRelayFromSettings()
        {
            var split = _vm.Settings.SplitDns;
            _relayResolver.Configure(
                split.UpstreamMode,
                _vm.GetActiveSplitPoolProfiles(),
                _vm.GetSelectedSingleSplitProfile(),
                split.SuppressIpv6AndHttpsRecords,
                split.VerifyTcp443Liveness,
                split.PreferSubstitutedOverPassthrough);
            SyncTelegramEdgeCandidatesToRelay();
        }

        private void SyncTelegramEdgeCandidatesToRelay()
        {
            var redirects = TelegramProxyService.ParseDcRedirects(_vm.Settings.TelegramProxy?.DcRedirects);
            var ips = new List<System.Net.IPAddress>();
            foreach (string rawIp in redirects.Values)
            {
                if (System.Net.IPAddress.TryParse(rawIp, out var ip))
                {
                    ips.Add(ip);
                }
            }
            _relayResolver.SetTelegramEdgeCandidates(ips);
        }

        private void PersistSplitControlsToSettings(bool validateCustomDomains)
        {
            var split = _vm.Settings.SplitDns;
            split.UpstreamMode = SplitModeSingle.IsChecked == true ? SplitUpstreamMode.SingleProfile : SplitUpstreamMode.AutoPool;
            split.PoolProfileIds = _vm.SplitPoolProviders.Where(p => p.IsInPool).Select(p => p.Id).ToList();
            split.SingleProfileId = (SplitSingleProfileCombo.SelectedItem as DnsProfile)?.Id ?? split.SingleProfileId;
            split.EnabledServiceIds = _vm.SplitServices.Where(s => s.IsEnabled).Select(s => s.Id).ToList();
            split.SuppressIpv6AndHttpsRecords = SplitSuppressIpv6Check.IsChecked == true;
            split.VerifyTcp443Liveness = SplitVerifyLivenessCheck.IsChecked == true;
            split.TakeOverConflictingWebRules = SplitTakeOverWebCheck.IsChecked == true;

            var (validDomains, invalidLines) = MainViewModel.ParseCustomDomains(SplitCustomDomainsBox.Text);
            split.CustomDomains = validDomains;

            if (validateCustomDomains && invalidLines.Count > 0)
            {
                SetStatus($"Пропущены некорректные домены: {string.Join(", ", invalidLines)}", isError: true);
            }

            ProfileStorageService.Save(_vm.Settings);
        }

        private void UpdateSplitDnsUiState(NrptInventory? inventory = null)
        {
            if (SplitPanelStatusText == null)
            {
                return;
            }

            inventory ??= NrptService.GetInventory();
            bool hasOwnedNrpt = inventory.OwnedRules.Count > 0;
            bool relayRunning = _relayServer.IsRunning;
            bool fullyActive = hasOwnedNrpt && relayRunning;

            foreach (var item in _vm.SplitPoolProviders)
            {
                item.HealthText = _relayResolver.GetProviderHealthText(item.Id);
            }

            // Annotate any service overlapping with foreign NRPT rules (e.g. ANTIGRAVITY-BYPASS-RUSSIA).
            bool takeOverWeb = _vm.Settings.SplitDns.TakeOverConflictingWebRules;
            var conflictOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var takeOverOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var svc in _vm.SplitServices)
            {
                var plan = NrptService.BuildCompatibilityPlan(inventory, svc.Domains, takeOverWeb);
                foreach (var rule in plan.ForeignRulesToTakeOver)
                {
                    string owner = !string.IsNullOrWhiteSpace(rule.Comment)
                        ? rule.Comment
                        : (!string.IsNullOrWhiteSpace(rule.DisplayName) ? rule.DisplayName : rule.KeyName);
                    if (svc.IsEnabled)
                    {
                        takeOverOwners.Add(owner);
                    }
                }

                if (plan.SkippedConflicts.Count > 0)
                {
                    var owners = plan.SkippedConflicts.Select(c => c.OwnerLabel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    foreach (var o in owners)
                    {
                        conflictOwners.Add(o);
                    }
                    svc.HasForeignConflict = true;
                    svc.ForeignConflictNote = $"Перекрывается сторонним NRPT ({string.Join(", ", owners)}): пропущено правил {plan.SkippedConflicts.Count} из {svc.Domains.Count} (служебные домены не затрагиваются).";
                }
                else
                {
                    svc.HasForeignConflict = false;
                    svc.ForeignConflictNote = string.Empty;
                }
            }

            if (conflictOwners.Count > 0 && _vm.SplitServices.Any(s => s.IsEnabled && s.HasForeignConflict))
            {
                SplitConflictText.Text = $"Обнаружены сторонние правила NRPT ({string.Join(", ", conflictOwners)}) — совпадающие служебные домены не перезаписываются для сохранения совместимости.";
                SplitConflictText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                SplitConflictText.Visibility = Visibility.Visible;
            }
            else if (takeOverOwners.Count > 0)
            {
                SplitConflictText.Text = $"Веб-домены, занятые сторонним NRPT ({string.Join(", ", takeOverOwners)}), переводятся на QuickDnsSwitcher с автоматическим возвратом при выключении; служебные правила Antigravity не затрагиваются.";
                SplitConflictText.Foreground = new SolidColorBrush(Color.FromRgb(163, 163, 163));
                SplitConflictText.Visibility = Visibility.Visible;
            }
            else if (inventory.GroupPolicyPresent)
            {
                SplitConflictText.Text = "Обнаружены правила NRPT из групповой политики Windows (GPO) — локальные правила могут игнорироваться системой.";
                SplitConflictText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                SplitConflictText.Visibility = Visibility.Visible;
            }
            else
            {
                SplitConflictText.Visibility = Visibility.Collapsed;
            }

            if (fullyActive)
            {
                SplitPanelDot.Fill = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                SplitSidebarDot.Fill = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                SplitPanelStatusText.Text = $"Активен · {_relayServer.ListenIp}:{_relayServer.ListenPort} · {inventory.OwnedRules.Count} правил NRPT";
                SplitPanelStatusText.Foreground = new SolidColorBrush(Color.FromRgb(212, 212, 212));
                SplitApplyButton.Content = "Применить";
                SplitDisableButton.IsEnabled = true;
            }
            else if (hasOwnedNrpt && !relayRunning)
            {
                SplitPanelDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                SplitSidebarDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                SplitPanelStatusText.Text = $"NRPT активны ({inventory.OwnedRules.Count}), но локальный релей остановлен";
                SplitPanelStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                SplitApplyButton.Content = "Запустить";
                SplitDisableButton.IsEnabled = true;
            }
            else
            {
                SplitPanelDot.Fill = new SolidColorBrush(Color.FromRgb(102, 102, 102));
                SplitSidebarDot.Fill = new SolidColorBrush(Color.FromRgb(82, 82, 82));
                SplitPanelStatusText.Text = "Выключен · обычный DNS адаптера";
                SplitPanelStatusText.Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 154));
                SplitApplyButton.Content = "Включить";
                SplitDisableButton.IsEnabled = false;
            }

            UpdateSplitSidebarLabel();
        }

        private async Task ApplySplitDnsAsync()
        {
            if (!await _dnsOperationLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения текущей операции DNS...");
                return;
            }

            try
            {
                PersistSplitControlsToSettings(validateCustomDomains: true);
                var requestedNamespaces = _vm.CollectRequestedSplitNamespaces();
                if (requestedNamespaces.Count == 0)
                {
                    SetStatus("Выберите хотя бы один сервис или добавьте корректный домен", isError: true);
                    return;
                }

                if (_vm.Settings.SplitDns.UpstreamMode == SplitUpstreamMode.AutoPool)
                {
                    if (_vm.GetActiveSplitPoolProfiles().Count == 0)
                    {
                        SetStatus("Выберите хотя бы одного провайдера в пуле", isError: true);
                        return;
                    }
                }
                else if (_vm.GetSelectedSingleSplitProfile() == null)
                {
                    SetStatus("Выберите DNS-профиль для режима одного провайдера", isError: true);
                    return;
                }

                ConfigureRelayFromSettings();

                var inventoryBefore = NrptService.GetInventory();
                bool hadOwnedRulesBefore = inventoryBefore.OwnedRules.Count > 0;
                string? preferredIp = inventoryBefore.OwnedRules
                    .Select(r => r.GenericDnsServers)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

                if (!_relayServer.Start(_relayResolver, preferredIp) || string.IsNullOrWhiteSpace(_relayServer.ListenIp))
                {
                    SetStatus(_relayServer.LastError ?? "Не удалось запустить локальный DNS-релей", isError: true);
                    UpdateActiveDnsState();
                    return;
                }

                var plan = NrptService.BuildCompatibilityPlan(
                    inventoryBefore,
                    requestedNamespaces,
                    _vm.Settings.SplitDns.TakeOverConflictingWebRules);
                if (plan.PlannedNamespaces.Count == 0)
                {
                    if (!hadOwnedRulesBefore)
                    {
                        _relayServer.Stop();
                    }
                    SetStatus("Все выбранные домены уже управляются сторонними правилами NRPT или GPO", isError: true);
                    UpdateActiveDnsState();
                    return;
                }

                SetStatus($"Применяю Split-DNS ({plan.PlannedNamespaces.Count} правил NRPT -> {_relayServer.ListenIp})...");
                var (ok, msg) = await NrptService.ApplyRulesAsync(
                    plan.PlannedNamespaces,
                    _relayServer.ListenIp,
                    plan.ForeignRulesToTakeOver);

                if (!ok)
                {
                    if (!hadOwnedRulesBefore)
                    {
                        _relayServer.Stop();
                    }
                    SetStatus(msg, isError: true);
                    UpdateActiveDnsState();
                    return;
                }

                _vm.Settings.SplitDns.Enabled = true;
                ProfileStorageService.Save(_vm.Settings);

                var notes = new List<string>();
                if (plan.ForeignRulesToTakeOver.Count > 0)
                {
                    notes.Add($"перехвачено веб-правил (с откатом): {plan.ForeignRulesToTakeOver.Count}");
                }
                if (plan.SkippedConflicts.Count > 0)
                {
                    notes.Add($"пропущено защищённых/сторонних: {plan.SkippedConflicts.Count}");
                }
                string fullMsg = notes.Count > 0 ? $"{msg} ({string.Join(", ", notes)})" : msg;
                SetStatus(fullMsg);
                UpdateActiveDnsState();
            }
            finally
            {
                _dnsOperationLock.Release();
            }
        }

        private async Task DisableSplitDnsAsync()
        {
            if (!await _dnsOperationLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения текущей операции DNS...");
                return;
            }

            try
            {
                SetStatus("Отключаю Split-DNS...");
                var (ok, msg) = await NrptService.RemoveAllOwnedRulesAsync();
                if (!ok)
                {
                    SetStatus(msg, isError: true);
                    UpdateActiveDnsState();
                    return;
                }

                _relayServer.Stop();
                _vm.Settings.SplitDns.Enabled = false;
                ProfileStorageService.Save(_vm.Settings);

                foreach (var svc in _vm.SplitServices)
                {
                    svc.DiagStatusText = "—";
                    svc.DiagTooltip = string.Empty;
                    svc.DiagState = DnsTestState.Unknown;
                }

                SetStatus(msg);
                UpdateActiveDnsState();
            }
            finally
            {
                _dnsOperationLock.Release();
            }
        }

        private async Task ToggleSplitDnsFromTrayAsync()
        {
            var inventory = NrptService.GetInventory();
            if (_relayServer.IsRunning && inventory.OwnedRules.Count > 0)
            {
                await DisableSplitDnsAsync();
            }
            else
            {
                await ApplySplitDnsAsync();
            }
        }

        private async Task VerifySplitDnsAsync()
        {
            var enabled = _vm.SplitServices.Where(s => s.IsEnabled).ToList();
            if (enabled.Count == 0)
            {
                SetStatus("Отметьте хотя бы один сервис для проверки", isError: true);
                return;
            }

            SplitVerifyButton.IsEnabled = false;
            SetStatus($"Проверяю {enabled.Count} сервисов через системный DNS...");

            foreach (var svc in enabled)
            {
                svc.DiagStatusText = "...";
                svc.DiagState = DnsTestState.Unknown;
                svc.DiagTooltip = "Идёт проверка...";
            }

            try
            {
                string listenIp = _relayServer.ListenIp ?? LocalDnsRelayServer.LoopbackBindPool[0];
                var (relayHealthy, relayError, results) = await _relayResolver.VerifyServicesAsync(
                    listenIp,
                    enabled.Select(s => s.Group).ToList());

                var byId = enabled.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
                foreach (var r in results)
                {
                    if (byId.TryGetValue(r.ServiceId, out var item))
                    {
                        item.DiagStatusText = r.StatusText;
                        item.DiagTooltip = r.DetailText;
                        item.DiagState = r.State;
                    }
                }

                int okCount = results.Count(r => r.Success);
                if (!_relayServer.IsRunning || !relayHealthy)
                {
                    SetStatus(
                        $"Релей: {(string.IsNullOrWhiteSpace(relayError) ? "не запущен" : relayError)} · Доступно сервисов: {okCount}/{results.Count}",
                        isError: !relayHealthy);
                }
                else
                {
                    SetStatus($"Проверка Split-DNS: релей OK · доступно {okCount} из {results.Count} сервисов");
                }

                UpdateSplitDnsUiState();
            }
            finally
            {
                SplitVerifyButton.IsEnabled = true;
            }
        }

        private void RefreshSplitRelayLogUi()
        {
            if (!_isRelayLogExpanded || SplitRelayLogBox == null)
            {
                return;
            }

            var logs = _relayResolver.GetRecentLogs();
            if (logs.Count == 0)
            {
                SplitRelayLogBox.Text = "Журнал пуст — запросы появятся после включения Split-DNS и обращения к выбранным сервисам.";
                return;
            }

            SplitRelayLogBox.Text = string.Join(Environment.NewLine, logs.Select(l =>
            {
                string verdictTag = l.Verdict switch
                {
                    RelayVerdict.Substituted => "PROXY",
                    RelayVerdict.Passthrough => "DIRECT",
                    RelayVerdict.Rejected => "REJECT",
                    _ => "OK"
                };
                return $"[{l.Timestamp:HH:mm:ss}] {l.Domain,-34} -> {l.ResultSummary,-17} ({l.ProviderName} · {verdictTag} · {l.LatencyMs}ms)";
            }));
        }

        private async void SplitApply_Click(object sender, RoutedEventArgs e) => await ApplySplitDnsAsync();

        private async void SplitDisable_Click(object sender, RoutedEventArgs e) => await DisableSplitDnsAsync();

        private async void SplitVerify_Click(object sender, RoutedEventArgs e) => await VerifySplitDnsAsync();

        private void SplitUpstreamMode_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            bool isAuto = SplitModeAutoPool.IsChecked == true;
            SplitPoolPanel.Visibility = isAuto ? Visibility.Visible : Visibility.Collapsed;
            SplitSingleProfileCombo.IsEnabled = !isAuto;
            PersistSplitControlsToSettings(validateCustomDomains: false);
            ConfigureRelayFromSettings();
            if (_relayServer.IsRunning)
            {
                _ = NetworkDnsService.FlushDnsCacheAsync();
            }
        }

        private void SplitSingleProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            PersistSplitControlsToSettings(validateCustomDomains: false);
            ConfigureRelayFromSettings();
            if (_relayServer.IsRunning)
            {
                _ = NetworkDnsService.FlushDnsCacheAsync();
            }
        }

        private void SplitOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            PersistSplitControlsToSettings(validateCustomDomains: false);
            ConfigureRelayFromSettings();
            UpdateSplitSidebarLabel();
            UpdateSplitDnsUiState();
        }

        private void SplitSelectAllServices_Click(object sender, RoutedEventArgs e)
        {
            _isInitializing = true;
            foreach (var svc in _vm.SplitServices)
            {
                svc.IsEnabled = true;
            }
            _isInitializing = false;
            PersistSplitControlsToSettings(validateCustomDomains: false);
            UpdateSplitSidebarLabel();
            UpdateSplitDnsUiState();
        }

        private void SplitClearAllServices_Click(object sender, RoutedEventArgs e)
        {
            _isInitializing = true;
            foreach (var svc in _vm.SplitServices)
            {
                svc.IsEnabled = false;
            }
            _isInitializing = false;
            PersistSplitControlsToSettings(validateCustomDomains: false);
            UpdateSplitSidebarLabel();
            UpdateSplitDnsUiState();
        }

        private void SplitCustomDomainsBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }

            PersistSplitControlsToSettings(validateCustomDomains: true);
        }

        private void SplitToggleLog_Click(object sender, RoutedEventArgs e)
        {
            _isRelayLogExpanded = !_isRelayLogExpanded;
            SplitRelayLogBox.Visibility = _isRelayLogExpanded ? Visibility.Visible : Visibility.Collapsed;
            SplitToggleLogButton.Content = _isRelayLogExpanded ? "Скрыть журнал" : "Журнал релея";
            RefreshSplitRelayLogUi();
        }

        private void SplitClearRelayCache_Click(object sender, RoutedEventArgs e)
        {
            _relayResolver.ClearCache();
            UpdateSplitDnsUiState();
            SetStatus("Кэш локального DNS-релея очищен");
        }

        // ==================== ZAPRET (DPI BYPASS) ====================

        private void InitializeZapretOnStartup()
        {
            _isUpdatingZapretControls = true;
            try
            {
                ZapretGameFilterModeCombo.DisplayMemberPath = "Label";
                ZapretGameFilterModeCombo.ItemsSource = new[]
                {
                    new ZapretChoice<ZapretGameFilterMode>(ZapretGameFilterMode.Disabled, "Выкл (12)"),
                    new ZapretChoice<ZapretGameFilterMode>(ZapretGameFilterMode.All, "TCP и UDP"),
                    new ZapretChoice<ZapretGameFilterMode>(ZapretGameFilterMode.Tcp, "Только TCP"),
                    new ZapretChoice<ZapretGameFilterMode>(ZapretGameFilterMode.Udp, "Только UDP")
                };

                ZapretIpsetModeCombo.DisplayMemberPath = "Label";
                ZapretIpsetModeCombo.ItemsSource = new[]
                {
                    new ZapretChoice<ZapretIpsetMode>(ZapretIpsetMode.Loaded, "Загружен (список IP)"),
                    new ZapretChoice<ZapretIpsetMode>(ZapretIpsetMode.None, "Отключён (none)"),
                    new ZapretChoice<ZapretIpsetMode>(ZapretIpsetMode.Any, "Любые IP (any)")
                };

                ZapretYoutubeWsCombo.DisplayMemberPath = "Label";
                ZapretYoutubeWsCombo.ItemsSource = new[]
                {
                    new ZapretChoice<ZapretYoutubeWsMode>(ZapretYoutubeWsMode.Disabled, "Выкл (disabled)"),
                    new ZapretChoice<ZapretYoutubeWsMode>(ZapretYoutubeWsMode.WsFake, "ws-fake"),
                    new ZapretChoice<ZapretYoutubeWsMode>(ZapretYoutubeWsMode.WsDisorder, "ws-disorder (рек.)"),
                    new ZapretChoice<ZapretYoutubeWsMode>(ZapretYoutubeWsMode.WsDisorder2, "ws-disorder2")
                };

                ZapretUserListCombo.DisplayMemberPath = "Label";
                ZapretUserListCombo.ItemsSource = new[]
                {
                    new ZapretChoice<string>("list-general-user.txt", "Доп. домены (list-general-user.txt)"),
                    new ZapretChoice<string>("list-exclude-user.txt", "Исключения доменов (list-exclude-user.txt)"),
                    new ZapretChoice<string>("ipset-exclude-user.txt", "Исключения IP (ipset-exclude-user.txt)")
                };
                ZapretUserListCombo.SelectedIndex = 0;
                ZapretAppBundleUpdateCheck.IsChecked = _vm.Settings.Zapret.AutoCheckBundleUpdates;
            }
            finally
            {
                _isUpdatingZapretControls = false;
            }

            RefreshZapretFullState();

            if (_zapretStatus.IsInstalled &&
                _vm.Settings.Zapret.AutoStartStandalone &&
                !_zapretStatus.IsActive &&
                ZapretService.QueryServiceState("zapret") == ZapretServiceState.NotInstalled &&
                !string.IsNullOrWhiteSpace(_vm.Settings.Zapret.SelectedStrategyFile))
            {
                _ = StartZapretAutoAsync(_zapretStatus.ActiveDirectory, _vm.Settings.Zapret.SelectedStrategyFile);
            }
        }

        private async Task StartZapretAutoAsync(string dir, string strategyFile)
        {
            await _zapretOpLock.WaitAsync();
            try
            {
                await _zapretService.StartStandaloneAsync(dir, strategyFile);
                RefreshZapretFullState();
                UpdateActiveDnsState();
            }
            finally
            {
                _zapretOpLock.Release();
            }
        }

        private void RefreshZapretFullState()
        {
            if (ZapretControlCard == null)
            {
                return;
            }

            _zapretStatus = _zapretService.GetRuntimeStatus(_vm.Settings.Zapret);
            _zapretStrategies = _zapretStatus.IsInstalled
                ? ZapretService.GetStrategies(_zapretStatus.ActiveDirectory)
                : new List<ZapretStrategyInfo>();

            _isUpdatingZapretControls = true;
            try
            {
                ZapretStrategyCombo.ItemsSource = _zapretStrategies;
                if (_zapretStrategies.Count > 0)
                {
                    string targetFile = _vm.Settings.Zapret.SelectedStrategyFile;
                    if (_zapretStatus.IsServiceRunning && !string.IsNullOrWhiteSpace(_zapretStatus.InstalledServiceStrategy))
                    {
                        var svcMatch = _zapretStrategies.FirstOrDefault(s =>
                            string.Equals(s.DisplayName, _zapretStatus.InstalledServiceStrategy, StringComparison.OrdinalIgnoreCase));
                        if (svcMatch != null)
                        {
                            targetFile = svcMatch.FileName;
                        }
                    }

                    var selected = _zapretStrategies.FirstOrDefault(s =>
                        string.Equals(s.FileName, targetFile, StringComparison.OrdinalIgnoreCase))
                        ?? _zapretStrategies[0];
                    ZapretStrategyCombo.SelectedItem = selected;
                    _vm.Settings.Zapret.SelectedStrategyFile = selected.FileName;
                }

                if (_zapretStatus.IsInstalled)
                {
                    string dir = _zapretStatus.ActiveDirectory;
                    ZapretService.EnsureUserListsExist(dir);

                    var gf = ZapretService.GetGameFilterConfig(dir);
                    SelectZapretChoice(ZapretGameFilterModeCombo, gf.Mode);
                    ZapretGameFilterTcpBox.Text = gf.TcpRange;
                    ZapretGameFilterUdpBox.Text = gf.UdpRange;

                    var ipsetMode = ZapretService.GetIpsetMode(dir);
                    SelectZapretChoice(ZapretIpsetModeCombo, ipsetMode);

                    var ytMode = ZapretService.GetYoutubeWsMode(dir);
                    SelectZapretChoice(ZapretYoutubeWsCombo, ytMode);

                    ZapretAutoUpdateFlagCheck.IsChecked = ZapretService.GetCheckUpdatesFlag(dir);

                    var fakes = ZapretService.GetActiveFakesInfo(dir);
                    ZapretDiscordFakeCombo.ItemsSource = fakes.AvailableFakes;
                    ZapretGameFakeCombo.ItemsSource = fakes.AvailableFakes;
                    ZapretDiscordFakeCombo.SelectedItem = fakes.AvailableFakes.FirstOrDefault(f =>
                        string.Equals(f, fakes.CurrentDiscordFake, StringComparison.OrdinalIgnoreCase));
                    ZapretGameFakeCombo.SelectedItem = fakes.AvailableFakes.FirstOrDefault(f =>
                        string.Equals(f, fakes.CurrentGameFake, StringComparison.OrdinalIgnoreCase));

                    LoadSelectedUserListToEditor();
                }
            }
            finally
            {
                _isUpdatingZapretControls = false;
            }

            UpdateZapretUiState(_zapretStatus);
        }

        private static void SelectZapretChoice<T>(ComboBox combo, T value)
        {
            if (combo.ItemsSource is System.Collections.IEnumerable items)
            {
                foreach (var item in items)
                {
                    if (item is ZapretChoice<T> c && EqualityComparer<T>.Default.Equals(c.Value, value))
                    {
                        combo.SelectedItem = item;
                        return;
                    }
                }
            }
        }

        private void UpdateZapretUiState(ZapretRuntimeStatus status)
        {
            if (ZapretPanelDot == null || ZapretSidebarDot == null)
            {
                return;
            }

            bool isActive = status.IsActive;
            bool isWarning = status.ZapretServiceState == ZapretServiceState.StopPending ||
                             (status.IsInstalled && !status.HasWinDivertSys);

            Brush dotBrush = isActive
                ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                : (isWarning ? new SolidColorBrush(Color.FromRgb(245, 158, 11)) : new SolidColorBrush(Color.FromRgb(102, 102, 102)));

            ZapretPanelDot.Fill = dotBrush;
            ZapretSidebarDot.Fill = isActive
                ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                : (isWarning ? new SolidColorBrush(Color.FromRgb(245, 158, 11)) : new SolidColorBrush(Color.FromRgb(82, 82, 82)));

            CatZapretText.Text = isActive ? "Zapret (Вкл)" : "Zapret (DPI)";

            if (!status.IsInstalled)
            {
                ZapretSetupCard.Visibility = Visibility.Visible;
                ZapretControlCard.IsEnabled = false;
                ZapretSettingsPanel.IsEnabled = false;
                ZapretListsPanel.IsEnabled = false;
                ZapretDiagPanel.IsEnabled = true;
                ZapretTestsPanel.IsEnabled = false;
                ZapretVersionTag.Text = string.Empty;
                ZapretFolderLabel.Text = string.Empty;
                ZapretPanelStatusText.Text = status.DetectedExternalDirectory != null
                    ? $"Обнаружен установленный Zapret: {status.DetectedExternalDirectory}"
                    : "Не установлен — скачайте с GitHub или выберите папку";
            }
            else
            {
                ZapretControlCard.IsEnabled = true;
                ZapretSettingsPanel.IsEnabled = true;
                ZapretListsPanel.IsEnabled = true;
                ZapretDiagPanel.IsEnabled = true;
                ZapretTestsPanel.IsEnabled = true;
                ZapretVersionTag.Text = string.IsNullOrWhiteSpace(status.LocalVersion) ? string.Empty : $"v{status.LocalVersion}";
                ZapretFolderLabel.Text = status.ActiveDirectory;
                ZapretPanelStatusText.Text = status.ModeSummary;

                if (!string.IsNullOrWhiteSpace(status.DetectedExternalDirectory))
                {
                    ZapretSetupCard.Visibility = Visibility.Visible;
                    ZapretSetupTitleText.Text = "Обнаружен другой каталог Zapret";
                    ZapretSetupSubtitleText.Text = $"В системе активен или установлен Zapret по пути: {status.DetectedExternalDirectory}";
                    ZapretAttachExternalButton.Content = "Подключить его";
                    ZapretAttachExternalButton.Visibility = Visibility.Visible;
                }
                else
                {
                    ZapretSetupCard.Visibility = Visibility.Collapsed;
                }
            }

            if (!status.IsInstalled && !string.IsNullOrWhiteSpace(status.DetectedExternalDirectory))
            {
                ZapretSetupTitleText.Text = "Обнаружен Zapret в системе";
                ZapretSetupSubtitleText.Text = $"Найден действующий Zapret по пути: {status.DetectedExternalDirectory}. Подключите его или скачайте отдельную копию.";
                ZapretAttachExternalButton.Content = $"Подключить ({Path.GetFileName(status.DetectedExternalDirectory)})";
                ZapretAttachExternalButton.Visibility = Visibility.Visible;
            }
            else if (!status.IsInstalled)
            {
                ZapretSetupTitleText.Text = "Zapret не установлен";
                ZapretSetupSubtitleText.Text = "Скачайте официальный пакет Flowseal/zapret-discord-youtube с GitHub или выберите существующую папку.";
                ZapretAttachExternalButton.Visibility = Visibility.Collapsed;
            }

            ZapretToggleButton.Content = isActive ? "Остановить" : "Запустить";
            ZapretServiceInstallButton.Content = status.ZapretServiceState == ZapretServiceState.NotInstalled
                ? "Установить службу"
                : "Переустановить службу";
            ZapretServiceRemoveButton.IsEnabled =
                status.ZapretServiceState != ZapretServiceState.NotInstalled ||
                status.WinDivertState != ZapretServiceState.NotInstalled ||
                status.IsWinwsRunning;
        }

        private void LoadSelectedUserListToEditor()
        {
            if (!_zapretStatus.IsInstalled || ZapretUserListCombo.SelectedItem is not ZapretChoice<string> choice)
            {
                return;
            }

            ZapretUserListEditorBox.Text = ZapretService.ReadUserList(_zapretStatus.ActiveDirectory, choice.Value);
        }

        private void ZapretInnerTab_Changed(object sender, RoutedEventArgs e)
        {
            if (ZapretSettingsPanel == null || ZapretListsPanel == null || ZapretDiagPanel == null || ZapretTestsPanel == null)
            {
                return;
            }

            ZapretSettingsPanel.Visibility = ZapretTabSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ZapretListsPanel.Visibility = ZapretTabLists.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ZapretDiagPanel.Visibility = ZapretTabDiag.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ZapretTestsPanel.Visibility = ZapretTabTests.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ZapretAttachExternal_Click(object sender, RoutedEventArgs e)
        {
            string? detected = _zapretStatus.DetectedExternalDirectory;
            if (string.IsNullOrWhiteSpace(detected) || !ZapretBundleService.IsValidZapretDirectory(detected))
            {
                SetStatus("Внешняя папка Zapret больше недоступна", isError: true);
                return;
            }

            _vm.Settings.Zapret.CustomDirectory = detected;
            ProfileStorageService.Save(_vm.Settings);
            RefreshZapretFullState();
            UpdateActiveDnsState();
            SetStatus($"Подключена папка Zapret: {detected}");
        }

        private void ZapretBrowseFolder_Click(object sender, RoutedEventArgs e)
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Выберите папку с Zapret (v2: bin\\winws2.exe + lists + lua, или v1: bin\\winws.exe + lists и *.bat)",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false
            };

            if (!string.IsNullOrWhiteSpace(_zapretStatus.ActiveDirectory) && Directory.Exists(_zapretStatus.ActiveDirectory))
            {
                dlg.SelectedPath = _zapretStatus.ActiveDirectory;
            }

            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            {
                return;
            }

            if (!ZapretBundleService.IsValidZapretDirectory(dlg.SelectedPath))
            {
                SetStatus("Выбранная папка не похожа на Zapret (v2: bin\\winws2.exe + lists + lua, или v1: bin\\winws.exe + lists и *.bat)", isError: true);
                return;
            }

            _vm.Settings.Zapret.CustomDirectory = dlg.SelectedPath;
            ProfileStorageService.Save(_vm.Settings);
            RefreshZapretFullState();
            UpdateActiveDnsState();
            SetStatus($"Выбрана папка Zapret: {dlg.SelectedPath}");
        }

        private async void ZapretDownload_Click(object sender, RoutedEventArgs e)
        {
            if (!await _zapretOpLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения текущей операции Zapret...");
                return;
            }

            ZapretDownloadButton.IsEnabled = false;
            ZapretBundleUpdateButton.IsEnabled = false;
            try
            {
                string targetDir = _zapretStatus.IsInstalled
                    ? _zapretStatus.ActiveDirectory
                    : ZapretBundleService.DefaultManagedDirectory;

                bool wasServiceRunning = _zapretStatus.IsServiceRunning;
                bool wasStandaloneRunning = _zapretStatus.IsWinwsRunning && !wasServiceRunning;
                if (_zapretStatus.IsActive)
                {
                    SetStatus("Останавливаю активный Zapret перед обновлением файлов...");
                    if (wasServiceRunning)
                    {
                        await _zapretService.StopServiceOnlyAsync();
                    }
                    else
                    {
                        await _zapretService.StopStandaloneAsync();
                    }
                    await Task.Delay(500);
                }

                var progress = new Progress<string>(msg => SetStatus(msg));
                var (ok, msg, _) = await ZapretBundleService.DownloadAndInstallBundleAsync(targetDir, progress);
                if (ok)
                {
                    _pendingZapretUpdate = null;
                    ZapretBundleUpdateButton.Visibility = Visibility.Collapsed;
                    if (!string.Equals(targetDir, ZapretBundleService.DefaultManagedDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        _vm.Settings.Zapret.CustomDirectory = targetDir;
                    }
                    else
                    {
                        _vm.Settings.Zapret.CustomDirectory = string.Empty;
                    }
                    ProfileStorageService.Save(_vm.Settings);

                    if (wasServiceRunning)
                    {
                        await _zapretService.InstallOrReinstallServiceAsync(targetDir, _vm.Settings.Zapret.SelectedStrategyFile);
                    }
                    else if (wasStandaloneRunning)
                    {
                        await _zapretService.StartStandaloneAsync(targetDir, _vm.Settings.Zapret.SelectedStrategyFile);
                    }
                }

                RefreshZapretFullState();
                UpdateActiveDnsState();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                ZapretDownloadButton.IsEnabled = true;
                ZapretBundleUpdateButton.IsEnabled = true;
                _zapretOpLock.Release();
            }
        }

        private async Task CheckZapretBundleUpdateInBackgroundAsync()
        {
            try
            {
                if (!_vm.Settings.Zapret.AutoCheckBundleUpdates)
                {
                    return;
                }

                await Task.Delay(2500);
                string dir = ZapretBundleService.ResolveActiveDirectory(_vm.Settings.Zapret);
                if (string.IsNullOrWhiteSpace(dir))
                {
                    return;
                }

                var info = await ZapretBundleService.CheckForBundleUpdateAsync(dir);
                if (info != null && info.IsUpdateAvailable)
                {
                    _pendingZapretUpdate = info;
                    ZapretBundleUpdateButton.Content = $"Обновить до v{info.LatestVersion}";
                    ZapretBundleUpdateButton.Visibility = Visibility.Visible;
                }
            }
            catch
            {
                // Ignore silent update check failure.
            }
        }

        private async void ZapretCheckBundleUpdate_Click(object sender, RoutedEventArgs e)
        {
            ZapretCheckBundleUpdateButton.IsEnabled = false;
            SetStatus("Проверяю обновления Flowseal/zapret-discord-youtube...");
            try
            {
                var info = await ZapretBundleService.CheckForBundleUpdateAsync(_zapretStatus.ActiveDirectory);
                if (info == null)
                {
                    SetStatus("Не удалось получить информацию о релизах Zapret на GitHub", isError: true);
                    return;
                }

                if (info.IsUpdateAvailable)
                {
                    _pendingZapretUpdate = info;
                    ZapretBundleUpdateButton.Content = $"Обновить до v{info.LatestVersion}";
                    ZapretBundleUpdateButton.Visibility = Visibility.Visible;
                    SetStatus($"Доступна новая версия Zapret: v{info.LatestVersion} (установлена {info.LocalVersion})");
                }
                else
                {
                    ZapretBundleUpdateButton.Visibility = Visibility.Collapsed;
                    SetStatus($"Установлена актуальная версия Zapret v{info.LocalVersion}");
                }
            }
            finally
            {
                ZapretCheckBundleUpdateButton.IsEnabled = true;
            }
        }

        private async void ZapretToggle_Click(object sender, RoutedEventArgs e) => await ToggleZapretAsync();

        private async Task ToggleZapretFromTrayAsync() => await ToggleZapretAsync();

        private async Task ToggleZapretAsync()
        {
            if (!await _zapretOpLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения операции Zapret...");
                return;
            }

            try
            {
                var status = _zapretService.GetRuntimeStatus(_vm.Settings.Zapret);
                if (!status.IsInstalled)
                {
                    SetStatus("Zapret не установлен", isError: true);
                    return;
                }

                bool ok;
                string msg;

                if (status.IsActive)
                {
                    SetStatus("Останавливаю Zapret...");
                    if (status.IsServiceRunning)
                    {
                        (ok, msg) = await _zapretService.StopServiceOnlyAsync();
                    }
                    else
                    {
                        (ok, msg) = await _zapretService.StopStandaloneAsync();
                    }
                }
                else if (status.ZapretServiceState == ZapretServiceState.Stopped)
                {
                    SetStatus("Запускаю установленную службу zapret...");
                    (ok, msg) = await _zapretService.StartServiceAsync();
                }
                else
                {
                    string stratFile = (ZapretStrategyCombo.SelectedItem as ZapretStrategyInfo)?.FileName
                                       ?? _vm.Settings.Zapret.SelectedStrategyFile;
                    SetStatus($"Запускаю Zapret в фоне ({Path.GetFileNameWithoutExtension(stratFile)})...");
                    (ok, msg) = await _zapretService.StartStandaloneAsync(status.ActiveDirectory, stratFile);
                }

                RefreshZapretFullState();
                UpdateActiveDnsState();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                _zapretOpLock.Release();
            }
        }

        private async void ZapretServiceInstall_Click(object sender, RoutedEventArgs e)
        {
            if (!await _zapretOpLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения операции Zapret...");
                return;
            }

            try
            {
                var status = _zapretService.GetRuntimeStatus(_vm.Settings.Zapret);
                if (!status.IsInstalled)
                {
                    SetStatus("Сначала установите или выберите папку Zapret", isError: true);
                    return;
                }

                string stratFile = (ZapretStrategyCombo.SelectedItem as ZapretStrategyInfo)?.FileName
                                   ?? _vm.Settings.Zapret.SelectedStrategyFile;
                SetStatus($"Устанавливаю службу zapret ({Path.GetFileNameWithoutExtension(stratFile)})...");
                var (ok, msg) = await _zapretService.InstallOrReinstallServiceAsync(status.ActiveDirectory, stratFile);
                RefreshZapretFullState();
                UpdateActiveDnsState();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                _zapretOpLock.Release();
            }
        }

        private async void ZapretServiceRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!await _zapretOpLock.WaitAsync(0))
            {
                SetStatus("Подождите завершения операции Zapret...");
                return;
            }

            try
            {
                SetStatus("Останавливаю и удаляю службы zapret и WinDivert...");
                var (ok, msg) = await _zapretService.RemoveServicesAsync();
                RefreshZapretFullState();
                UpdateActiveDnsState();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                _zapretOpLock.Release();
            }
        }

        private async void ZapretStrategyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingZapretControls || ZapretStrategyCombo.SelectedItem is not ZapretStrategyInfo strat)
            {
                return;
            }

            await SwitchZapretStrategyAsync(strat.FileName);
        }

        private async Task SwitchZapretStrategyFromTrayAsync(string strategyFileName)
        {
            await SwitchZapretStrategyAsync(strategyFileName);
        }

        private async Task SwitchZapretStrategyAsync(string strategyFileName)
        {
            _vm.Settings.Zapret.SelectedStrategyFile = strategyFileName;
            ProfileStorageService.Save(_vm.Settings);

            if (!await _zapretOpLock.WaitAsync(0))
            {
                return;
            }

            try
            {
                var status = _zapretService.GetRuntimeStatus(_vm.Settings.Zapret);
                if (!status.IsInstalled)
                {
                    return;
                }

                if (status.IsServiceRunning)
                {
                    SetStatus($"Переключаю службу zapret на {Path.GetFileNameWithoutExtension(strategyFileName)}...");
                    var (ok, msg) = await _zapretService.InstallOrReinstallServiceAsync(status.ActiveDirectory, strategyFileName);
                    RefreshZapretFullState();
                    UpdateActiveDnsState();
                    SetStatus(msg, isError: !ok);
                }
                else if (status.IsWinwsRunning)
                {
                    SetStatus($"Перезапускаю Zapret со стратегией {Path.GetFileNameWithoutExtension(strategyFileName)}...");
                    await _zapretService.StopStandaloneAsync();
                    var (ok, msg) = await _zapretService.StartStandaloneAsync(status.ActiveDirectory, strategyFileName);
                    RefreshZapretFullState();
                    UpdateActiveDnsState();
                    SetStatus(msg, isError: !ok);
                }
                else
                {
                    UpdateActiveDnsState();
                    SetStatus($"Выбрана стратегия Zapret: {Path.GetFileNameWithoutExtension(strategyFileName)}");
                }
            }
            finally
            {
                _zapretOpLock.Release();
            }
        }

        private void ZapretSaveGameFilter_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled || ZapretGameFilterModeCombo.SelectedItem is not ZapretChoice<ZapretGameFilterMode> choice)
            {
                return;
            }

            var cfg = new ZapretGameFilterConfig
            {
                Mode = choice.Value,
                TcpRange = ZapretGameFilterTcpBox.Text,
                UdpRange = ZapretGameFilterUdpBox.Text
            };

            var (ok, msg) = ZapretService.SaveGameFilterConfig(_zapretStatus.ActiveDirectory, cfg);
            SetStatus(msg, isError: !ok);
            if (ok)
            {
                ZapretGameFilterTcpBox.Text = cfg.TcpRange;
                ZapretGameFilterUdpBox.Text = cfg.UdpRange;
            }
        }

        private void ZapretIpsetMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingZapretControls || !_zapretStatus.IsInstalled)
            {
                return;
            }

            if (ZapretIpsetModeCombo.SelectedItem is ZapretChoice<ZapretIpsetMode> choice)
            {
                var (ok, msg) = ZapretService.SetIpsetMode(_zapretStatus.ActiveDirectory, choice.Value);
                SetStatus(msg, isError: !ok);
                if (!ok)
                {
                    RefreshZapretFullState();
                }
            }
        }

        private async void ZapretUpdateIpset_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled)
            {
                return;
            }

            ZapretUpdateIpsetButton.IsEnabled = false;
            SetStatus("Загружаю актуальный список IPSet...");
            try
            {
                var (ok, msg) = await ZapretService.UpdateIpsetListAsync(_zapretStatus.ActiveDirectory);
                RefreshZapretFullState();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                ZapretUpdateIpsetButton.IsEnabled = true;
            }
        }

        private void ZapretYoutubeWs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingZapretControls || !_zapretStatus.IsInstalled)
            {
                return;
            }

            if (ZapretYoutubeWsCombo.SelectedItem is ZapretChoice<ZapretYoutubeWsMode> choice)
            {
                var (ok, msg) = ZapretService.SaveYoutubeWsMode(_zapretStatus.ActiveDirectory, choice.Value);
                SetStatus(msg, isError: !ok);
            }
        }

        private void ZapretDiscordFake_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingZapretControls || !_zapretStatus.IsInstalled || ZapretDiscordFakeCombo.SelectedItem is not string fakeName)
            {
                return;
            }

            var (ok, msg) = ZapretService.ReplaceActiveFake(_zapretStatus.ActiveDirectory, isDiscordFake: true, fakeName);
            SetStatus(msg, isError: !ok);
        }

        private void ZapretGameFake_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingZapretControls || !_zapretStatus.IsInstalled || ZapretGameFakeCombo.SelectedItem is not string fakeName)
            {
                return;
            }

            var (ok, msg) = ZapretService.ReplaceActiveFake(_zapretStatus.ActiveDirectory, isDiscordFake: false, fakeName);
            SetStatus(msg, isError: !ok);
        }

        private void ZapretAutoUpdateFlag_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingZapretControls || !_zapretStatus.IsInstalled)
            {
                return;
            }

            ZapretService.SetCheckUpdatesFlag(_zapretStatus.ActiveDirectory, ZapretAutoUpdateFlagCheck.IsChecked == true);
        }

        private void ZapretAppSetting_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingZapretControls || _isInitializing)
            {
                return;
            }

            _vm.Settings.Zapret.AutoCheckBundleUpdates = ZapretAppBundleUpdateCheck.IsChecked == true;
            ProfileStorageService.Save(_vm.Settings);
        }

        private async void ZapretUpdateHosts_Click(object sender, RoutedEventArgs e)
        {
            ZapretUpdateHostsButton.IsEnabled = false;
            SetStatus("Проверяю обновления файла hosts в репозитории Flowseal...");
            try
            {
                var (ok, hasChanges, addedCount, merged, msg) = await ZapretService.CheckAndPrepareHostsUpdateAsync();
                if (!ok)
                {
                    SetStatus(msg, isError: true);
                    return;
                }

                if (!hasChanges)
                {
                    SetStatus(msg);
                    return;
                }

                var answer = MessageBox.Show(
                    $"Найдено записей для добавления в системный файл hosts: {addedCount}.\n" +
                    "Перед записью будет создана резервная копия hosts.qds.bak, а записи будут выделены отдельным блоком (его можно убрать в 1 клик).\n\nПрименить обновление hosts?",
                    "Обновление файла hosts",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (answer != MessageBoxResult.Yes)
                {
                    SetStatus("Обновление hosts отменено");
                    return;
                }

                var (applyOk, applyMsg) = await ZapretService.ApplyHostsContentAsync(merged);
                SetStatus(applyMsg, isError: !applyOk);
            }
            finally
            {
                ZapretUpdateHostsButton.IsEnabled = true;
            }
        }

        private async void ZapretRemoveHosts_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await ZapretService.RemoveHostsBlockAsync();
            SetStatus(msg, isError: !ok);
        }

        private void ZapretOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled)
            {
                return;
            }
            Process.Start(new ProcessStartInfo(_zapretStatus.ActiveDirectory) { UseShellExecute = true });
        }

        private void ZapretUserListCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isUpdatingZapretControls)
            {
                LoadSelectedUserListToEditor();
            }
        }

        private void ZapretSaveUserList_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled || ZapretUserListCombo.SelectedItem is not ZapretChoice<string> choice)
            {
                return;
            }

            var (ok, msg) = ZapretService.SaveUserList(_zapretStatus.ActiveDirectory, choice.Value, ZapretUserListEditorBox.Text);
            SetStatus(msg, isError: !ok);
        }

        private void ZapretOpenListsFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled)
            {
                return;
            }
            string listsDir = Path.Combine(_zapretStatus.ActiveDirectory, "lists");
            if (Directory.Exists(listsDir))
            {
                Process.Start(new ProcessStartInfo(listsDir) { UseShellExecute = true });
            }
        }

        private async void ZapretRunDiag_Click(object sender, RoutedEventArgs e)
        {
            ZapretRunDiagButton.IsEnabled = false;
            SetStatus("Выполняю диагностику Zapret...");
            try
            {
                var report = await ZapretDiagnosticsService.RunDiagnosticsAsync(
                    _zapretStatus.IsInstalled ? _zapretStatus.ActiveDirectory : null);
                _lastZapretDiag = report;
                ZapretDiagItemsControl.ItemsSource = report.Items;

                ZapretFixTcpTimestampsButton.Visibility = report.NeedsTcpTimestamps ? Visibility.Visible : Visibility.Collapsed;
                ZapretFixWinDivertButton.Visibility = report.HasOrphanedWinDivert ? Visibility.Visible : Visibility.Collapsed;
                ZapretFixConflictsButton.Visibility = report.ConflictingBypassServices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

                int issues = report.Items.Count(i => i.Severity != ZapretDiagSeverity.Ok);
                SetStatus(issues == 0
                    ? "Диагностика Zapret завершена: проблем не найдено"
                    : $"Диагностика Zapret завершена: найдено замечаний ({issues})", isError: issues > 0);
            }
            finally
            {
                ZapretRunDiagButton.IsEnabled = true;
            }
        }

        private async void ZapretFixTcpTimestamps_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await ZapretDiagnosticsService.EnableTcpTimestampsAsync();
            SetStatus(msg, isError: !ok);
            if (ok)
            {
                ZapretRunDiag_Click(sender, e);
            }
        }

        private async void ZapretFixWinDivert_Click(object sender, RoutedEventArgs e)
        {
            var (ok, msg) = await ZapretDiagnosticsService.CleanupWinDivertAsync();
            SetStatus(msg, isError: !ok);
            RefreshZapretFullState();
            UpdateActiveDnsState();
            if (ok)
            {
                ZapretRunDiag_Click(sender, e);
            }
        }

        private async void ZapretFixConflicts_Click(object sender, RoutedEventArgs e)
        {
            if (_lastZapretDiag == null || _lastZapretDiag.ConflictingBypassServices.Count == 0)
            {
                return;
            }

            var (ok, msg) = await ZapretDiagnosticsService.RemoveConflictingServicesAsync(_lastZapretDiag.ConflictingBypassServices);
            SetStatus(msg, isError: !ok);
            RefreshZapretFullState();
            UpdateActiveDnsState();
            if (ok)
            {
                ZapretRunDiag_Click(sender, e);
            }
        }

        private async void ZapretClearDiscordCache_Click(object sender, RoutedEventArgs e)
        {
            ZapretClearDiscordCacheButton.IsEnabled = false;
            try
            {
                var (ok, msg) = await ZapretDiagnosticsService.ClearDiscordCacheAsync();
                SetStatus(msg, isError: !ok);
            }
            finally
            {
                ZapretClearDiscordCacheButton.IsEnabled = true;
            }
        }

        private async void ZapretTestCurrent_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled)
            {
                return;
            }

            _zapretTestCts?.Cancel();
            _zapretTestCts?.Dispose();
            _zapretTestCts = new CancellationTokenSource();

            ZapretTestCurrentButton.IsEnabled = false;
            ZapretTestAutoButton.IsEnabled = false;
            ZapretTestCancelButton.Visibility = Visibility.Visible;
            ZapretApplyBestButton.Visibility = Visibility.Collapsed;

            try
            {
                var targets = ZapretTesterService.LoadTargets(_zapretStatus.ActiveDirectory);
                string stratName = _zapretStatus.IsActive
                    ? (_zapretStatus.InstalledServiceStrategy is { Length: > 0 } s
                        ? s
                        : Path.GetFileNameWithoutExtension(_vm.Settings.Zapret.SelectedStrategyFile))
                    : "Текущее соединение (без Zapret)";

                ZapretTestProgressText.Text = $"Проверяю {targets.Count} узлов ({stratName})...";
                var res = await ZapretTesterService.TestCurrentConnectivityAsync(
                    _vm.Settings.Zapret.SelectedStrategyFile,
                    stratName,
                    targets,
                    _zapretTestCts.Token);

                res.IsExpanded = true;
                ZapretTestResultsControl.ItemsSource = new[] { res };
                ZapretTestProgressText.Text = $"Готово: {res.Summary}";
                SetStatus($"Тест соединения: {res.Summary}");
            }
            catch (OperationCanceledException)
            {
                ZapretTestProgressText.Text = "Проверка отменена.";
            }
            finally
            {
                ZapretTestCurrentButton.IsEnabled = true;
                ZapretTestAutoButton.IsEnabled = true;
                ZapretTestCancelButton.Visibility = Visibility.Collapsed;
            }
        }

        private async void ZapretTestAuto_Click(object sender, RoutedEventArgs e)
        {
            if (!_zapretStatus.IsInstalled)
            {
                return;
            }

            if (!NetworkDnsService.IsRunningAsAdministrator())
            {
                SetStatus("Для автоподбора стратегий запустите программу от имени администратора (кнопка «Админ» вверху)", isError: true);
                ZapretTestProgressText.Text = "Требуются права администратора: без них каждая из ~24 стратегий требовала бы подтверждение UAC.";
                return;
            }

            if (_zapretStrategies.Count == 0)
            {
                SetStatus("В папке Zapret не найдено файлов стратегий", isError: true);
                return;
            }

            _zapretTestCts?.Cancel();
            _zapretTestCts?.Dispose();
            _zapretTestCts = new CancellationTokenSource();

            ZapretTestCurrentButton.IsEnabled = false;
            ZapretTestAutoButton.IsEnabled = false;
            ZapretTestCancelButton.Visibility = Visibility.Visible;
            ZapretApplyBestButton.Visibility = Visibility.Collapsed;
            _bestTestedStrategyFile = null;

            var liveList = new List<ZapretStrategyTestResult>();
            ZapretTestResultsControl.ItemsSource = null;

            try
            {
                var targets = ZapretTesterService.LoadTargets(_zapretStatus.ActiveDirectory);
                var gf = ZapretService.GetGameFilterConfig(_zapretStatus.ActiveDirectory);
                var yt = ZapretService.GetYoutubeWsMode(_zapretStatus.ActiveDirectory);

                var progress = new Progress<(int Current, int Total, string Message, ZapretStrategyTestResult? Latest)>(u =>
                {
                    ZapretTestProgressText.Text = u.Message;
                    if (u.Latest != null)
                    {
                        liveList.Add(u.Latest);
                        ZapretTestResultsControl.ItemsSource = liveList.ToList();
                    }
                });

                var ranked = await ZapretTesterService.RunAutoSelectAsync(
                    _zapretStatus.ActiveDirectory,
                    _zapretStrategies,
                    targets,
                    gf,
                    yt,
                    progress,
                    _zapretTestCts.Token);

                ZapretTestResultsControl.ItemsSource = ranked;
                var best = ranked.FirstOrDefault(r => !r.FailedToStart);
                if (best != null)
                {
                    best.IsExpanded = true;
                    _bestTestedStrategyFile = best.StrategyFile;
                    ZapretApplyBestButton.Content = $"Применить лучшую ({best.StrategyName})";
                    ZapretApplyBestButton.Visibility = Visibility.Visible;
                    ZapretTestProgressText.Text = $"Автоподбор завершён. Лучшая стратегия: {best.StrategyName} ({best.MetricsText})";
                    SetStatus($"Лучшая стратегия Zapret: {best.StrategyName} ({best.MetricsText})");
                }
                else
                {
                    ZapretTestProgressText.Text = "Автоподбор завершён, но ни одна стратегия не запустилась успешно.";
                }
            }
            catch (OperationCanceledException)
            {
                ZapretTestProgressText.Text = "Автоподбор отменён пользователем. Исходное состояние Zapret восстановлено.";
                SetStatus("Автоподбор стратегий отменён");
            }
            catch (Exception ex)
            {
                ZapretTestProgressText.Text = ex.Message;
                SetStatus(ex.Message, isError: true);
            }
            finally
            {
                RefreshZapretFullState();
                UpdateActiveDnsState();
                ZapretTestCurrentButton.IsEnabled = true;
                ZapretTestAutoButton.IsEnabled = true;
                ZapretTestCancelButton.Visibility = Visibility.Collapsed;
            }
        }

        private void ZapretTestCancel_Click(object sender, RoutedEventArgs e)
        {
            _zapretTestCts?.Cancel();
            ZapretTestProgressText.Text = "Останавливаю тестирование и восстанавливаю исходный режим Zapret...";
        }

        private async void ZapretApplyBest_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_bestTestedStrategyFile))
            {
                return;
            }

            await ApplyStrategySelectionFromTesterAsync(_bestTestedStrategyFile);
        }

        private void ZapretToggleStrategyDetails_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is ZapretStrategyTestResult res)
            {
                res.IsExpanded = !res.IsExpanded;
            }
        }

        private async void ZapretApplyRowStrategy_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is ZapretStrategyTestResult res &&
                !string.IsNullOrWhiteSpace(res.StrategyFile))
            {
                await ApplyStrategySelectionFromTesterAsync(res.StrategyFile);
            }
        }

        private async Task ApplyStrategySelectionFromTesterAsync(string strategyFile)
        {
            var match = _zapretStrategies.FirstOrDefault(s =>
                string.Equals(s.FileName, strategyFile, StringComparison.OrdinalIgnoreCase));
            if (match != null && !ReferenceEquals(ZapretStrategyCombo.SelectedItem, match))
            {
                ZapretStrategyCombo.SelectedItem = match;
            }
            else
            {
                await SwitchZapretStrategyAsync(strategyFile);
            }
        }

        // ==================== TELEGRAM PROXY ====================

        private void InitializeTelegramProxyOnStartup()
        {
            var tg = _vm.Settings.TelegramProxy;
            TelegramProxyService.EnsureValidSecretHex(tg);

            TelegramHostBox.Text = string.IsNullOrWhiteSpace(tg.ListenHost) ? "127.0.0.1" : tg.ListenHost;
            TelegramPortBox.Text = tg.Port.ToString();
            TelegramPoolSizeBox.Text = tg.PoolSize.ToString();
            TelegramSecretBox.Text = tg.Secret;
            TelegramDcRedirectsBox.Text = tg.DcRedirects;
            TelegramCustomCfBox.Text = tg.CustomCfDomains;
            TelegramFrontingCheck.IsChecked = tg.EnableTlsFronting;
            TelegramCfFallbackCheck.IsChecked = tg.EnableCfFallback;
            TelegramTcpFallbackCheck.IsChecked = tg.EnableTcpFallback;
            TelegramPaddedCheck.IsChecked = tg.UsePaddedSecretInLink;

            if (tg.Enabled)
            {
                if (!_telegramProxy.Start(tg) && !string.IsNullOrWhiteSpace(_telegramProxy.LastError))
                {
                    SetStatus(_telegramProxy.LastError, isError: true);
                }
            }

            UpdateTelegramUiState();
            RefreshTelegramLogUi();
        }

        private bool ReadTelegramControlsIntoSettings(bool showErrors)
        {
            var tg = _vm.Settings.TelegramProxy;
            string host = TelegramHostBox.Text.Trim();
            if (!System.Net.IPAddress.TryParse(host, out _))
            {
                if (showErrors) SetStatus("Некорректный IP для Telegram Proxy", isError: true);
                return false;
            }

            if (!int.TryParse(TelegramPortBox.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                if (showErrors) SetStatus("Порт Telegram Proxy должен быть от 1 до 65535", isError: true);
                return false;
            }

            if (!int.TryParse(TelegramPoolSizeBox.Text.Trim(), out int poolSize) || poolSize < 0 || poolSize > 12)
            {
                if (showErrors) SetStatus("Размер пула WS должен быть от 0 до 12", isError: true);
                return false;
            }

            string rawSecret = TelegramSecretBox.Text.Trim().ToLowerInvariant();
            if (rawSecret.StartsWith("dd", StringComparison.OrdinalIgnoreCase) && rawSecret.Length == 34)
            {
                rawSecret = rawSecret.Substring(2);
            }
            if (!TelegramProxyService.IsHex32(rawSecret))
            {
                if (showErrors) SetStatus("Secret должен содержать ровно 32 hex-символа (или нажмите «Сгенерировать»)", isError: true);
                return false;
            }

            tg.ListenHost = host;
            tg.Port = port;
            tg.PoolSize = poolSize;
            tg.Secret = rawSecret;
            tg.DcRedirects = TelegramDcRedirectsBox.Text.Trim();
            tg.CustomCfDomains = TelegramCustomCfBox.Text.Trim();
            tg.EnableTlsFronting = TelegramFrontingCheck.IsChecked == true;
            tg.EnableCfFallback = TelegramCfFallbackCheck.IsChecked == true;
            tg.EnableTcpFallback = TelegramTcpFallbackCheck.IsChecked == true;
            tg.UsePaddedSecretInLink = TelegramPaddedCheck.IsChecked == true;

            TelegramSecretBox.Text = rawSecret;
            ProfileStorageService.Save(_vm.Settings);
            return true;
        }

        private void UpdateTelegramUiState()
        {
            if (TelegramPanelDot == null || TelegramSidebarDot == null)
            {
                return;
            }

            var stats = _telegramProxy.GetStatsSnapshot();
            bool running = stats.IsRunning;

            TelegramPanelDot.Fill = running
                ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                : new SolidColorBrush(Color.FromRgb(102, 102, 102));
            TelegramSidebarDot.Fill = running
                ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                : new SolidColorBrush(Color.FromRgb(82, 82, 82));

            CatTelegramText.Text = running ? $"Telegram (:{stats.Port})" : "Telegram";
            TelegramPanelStatusText.Text = stats.FormattedSummary;
            TelegramPanelStatusText.Foreground = running
                ? new SolidColorBrush(Color.FromRgb(212, 212, 212))
                : new SolidColorBrush(Color.FromRgb(154, 154, 154));
            TelegramToggleButton.Content = running ? "Выключить" : "Включить";

            TelegramStatsDetailText.Text = running
                ? $"WS:{stats.WsDirectConnections} (Front:{stats.WsFrontingConnections}, Pool:{stats.PoolHits}) · CF:{stats.CfFallbackConnections} · TCP:{stats.TcpFallbackConnections}"
                : string.Empty;
        }

        private void RefreshTelegramLogUi()
        {
            if (TelegramLogBox == null)
            {
                return;
            }

            var logs = _telegramProxy.GetRecentLogs();
            if (logs.Count == 0)
            {
                TelegramLogBox.Text = "Журнал пуст — включите прокси и подключитесь из Telegram Desktop.";
                return;
            }

            TelegramLogBox.Text = string.Join(Environment.NewLine, logs.Select(l =>
                $"[{l.Timestamp:HH:mm:ss}] {l.Message}"));
        }

        private void TelegramToggle_Click(object sender, RoutedEventArgs e) => ToggleTelegramProxy();

        private Task ToggleTelegramFromTrayAsync()
        {
            ToggleTelegramProxy();
            return Task.CompletedTask;
        }

        private void ToggleTelegramProxy()
        {
            if (_telegramProxy.IsRunning)
            {
                _telegramProxy.Stop();
                _vm.Settings.TelegramProxy.Enabled = false;
                ProfileStorageService.Save(_vm.Settings);
                UpdateActiveDnsState();
                SetStatus("Telegram Proxy остановлен");
            }
            else
            {
                if (!ReadTelegramControlsIntoSettings(showErrors: true))
                {
                    return;
                }

                if (_telegramProxy.Start(_vm.Settings.TelegramProxy))
                {
                    _vm.Settings.TelegramProxy.Enabled = true;
                    SyncTelegramEdgeCandidatesToRelay();
                    ProfileStorageService.Save(_vm.Settings);
                    UpdateActiveDnsState();
                    SetStatus($"Telegram Proxy запущен на {_vm.Settings.TelegramProxy.ListenHost}:{_vm.Settings.TelegramProxy.Port}");
                }
                else
                {
                    UpdateActiveDnsState();
                    SetStatus(_telegramProxy.LastError ?? "Не удалось запустить Telegram Proxy", isError: true);
                }
            }
        }

        private void TelegramSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (!ReadTelegramControlsIntoSettings(showErrors: true))
            {
                return;
            }

            SyncTelegramEdgeCandidatesToRelay();
            if (_telegramProxy.IsRunning)
            {
                if (_telegramProxy.Start(_vm.Settings.TelegramProxy))
                {
                    UpdateActiveDnsState();
                    SetStatus("Настройки Telegram Proxy сохранены и применены");
                }
                else
                {
                    UpdateActiveDnsState();
                    SetStatus(_telegramProxy.LastError ?? "Ошибка перезапуска Telegram Proxy", isError: true);
                }
            }
            else
            {
                SetStatus("Настройки Telegram Proxy сохранены");
            }
        }

        private void TelegramGenerateSecret_Click(object sender, RoutedEventArgs e)
        {
            string secret = TelegramProxyService.GenerateNewSecretHex();
            TelegramSecretBox.Text = secret;
            _vm.Settings.TelegramProxy.Secret = secret;
            ProfileStorageService.Save(_vm.Settings);
            if (_telegramProxy.IsRunning)
            {
                _telegramProxy.Start(_vm.Settings.TelegramProxy);
                UpdateActiveDnsState();
            }
            SetStatus("Сгенерирован новый MTProto Secret — обновите ссылку в Telegram Desktop");
        }

        private void TelegramOpenClient_Click(object sender, RoutedEventArgs e)
        {
            if (!ReadTelegramControlsIntoSettings(showErrors: true))
            {
                return;
            }

            if (!_telegramProxy.IsRunning)
            {
                if (!_telegramProxy.Start(_vm.Settings.TelegramProxy))
                {
                    SetStatus(_telegramProxy.LastError ?? "Не удалось запустить Telegram Proxy", isError: true);
                    return;
                }
                _vm.Settings.TelegramProxy.Enabled = true;
                SyncTelegramEdgeCandidatesToRelay();
                ProfileStorageService.Save(_vm.Settings);
                UpdateActiveDnsState();
            }

            string link = TelegramProxyService.BuildProxyLink(_vm.Settings.TelegramProxy);
            try
            {
                Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
                SetStatus("Открываю настройки прокси в Telegram Desktop...");
            }
            catch (Exception ex)
            {
                SetStatus(TrySetClipboardText(link)
                    ? $"Не удалось открыть tg:// ({ex.Message}) — ссылка скопирована в буфер обмена"
                    : $"Не удалось открыть tg:// ({ex.Message})");
            }
        }

        private void TelegramCopyLink_Click(object sender, RoutedEventArgs e)
        {
            if (!ReadTelegramControlsIntoSettings(showErrors: true))
            {
                return;
            }

            string link = TelegramProxyService.BuildProxyLink(_vm.Settings.TelegramProxy);
            SetStatus(TrySetClipboardText(link)
                ? $"Ссылка скопирована: {link}"
                : "Буфер обмена занят другим приложением");
        }

        private async void TelegramProbe_Click(object sender, RoutedEventArgs e)
        {
            if (!ReadTelegramControlsIntoSettings(showErrors: true))
            {
                return;
            }

            TelegramProbeButton.IsEnabled = false;
            TelegramProbeSummaryText.Text = "Проверяю прямое WS-подключение к DC Telegram...";
            try
            {
                var results = await TelegramProxyService.ProbeConnectivityAsync(_vm.Settings.TelegramProxy);
                string summary = string.Join("  |  ", results.Select(r => r.Summary));
                TelegramProbeSummaryText.Text = summary;
                SetStatus($"Тест Telegram WS: {summary}");
            }
            catch (Exception ex)
            {
                TelegramProbeSummaryText.Text = $"Ошибка проверки: {ex.Message}";
                SetStatus($"Ошибка проверки Telegram WS: {ex.Message}", isError: true);
            }
            finally
            {
                TelegramProbeButton.IsEnabled = true;
            }
        }

        private async void TelegramEnableSplitPreset_Click(object sender, RoutedEventArgs e)
        {
            var tgGroup = _vm.SplitServices.FirstOrDefault(s =>
                string.Equals(s.Id, "telegram-web", StringComparison.OrdinalIgnoreCase));
            if (tgGroup == null)
            {
                SetStatus("Пресет telegram-web не найден в каталоге", isError: true);
                return;
            }

            _isInitializing = true;
            tgGroup.IsEnabled = true;
            _isInitializing = false;

            PersistSplitControlsToSettings(validateCustomDomains: false);
            UpdateSplitSidebarLabel();
            UpdateSplitDnsUiState();
            CatSplitDns.IsChecked = true;
            await ApplySplitDnsAsync();
        }

        private void TelegramResetRoutes_Click(object sender, RoutedEventArgs e)
        {
            _telegramProxy.ResetRouteCaches();
            UpdateTelegramUiState();
            SetStatus("Кэш маршрутов и пул WebSocket Telegram сброшены");
        }

        // ==================== WINDOW & TRAY LIFECYCLE ====================

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SingleInstanceHelper.AllowShowWindowMessage(hwnd);
                HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if ((uint)msg == SingleInstanceHelper.ShowWindowMessage && SingleInstanceHelper.ShowWindowMessage != 0)
            {
                ShowAndActivateWindow();
                handled = true;
            }
            return IntPtr.Zero;
        }

        public void ShowAndActivateWindow()
        {
            Dispatcher.Invoke(() =>
            {
                Show();
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
                Activate();
                Focus();
            });
        }

        private bool HasActiveManagedForegroundLayers()
        {
            return NrptService.GetInventory().OwnedRules.Count > 0 ||
                   _zapretService.ManagedProcessId.HasValue ||
                   _telegramProxy.IsRunning;
        }

        private async Task RequestUserExitAsync()
        {
            var inventory = NrptService.GetInventory();
            bool splitRunning = inventory.OwnedRules.Count > 0;
            bool zapretManagedProcRunning = _zapretService.ManagedProcessId.HasValue;
            bool tgRunning = _telegramProxy.IsRunning;

            if (splitRunning || zapretManagedProcRunning || tgRunning)
            {
                var activeParts = new List<string>();
                if (splitRunning) activeParts.Add("Split-DNS (правила NRPT и локальный релей)");
                if (zapretManagedProcRunning)
                {
                    string procName = string.IsNullOrWhiteSpace(_zapretStatus.RunningWinwsName) ? "winws2.exe" : _zapretStatus.RunningWinwsName;
                    activeParts.Add($"фоновый процесс Zapret ({procName})");
                }
                if (tgRunning) activeParts.Add($"Telegram Proxy (:{_vm.Settings.TelegramProxy.Port})");

                var answer = MessageBox.Show(
                    $"Сейчас активны: {string.Join(" и ", activeParts)}.\n\n" +
                    "Отключить их перед выходом?\n\n" +
                    "• Да — отключить и выйти\n" +
                    "• Нет — свернуть в трей, чтобы всё продолжало работать\n" +
                    "• Отмена — остаться в окне",
                    "QuickDnsSwitcher — Активна защита/обход",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (answer == MessageBoxResult.Cancel)
                {
                    return;
                }

                if (answer == MessageBoxResult.No)
                {
                    Hide();
                    return;
                }

                if (splitRunning)
                {
                    await DisableSplitDnsAsync();
                    if (NrptService.GetInventory().OwnedRules.Count > 0)
                    {
                        SetStatus("Выход отменён: правила NRPT не были удалены", isError: true);
                        return;
                    }
                }

                if (zapretManagedProcRunning)
                {
                    await _zapretService.StopStandaloneAsync();
                }

                if (tgRunning)
                {
                    _telegramProxy.Stop();
                }
            }

            ExitApplication(skipSplitDnsPrompt: true);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_forceExit)
            {
                _trayService.Dispose();
                base.OnClosing(e);
                return;
            }

            if (_settings.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            if (HasActiveManagedForegroundLayers())
            {
                e.Cancel = true;
                _ = Dispatcher.InvokeAsync(RequestUserExitAsync);
                return;
            }

            _trayService.Dispose();
            base.OnClosing(e);
        }

        private AppSettings _settings => _vm.Settings;

        protected override void OnClosed(EventArgs e)
        {
            _telegramStatsTimer.Stop();
            _telegramProxy.Dispose();
            _zapretTestCts?.Cancel();
            _zapretTestCts?.Dispose();
            _testAllCts?.Cancel();
            _testAllCts?.Dispose();
            _relayServer.Dispose();
            _relayResolver.Dispose();
            _trayService.Dispose();
            _dnsOperationLock.Dispose();
            _zapretOpLock.Dispose();
            base.OnClosed(e);
            Application.Current.Shutdown();
        }

        private void ExitApplication(bool skipSplitDnsPrompt = false)
        {
            if (!skipSplitDnsPrompt && HasActiveManagedForegroundLayers())
            {
                _ = Dispatcher.InvokeAsync(RequestUserExitAsync);
                return;
            }

            _forceExit = true;
            _telegramStatsTimer.Stop();
            _telegramProxy.Stop();
            _zapretTestCts?.Cancel();
            _relayServer.Stop();
            _trayService.Dispose();
            Close();
            Application.Current.Shutdown();
        }
    }
}
