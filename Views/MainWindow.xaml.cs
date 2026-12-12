using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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
        private readonly SemaphoreSlim _dnsOperationLock = new SemaphoreSlim(1, 1);
        private bool _isInitializing = true;
        private bool _forceExit;
        private bool _isStatusExpanded;
        private bool _isRelayLogExpanded;
        private string _fullStatusMessage = string.Empty;
        private CancellationTokenSource? _testAllCts;
        private UpdateInfo? _pendingUpdate;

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

            _trayService = new TrayIconService();
            _trayService.ShowWindowRequested += ShowAndActivateWindow;
            _trayService.ApplyProfileRequested += p => Dispatcher.InvokeAsync(() => ApplyProfileAsync(p));
            _trayService.ToggleSplitDnsRequested += () => Dispatcher.InvokeAsync(ToggleSplitDnsFromTrayAsync);
            _trayService.ResetDhcpRequested += () => Dispatcher.InvokeAsync(ResetDhcpAsync);
            _trayService.FlushDnsRequested += () => Dispatcher.InvokeAsync(FlushDnsAsync);
            _trayService.ExitRequested += () => Dispatcher.InvokeAsync(RequestUserExitAsync);

            LoadSettingsToUi();
            InitializeSplitDnsOnStartup();
            UpdateCategoryCounts();
            UpdateAdminBadge();
            RefreshAdapters();
            ApplyFilters();

            _isInitializing = false;

            if (startMinimized)
            {
                Hide();
            }

            Loaded += (_, _) => _ = CheckForUpdateInBackgroundAsync();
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

            if (adapter == null)
            {
                ActiveDnsText.Text = splitActive
                    ? $"Нет адаптеров · Split-DNS ({_relayServer.ListenIp})"
                    : "Нет активных адаптеров";
                ActiveDnsText.ToolTip = null;
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                _trayService.RebuildMenu(
                    _vm.AllProfiles,
                    "Нет адаптера",
                    splitActive ? TrayBadgeState.SmartAi : TrayBadgeState.Dhcp,
                    splitActive,
                    enabledServices);
                UpdateSplitDnsUiState(nrptInventory);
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

            if (activeProfile != null)
            {
                activeProfile.IsActive = true;
                ActiveDnsText.Text = $"{activeProfile.Name} · {adapter.CurrentDnsSummary}{dohTag}{ipv6WarningTag}{splitTag}";

                if (ipv6LeakRisk)
                {
                    ActiveDnsText.ToolTip = $"Внимание: на адаптере активен IPv6 DNS ({adapter.Ipv6DnsSummary}) — запросы могут обходить IPv4-профиль.";
                    ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                }
                else
                {
                    ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                    ActiveStatusDot.Fill = (activeProfile.Category == DnsCategory.SmartAi || splitActive)
                        ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                        : new SolidColorBrush(Color.FromRgb(229, 229, 229));
                }

                badgeState = (activeProfile.Category == DnsCategory.SmartAi || splitActive)
                    ? TrayBadgeState.SmartAi
                    : TrayBadgeState.Public;

                trayStatus = $"{activeProfile.Name} ({currentPrimary}){dohTag}{splitTag}";
            }
            else if (adapter.IsDhcpDns)
            {
                ActiveDnsText.Text = $"{adapter.CurrentDnsSummary}{splitTag}";
                ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                ActiveStatusDot.Fill = splitActive
                    ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                    : new SolidColorBrush(Color.FromRgb(102, 102, 102));
                badgeState = splitActive ? TrayBadgeState.SmartAi : TrayBadgeState.Dhcp;
                trayStatus = splitActive ? $"DHCP + Split-DNS ({enabledServices})" : "DHCP (Авто)";
            }
            else
            {
                ActiveDnsText.Text = $"{adapter.CurrentDnsSummary}{dohTag}{splitTag}";
                ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                ActiveStatusDot.Fill = splitActive
                    ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                    : new SolidColorBrush(Color.FromRgb(229, 229, 229));
                badgeState = splitActive ? TrayBadgeState.SmartAi : TrayBadgeState.Public;
                trayStatus = $"{currentPrimary}{dohTag}{splitTag}";
            }

            _trayService.RebuildMenu(_vm.AllProfiles, trayStatus, badgeState, splitActive, enabledServices);
            UpdateSplitDnsUiState(nrptInventory);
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
            CatSplitDnsText.Text = $"Сервисы ({enabledCount})";
        }

        private void ApplyFilters()
        {
            if (_vm == null)
            {
                return;
            }

            bool isSplitView = CatSplitDns?.IsChecked == true;
            if (ProfilesScrollViewer != null && SplitDnsScrollViewer != null)
            {
                ProfilesScrollViewer.Visibility = isSplitView ? Visibility.Collapsed : Visibility.Visible;
                SplitDnsScrollViewer.Visibility = isSplitView ? Visibility.Visible : Visibility.Collapsed;
            }

            if (isSplitView)
            {
                UpdateSplitDnsUiState(NrptService.GetInventory());
                RefreshSplitRelayLogUi();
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

        private void CopyStatusDetail_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_fullStatusMessage))
            {
                Clipboard.SetText(_fullStatusMessage);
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
            app?.ReleaseSingleInstanceMutex();
            _relayServer.Stop();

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
                app?.TryReacquireSingleInstanceMutex();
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
                Clipboard.SetText(text);
                SetStatus($"Скопировано: {text}");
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
                Clipboard.SetText(profile.PrimaryIpv4);
                SetStatus($"Скопировано: {profile.PrimaryIpv4}");
            }
        }

        private void CtxCopySecondary_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasSecondaryIpv4)
            {
                Clipboard.SetText(profile.SecondaryIpv4);
                SetStatus($"Скопировано: {profile.SecondaryIpv4}");
            }
        }

        private void CtxCopyDoh_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasDoh)
            {
                Clipboard.SetText(profile.DohUrl);
                SetStatus($"Скопировано: {profile.DohUrl}");
            }
        }

        private void CtxCopyDot_Click(object sender, RoutedEventArgs e)
        {
            if (GetProfileFromContextMenuItem(sender) is DnsProfile profile && profile.HasDot)
            {
                Clipboard.SetText(profile.DotHost);
                SetStatus($"Скопировано: {profile.DotHost}");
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
                Clipboard.SetText(AiDiagResultText.Text);
                SetStatus("Результат диагностики ИИ скопирован");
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

            _relayServer.Stop();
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
                            _ = NrptService.ApplyRulesAsync(plan.PlannedNamespaces, _relayServer.ListenIp!, plan.ForeignRulesToTakeOver);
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
                            _ = NrptService.ApplyRulesAsync(plan.PlannedNamespaces, _relayServer.ListenIp!, plan.ForeignRulesToTakeOver);
                        }
                    }
                }
                else
                {
                    SetStatus(_relayServer.LastError ?? "Не удалось запустить локальный DNS-релей", isError: true);
                }
            }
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

        private async Task RequestUserExitAsync()
        {
            var inventory = NrptService.GetInventory();
            if (inventory.OwnedRules.Count > 0)
            {
                var answer = MessageBox.Show(
                    "Split-DNS сейчас активен (трафик выбранных сервисов идёт через локальный релей программы).\n\n" +
                    "Отключить Split-DNS (удалить правила NRPT) перед выходом?\n\n" +
                    "• Да — отключить Split-DNS и выйти\n" +
                    "• Нет — свернуть в трей, чтобы Split-DNS продолжал работать\n" +
                    "• Отмена — остаться в окне",
                    "QuickDnsSwitcher — Split-DNS активен",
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

                await DisableSplitDnsAsync();
                if (NrptService.GetInventory().OwnedRules.Count > 0)
                {
                    SetStatus("Выход отменён: правила NRPT не были удалены", isError: true);
                    return;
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

            if (NrptService.GetInventory().OwnedRules.Count > 0)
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
            _relayServer.Dispose();
            _relayResolver.Dispose();
            _trayService.Dispose();
            _dnsOperationLock.Dispose();
            base.OnClosed(e);
            Application.Current.Shutdown();
        }

        private void ExitApplication(bool skipSplitDnsPrompt = false)
        {
            if (!skipSplitDnsPrompt && NrptService.GetInventory().OwnedRules.Count > 0)
            {
                _ = Dispatcher.InvokeAsync(RequestUserExitAsync);
                return;
            }

            _forceExit = true;
            _relayServer.Stop();
            _trayService.Dispose();
            Close();
            Application.Current.Shutdown();
        }
    }
}
