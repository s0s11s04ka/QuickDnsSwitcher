using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class SmartDnsRefresher
    {
        public static async Task<(int UpdatedCount, List<string> UpdatedNames)> RefreshSmartDnsIpsAsync(
            IEnumerable<DnsProfile> profiles,
            AppSettings settings,
            CancellationToken ct = default)
        {
            var targets = profiles
                .Where(p => !string.IsNullOrWhiteSpace(p.ResolveHost))
                .ToList();

            int updated = 0;
            var names = new List<string>();

            var results = await Task.WhenAll(targets.Select(async profile =>
            {
                var ips = await ResolveFreshIpv4Async(profile.ResolveHost, ct).ConfigureAwait(false);
                return (profile, ips);
            }));

            foreach (var (profile, ips) in results)
            {
                var publicIps = ips.Where(IsPublicRoutableIpv4).Distinct().ToList();
                if (publicIps.Count == 0)
                {
                    continue;
                }

                string newPrimary = publicIps[0];
                string newSecondary = publicIps.Count > 1 ? publicIps[1] : profile.SecondaryIpv4;

                if (profile.PrimaryIpv4 != newPrimary || profile.SecondaryIpv4 != newSecondary)
                {
                    profile.PrimaryIpv4 = newPrimary;
                    profile.SecondaryIpv4 = newSecondary;

                    settings.IpOverrides[profile.Id] = new IpOverride
                    {
                        PrimaryIpv4 = newPrimary,
                        SecondaryIpv4 = newSecondary
                    };

                    updated++;
                    names.Add(profile.Name);
                }
            }

            return (updated, names);
        }

        internal static bool IsPublicRoutableIpv4(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip) ||
                !IPAddress.TryParse(ip.Trim(), out var parsed) ||
                parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            byte[] b = parsed.GetAddressBytes();
            if (b[0] == 0) return false;                                     // 0.0.0.0/8 ("this network")
            if (b[0] == 10) return false;                                    // 10.0.0.0/8 (RFC1918)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;      // 100.64.0.0/10 (CGNAT)
            if (b[0] == 127) return false;                                   // 127.0.0.0/8 (Loopback)
            if (b[0] == 169 && b[1] == 254) return false;                    // 169.254.0.0/16 (Link-local)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;       // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;         // 192.0.0.0/24 (IETF)
            if (b[0] == 192 && b[1] == 168) return false;                    // 192.168.0.0/16 (RFC1918)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;     // 198.18.0.0/15 (Benchmark)
            if (b[0] >= 224) return false;                                   // Multicast & reserved

            return true;
        }

        private static async Task<List<string>> ResolveFreshIpv4Async(string host, CancellationToken ct)
        {
            var res = await DnsWireClient.QueryDohAsync("https://cloudflare-dns.com/dns-query", host, 3500, ct).ConfigureAwait(false);
            if (res.Success && res.Addresses.Count > 0)
            {
                return res.Addresses;
            }

            res = await DnsWireClient.QueryDohAsync("https://dns.google/dns-query", host, 3500, ct).ConfigureAwait(false);
            if (res.Success && res.Addresses.Count > 0)
            {
                return res.Addresses;
            }

            res = await DnsWireClient.QueryUdpAsync("1.1.1.1", host, 2500, ct).ConfigureAwait(false);
            if (res.Success && res.Addresses.Count > 0)
            {
                return res.Addresses;
            }

            res = await DnsWireClient.QueryUdpAsync("8.8.8.8", host, 2500, ct).ConfigureAwait(false);
            return res.Success ? res.Addresses : new List<string>();
        }
    }
}
