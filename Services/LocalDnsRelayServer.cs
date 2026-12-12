using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace QuickDnsSwitcher.Services
{
    public sealed class LocalDnsRelayServer : IDisposable
    {
        public const string HealthDomain = "quickdnsswitcher-relay-health.invalid";
        private const int SioUdpConnReset = -1744830452; // 0x9800000C

        public static readonly string[] LoopbackBindPool =
        {
            "127.0.0.63",
            "127.0.0.64",
            "127.0.0.65",
            "127.0.0.66",
            "127.0.0.67"
        };

        private readonly object _stateSync = new object();
        private UdpClient? _udpClient;
        private CancellationTokenSource? _cts;
        private Task? _receiveLoopTask;
        private SmartRelayResolver? _resolver;
        private SemaphoreSlim? _concurrencyGate;
        private bool _disposed;

        public bool IsRunning { get; private set; }
        public string? ListenIp { get; private set; }
        public int ListenPort { get; private set; }
        public string? LastError { get; private set; }

        public bool Start(SmartRelayResolver resolver, string? preferredListenIp = null, int port = 53)
        {
            if (resolver == null)
            {
                throw new ArgumentNullException(nameof(resolver));
            }

            lock (_stateSync)
            {
                if (IsRunning && ListenPort == port)
                {
                    _resolver = resolver;
                    return true;
                }

                StopInternal();

                var candidates = BuildCandidateIps(preferredListenIp);
                Exception? lastBindException = null;

                foreach (var ip in candidates)
                {
                    UdpClient? udp = null;
                    try
                    {
                        udp = new UdpClient(new IPEndPoint(ip, port));
                        TryDisableUdpConnReset(udp);

                        _udpClient = udp;
                        _resolver = resolver;
                        _cts = new CancellationTokenSource();
                        _concurrencyGate = new SemaphoreSlim(64, 64);
                        ListenIp = ip.ToString();
                        ListenPort = port;
                        IsRunning = true;
                        LastError = null;

                        var token = _cts.Token;
                        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(udp, token), token);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        lastBindException = ex;
                        udp?.Dispose();
                    }
                }

                IsRunning = false;
                ListenIp = null;
                ListenPort = 0;
                LastError = lastBindException != null
                    ? $"Не удалось занять UDP/{port} ни на одном loopback-адресе ({string.Join(", ", LoopbackBindPool)}): {lastBindException.Message}"
                    : $"Не удалось запустить локальный DNS-релей на порту {port}.";
                return false;
            }
        }

        private static List<IPAddress> BuildCandidateIps(string? preferredListenIp)
        {
            var list = new List<IPAddress>();
            if (!string.IsNullOrWhiteSpace(preferredListenIp) &&
                IPAddress.TryParse(preferredListenIp.Trim(), out var pref) &&
                pref.AddressFamily == AddressFamily.InterNetwork &&
                IPAddress.IsLoopback(pref))
            {
                list.Add(pref);
            }

            foreach (var raw in LoopbackBindPool)
            {
                if (IPAddress.TryParse(raw, out var ip) && !list.Contains(ip))
                {
                    list.Add(ip);
                }
            }

            return list;
        }

        private static void TryDisableUdpConnReset(UdpClient udp)
        {
            try
            {
                udp.Client.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch
            {
                // Non-fatal on platforms or restricted sockets that do not support SIO_UDP_CONNRESET.
            }
        }

        private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try
                {
                    packet = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    continue;
                }

                var gate = _concurrencyGate;
                if (gate == null)
                {
                    continue;
                }

                if (!gate.Wait(0))
                {
                    // Drop excess packets cleanly instead of unbounded queuing.
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandlePacketAsync(udp, packet.Buffer, packet.RemoteEndPoint, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Never allow an unhandled packet exception to terminate worker processing.
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct);
            }
        }

        private async Task HandlePacketAsync(UdpClient udp, byte[] buffer, IPEndPoint remoteEndPoint, CancellationToken ct)
        {
            var question = DnsWireClient.ParseQuestion(buffer);
            if (question == null)
            {
                return;
            }

            byte[]? reply;
            if (question.Domain.Equals(HealthDomain, StringComparison.OrdinalIgnoreCase))
            {
                reply = question.QType == 1
                    ? DnsWireClient.BuildARecordResponse(buffer, new[] { IPAddress.Loopback }, ttlSeconds: 5)
                    : DnsWireClient.BuildNoDataResponse(buffer);
            }
            else if (_resolver is { SuppressIpv6AndHttpsRecords: true } &&
                     (question.QType == 28 || question.QType == 64 || question.QType == 65))
            {
                reply = DnsWireClient.BuildNoDataResponse(buffer);
            }
            else if (_resolver != null)
            {
                reply = await _resolver.ResolveAsync(question.Domain, question.QType, buffer, ct).ConfigureAwait(false)
                        ?? DnsWireClient.BuildServFailResponse(buffer);
            }
            else
            {
                reply = DnsWireClient.BuildServFailResponse(buffer);
            }

            if (reply != null && reply.Length > 0 && !ct.IsCancellationRequested)
            {
                try
                {
                    await udp.SendAsync(reply, remoteEndPoint, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Socket may have been stopped concurrently.
                }
            }
        }

        public void Stop()
        {
            lock (_stateSync)
            {
                StopInternal();
            }
        }

        private void StopInternal()
        {
            IsRunning = false;
            ListenIp = null;
            ListenPort = 0;

            try
            {
                _cts?.Cancel();
            }
            catch
            {
                // Ignore cancellation error.
            }

            try
            {
                _udpClient?.Dispose();
            }
            catch
            {
                // Ignore socket dispose error.
            }

            if (_receiveLoopTask != null)
            {
                try
                {
                    _receiveLoopTask.Wait(TimeSpan.FromMilliseconds(400));
                }
                catch
                {
                    // Best-effort bounded wait for loop shutdown.
                }
            }

            _receiveLoopTask = null;
            _udpClient = null;
            _cts?.Dispose();
            _cts = null;
            _concurrencyGate?.Dispose();
            _concurrencyGate = null;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Stop();
        }
    }
}
