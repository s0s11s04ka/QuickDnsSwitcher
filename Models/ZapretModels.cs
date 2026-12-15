using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace QuickDnsSwitcher.Models
{
    public enum ZapretGameFilterMode
    {
        Disabled,
        All,
        Tcp,
        Udp
    }

    public enum ZapretIpsetMode
    {
        Loaded,
        None,
        Any
    }

    public enum ZapretYoutubeWsMode
    {
        Disabled,
        WsFake,
        WsDisorder,
        WsDisorder2
    }

    public enum ZapretServiceState
    {
        NotInstalled,
        Stopped,
        Running,
        StopPending,
        StartPending,
        Other
    }

    public enum ZapretDiagSeverity
    {
        Ok,
        Warning,
        Error
    }

    public class ZapretSettings
    {
        public string CustomDirectory { get; set; } = string.Empty;
        public string SelectedStrategyFile { get; set; } = "general.bat";
        public bool PreferServiceMode { get; set; } = true;
        public bool AutoStartStandalone { get; set; } = false;
        public bool AutoCheckBundleUpdates { get; set; } = true;
    }

    public sealed class ZapretStrategyInfo
    {
        public string FileName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;

        public override string ToString() => DisplayName;
    }

    public sealed class ZapretGameFilterConfig
    {
        public ZapretGameFilterMode Mode { get; set; } = ZapretGameFilterMode.Disabled;
        public string TcpRange { get; set; } = "1024-65535";
        public string UdpRange { get; set; } = "1024-65535";

        public string ModeDisplay => Mode switch
        {
            ZapretGameFilterMode.All => "TCP и UDP",
            ZapretGameFilterMode.Tcp => "Только TCP",
            ZapretGameFilterMode.Udp => "Только UDP",
            _ => "Выкл"
        };
    }

    public sealed class ZapretActiveFakesInfo
    {
        public string CurrentDiscordFake { get; set; } = "(не найден)";
        public string CurrentGameFake { get; set; } = "(не найден)";
        public List<string> AvailableFakes { get; set; } = new List<string>();
    }

    public sealed class ZapretRuntimeStatus
    {
        public bool IsInstalled { get; set; }
        public int ZapretMajorVersion { get; set; }
        public string ActiveDirectory { get; set; } = string.Empty;
        public string? DetectedExternalDirectory { get; set; }
        public string LocalVersion { get; set; } = string.Empty;
        public ZapretServiceState ZapretServiceState { get; set; } = ZapretServiceState.NotInstalled;
        public string InstalledServiceStrategy { get; set; } = string.Empty;
        public ZapretServiceState WinDivertState { get; set; } = ZapretServiceState.NotInstalled;
        public bool HasWinDivertSys { get; set; }
        public bool IsWinwsRunning { get; set; }
        public int? RunningWinwsPid { get; set; }
        public string? RunningWinwsPath { get; set; }
        public string RunningWinwsName { get; set; } = string.Empty;
        public bool IsManagedProcessRunning { get; set; }

        public bool IsServiceRunning => ZapretServiceState == ZapretServiceState.Running;
        public bool IsActive => IsWinwsRunning || IsServiceRunning;

        public string ModeSummary
        {
            get
            {
                if (!IsInstalled)
                {
                    return "Не установлен";
                }

                if (IsServiceRunning)
                {
                    string strat = string.IsNullOrWhiteSpace(InstalledServiceStrategy)
                        ? "неизвестно"
                        : InstalledServiceStrategy;
                    return $"Служба Windows · {strat}";
                }

                if (ZapretServiceState == ZapretServiceState.StopPending)
                {
                    return "Служба останавливается (конфликт WinDivert?)";
                }

                if (IsWinwsRunning)
                {
                    string procLabel = string.IsNullOrWhiteSpace(RunningWinwsName) ? "winws2.exe" : RunningWinwsName;
                    return IsManagedProcessRunning
                        ? $"Фоновый процесс · PID {RunningWinwsPid}"
                        : $"Внешний {procLabel} · PID {RunningWinwsPid}";
                }

                return ZapretServiceState == ZapretServiceState.Stopped
                    ? "Служба остановлена"
                    : "Остановлен";
            }
        }
    }

    public sealed class ZapretBundleUpdateInfo
    {
        public string LocalVersion { get; set; } = string.Empty;
        public string LatestVersion { get; set; } = string.Empty;
        public bool IsUpdateAvailable { get; set; }
        public string DownloadUrl { get; set; } = string.Empty;
        public string ExpectedSha256 { get; set; } = string.Empty;
        public string ReleaseUrl { get; set; } = string.Empty;
        public long AssetSizeBytes { get; set; }
    }

    public sealed class ZapretDiagItem
    {
        public string Title { get; set; } = string.Empty;
        public string StatusText { get; set; } = string.Empty;
        public string Details { get; set; } = string.Empty;
        public ZapretDiagSeverity Severity { get; set; } = ZapretDiagSeverity.Ok;
        public string? FixActionId { get; set; }
    }

    public sealed class ZapretDiagReport
    {
        public List<ZapretDiagItem> Items { get; set; } = new List<ZapretDiagItem>();
        public List<string> ConflictingBypassServices { get; set; } = new List<string>();
        public bool NeedsTcpTimestamps { get; set; }
        public bool HasOrphanedWinDivert { get; set; }
    }

    public sealed class ZapretTestTarget
    {
        public string Name { get; set; } = string.Empty;
        public string? Url { get; set; }
        public string PingTarget { get; set; } = string.Empty;
        public bool IsPingOnly => string.IsNullOrEmpty(Url);
    }

    public sealed class ZapretTargetTestResult
    {
        public string Name { get; set; } = string.Empty;
        public bool IsPingOnly { get; set; }
        public bool HttpOk { get; set; }
        public string HttpSummary { get; set; } = string.Empty;
        public bool PingOk { get; set; }
        public long? PingMs { get; set; }
        public string PingSummary { get; set; } = string.Empty;

        public bool OverallOk => IsPingOnly ? PingOk : HttpOk;
        public string StatusBadge => OverallOk ? "OK" : "ERR";
        public string DisplayDetail => IsPingOnly
            ? $"Ping: {PingSummary}"
            : $"HTTP: {HttpSummary} · Ping: {PingSummary}";
    }

    public sealed class ZapretStrategyTestResult : INotifyPropertyChanged
    {
        private bool _isBest;
        private bool _isExpanded;

        public string StrategyFile { get; set; } = string.Empty;
        public string StrategyName { get; set; } = string.Empty;
        public int HttpOkCount { get; set; }
        public int HttpTotalCount { get; set; }
        public int PingOkCount { get; set; }
        public int PingTotalCount { get; set; }
        public double? AvgPingMs { get; set; }
        public bool FailedToStart { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string WorkedSummary { get; set; } = string.Empty;
        public string FailedSummary { get; set; } = string.Empty;
        public List<ZapretTargetTestResult> TargetResults { get; set; } = new List<ZapretTargetTestResult>();

        public bool IsBest
        {
            get => _isBest;
            set
            {
                if (_isBest != value)
                {
                    _isBest = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ExpandButtonText));
                }
            }
        }

        public bool HasTargetResults => TargetResults.Count > 0;
        public bool HasWorkedSummary => !string.IsNullOrWhiteSpace(WorkedSummary);
        public bool HasFailedSummary => !string.IsNullOrWhiteSpace(FailedSummary);
        public string ExpandButtonText => IsExpanded ? "Скрыть" : $"Детали ({TargetResults.Count})";

        public string MetricsText => FailedToStart
            ? "Ошибка запуска"
            : $"HTTP: {HttpOkCount}/{HttpTotalCount} · Ping: {PingOkCount}/{PingTotalCount}" +
              (AvgPingMs.HasValue ? $" · {AvgPingMs.Value:F0} ms" : string.Empty);

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? prop = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }
}
