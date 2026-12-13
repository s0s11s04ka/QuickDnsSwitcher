using System.Collections.Generic;

namespace QuickDnsSwitcher.Models
{
    public class IpOverride
    {
        public string PrimaryIpv4 { get; set; } = string.Empty;
        public string SecondaryIpv4 { get; set; } = string.Empty;
    }

    public class AppSettings
    {
        public List<string> FavoriteIds { get; set; } = new List<string>
        {
            "pereval-top",
            "malw-link",
            "comss-one",
            "magic-dns",
            "cloudflare",
            "google",
            "quad9"
        };

        public List<DnsProfile> CustomProfiles { get; set; } = new List<DnsProfile>();

        public Dictionary<string, IpOverride> IpOverrides { get; set; } = new Dictionary<string, IpOverride>();

        public bool EnableWindowsDoh { get; set; } = true;
        public bool StrictDohNoUdpFallback { get; set; } = true;
        public bool MinimizeToTray { get; set; } = true;
        public bool AutoStartWithWindows { get; set; } = false;
        public bool ShowVirtualAdapters { get; set; } = false;
        public string? LastSelectedAdapter { get; set; }
        public SplitDnsSettings SplitDns { get; set; } = new SplitDnsSettings();
        public ZapretSettings Zapret { get; set; } = new ZapretSettings();
        public TelegramProxySettings TelegramProxy { get; set; } = new TelegramProxySettings();
    }
}
