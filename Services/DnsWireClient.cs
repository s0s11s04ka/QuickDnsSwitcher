using System;
using System.Collections.Concurrent;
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

    public sealed record DnsQuestion(
        ushort TransactionId,
        string Domain,
        ushort QType,
        ushort QClass,
        int QuestionEndOffset);

    public static class DnsWireClient
    {
        public const int MaxDohResponseBytes = 65536;

        private static readonly HttpClient SharedDohClient = CreateDohHttpClient(bootstrapIps: null);
        private static readonly ConcurrentDictionary<string, HttpClient> BootstrapClients = new ConcurrentDictionary<string, HttpClient>(StringComparer.OrdinalIgnoreCase);

        private static HttpClient CreateDohHttpClient(IReadOnlyList<IPAddress>? bootstrapIps)
        {
            var capturedIps = bootstrapIps?
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                .Distinct()
                .ToArray() ?? Array.Empty<IPAddress>();

            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                ConnectTimeout = TimeSpan.FromMilliseconds(1800),
                AutomaticDecompression = DecompressionMethods.All
            };

            if (capturedIps.Length > 0)
            {
                handler.ConnectCallback = async (context, cancellationToken) =>
                {
                    int port = context.DnsEndPoint.Port > 0 ? context.DnsEndPoint.Port : 443;
                    Exception? lastEx = null;

                    foreach (var ip in capturedIps)
                    {
                        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = true
                        };

                        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        attemptCts.CancelAfter(900);

                        try
                        {
                            await socket.ConnectAsync(new IPEndPoint(ip, port), attemptCts.Token).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            lastEx = ex;
                            socket.Dispose();
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    }

                    // Fall back once to system DNS resolution if all bootstrap IPs failed/timed out.
                    var fallbackSocket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await fallbackSocket.ConnectAsync(context.DnsEndPoint.Host, port, cancellationToken).ConfigureAwait(false);
                        return new NetworkStream(fallbackSocket, ownsSocket: true);
                    }
                    catch
                    {
                        fallbackSocket.Dispose();
                        if (lastEx != null)
                        {
                            throw lastEx;
                        }
                        throw;
                    }
                };
            }

            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
        }

        public static void ResetBootstrapClients()
        {
            foreach (var key in BootstrapClients.Keys.ToList())
            {
                if (BootstrapClients.TryRemove(key, out var client))
                {
                    try
                    {
                        client.Dispose();
                    }
                    catch
                    {
                        // Best-effort disposal on network change.
                    }
                }
            }
        }

        private static HttpClient GetClientForBootstrap(string dohUrl, IReadOnlyList<IPAddress>? bootstrapIps)
        {
            if (bootstrapIps == null || bootstrapIps.Count == 0)
            {
                return SharedDohClient;
            }

            var v4 = bootstrapIps
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
                .Distinct()
                .ToArray();

            if (v4.Length == 0)
            {
                return SharedDohClient;
            }

            string key = $"{dohUrl}|{string.Join(",", v4.Select(ip => ip.ToString()))}";
            return BootstrapClients.GetOrAdd(key, _ => CreateDohHttpClient(v4));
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

        public static DnsQuestion? ParseQuestion(byte[] packet)
        {
            if (packet == null || packet.Length < 12)
            {
                return null;
            }

            int qdCount = (packet[4] << 8) | packet[5];
            if (qdCount < 1)
            {
                return null;
            }

            ushort txId = (ushort)((packet[0] << 8) | packet[1]);
            int offset = 12;
            var sb = new StringBuilder();
            int safety = 0;

            while (offset < packet.Length && safety++ < 128)
            {
                byte len = packet[offset];
                if (len == 0)
                {
                    offset++;
                    break;
                }

                // Reject compression pointers or extended labels inside the question QNAME.
                if (len > 63)
                {
                    return null;
                }

                offset++;
                if (offset + len > packet.Length)
                {
                    return null;
                }

                if (sb.Length > 0)
                {
                    sb.Append('.');
                }

                for (int i = 0; i < len; i++)
                {
                    byte b = packet[offset + i];
                    if (b <= 0x20 || b > 127)
                    {
                        return null;
                    }
                    sb.Append(char.ToLowerInvariant((char)b));
                }

                offset += len;
                if (sb.Length > 253)
                {
                    return null;
                }
            }

            if (offset + 4 > packet.Length)
            {
                return null;
            }

            ushort qtype = (ushort)((packet[offset] << 8) | packet[offset + 1]);
            ushort qclass = (ushort)((packet[offset + 2] << 8) | packet[offset + 3]);
            int questionEndOffset = offset + 4;

            return new DnsQuestion(txId, sb.ToString(), qtype, qclass, questionEndOffset);
        }

        public static byte[] RewriteTxId(byte[] packet, ushort txId)
        {
            if (packet == null || packet.Length < 2)
            {
                return Array.Empty<byte>();
            }

            var copy = (byte[])packet.Clone();
            copy[0] = (byte)(txId >> 8);
            copy[1] = (byte)(txId & 0xFF);
            return copy;
        }

        public static byte[] BuildNoDataResponse(byte[] query) => BuildEmptyRcodeResponse(query, rcode: 0);

        public static byte[] BuildServFailResponse(byte[] query) => BuildEmptyRcodeResponse(query, rcode: 2);

        private static byte[] BuildEmptyRcodeResponse(byte[] query, byte rcode)
        {
            var q = ParseQuestion(query);
            int qLen = q != null ? q.QuestionEndOffset - 12 : 0;
            byte[] resp = new byte[12 + qLen];

            if (query != null && query.Length >= 12)
            {
                resp[0] = query[0];
                resp[1] = query[1];
                resp[2] = (byte)(0x80 | (query[2] & 0x01)); // QR=1, preserve RD
            }
            else
            {
                resp[2] = 0x81;
            }

            resp[3] = (byte)(0x80 | (rcode & 0x0F)); // RA=1, RCODE
            if (qLen > 0 && query != null)
            {
                resp[4] = 0x00;
                resp[5] = 0x01; // QDCOUNT = 1
                Buffer.BlockCopy(query, 12, resp, 12, qLen);
            }

            return resp;
        }

        public static byte[] BuildARecordResponse(byte[] query, IReadOnlyList<IPAddress> ipv4Addresses, uint ttlSeconds = 120)
        {
            var q = ParseQuestion(query);
            if (q == null || query == null)
            {
                return Array.Empty<byte>();
            }

            var v4 = ipv4Addresses
                .Where(ip => ip != null && ip.AddressFamily == AddressFamily.InterNetwork)
                .Distinct()
                .ToList();

            if (v4.Count == 0)
            {
                return BuildNoDataResponse(query);
            }

            int qLen = q.QuestionEndOffset - 12;
            int answerCount = Math.Min(v4.Count, 16);
            int totalLen = 12 + qLen + (answerCount * 16);
            byte[] resp = new byte[totalLen];

            resp[0] = query[0];
            resp[1] = query[1];
            resp[2] = (byte)(0x80 | (query[2] & 0x01)); // QR=1, preserve RD
            resp[3] = 0x80; // RA=1, RCODE=0
            resp[4] = 0x00;
            resp[5] = 0x01; // QDCOUNT = 1
            resp[6] = (byte)(answerCount >> 8);
            resp[7] = (byte)(answerCount & 0xFF); // ANCOUNT

            Buffer.BlockCopy(query, 12, resp, 12, qLen);

            int pos = 12 + qLen;
            for (int i = 0; i < answerCount; i++)
            {
                resp[pos++] = 0xC0;
                resp[pos++] = 0x0C; // Pointer to question name
                resp[pos++] = 0x00;
                resp[pos++] = 0x01; // TYPE A
                resp[pos++] = 0x00;
                resp[pos++] = 0x01; // CLASS IN
                resp[pos++] = (byte)(ttlSeconds >> 24);
                resp[pos++] = (byte)((ttlSeconds >> 16) & 0xFF);
                resp[pos++] = (byte)((ttlSeconds >> 8) & 0xFF);
                resp[pos++] = (byte)(ttlSeconds & 0xFF);
                resp[pos++] = 0x00;
                resp[pos++] = 0x04; // RDLENGTH = 4

                byte[] bytes = v4[i].GetAddressBytes();
                Buffer.BlockCopy(bytes, 0, resp, pos, 4);
                pos += 4;
            }

            return resp;
        }

        public static List<IPAddress> ParseIpv4Addresses(byte[] packet)
        {
            var (rcode, strings) = ParseARecordResponse(packet);
            if (rcode != 0 || strings.Count == 0)
            {
                return new List<IPAddress>();
            }

            var result = new List<IPAddress>(strings.Count);
            foreach (var s in strings)
            {
                if (IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    result.Add(ip);
                }
            }
            return result;
        }

        public static async Task<(bool Success, byte[]? Response, int LatencyMs, string? Error)> SendRawDohWithBootstrapAsync(
            string dohUrl,
            IReadOnlyList<IPAddress>? bootstrapIps,
            byte[] rawQuery,
            int timeoutMs = 2800,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(dohUrl) || rawQuery == null || rawQuery.Length < 12)
            {
                return (false, null, 0, "Некорректный DoH-запрос");
            }

            ushort callerTxId = (ushort)((rawQuery[0] << 8) | rawQuery[1]);
            byte[] dohPayload = RewriteTxId(rawQuery, 0x0000);
            HttpClient client = GetClientForBootstrap(dohUrl, bootstrapIps);
            var sw = Stopwatch.StartNew();

            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(timeoutMs);

                using var postReq = new HttpRequestMessage(HttpMethod.Post, dohUrl)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    Content = new ByteArrayContent(dohPayload)
                };
                postReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                postReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));

                using var response = await client.SendAsync(postReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                    .ConfigureAwait(false);

                HttpResponseMessage activeResponse = response;
                HttpResponseMessage? getResp = null;

                if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
                {
                    string b64 = Convert.ToBase64String(dohPayload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    string sep = dohUrl.Contains('?') ? "&" : "?";
                    using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{dohUrl}{sep}dns={b64}")
                    {
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };
                    getReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));

                    getResp = await client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                        .ConfigureAwait(false);
                    activeResponse = getResp;
                }

                try
                {
                    if (!activeResponse.IsSuccessStatusCode)
                    {
                        sw.Stop();
                        return (false, null, (int)sw.ElapsedMilliseconds, $"HTTP {(int)activeResponse.StatusCode}");
                    }

                    if (activeResponse.Content.Headers.ContentLength > MaxDohResponseBytes)
                    {
                        sw.Stop();
                        return (false, null, (int)sw.ElapsedMilliseconds, "Ответ DoH слишком большой");
                    }

                    await using var stream = await activeResponse.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    byte[] buffer = new byte[4096];
                    int total = 0;

                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        total += read;
                        if (total > MaxDohResponseBytes)
                        {
                            sw.Stop();
                            return (false, null, (int)sw.ElapsedMilliseconds, "Ответ DoH слишком большой");
                        }

                        ms.Write(buffer, 0, read);
                    }

                    sw.Stop();
                    byte[] body = ms.ToArray();
                    if (body.Length < 12)
                    {
                        return (false, null, (int)sw.ElapsedMilliseconds, "Короткий ответ DoH");
                    }

                    int rcode = body[3] & 0x0F;
                    if (rcode != 0)
                    {
                        return (false, RewriteTxId(body, callerTxId), (int)sw.ElapsedMilliseconds, $"RCODE {rcode}");
                    }

                    return (true, RewriteTxId(body, callerTxId), (int)sw.ElapsedMilliseconds, null);
                }
                finally
                {
                    getResp?.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return (false, null, (int)sw.ElapsedMilliseconds, "Таймаут DoH");
            }
            catch (Exception ex)
            {
                sw.Stop();
                return (false, null, (int)sw.ElapsedMilliseconds, ex.Message);
            }
        }

        public static async Task<(bool Success, byte[]? Response, int LatencyMs, string? Error)> SendRawUdpAsync(
            IPAddress serverIp,
            byte[] rawQuery,
            int timeoutMs = 1500,
            CancellationToken ct = default)
        {
            if (serverIp == null || rawQuery == null || rawQuery.Length < 12)
            {
                return (false, null, 0, "Некорректный UDP-запрос");
            }

            ushort callerTxId = (ushort)((rawQuery[0] << 8) | rawQuery[1]);
            ushort wireTxId = (ushort)Random.Shared.Next(1, 65535);
            byte[] wireQuery = RewriteTxId(rawQuery, wireTxId);
            var sw = Stopwatch.StartNew();

            try
            {
                using var udp = new UdpClient(serverIp.AddressFamily);
                udp.Connect(serverIp, 53);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(timeoutMs);

                await udp.SendAsync(wireQuery, linkedCts.Token).ConfigureAwait(false);
                var received = await udp.ReceiveAsync(linkedCts.Token).ConfigureAwait(false);
                sw.Stop();

                if (!IsValidUdpResponseHeader(received.Buffer, wireTxId))
                {
                    return (false, null, (int)sw.ElapsedMilliseconds, "Некорректный ответ DNS");
                }

                int rcode = received.Buffer[3] & 0x0F;
                byte[] reply = RewriteTxId(received.Buffer, callerTxId);
                return rcode == 0
                    ? (true, reply, (int)sw.ElapsedMilliseconds, null)
                    : (false, reply, (int)sw.ElapsedMilliseconds, $"RCODE {rcode}");
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return (false, null, (int)sw.ElapsedMilliseconds, "Таймаут UDP");
            }
            catch (Exception ex)
            {
                sw.Stop();
                return (false, null, (int)sw.ElapsedMilliseconds, ex.Message);
            }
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
