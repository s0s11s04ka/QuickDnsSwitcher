using System;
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
        private readonly SemaphoreSlim _dnsOperationLock = new SemaphoreSlim(1, 1);
        private bool _isInitializing = true;
        private bool _forceExit;
        private bool _isStatusExpanded;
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

            _trayService = new TrayIconService();
            _trayService.ShowWindowRequested += ShowAndActivateWindow;
            _trayService.ApplyProfileRequested += p => Dispatcher.InvokeAsync(() => ApplyProfileAsync(p));
            _trayService.ResetDhcpRequested += () => Dispatcher.InvokeAsync(ResetDhcpAsync);
            _trayService.FlushDnsRequested += () => Dispatcher.InvokeAsync(FlushDnsAsync);
            _trayService.ExitRequested += ExitApplication;

            LoadSettingsToUi();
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

            if (adapter == null)
            {
                ActiveDnsText.Text = "Нет активных адаптеров";
                ActiveDnsText.ToolTip = null;
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                _trayService.RebuildMenu(_vm.AllProfiles, "Нет адаптера", TrayBadgeState.Dhcp);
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

            if (activeProfile != null)
            {
                activeProfile.IsActive = true;
                ActiveDnsText.Text = $"{activeProfile.Name} · {adapter.CurrentDnsSummary}{dohTag}{ipv6WarningTag}";

                if (ipv6LeakRisk)
                {
                    ActiveDnsText.ToolTip = $"Внимание: на адаптере активен IPv6 DNS ({adapter.Ipv6DnsSummary}) — запросы могут обходить IPv4-профиль.";
                    ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                }
                else
                {
                    ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                    ActiveStatusDot.Fill = activeProfile.Category == DnsCategory.SmartAi
                        ? new SolidColorBrush(Color.FromRgb(74, 222, 128))
                        : new SolidColorBrush(Color.FromRgb(229, 229, 229));
                }

                badgeState = activeProfile.Category == DnsCategory.SmartAi
                    ? TrayBadgeState.SmartAi
                    : TrayBadgeState.Public;

                trayStatus = $"{activeProfile.Name} ({currentPrimary}){dohTag}";
            }
            else if (adapter.IsDhcpDns)
            {
                ActiveDnsText.Text = adapter.CurrentDnsSummary;
                ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(102, 102, 102));
                badgeState = TrayBadgeState.Dhcp;
                trayStatus = "DHCP (Авто)";
            }
            else
            {
                ActiveDnsText.Text = $"{adapter.CurrentDnsSummary}{dohTag}";
                ActiveDnsText.ToolTip = adapter.HasActiveIpv6Dns ? $"IPv6 DNS: {adapter.Ipv6DnsSummary}" : null;
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(229, 229, 229));
                badgeState = TrayBadgeState.Public;
                trayStatus = $"{currentPrimary}{dohTag}";
            }

            _trayService.RebuildMenu(_vm.AllProfiles, trayStatus, badgeState);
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
        }

        private void ApplyFilters()
        {
            if (_vm == null)
            {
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

            if (NetworkDnsService.RelaunchAsAdministrator())
            {
                ExitApplication();
            }
            else
            {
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

            var (ok, shouldExit, msg) = await UpdateService.DownloadAndInstallUpdateAsync(_pendingUpdate, progress);
            SetStatus(msg, isError: !ok);

            if (ok && shouldExit)
            {
                (Application.Current as App)?.ReleaseSingleInstanceMutex();
                ExitApplication();
                return;
            }

            UpdateButton.Content = $"Обновить до {_pendingUpdate.TagName}?";
            UpdateButton.IsEnabled = true;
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

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_forceExit && _settings.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            _trayService.Dispose();
            base.OnClosing(e);
        }

        private AppSettings _settings => _vm.Settings;

        protected override void OnClosed(EventArgs e)
        {
            _trayService.Dispose();
            _dnsOperationLock.Dispose();
            base.OnClosed(e);
            Application.Current.Shutdown();
        }

        private void ExitApplication()
        {
            _forceExit = true;
            _trayService.Dispose();
            Close();
            Application.Current.Shutdown();
        }
    }
}
