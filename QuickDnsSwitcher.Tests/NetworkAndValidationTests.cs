using QuickDnsSwitcher.Models;
using QuickDnsSwitcher.Services;
using Xunit;

namespace QuickDnsSwitcher.Tests;

public class NetworkAndValidationTests
{
    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData("179.254.166.171", true)]
    [InlineData("2001:4860:4860::8888", false)]
    [InlineData("999.1.1.1", false)]
    [InlineData("1.1.1.1; whoami", false)]
    [InlineData("", false)]
    public void IsValidIpv4_ValidatesStrictly(string ip, bool expected)
    {
        Assert.Equal(expected, NetworkDnsService.IsValidIpv4(ip));
    }

    [Theory]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("2a12:bec4:1bb0:27dd::2", true)]
    [InlineData("1.1.1.1", false)]
    [InlineData("not-an-ip", false)]
    public void IsValidIpv6_ValidatesStrictly(string ip, bool expected)
    {
        Assert.Equal(expected, NetworkDnsService.IsValidIpv6(ip));
    }

    [Theory]
    [InlineData("https://dns.malw.link/dns-query", true)]
    [InlineData("http://dns.malw.link/dns-query", false)]
    [InlineData("https://dns.google/dns-query\nwhoami", false)]
    [InlineData("https://dns.google/dns query", false)]
    [InlineData("", false)]
    public void IsValidDohUrl_ValidatesStrictly(string url, bool expected)
    {
        Assert.Equal(expected, NetworkDnsService.IsValidDohUrl(url));
    }

    [Theory]
    [InlineData("dns.malw.link", true)]
    [InlineData("one.one.one.one", true)]
    [InlineData("https://dns.malw.link", false)]
    [InlineData("bad host", false)]
    [InlineData("", false)]
    public void IsValidDnsHostname_ValidatesStrictly(string host, bool expected)
    {
        Assert.Equal(expected, ProfileValidator.IsValidDnsHostname(host));
    }

    [Fact]
    public void EscapePowerShellSingleQuote_DoublesQuotes()
    {
        Assert.Equal("Wi-Fi ''Home''", NetworkDnsService.EscapePowerShellSingleQuote("Wi-Fi 'Home'"));
    }

    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData("45.8.146.108", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.16.1.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("224.0.0.1", false)]
    public void IsPublicRoutableIpv4_RejectsPrivateAndReservedIps(string ip, bool expected)
    {
        Assert.Equal(expected, SmartDnsRefresher.IsPublicRoutableIpv4(ip));
    }

    [Fact]
    public void ValidateAndNormalizeProfile_NormalizesAndRejectsInvalid()
    {
        var valid = new DnsProfile
        {
            Name = "  My Custom DNS  ",
            PrimaryIpv4 = " 1.1.1.1 ",
            SecondaryIpv4 = " 1.0.0.1 ",
            DohUrl = " https://cloudflare-dns.com/dns-query ",
            DotHost = " one.one.one.one ",
            ResolveHost = " cloudflare-dns.com ",
            Description = "   "
        };

        Assert.True(ProfileValidator.ValidateAndNormalizeProfile(valid, out string err));
        Assert.Equal(string.Empty, err);
        Assert.Equal("My Custom DNS", valid.Name);
        Assert.Equal("1.1.1.1", valid.PrimaryIpv4);
        Assert.Equal("Пользовательский DNS-профиль.", valid.Description);

        var badDot = valid.Clone();
        badDot.DotHost = "https://not-a-hostname";
        Assert.False(ProfileValidator.ValidateAndNormalizeProfile(badDot, out _));
    }

    [Fact]
    public void ImportProfiles_FiltersInvalidEntriesAndNormalizesValidOnes()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"qds_test_{Guid.NewGuid():N}.json");
        try
        {
            string json = """
            [
              {
                "Name": "Valid Test",
                "PrimaryIpv4": " 8.8.8.8 ",
                "DohUrl": "https://dns.google/dns-query",
                "DotHost": "dns.google"
              },
              {
                "Name": "Injection Attempt",
                "PrimaryIpv4": "8.8.8.8; calc.exe"
              },
              {
                "Name": "Bad DoH",
                "PrimaryIpv4": "1.1.1.1",
                "DohUrl": "http://insecure.example/dns-query"
              }
            ]
            """;
            File.WriteAllText(tempFile, json);

            var imported = ProfileStorageService.ImportProfiles(tempFile);
            Assert.Single(imported);
            Assert.Equal("Valid Test", imported[0].Name);
            Assert.Equal("8.8.8.8", imported[0].PrimaryIpv4);
            Assert.True(imported[0].IsCustom);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
