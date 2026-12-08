using System.Collections.Generic;
using System.Linq;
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
            })).ConfigureAwait(false);

            foreach (var (profile, ips) in results)
            {
                if (ips.Count == 0)
                {
                    continue;
                }

                string newPrimary = ips[0];
                string newSecondary = ips.Count > 1 ? ips[1] : profile.SecondaryIpv4;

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
