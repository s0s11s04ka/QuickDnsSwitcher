using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class ProfileValidator
    {
        public const int MaxNameLength = 80;
        public const int MaxDescriptionLength = 300;
        public const int MaxHostLength = 253;
        public const int MaxUrlLength = 300;
        public const int MaxTagsCount = 8;
        public const int MaxTagLength = 32;

        public static bool IsValidIpv4(string? ip)
        {
            return !string.IsNullOrWhiteSpace(ip) &&
                   IPAddress.TryParse(ip.Trim(), out var parsed) &&
                   parsed.AddressFamily == AddressFamily.InterNetwork;
        }

        public static bool IsValidIpv6(string? ip)
        {
            return !string.IsNullOrWhiteSpace(ip) &&
                   IPAddress.TryParse(ip.Trim(), out var parsed) &&
                   parsed.AddressFamily == AddressFamily.InterNetworkV6;
        }

        public static bool IsValidDohUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            string trimmed = url.Trim();
            if (trimmed.Length > MaxUrlLength || trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
            {
                return false;
            }

            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                   uri.Scheme == Uri.UriSchemeHttps &&
                   !string.IsNullOrWhiteSpace(uri.Host);
        }

        public static bool IsValidDnsHostname(string? host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            string trimmed = host.Trim();
            if (trimmed.Length > MaxHostLength || trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
            {
                return false;
            }

            return Uri.CheckHostName(trimmed) == UriHostNameType.Dns;
        }

        public static bool IsValidWebsiteUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            string trimmed = url.Trim();
            if (trimmed.Length > MaxUrlLength || trimmed.Any(char.IsControl))
            {
                return false;
            }

            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                   (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
                   !string.IsNullOrWhiteSpace(uri.Host);
        }

        public static bool ValidateAndNormalizeProfile(DnsProfile profile, out string error)
        {
            error = string.Empty;

            if (profile == null)
            {
                error = "Профиль не задан.";
                return false;
            }

            string name = (profile.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Введите название профиля.";
                return false;
            }

            if (name.Length > MaxNameLength)
            {
                error = $"Название не должно превышать {MaxNameLength} символов.";
                return false;
            }

            string primaryV4 = (profile.PrimaryIpv4 ?? string.Empty).Trim();
            if (!IsValidIpv4(primaryV4))
            {
                error = "Введите корректный основной IPv4-адрес (например, 1.1.1.1).";
                return false;
            }
            primaryV4 = IPAddress.Parse(primaryV4).ToString();

            string secondaryV4 = (profile.SecondaryIpv4 ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(secondaryV4))
            {
                if (!IsValidIpv4(secondaryV4))
                {
                    error = "Некорректный резервный IPv4-адрес.";
                    return false;
                }
                secondaryV4 = IPAddress.Parse(secondaryV4).ToString();
            }

            string primaryV6 = (profile.PrimaryIpv6 ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(primaryV6))
            {
                if (!IsValidIpv6(primaryV6))
                {
                    error = "Некорректный основной IPv6-адрес.";
                    return false;
                }
                primaryV6 = IPAddress.Parse(primaryV6).ToString();
            }

            string secondaryV6 = (profile.SecondaryIpv6 ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(secondaryV6))
            {
                if (!IsValidIpv6(secondaryV6))
                {
                    error = "Некорректный резервный IPv6-адрес.";
                    return false;
                }
                secondaryV6 = IPAddress.Parse(secondaryV6).ToString();
            }

            string dohUrl = (profile.DohUrl ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(dohUrl))
            {
                if (!IsValidDohUrl(dohUrl))
                {
                    error = "DoH URL должен быть корректной https:// ссылкой без пробелов и управляющих символов.";
                    return false;
                }
                dohUrl = new Uri(dohUrl, UriKind.Absolute).AbsoluteUri;
            }

            string dotHost = (profile.DotHost ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(dotHost) && !IsValidDnsHostname(dotHost))
            {
                error = "DoT Host должен быть корректным доменным именем (без http:// и пробелов).";
                return false;
            }

            string resolveHost = (profile.ResolveHost ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(resolveHost) && !IsValidDnsHostname(resolveHost))
            {
                error = "Домен авто-обновления IP должен быть корректным доменным именем.";
                return false;
            }

            string websiteUrl = (profile.WebsiteUrl ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(websiteUrl) && !IsValidWebsiteUrl(websiteUrl))
            {
                websiteUrl = string.Empty;
            }

            string description = (profile.Description ?? string.Empty).Trim();
            if (description.Length > MaxDescriptionLength)
            {
                description = description.Substring(0, MaxDescriptionLength);
            }
            if (string.IsNullOrWhiteSpace(description))
            {
                description = "Пользовательский DNS-профиль.";
            }

            var normalizedTags = new List<string>();
            if (profile.Tags != null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rawTag in profile.Tags)
                {
                    string t = (rawTag ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(t))
                    {
                        continue;
                    }
                    if (t.Length > MaxTagLength)
                    {
                        t = t.Substring(0, MaxTagLength);
                    }
                    if (seen.Add(t))
                    {
                        normalizedTags.Add(t);
                        if (normalizedTags.Count >= MaxTagsCount)
                        {
                            break;
                        }
                    }
                }
            }

            profile.Name = name;
            profile.Description = description;
            profile.PrimaryIpv4 = primaryV4;
            profile.SecondaryIpv4 = secondaryV4;
            profile.PrimaryIpv6 = primaryV6;
            profile.SecondaryIpv6 = secondaryV6;
            profile.DohUrl = dohUrl;
            profile.DotHost = dotHost;
            profile.ResolveHost = resolveHost;
            profile.WebsiteUrl = websiteUrl;
            profile.Tags = normalizedTags;

            return true;
        }
    }
}
