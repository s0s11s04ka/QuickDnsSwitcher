using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using QuickDnsSwitcher.Data;
using QuickDnsSwitcher.Helpers;
using QuickDnsSwitcher.Models;
using QuickDnsSwitcher.Services;

namespace QuickDnsSwitcher.Views
{
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly List<DnsProfile> _allProfiles = new List<DnsProfile>();
        private readonly ObservableCollection<DnsProfile> _filteredProfiles = new ObservableCollection<DnsProfile>();
        private readonly TrayIconService _trayService;
        private bool _isInitializing = true;
        private bool _forceExit;
        private bool _sortByPing;
        private CancellationTokenSource? _testAllCts;
        private UpdateInfo? _pendingUpdate;

        public MainWindow(bool startMinimized = false)
        {
            InitializeComponent();
            DarkTitleBarHelper.ApplyDarkTitleBar(this);
            Title = $"QuickDnsSwitcher {UpdateService.GetCurrentVersionDisplay()}";

            _settings = ProfileStorageService.Load();
            ProfilesItemsControl.ItemsSource = _filteredProfiles;

            _trayService = new TrayIconService();
            _trayService.ShowWindowRequested += ShowAndActivateWindow;
            _trayService.ApplyProfileRequested += p => Dispatcher.InvokeAsync(() => ApplyProfileAsync(p));
            _trayService.ResetDhcpRequested += () => Dispatcher.InvokeAsync(ResetDhcpAsync);
            _trayService.FlushDnsRequested += () => Dispatcher.InvokeAsync(FlushDnsAsync);
            _trayService.ExitRequested += ExitApplication;

            LoadSettingsToUi();
            LoadProfiles();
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
                EnableDohCheck.IsChecked = _settings.EnableWindowsDoh;
                StrictDohCheck.IsChecked = _settings.StrictDohNoUdpFallback;
            }

            MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
            AutoStartCheck.IsChecked = _settings.AutoStartWithWindows;
            ShowVirtualCheck.IsChecked = _settings.ShowVirtualAdapters;
        }

        private void LoadProfiles()
        {
            _allProfiles.Clear();
            var favSet = new HashSet<string>(_settings.FavoriteIds, StringComparer.OrdinalIgnoreCase);

            foreach (var preset in PresetCatalog.GetDefaultPresets())
            {
                if (_settings.IpOverrides.TryGetValue(preset.Id, out var ov))
                {
                    if (!string.IsNullOrWhiteSpace(ov.PrimaryIpv4))
                    {
                        preset.PrimaryIpv4 = ov.PrimaryIpv4;
                    }
                    if (!string.IsNullOrWhiteSpace(ov.SecondaryIpv4))
                    {
                        preset.SecondaryIpv4 = ov.SecondaryIpv4;
                    }
                }

                preset.IsFavorite = favSet.Contains(preset.Id);
                _allProfiles.Add(preset);
            }

            foreach (var custom in _settings.CustomProfiles)
            {
                var copy = custom.Clone();
                copy.IsCustom = true;
                copy.IsFavorite = favSet.Contains(copy.Id);
                _allProfiles.Add(copy);
            }

            UpdateCategoryCounts();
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
            var prevName = (AdapterComboBox.SelectedItem as NetworkAdapterInfo)?.Name ?? _settings.LastSelectedAdapter;
            var adapters = NetworkDnsService.GetAdapters(_settings.ShowVirtualAdapters);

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
            foreach (var p in _allProfiles)
            {
                p.IsActive = false;
            }

            if (adapter == null)
            {
                ActiveDnsText.Text = "Нет активных адаптеров";
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                _trayService.RebuildMenu(_allProfiles, "Нет адаптера", TrayBadgeState.Dhcp);
                return;
            }

            string currentPrimary = adapter.CurrentIpv4Dns.FirstOrDefault() ?? string.Empty;
            DnsProfile? activeProfile = null;

            if (!adapter.IsDhcpDns && !string.IsNullOrWhiteSpace(currentPrimary))
            {
                activeProfile = _allProfiles.FirstOrDefault(p =>
                    string.Equals(p.PrimaryIpv4, currentPrimary, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.SecondaryIpv4, currentPrimary, StringComparison.OrdinalIgnoreCase));
            }

            TrayBadgeState badgeState;
            string trayStatus;

            string dohTag = adapter.IsDhcpDns
                ? string.Empty
                : (adapter.IsDohActive ? " · DoH" : " · UDP");

            if (activeProfile != null)
            {
                activeProfile.IsActive = true;
                ActiveDnsText.Text = $"{activeProfile.Name} · {adapter.CurrentDnsSummary}{dohTag}";

                if (activeProfile.Category == DnsCategory.SmartAi)
                {
                    ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                    badgeState = TrayBadgeState.SmartAi;
                }
                else
                {
                    ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(229, 229, 229));
                    badgeState = TrayBadgeState.Public;
                }

                trayStatus = $"{activeProfile.Name} ({currentPrimary}){dohTag}";
            }
            else if (adapter.IsDhcpDns)
            {
                ActiveDnsText.Text = adapter.CurrentDnsSummary;
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(102, 102, 102));
                badgeState = TrayBadgeState.Dhcp;
                trayStatus = "DHCP (Авто)";
            }
            else
            {
                ActiveDnsText.Text = $"{adapter.CurrentDnsSummary}{dohTag}";
                ActiveStatusDot.Fill = new SolidColorBrush(Color.FromRgb(229, 229, 229));
                badgeState = TrayBadgeState.Public;
                trayStatus = $"{currentPrimary}{dohTag}";
            }

            _trayService.RebuildMenu(_allProfiles, trayStatus, badgeState);
        }

        private void UpdateCategoryCounts()
        {
            CatAllText.Text = $"Все ({_allProfiles.Count})";
            CatFavoritesText.Text = $"Избранное ({_allProfiles.Count(p => p.IsFavorite)})";
            CatSmartAiText.Text = $"Smart DNS ({_allProfiles.Count(p => p.Category == DnsCategory.SmartAi)})";
            CatPublicText.Text = $"Публичные ({_allProfiles.Count(p => p.Category == DnsCategory.Public)})";
            CatPrivacyText.Text = $"AdBlock ({_allProfiles.Count(p => p.Category == DnsCategory.PrivacyAdBlock)})";
            CatCustomText.Text = $"Мои профили ({_allProfiles.Count(p => p.IsCustom)})";
        }

        private void ApplyFilters()
        {
            if (_filteredProfiles == null)
            {
                return;
            }

            string query = SearchBox?.Text?.Trim() ?? string.Empty;

            IEnumerable<DnsProfile> seq = _allProfiles;

            if (CatFavorites.IsChecked == true)
            {
                seq = seq.Where(p => p.IsFavorite);
            }
            else if (CatSmartAi.IsChecked == true)
            {
                seq = seq.Where(p => p.Category == DnsCategory.SmartAi);
            }
            else if (CatPublic.IsChecked == true)
            {
                seq = seq.Where(p => p.Category == DnsCategory.Public);
            }
            else if (CatPrivacy.IsChecked == true)
            {
                seq = seq.Where(p => p.Category == DnsCategory.PrivacyAdBlock);
            }
            else if (CatCustom.IsChecked == true)
            {
                seq = seq.Where(p => p.IsCustom);
            }

            if (!string.IsNullOrWhiteSpace(query))
            {
                seq = seq.Where(p =>
                    p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.PrimaryIpv4.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.SecondaryIpv4.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.DohUrl.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.DotHost.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            if (_sortByPing)
            {
                seq = seq
                    .OrderBy(p => p.LatencyMs.HasValue ? 0 : 1)
                    .ThenBy(p => p.LatencyMs ?? int.MaxValue);
            }

            _filteredProfiles.Clear();
            foreach (var item in seq)
            {
                _filteredProfiles.Add(item);
            }

            EmptyPlaceholder.Visibility = _filteredProfiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task ApplyProfileAsync(DnsProfile profile)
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
                _settings.EnableWindowsDoh,
                _settings.StrictDohNoUdpFallback);

            SetStatus(msg, isError: !ok);
            RefreshAdapters();

            if (ok && !IsVisible)
            {
                _trayService.ShowNotification("DNS переключён", $"{profile.Name} ({profile.PrimaryIpv4})");
            }
        }

        private async Task ResetDhcpAsync()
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

        private async Task FlushDnsAsync()
        {
            var (ok, msg) = await NetworkDnsService.FlushDnsCacheAsync();
            SetStatus(msg, isError: !ok);
        }

        private void SaveSettings()
        {
            _settings.FavoriteIds = _allProfiles.Where(p => p.IsFavorite).Select(p => p.Id).ToList();
            _settings.CustomProfiles = _allProfiles.Where(p => p.IsCustom).Select(p => p.Clone()).ToList();
            ProfileStorageService.Save(_settings);
        }

        private void SetStatus(string message, bool isError = false)
        {
            StatusToastText.Text = message;
            StatusToastText.Foreground = isError
                ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
                : new SolidColorBrush(Color.FromRgb(180, 180, 180));
        }

        // ==================== UI EVENT HANDLERS ====================

        private void AdapterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SelectedAdapter != null && !_isInitializing)
            {
                _settings.LastSelectedAdapter = SelectedAdapter.Name;
                ProfileStorageService.Save(_settings);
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
                _testAllCts.Cancel();
                _testAllCts.Dispose();
                _testAllCts = null;
                TestAllButton.Content = "Тест";
                SetStatus("Проверка остановлена");
                return;
            }

            _testAllCts = new CancellationTokenSource();
            var token = _testAllCts.Token;
            TestAllButton.Content = "Стоп";

            var targets = _filteredProfiles.ToList();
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

                if (_sortByPing)
                {
                    ApplyFilters();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by user
            }
            finally
            {
                TestAllButton.Content = "Тест";
                _testAllCts?.Dispose();
                _testAllCts = null;
            }
        }

        private void SortByPing_Click(object sender, RoutedEventArgs e)
        {
            _sortByPing = !_sortByPing;
            SortPingButton.Background = new SolidColorBrush(_sortByPing
                ? Color.FromRgb(42, 42, 42)
                : Color.FromRgb(30, 30, 30));
            SortPingButton.BorderBrush = new SolidColorBrush(_sortByPing
                ? Color.FromRgb(90, 90, 90)
                : Color.FromRgb(46, 46, 46));
            ApplyFilters();
            SetStatus(_sortByPing ? "Сортировка по пингу включена" : "Стандартный порядок");
        }

        private async void RefreshSmartIps_Click(object sender, RoutedEventArgs e)
        {
            RefreshIpsButton.IsEnabled = false;
            SetStatus("Обновляю IP для Smart DNS...");

            try
            {
                var (count, names) = await SmartDnsRefresher.RefreshSmartDnsIpsAsync(_allProfiles, _settings);
                if (count > 0)
                {
                    ProfileStorageService.Save(_settings);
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

        private void SettingCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }
            _settings.EnableWindowsDoh = EnableDohCheck.IsChecked == true;
            _settings.StrictDohNoUdpFallback = StrictDohCheck.IsChecked == true;
            _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
            ProfileStorageService.Save(_settings);
        }

        private void AutoStartCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }
            bool enable = AutoStartCheck.IsChecked == true;
            _settings.AutoStartWithWindows = enable;
            ProfileStorageService.SetAutoStart(enable);
            ProfileStorageService.Save(_settings);
        }

        private void ShowVirtualCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isInitializing)
            {
                return;
            }
            _settings.ShowVirtualAdapters = ShowVirtualCheck.IsChecked == true;
            ProfileStorageService.Save(_settings);
            RefreshAdapters();
        }

        private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is DnsProfile profile)
            {
                profile.IsFavorite = !profile.IsFavorite;
                SaveSettings();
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
                if (_sortByPing)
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

        private void AddProfile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new EditProfileDialog { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultProfile != null)
            {
                _allProfiles.Add(dlg.ResultProfile);
                SaveSettings();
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
                int idx = _allProfiles.IndexOf(profile);
                if (idx >= 0)
                {
                    _allProfiles[idx] = dlg.ResultProfile;
                }
                SaveSettings();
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
                _allProfiles.Remove(profile);
                SaveSettings();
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
                    foreach (var p in imported)
                    {
                        if (_allProfiles.Any(existing => existing.Id == p.Id))
                        {
                            p.Id = $"custom-{Guid.NewGuid():N}";
                        }
                        _allProfiles.Add(p);
                    }

                    SaveSettings();
                    UpdateCategoryCounts();
                    ApplyFilters();
                    UpdateActiveDnsState();
                    SetStatus($"Импортировано: {imported.Count}");
                }
                catch (Exception ex)
                {
                    SetStatus($"Ошибка импорта: {ex.Message}", isError: true);
                }
            }
        }

        private void ExportProfiles_Click(object sender, RoutedEventArgs e)
        {
            var custom = _allProfiles.Where(p => p.IsCustom).ToList();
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

        protected override void OnClosed(EventArgs e)
        {
            _trayService.Dispose();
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
