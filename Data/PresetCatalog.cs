using System.Collections.Generic;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Data
{
    public static class PresetCatalog
    {
        public static List<DnsProfile> GetDefaultPresets()
        {
            return new List<DnsProfile>
            {
                // ==================== SMART DNS ====================
                new DnsProfile
                {
                    Id = "pereval-top",
                    Name = "Pereval.top DNS",
                    Description = "Smart DNS (DoH) для ChatGPT, Claude, Gemini, Google AI Studio, Antigravity",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "153.80.200.170",
                    DohUrl = "https://free.pereval.top/dns-query",
                    DotHost = "free.pereval.top",
                    ResolveHost = "free.pereval.top",
                    PreferDoH = true,
                    WebsiteUrl = "https://pereval.top"
                },
                new DnsProfile
                {
                    Id = "malw-link",
                    Name = "Malw.link DNS",
                    Description = "Smart DNS + SNI Proxy для ChatGPT, Claude, Gemini, Copilot, JetBrains, Notion",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "179.254.166.171",
                    SecondaryIpv4 = "164.5.224.81",
                    PrimaryIpv6 = "2a12:bec4:1bb0:27dd::2",
                    SecondaryIpv6 = "2a13:82c0:0:d::3",
                    DohUrl = "https://dns.malw.link/dns-query",
                    DotHost = "dns.malw.link",
                    ResolveHost = "dns.malw.link",
                    PreferDoH = false,
                    WebsiteUrl = "https://malw.link"
                },
                new DnsProfile
                {
                    Id = "comss-one",
                    Name = "Comss.one DNS",
                    Description = "Быстрый Smart DNS + AdBlock для ChatGPT, Gemini, Copilot, Grok",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "45.8.146.108",
                    SecondaryIpv4 = "45.8.146.110",
                    PrimaryIpv6 = "2a03:6f00:a::3f24",
                    SecondaryIpv6 = "2a03:6f00:a::2944",
                    DohUrl = "https://dns.comss.one/dns-query",
                    DotHost = "dns.comss.one",
                    ResolveHost = "dns.comss.one",
                    PreferDoH = false,
                    WebsiteUrl = "https://www.comss.ru/page.php?id=7315"
                },
                new DnsProfile
                {
                    Id = "comss-backup",
                    Name = "Comss.one (Резерв)",
                    Description = "Резервный пул узлов Comss.one Smart DNS + AdBlock",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "212.109.221.20",
                    SecondaryIpv4 = "91.107.124.176",
                    PrimaryIpv6 = "2a03:6f00:a::3f24",
                    SecondaryIpv6 = "2a03:6f00:a::2944",
                    DohUrl = "https://dns.comss.one/dns-query",
                    DotHost = "dns.comss.one",
                    ResolveHost = string.Empty,
                    PreferDoH = false,
                    WebsiteUrl = "https://www.comss.ru/page.php?id=7315"
                },
                new DnsProfile
                {
                    Id = "magic-dns",
                    Name = "MagicDNS",
                    Description = "Smart DNS (DoH) для ChatGPT, Gemini, Google AI Studio, Claude",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "217.144.190.216",
                    SecondaryIpv4 = "109.120.187.249",
                    DohUrl = "https://dns.magicdns.ru/dns-query",
                    DotHost = "dns.magicdns.ru",
                    ResolveHost = "dns.magicdns.ru",
                    PreferDoH = true,
                    WebsiteUrl = "https://magicdns.ru"
                },
                new DnsProfile
                {
                    Id = "geohide-dns",
                    Name = "GeoHide DNS",
                    Description = "Smart DNS + SNI Proxy для ChatGPT, Claude, Gemini",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "37.221.93.141",
                    SecondaryIpv4 = "143.20.64.192",
                    DohUrl = "https://dns.geohide.ru/dns-query",
                    DotHost = "dns.geohide.ru",
                    ResolveHost = "dns.geohide.ru",
                    PreferDoH = false,
                    WebsiteUrl = "https://geohide.ru"
                },
                new DnsProfile
                {
                    Id = "xbox-dns",
                    Name = "Xbox DNS",
                    Description = "Smart DNS для Xbox Live, игр и ИИ (при 0.0.0.0 нужен DoH или активация IP)",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "111.88.96.57",
                    SecondaryIpv4 = "111.88.96.56",
                    DohUrl = "https://xbox-dns.ru/dns-query",
                    DotHost = "xbox-dns.ru",
                    ResolveHost = "xbox-dns.ru",
                    PreferDoH = false,
                    WebsiteUrl = "https://xbox-dns.ru"
                },
                new DnsProfile
                {
                    Id = "astracat-dns",
                    Name = "AstraCat DNS",
                    Description = "Smart DNS (SNIx) для игр и ИИ",
                    Category = DnsCategory.SmartAi,
                    PrimaryIpv4 = "135.106.217.200",
                    SecondaryIpv4 = "77.239.113.0",
                    DohUrl = "https://dns.astracat.ru/dns-query",
                    DotHost = "dns.astracat.ru",
                    ResolveHost = "dns.astracat.ru",
                    PreferDoH = false,
                    WebsiteUrl = "https://astracat.ru"
                },

                // ==================== PUBLIC DNS ====================
                new DnsProfile
                {
                    Id = "cloudflare",
                    Name = "Cloudflare DNS",
                    Description = "Быстрый публичный DNS без фильтрации и логирования",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "1.1.1.1",
                    SecondaryIpv4 = "1.0.0.1",
                    PrimaryIpv6 = "2606:4700:4700::1111",
                    SecondaryIpv6 = "2606:4700:4700::1001",
                    DohUrl = "https://cloudflare-dns.com/dns-query",
                    DotHost = "one.one.one.one",
                    WebsiteUrl = "https://1.1.1.1"
                },
                new DnsProfile
                {
                    Id = "google",
                    Name = "Google Public DNS",
                    Description = "Стандартный публичный DNS от Google",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "8.8.8.8",
                    SecondaryIpv4 = "8.8.4.4",
                    PrimaryIpv6 = "2001:4860:4860::8888",
                    SecondaryIpv6 = "2001:4860:4860::8844",
                    DohUrl = "https://dns.google/dns-query",
                    DotHost = "dns.google",
                    WebsiteUrl = "https://dns.google"
                },
                new DnsProfile
                {
                    Id = "quad9",
                    Name = "Quad9 (Security)",
                    Description = "Защита от фишинга и вредоносных доменов, DNSSEC",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "9.9.9.9",
                    SecondaryIpv4 = "149.112.112.112",
                    PrimaryIpv6 = "2620:fe::fe",
                    SecondaryIpv6 = "2620:fe::9",
                    DohUrl = "https://dns.quad9.net/dns-query",
                    DotHost = "dns.quad9.net",
                    WebsiteUrl = "https://www.quad9.net"
                },
                new DnsProfile
                {
                    Id = "quad9-unfiltered",
                    Name = "Quad9 (Без фильтров)",
                    Description = "Публичный Quad9 без блокировки угроз и DNSSEC",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "9.9.9.10",
                    SecondaryIpv4 = "149.112.112.10",
                    PrimaryIpv6 = "2620:fe::10",
                    SecondaryIpv6 = "2620:fe::fe:10",
                    DohUrl = "https://dns10.quad9.net/dns-query",
                    DotHost = "dns10.quad9.net",
                    WebsiteUrl = "https://www.quad9.net"
                },
                new DnsProfile
                {
                    Id = "opendns",
                    Name = "OpenDNS (Cisco)",
                    Description = "Публичный DNS от Cisco с базовой защитой от фишинга",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "208.67.222.222",
                    SecondaryIpv4 = "208.67.220.220",
                    PrimaryIpv6 = "2620:119:35::35",
                    SecondaryIpv6 = "2620:119:53::53",
                    DohUrl = "https://doh.opendns.com/dns-query",
                    DotHost = "dns.opendns.com",
                    WebsiteUrl = "https://www.opendns.com"
                },
                new DnsProfile
                {
                    Id = "dns-sb",
                    Name = "DNS.SB",
                    Description = "Независимый публичный DNS без логов и фильтрации",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "185.222.222.222",
                    SecondaryIpv4 = "45.11.45.11",
                    PrimaryIpv6 = "2a09::",
                    SecondaryIpv6 = "2a11::",
                    DohUrl = "https://doh.dns.sb/dns-query",
                    DotHost = "dot.sb",
                    WebsiteUrl = "https://dns.sb"
                },
                new DnsProfile
                {
                    Id = "yandex-basic",
                    Name = "Яндекс DNS (Базовый)",
                    Description = "Локальный DNS без фильтрации трафика",
                    Category = DnsCategory.Public,
                    PrimaryIpv4 = "77.88.8.8",
                    SecondaryIpv4 = "77.88.8.1",
                    PrimaryIpv6 = "2a02:6b8::feed:0ff",
                    SecondaryIpv6 = "2a02:6b8:0:1::feed:0ff",
                    DohUrl = "https://common.dot.dns.yandex.net/dns-query",
                    DotHost = "common.dot.dns.yandex.net",
                    WebsiteUrl = "https://dns.yandex.ru"
                },

                // ==================== PRIVACY & ADBLOCK ====================
                new DnsProfile
                {
                    Id = "adguard-adblock",
                    Name = "AdGuard DNS (AdBlock)",
                    Description = "Блокировка рекламы, трекеров и фишинга",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "94.140.14.14",
                    SecondaryIpv4 = "94.140.15.15",
                    PrimaryIpv6 = "2a10:50c0::ad1:ff",
                    SecondaryIpv6 = "2a10:50c0::ad2:ff",
                    DohUrl = "https://dns.adguard-dns.com/dns-query",
                    DotHost = "dns.adguard-dns.com",
                    WebsiteUrl = "https://adguard-dns.io"
                },
                new DnsProfile
                {
                    Id = "adguard-unfiltered",
                    Name = "AdGuard DNS (Без фильтров)",
                    Description = "Приватный DNS AdGuard без фильтрации доменов",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "94.140.14.140",
                    SecondaryIpv4 = "94.140.14.141",
                    PrimaryIpv6 = "2a10:50c0::1:ff",
                    SecondaryIpv6 = "2a10:50c0::2:ff",
                    DohUrl = "https://unfiltered.adguard-dns.com/dns-query",
                    DotHost = "unfiltered.adguard-dns.com",
                    WebsiteUrl = "https://adguard-dns.io"
                },
                new DnsProfile
                {
                    Id = "cloudflare-malware",
                    Name = "Cloudflare Malware Block",
                    Description = "Cloudflare с блокировкой вредоносных доменов",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "1.1.1.2",
                    SecondaryIpv4 = "1.0.0.2",
                    PrimaryIpv6 = "2606:4700:4700::1112",
                    SecondaryIpv6 = "2606:4700:4700::1002",
                    DohUrl = "https://security.cloudflare-dns.com/dns-query",
                    DotHost = "security.cloudflare-dns.com",
                    WebsiteUrl = "https://1.1.1.1/family/"
                },
                new DnsProfile
                {
                    Id = "mullvad-adblock",
                    Name = "Mullvad DNS (AdBlock)",
                    Description = "Приватный DNS без логов с блокировкой рекламы и трекеров",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "194.242.2.3",
                    SecondaryIpv4 = "194.242.2.2",
                    PrimaryIpv6 = "2a07:e340::3",
                    SecondaryIpv6 = "2a07:e340::2",
                    DohUrl = "https://adblock.dns.mullvad.net/dns-query",
                    DotHost = "adblock.dns.mullvad.net",
                    WebsiteUrl = "https://mullvad.net/en/help/dns-over-https-and-dns-over-tls"
                },
                new DnsProfile
                {
                    Id = "controld-p0",
                    Name = "Control D Free (Без фильтров)",
                    Description = "Бесплатный публичный DNS Control D без фильтрации",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "76.76.2.0",
                    SecondaryIpv4 = "76.76.10.0",
                    PrimaryIpv6 = "2606:1a40::",
                    SecondaryIpv6 = "2606:1a40:1::",
                    DohUrl = "https://freedns.controld.com/p0",
                    DotHost = "p0.freedns.controld.com",
                    WebsiteUrl = "https://controld.com/free-dns"
                },
                new DnsProfile
                {
                    Id = "controld-p2",
                    Name = "Control D Free (AdBlock + Malware)",
                    Description = "Control D с блокировкой рекламы, трекеров и угроз",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "76.76.2.2",
                    SecondaryIpv4 = "76.76.10.2",
                    PrimaryIpv6 = "2606:1a40::2",
                    SecondaryIpv6 = "2606:1a40:1::2",
                    DohUrl = "https://freedns.controld.com/p2",
                    DotHost = "p2.freedns.controld.com",
                    WebsiteUrl = "https://controld.com/free-dns"
                },
                new DnsProfile
                {
                    Id = "cleanbrowsing-sec",
                    Name = "CleanBrowsing (Security)",
                    Description = "Блокировка фишинга, спама и вредоносных доменов",
                    Category = DnsCategory.PrivacyAdBlock,
                    PrimaryIpv4 = "185.228.168.9",
                    SecondaryIpv4 = "185.228.169.9",
                    PrimaryIpv6 = "2a0d:2a00:1::2",
                    SecondaryIpv6 = "2a0d:2a00:2::2",
                    DohUrl = "https://doh.cleanbrowsing.org/doh/security-filter/",
                    DotHost = "security-filter-dns.cleanbrowsing.org",
                    WebsiteUrl = "https://cleanbrowsing.org/filters"
                }
            };
        }
    }
}
