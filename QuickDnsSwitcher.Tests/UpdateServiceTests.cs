using QuickDnsSwitcher.Services;
using Xunit;

namespace QuickDnsSwitcher.Tests;

public class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.2.0", 1, 2, 0)]
    [InlineData("V1.10.3", 1, 10, 3)]
    [InlineData("v2.0.0-beta.1", 2, 0, 0)]
    public void TryParseTagVersion_ValidTags_ParsesCorrectly(string tag, int major, int minor, int build)
    {
        Assert.True(UpdateService.TryParseTagVersion(tag, out var v));
        Assert.Equal(new Version(major, minor, build), v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v-invalid")]
    public void TryParseTagVersion_InvalidTags_ReturnsFalse(string tag)
    {
        Assert.False(UpdateService.TryParseTagVersion(tag, out _));
    }

    [Theory]
    [InlineData("https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/download/v1.1.0/QuickDnsSwitcher.exe", true)]
    [InlineData("https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/download/v1.1.0/SHA256SUMS.txt", true)]
    [InlineData("http://github.com/s0s11s04ka/QuickDnsSwitcher/releases/download/v1.1.0/QuickDnsSwitcher.exe", false)]
    [InlineData("https://github.com/evil/OtherRepo/releases/download/v1.0.0/QuickDnsSwitcher.exe", false)]
    [InlineData("https://evil.example.com/QuickDnsSwitcher.exe", false)]
    public void IsTrustedReleaseAssetUrl_ChecksExactRepoPrefix(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsTrustedReleaseAssetUrl(url));
    }

    [Theory]
    [InlineData("https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/tag/v1.1.0", true)]
    [InlineData("https://github.com/evil/OtherRepo", false)]
    [InlineData("javascript:alert(1)", false)]
    public void IsTrustedReleasePageUrl_ChecksExactRepoPrefix(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsTrustedReleasePageUrl(url));
    }

    [Fact]
    public void TryParseSha256Sums_ExtractsExactHash()
    {
        string expected = "3B82BF5CBB9C3A5F556DE1513B04FE6AC25A7F3E6244B195A21CE6DC17C89968";
        string sums = $"""
        aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  QuickDnsSwitcher-lite.exe
        {expected.ToLowerInvariant()}  QuickDnsSwitcher.exe
        """;

        Assert.True(UpdateService.TryParseSha256Sums(sums, "QuickDnsSwitcher.exe", out string actual));
        Assert.Equal(expected, actual);

        Assert.False(UpdateService.TryParseSha256Sums("not-a-hash  QuickDnsSwitcher.exe", "QuickDnsSwitcher.exe", out _));
        Assert.False(UpdateService.TryParseSha256Sums(sums, "missing.exe", out _));
    }
}
