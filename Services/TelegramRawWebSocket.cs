using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QuickDnsSwitcher.Services
{
    internal sealed class TelegramRawWebSocket : IAsyncDisposable
    {
        public const byte OpCont = 0x0;
        public const byte OpText = 0x1;
        public const byte OpBinary = 0x2;
        public const byte OpClose = 0x8;
        public const byte OpPing = 0x9;
        public const byte OpPong = 0xA;

        private const int MaxMessageBytes = 16 * 1024 * 1024;

        private readonly TcpClient _tcp;
        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly MemoryStream _frag = new MemoryStream();
        private volatile bool _closed;

        public DateTime CreatedUtc { get; } = DateTime.UtcNow;
        public bool UsedFronting { get; }

        private TelegramRawWebSocket(TcpClient tcp, Stream stream, bool usedFronting)
        {
            _tcp = tcp;
            _stream = stream;
            UsedFronting = usedFronting;
        }

        public bool IsStale(TimeSpan maxAge)
        {
            if (_closed || DateTime.UtcNow - CreatedUtc >= maxAge)
            {
                return true;
            }

            try
            {
                return !_tcp.Connected;
            }
            catch
            {
                return true;
            }
        }

        public static async Task<TelegramRawWebSocket> ConnectAsync(
            string connectHost,
            string httpHostHeader,
            string path = "/apiws",
            bool secure = true,
            string? sniOverride = null,
            int timeoutMs = 8000,
            int bufferSize = 256 * 1024,
            CancellationToken ct = default)
        {
            var tcp = new TcpClient
            {
                NoDelay = true,
                ReceiveBufferSize = bufferSize,
                SendBufferSize = bufferSize
            };
            try
            {
                tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            }
            catch
            {
                // Best-effort keepalive.
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            Stream? stream = null;
            try
            {
                int port = secure ? 443 : 80;
                await tcp.ConnectAsync(connectHost, port, cts.Token).ConfigureAwait(false);

                stream = tcp.GetStream();
                bool usedFronting = false;
                if (secure)
                {
                    usedFronting = !string.IsNullOrWhiteSpace(sniOverride);
                    var ssl = new SslStream(
                        stream,
                        leaveInnerStreamOpen: false,
                        usedFronting
                            ? (_, _, _, _) => true
                            : null);

                    var authOpts = new SslClientAuthenticationOptions
                    {
                        TargetHost = usedFronting ? sniOverride! : httpHostHeader
                    };
                    await ssl.AuthenticateAsClientAsync(authOpts, cts.Token).ConfigureAwait(false);
                    stream = ssl;
                }

                byte[] keyBytes = new byte[16];
                RandomNumberGenerator.Fill(keyBytes);
                string wsKey = Convert.ToBase64String(keyBytes);

                string reqText =
                    $"GET {path} HTTP/1.1\r\n" +
                    $"Host: {httpHostHeader}\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Key: {wsKey}\r\n" +
                    "Sec-WebSocket-Version: 13\r\n" +
                    "Sec-WebSocket-Protocol: binary\r\n\r\n";

                byte[] reqBytes = Encoding.ASCII.GetBytes(reqText);
                await stream.WriteAsync(reqBytes, cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);

                string statusLine = await ReadHttpHeadersAndStatusAsync(stream, cts.Token).ConfigureAwait(false);
                string[] parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                int code = (parts.Length >= 2 && int.TryParse(parts[1], out int c)) ? c : 0;
                if (code != 101)
                {
                    throw new IOException($"WS handshake failed: {statusLine}");
                }

                return new TelegramRawWebSocket(tcp, stream, usedFronting);
            }
            catch
            {
                if (stream != null)
                {
                    try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                tcp.Dispose();
                throw;
            }
        }

        private static async Task<string> ReadHttpHeadersAndStatusAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(512);
            byte[] one = new byte[1];
            int matchState = 0;

            while (headerBytes.Count < 16384)
            {
                int read = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                byte b = one[0];
                headerBytes.Add(b);
                if ((matchState == 0 || matchState == 2) && b == '\r')
                {
                    matchState++;
                }
                else if (matchState == 1 && b == '\n')
                {
                    matchState = 2;
                }
                else if (matchState == 3 && b == '\n')
                {
                    break;
                }
                else
                {
                    matchState = b == '\r' ? 1 : 0;
                }
            }

            string text = Encoding.UTF8.GetString(headerBytes.ToArray());
            int crlf = text.IndexOf('\n');
            return (crlf >= 0 ? text.Substring(0, crlf) : text).Trim();
        }

        public async Task SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            if (_closed)
            {
                throw new IOException("WebSocket is closed.");
            }

            byte[] frame = BuildFrame(OpBinary, payload.Span, mask: true);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_closed)
                {
                    throw new IOException("WebSocket is closed.");
                }
                await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task SendBinaryBatchAsync(IReadOnlyList<byte[]> parts, CancellationToken ct = default)
        {
            if (parts.Count == 0)
            {
                return;
            }
            if (parts.Count == 1)
            {
                await SendBinaryAsync(parts[0], ct).ConfigureAwait(false);
                return;
            }

            if (_closed)
            {
                throw new IOException("WebSocket is closed.");
            }

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_closed)
                {
                    throw new IOException("WebSocket is closed.");
                }

                foreach (byte[] part in parts)
                {
                    byte[] frame = BuildFrame(OpBinary, part, mask: true);
                    await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
                }
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<byte[]?> ReceiveMessageAsync(CancellationToken ct = default)
        {
            while (!_closed)
            {
                var frame = await ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                if (!frame.HasValue)
                {
                    _closed = true;
                    return null;
                }

                var (opcode, payload, fin) = frame.Value;

                if (opcode == OpClose)
                {
                    _closed = true;
                    try
                    {
                        byte[] closeResp = BuildFrame(
                            OpClose,
                            payload.Length >= 2 ? payload.AsSpan(0, 2) : ReadOnlySpan<byte>.Empty,
                            mask: true);
                        await _writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            await _stream.WriteAsync(closeResp, CancellationToken.None).ConfigureAwait(false);
                            await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        finally
                        {
                            _writeLock.Release();
                        }
                    }
                    catch
                    {
                        // Ignore close reply error.
                    }
                    return null;
                }

                if (opcode == OpPing)
                {
                    try
                    {
                        byte[] pong = BuildFrame(OpPong, payload, mask: true);
                        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            await _stream.WriteAsync(pong, ct).ConfigureAwait(false);
                            await _stream.FlushAsync(ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _writeLock.Release();
                        }
                    }
                    catch
                    {
                        // Ignore pong failure.
                    }
                    continue;
                }

                if (opcode == OpPong)
                {
                    continue;
                }

                if (opcode == OpBinary || opcode == OpText || opcode == OpCont)
                {
                    if (fin && _frag.Length == 0)
                    {
                        return payload;
                    }

                    if (_frag.Length + payload.Length > MaxMessageBytes)
                    {
                        throw new IOException("WebSocket fragmented message exceeded limit.");
                    }

                    _frag.Write(payload, 0, payload.Length);
                    if (!fin)
                    {
                        continue;
                    }

                    byte[] assembled = _frag.ToArray();
                    _frag.SetLength(0);
                    return assembled;
                }
            }

            return null;
        }

        internal static byte[] BuildFrame(byte opcode, ReadOnlySpan<byte> data, bool mask)
        {
            int len = data.Length;
            int headerLen = 2 + (len >= 65536 ? 8 : (len >= 126 ? 2 : 0)) + (mask ? 4 : 0);
            byte[] frame = new byte[headerLen + len];

            frame[0] = (byte)(0x80 | (opcode & 0x0F));
            int pos = 2;
            if (len < 126)
            {
                frame[1] = (byte)((mask ? 0x80 : 0) | len);
            }
            else if (len < 65536)
            {
                frame[1] = (byte)((mask ? 0x80 : 0) | 126);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(pos, 2), (ushort)len);
                pos += 2;
            }
            else
            {
                frame[1] = (byte)((mask ? 0x80 : 0) | 127);
                BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(pos, 8), (ulong)len);
                pos += 8;
            }

            if (mask)
            {
                Span<byte> maskKey = frame.AsSpan(pos, 4);
                RandomNumberGenerator.Fill(maskKey);
                pos += 4;
                for (int i = 0; i < len; i++)
                {
                    frame[pos + i] = (byte)(data[i] ^ maskKey[i & 3]);
                }
            }
            else
            {
                data.CopyTo(frame.AsSpan(pos));
            }

            return frame;
        }

        internal static async Task<(byte Opcode, byte[] Payload, bool Fin)?> ReadFrameAsync(
            Stream stream,
            CancellationToken ct)
        {
            byte[] hdr = new byte[2];
            if (!await ReadExactAsync(stream, hdr, ct).ConfigureAwait(false))
            {
                return null;
            }

            bool fin = (hdr[0] & 0x80) != 0;
            byte opcode = (byte)(hdr[0] & 0x0F);
            bool masked = (hdr[1] & 0x80) != 0;
            ulong len = (ulong)(hdr[1] & 0x7F);

            if (len == 126)
            {
                byte[] ext = new byte[2];
                if (!await ReadExactAsync(stream, ext, ct).ConfigureAwait(false))
                {
                    return null;
                }
                len = BinaryPrimitives.ReadUInt16BigEndian(ext);
            }
            else if (len == 127)
            {
                byte[] ext = new byte[8];
                if (!await ReadExactAsync(stream, ext, ct).ConfigureAwait(false))
                {
                    return null;
                }
                len = BinaryPrimitives.ReadUInt64BigEndian(ext);
            }

            if (len > MaxMessageBytes)
            {
                throw new IOException($"WebSocket frame too large: {len}");
            }

            byte[]? maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                if (!await ReadExactAsync(stream, maskKey, ct).ConfigureAwait(false))
                {
                    return null;
                }
            }

            byte[] payload = new byte[(int)len];
            if (len > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            {
                return null;
            }

            if (maskKey != null)
            {
                for (int i = 0; i < payload.Length; i++)
                {
                    payload[i] ^= maskKey[i & 3];
                }
            }

            return (opcode, payload, fin);
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    return false;
                }
                offset += n;
            }
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_closed)
            {
                _closed = true;
                try
                {
                    byte[] closeFrame = BuildFrame(OpClose, ReadOnlySpan<byte>.Empty, mask: true);
                    if (_writeLock.Wait(150))
                    {
                        try
                        {
                            using var cts = new CancellationTokenSource(500);
                            await _stream.WriteAsync(closeFrame, cts.Token).ConfigureAwait(false);
                            await _stream.FlushAsync(cts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            _writeLock.Release();
                        }
                    }
                }
                catch
                {
                    // Ignore close frame errors.
                }
            }

            try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { }
            try { _tcp.Dispose(); } catch { }
            _writeLock.Dispose();
            _frag.Dispose();
        }
    }
}
