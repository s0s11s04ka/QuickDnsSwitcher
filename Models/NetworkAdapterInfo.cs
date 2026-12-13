using System.Collections.Generic;

namespace QuickDnsSwitcher.Models
{
    public class NetworkAdapterInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public bool IsUp { get; set; }
        public bool IsVirtual { get; set; }
        public List<string> CurrentIpv4Dns { get; set; } = new List<string>();
        public List<string> CurrentIpv6Dns { get; set; } = new List<string>();
        public bool IsDhcpDns { get; set; }
        public bool IsDohActive { get; set; }

        public bool HasActiveIpv6Dns => CurrentIpv6Dns.Count > 0;
        public string Ipv6DnsSummary => string.Join(", ", CurrentIpv6Dns);

        public string DisplayName => IsVirtual ? $"{Name} [Вирт.]" : Name;

        public string CurrentDnsSummary
        {
            get
            {
                if (IsDhcpDns && CurrentIpv4Dns.Count == 0)
                {
                    return "DHCP (Авто)";
                }

                var list = CurrentIpv4Dns.Count > 0 ? string.Join(", ", CurrentIpv4Dns) : "Не задан";
                return IsDhcpDns ? $"DHCP ({list})" : list;
            }
        }

        public override string ToString() => DisplayName;
    }
}
