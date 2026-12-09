using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public record DnsQueryResult(
        bool Success,
        int LatencyMs,
        List<string> Addresses,
        string Transport,
        string? Error = null);

    public record AiResolutionCheckItem(
        string Domain,
        bool Success,
        int LatencyMs,
        List<string> Addresses,
        string? Error = null);

    public static class DnsWireClient
    {
        public const int MaxDohResponseBytes = 65536;

        private static readonly HttpClient SharedDohClient = CreateDohHttpClient();

        private static HttpClient CreateDohHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(3),
                AutomaticDecompression = DecompressionMethods.All
            };

            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
        }

        public static byte[] BuildQueryPacket(string domain, ushort transactionId = 0x1337, ushort qtype = 1)
        {
            if (string.IsNullOrWhiteSpace(domain))
            {
                throw new ArgumentException("Домен не задан.", nameof(domain));
            }

            string normalized = domain.Trim().Trim('.');
            if (normalized.Length == 0 || normalized.Length > 253 || normalized.Any(char.IsControl))
            {
                throw new ArgumentException("Некорректная длина домена.", nameof(domain));
            }

            string[] labels = normalized.Split('.');
            if (labels.Any(l => l.Length == 0 || l.Length > 63))
            {
                throw new ArgumentException("Некорректная метка домена (RFC 1035: 1..63 байта).", nameof(domain));
            }

            var packet = new List<byte>(64)
            {
                (byte)(transactionId >> 8),
                (byte)(transactionId & 0xFF),
                0x01, 0x00, // Standard query, recursion desired
                0x00, 0x01, // QDCOUNT = 1
                0x00, 0x00, // ANCOUNT = 0
                0x00, 0x00, // NSCOUNT = 0
                0x00, 0x00  // ARCOUNT = 0
            };

            foreach (var label in labels)
            {
                byte[] bytes = Encoding.ASCII.GetBytes(label);
                if (bytes.Length == 0 || bytes.Length > 63 || bytes.Any(b => b > 127))
                {
                    throw new ArgumentException("Домен должен содержать корректные ASCII-метки.", nameof(domain));
                }

                packet.Add((byte)bytes.Length);
                packet.AddRange(bytes);
            }

            packet.Add(0x00); // Root label
            packet.Add((byte)(qtype >> 8));
            packet.Add((byte)(qtype & 0xFF));
            packet.Add(0x00);
            packet.Add(0x01); // QCLASS = IN

            return packet.ToArray();
        }

        internal static bool IsValidUdpResponseHeader(byte[] data, ushort expectedTxId)
        {
            if (data == null || data.Length < 12)
            {
                return false;
            }

            ushort actualTxId = (ushort)((data[0] << 8) | data[1]);
            bool isResponse = (data[2] & 0x80) != 0;
            return actualTxId == expectedTxId && isResponse;
        }

        public static (int Rcode, List<string> Addresses) ParseARecordResponse(byte[] data)
        {
            var addresses = new List<string>();
            if (data.Length < 12)
            {
                return (-1, addresses);
            }

            int rcode = data[3] & 0x0F;
            int qdCount = (data[4] << 8) | data[5];
            int anCount = (data[6] << 8) | data[7];

            int offset = 12;

            for (int i = 0; i < qdCount; i++)
            {
                offset = SkipDnsName(data, offset);
                if (offset < 0 || offset + 4 > data.Length)
                {
                    return (rcode, addresses);
                }
                offset += 4; // QTYPE + QCLASS
            }

            for (int i = 0; i < anCount; i++)
            {
                offset = SkipDnsName(data, offset);
                if (offset < 0 || offset + 10 > data.Length)
                {
                    break;
                }

                ushort type = (ushort)((data[offset] << 8) | data[offset + 1]);
                ushort rdLength = (ushort)((data[offset + 8] << 8) | data[offset + 9]);
                offset += 10;

                if (offset + rdLength > data.Length)
                {
                    break;
                }

                if (type == 1 && rdLength == 4)
                {
                    var ip = $"{data[offset]}.{data[offset + 1]}.{data[offset + 2]}.{data[offset + 3]}";
                    addresses.Add(ip);
                }

                offset += rdLength;
            }

            return (rcode, addresses);
        }

        private static int SkipDnsName(byte[] data, int offset)
        {
            if (offset < 0 || offset >= data.Length)
            {
                return -1;
            }

            int safety = 0;
            while (offset < data.Length && safety++ < 128)
            {
                byte len = data[offset];
                if (len == 0)
                {
                    return offset + 1;
                }

                if ((len & 0xC0) == 0xC0)
                {
                    return offset + 2 <= data.Length ? offset + 2 : -1;
                }

                if (len > 63)
                {
                    return -1;
                }

                offset += 1 + len;
            }

            return -1;
        }

        public static async Task<DnsQueryResult> QueryUdpAsync(
            string serverIp,
            string domain,
            int timeoutMs = 2200,
            CancellationToken ct = default)
        {
            if (!IPAddress.TryParse(serverIp, out var ip))
            {
                return new DnsQueryResult(false, 0, new List<string>(), "UDP", "Некорректный IP");
            }

            ushort txId = (ushort)Random.Shared.Next(1, 65535);
            byte[] query;
            try
            {
                query = BuildQueryPacket(domain, txId);
            }
            catch (ArgumentException ex)
            {
                return new DnsQueryResult(false, 0, new List<string>(), "UDP", ex.Message);
            }

            var sw = Stopwatch.StartNew();
            try
            {
                using var udp = new UdpClient(ip.AddressFamily);
                udp.Connect(ip, 53);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(timeoutMs);

                await udp.SendAsync(query, linkedCts.Token).ConfigureAwait(false);
                var received = await udp.ReceiveAsync(linkedCts.Token).ConfigureAwait(false);
                sw.Stop();

                if (!IsValidUdpResponseHeader(received.Buffer, txId))
                {
                    return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "UDP", "Некорректный ответ DNS");
                }

                var (rcode, addresses) = ParseARecordResponse(received.Buffer);
                if (rcode != 0)
                {
                    return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, addresses, "UDP", $"RCODE {rcode}");
                }

                if (addresses.Count == 0)
                {
                    return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, addresses, "UDP", "Нет A-записей");
                }

                return new DnsQueryResult(true, (int)sw.ElapsedMilliseconds, addresses, "UDP");
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "UDP", "Таймаут");
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "UDP", ex.Message);
            }
        }

        public static async Task<DnsQueryResult> QueryDohAsync(
            string dohUrl,
            string domain,
            int timeoutMs = 3500,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(dohUrl))
            {
                return new DnsQueryResult(false, 0, new List<string>(), "DoH", "URL не задан");
            }

            byte[] query;
            try
            {
                query = BuildQueryPacket(domain, 0x0000);
            }
            catch (ArgumentException ex)
            {
                return new DnsQueryResult(false, 0, new List<string>(), "DoH", ex.Message);
            }

            var sw = Stopwatch.StartNew();

            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(timeoutMs);

                using var postReq = new HttpRequestMessage(HttpMethod.Post, dohUrl)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    Content = new ByteArrayContent(query)
                };
                postReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                postReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));

                using var response = await SharedDohClient.SendAsync(postReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
                {
                    string b64 = Convert.ToBase64String(query).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    string sep = dohUrl.Contains('?') ? "&" : "?";
                    using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{dohUrl}{sep}dns={b64}")
                    {
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };
                    getReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));

                    using var getResp = await SharedDohClient.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                        .ConfigureAwait(false);
                    return await ParseDohHttpResponseAsync(getResp, sw, linkedCts.Token).ConfigureAwait(false);
                }

                return await ParseDohHttpResponseAsync(response, sw, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "DoH", "Таймаут DoH");
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "DoH", ex.Message);
            }
        }

        private static async Task<DnsQueryResult> ParseDohHttpResponseAsync(
            HttpResponseMessage response,
            Stopwatch sw,
            CancellationToken ct)
        {
            if (!response.IsSuccessStatusCode)
            {
                sw.Stop();
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "DoH", $"HTTP {(int)response.StatusCode}");
            }

            if (response.Content.Headers.ContentLength > MaxDohResponseBytes)
            {
                sw.Stop();
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "DoH", "Ответ DoH слишком большой");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[4096];
            int total = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxDohResponseBytes)
                {
                    sw.Stop();
                    return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, new List<string>(), "DoH", "Ответ DoH слишком большой");
                }

                ms.Write(buffer, 0, read);
            }

            sw.Stop();
            byte[] body = ms.ToArray();

            var (rcode, addresses) = ParseARecordResponse(body);
            if (rcode != 0)
            {
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, addresses, "DoH", $"RCODE {rcode}");
            }

            if (addresses.Count == 0)
            {
                return new DnsQueryResult(false, (int)sw.ElapsedMilliseconds, addresses, "DoH", "Нет A-записей");
            }

            return new DnsQueryResult(true, (int)sw.ElapsedMilliseconds, addresses, "DoH");
        }

        public static async Task TestProfileAsync(DnsProfile profile, CancellationToken ct = default)
        {
            profile.IsTesting = true;
            profile.TestStatusText = "Проверка...";
            profile.TestState = DnsTestState.Unknown;

            string domain = profile.Category == DnsCategory.SmartAi ? "chatgpt.com" : "example.com";

            try
            {
                DnsQueryResult result;

                if (profile.PreferDoH && !string.IsNullOrWhiteSpace(profile.DohUrl))
                {
                    result = await QueryDohAsync(profile.DohUrl, domain, 3500, ct);
                    if (!result.Success && !string.IsNullOrWhiteSpace(profile.PrimaryIpv4))
                    {
                        var udpFallback = await QueryUdpAsync(profile.PrimaryIpv4, domain, 2200, ct);
                        if (udpFallback.Success)
                        {
                            result = udpFallback;
                        }
                    }
                }
                else
                {
                    result = !string.IsNullOrWhiteSpace(profile.PrimaryIpv4)
                        ? await QueryUdpAsync(profile.PrimaryIpv4, domain, 2200, ct)
                        : new DnsQueryResult(false, 0, new List<string>(), "UDP", "IP не задан");

                    if (!result.Success && !string.IsNullOrWhiteSpace(profile.DohUrl))
                    {
                        var dohFallback = await QueryDohAsync(profile.DohUrl, domain, 3500, ct);
                        if (dohFallback.Success)
                        {
                            result = dohFallback;
                        }
                    }
                }

                if (result.Success)
                {
                    profile.LatencyMs = result.LatencyMs;
                    profile.ResolvedSampleIp = string.Join(", ", result.Addresses);

                    if (result.Addresses.Contains("0.0.0.0"))
                    {
                        profile.TestState = DnsTestState.Warning;
                        profile.TestStatusText = "⚠ 0.0.0.0";
                    }
                    else
                    {
                        profile.TestState = result.LatencyMs <= 120 ? DnsTestState.Good : DnsTestState.Medium;
                        profile.TestStatusText = $"{result.LatencyMs} ms · {result.Transport}";
                    }
                }
                else
                {
                    profile.LatencyMs = null;
                    profile.ResolvedSampleIp = string.Empty;
                    profile.TestState = DnsTestState.Error;
                    profile.TestStatusText = string.IsNullOrWhiteSpace(result.Error) ? "Недоступен" : result.Error;
                }
            }
            finally
            {
                profile.IsTesting = false;
            }
        }

        public static async Task<List<AiResolutionCheckItem>> CheckSystemAiResolutionAsync(CancellationToken ct = default)
        {
            string[] domains = { "chatgpt.com", "claude.ai", "gemini.google.com", "copilot.microsoft.com" };
            var tasks = domains.Select(async domain =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var ips = await Dns.GetHostAddressesAsync(domain, ct).ConfigureAwait(false);
                    sw.Stop();
                    var v4 = ips
                        .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                        .Select(ip => ip.ToString())
                        .Distinct()
                        .Take(2)
                        .ToList();
                    return new AiResolutionCheckItem(domain, v4.Count > 0, (int)sw.ElapsedMilliseconds, v4);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new AiResolutionCheckItem(domain, false, (int)sw.ElapsedMilliseconds, new List<string>(), ex.Message);
                }
            });

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            return results.ToList();
        }
    }
}
