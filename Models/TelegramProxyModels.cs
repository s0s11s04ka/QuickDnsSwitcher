using System;

namespace QuickDnsSwitcher.Models
{
    public class TelegramProxySettings
    {
        public bool Enabled { get; set; } = false;
        public string ListenHost { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 1443;
        public string Secret { get; set; } = string.Empty;
        public string DcRedirects { get; set; } = "2:149.154.167.220, 4:149.154.167.220";
        public int PoolSize { get; set; } = 6;
        public bool EnableTlsFronting { get; set; } = true;
        public string FrontingSni { get; set; } = "sprinthost.ru";
        public bool EnableCfFallback { get; set; } = true;
        public string CustomCfDomains { get; set; } = string.Empty;
        public bool EnableTcpFallback { get; set; } = true;
        public bool UsePaddedSecretInLink { get; set; } = true;
    }

    public sealed class TelegramProxyStatsSnapshot
    {
        public bool IsRunning { get; set; }
        public string ListenHost { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 1443;
        public long ActiveConnections { get; set; }
        public long TotalConnections { get; set; }
        public long WsDirectConnections { get; set; }
        public long WsFrontingConnections { get; set; }
        public long CfFallbackConnections { get; set; }
        public long TcpFallbackConnections { get; set; }
        public long PoolHits { get; set; }
        public long BadHandshakes { get; set; }
        public long BytesUp { get; set; }
        public long BytesDown { get; set; }

        public string FormattedSummary => !IsRunning
            ? "Выключен"
            : $"Активен {ListenHost}:{Port} · сессий: {ActiveConnections} (всего {TotalConnections}) · ▲ {FormatBytes(BytesUp)} ▼ {FormatBytes(BytesDown)}";

        public static string FormatBytes(long bytes)
        {
            double v = bytes;
            string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
            int idx = 0;
            while (v >= 1024 && idx < units.Length - 1)
            {
                v /= 1024;
                idx++;
            }
            return idx == 0 ? $"{v:F0} {units[idx]}" : $"{v:F1} {units[idx]}";
        }
    }

    public sealed class TelegramProxyLogEntry
    {
        public DateTime Timestamp { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class TelegramDcProbeResult
    {
        public int Dc { get; set; }
        public string Target { get; set; } = string.Empty;
        public bool DirectWsOk { get; set; }
        public long? DirectWsMs { get; set; }
        public bool FrontingWsOk { get; set; }
        public long? FrontingWsMs { get; set; }
        public string Summary { get; set; } = string.Empty;
    }
}
