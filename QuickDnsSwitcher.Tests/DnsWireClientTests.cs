using QuickDnsSwitcher.Services;
using Xunit;

namespace QuickDnsSwitcher.Tests;

public class DnsWireClientTests
{
    [Fact]
    public void BuildQueryPacket_ValidDomain_EncodesLabelsCorrectly()
    {
        byte[] pkt = DnsWireClient.BuildQueryPacket("example.com", 0xABCD);

        Assert.Equal(0xAB, pkt[0]);
        Assert.Equal(0xCD, pkt[1]);
        Assert.Equal(7, pkt[12]); // "example"
        Assert.Equal((byte)'e', pkt[13]);
        Assert.Equal(3, pkt[20]); // "com"
        Assert.Equal(0, pkt[24]); // root terminator
        Assert.Equal(1, pkt[26]); // QTYPE A
        Assert.Equal(1, pkt[28]); // QCLASS IN
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    public void BuildQueryPacket_EmptyOrInvalidDomain_ThrowsArgumentException(string domain)
    {
        Assert.Throws<ArgumentException>(() => DnsWireClient.BuildQueryPacket(domain));
    }

    [Fact]
    public void BuildQueryPacket_LabelTooLong_ThrowsArgumentException()
    {
        string longLabel = new string('a', 64) + ".com";
        Assert.Throws<ArgumentException>(() => DnsWireClient.BuildQueryPacket(longLabel));
    }

    [Fact]
    public void BuildQueryPacket_DomainTooLong_ThrowsArgumentException()
    {
        string longDomain = string.Join(".", Enumerable.Repeat(new string('a', 50), 5)) + ".com";
        Assert.Throws<ArgumentException>(() => DnsWireClient.BuildQueryPacket(longDomain));
    }

    [Fact]
    public void ParseARecordResponse_WithCompressionPointer_ExtractsIpv4()
    {
        byte[] response =
        {
            0x13, 0x37, 0x81, 0x80, // TxId=0x1337, QR=1, RCODE=0
            0x00, 0x01,             // QDCOUNT=1
            0x00, 0x01,             // ANCOUNT=1
            0x00, 0x00, 0x00, 0x00, // NSCOUNT=0, ARCOUNT=0
            // Question: example.com A IN
            7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
            3, (byte)'c', (byte)'o', (byte)'m', 0,
            0x00, 0x01, 0x00, 0x01,
            // Answer: pointer 0xC00C, TYPE=A, CLASS=IN, TTL=60, RDLEN=4, IP=93.184.216.34
            0xC0, 0x0C,
            0x00, 0x01, 0x00, 0x01,
            0x00, 0x00, 0x00, 0x3C,
            0x00, 0x04,
            93, 184, 216, 34
        };

        var (rcode, addresses) = DnsWireClient.ParseARecordResponse(response);

        Assert.Equal(0, rcode);
        Assert.Single(addresses);
        Assert.Equal("93.184.216.34", addresses[0]);
    }

    [Fact]
    public void ParseARecordResponse_ZeroIp_ReturnsZeroAddress()
    {
        byte[] response =
        {
            0x00, 0x01, 0x81, 0x80,
            0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
            1, (byte)'a', 0, 0x00, 0x01, 0x00, 0x01,
            0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x05, 0x00, 0x04,
            0, 0, 0, 0
        };

        var (rcode, addresses) = DnsWireClient.ParseARecordResponse(response);

        Assert.Equal(0, rcode);
        Assert.Contains("0.0.0.0", addresses);
    }

    [Fact]
    public void ParseARecordResponse_TruncatedOrCorruptPacket_DoesNotThrow()
    {
        byte[] truncated = { 0x13, 0x37, 0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x07, (byte)'a' };
        var (_, addresses) = DnsWireClient.ParseARecordResponse(truncated);
        Assert.Empty(addresses);

        byte[] tooShort = { 0x01, 0x02 };
        var (rcode, addrs2) = DnsWireClient.ParseARecordResponse(tooShort);
        Assert.Equal(-1, rcode);
        Assert.Empty(addrs2);
    }

    [Fact]
    public void ParseARecordResponse_InvalidLabelLengthInCompressionRange_StopsSafely()
    {
        byte[] invalidLabel =
        {
            0x13, 0x37, 0x81, 0x80,
            0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
            0x7F, (byte)'a', 0x00 // invalid length 127 (>63)
        };

        var (_, addresses) = DnsWireClient.ParseARecordResponse(invalidLabel);
        Assert.Empty(addresses);
    }

    [Fact]
    public void IsValidUdpResponseHeader_ChecksTxIdAndQrBit()
    {
        byte[] valid = new byte[12];
        valid[0] = 0x12;
        valid[1] = 0x34;
        valid[2] = 0x81; // QR = 1

        Assert.True(DnsWireClient.IsValidUdpResponseHeader(valid, 0x1234));
        Assert.False(DnsWireClient.IsValidUdpResponseHeader(valid, 0x9999));

        byte[] requestNotResponse = new byte[12];
        requestNotResponse[0] = 0x12;
        requestNotResponse[1] = 0x34;
        requestNotResponse[2] = 0x01; // QR = 0

        Assert.False(DnsWireClient.IsValidUdpResponseHeader(requestNotResponse, 0x1234));
        Assert.False(DnsWireClient.IsValidUdpResponseHeader(new byte[5], 0x1234));
    }
}
