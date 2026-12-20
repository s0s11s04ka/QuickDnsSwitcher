using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public sealed class TelegramProxyService : IDisposable
    {
        private const string CfDomainsRemoteUrl = "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt";
        private static readonly TimeSpan WsPoolMaxAge = TimeSpan.FromSeconds(110);
        private static readonly TimeSpan CfCooldown = TimeSpan.FromSeconds(30);
        private const int SocketBufferSize = 256 * 1024;
        private const int MaxLogEntries = 150;

        private static readonly string[] DefaultEncodedCfDomains =
        {
            "virkgj.com", "vmmzovy.com", "mkuosckvso.com", "zaewayzmplad.com", "twdmbzcm.com",
            "awzwsldi.com", "clngqrflngqin.com", "tjacxbqtj.com", "bxaxtxmrw.com", "dmohrsgmohcrwb.com",
            "vwbmtmoi.com", "khgrre.com", "ulihssf.com", "tmhqsdqmfpmk.com", "xwuwoqbm.com",
            "orgcnunpj.com", "zhkuldz.com", "zypoljnslxa.com", "efabnxaowuzs.com", "zaftuzsftqdq.com"
        };

        internal static readonly IReadOnlyDictionary<int, string> DcDefaultIps = new Dictionary<int, string>
        {
            [1] = "149.154.175.50",
            [2] = "149.154.167.51",
            [3] = "149.154.175.100",
            [4] = "149.154.167.91",
            [5] = "149.154.171.5",
            [203] = "91.105.192.100"
        };

        private static readonly IReadOnlyDictionary<int, string> DcTestIps = new Dictionary<int, string>
        {
            [1] = "149.154.175.10",
            [2] = "149.154.167.40",
            [3] = "149.154.175.117"
        };

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        static TelegramProxyService()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd($"QuickDnsSwitcher/{UpdateService.GetCurrentVersionDisplay()}");
        }

        private readonly object _lifecycleLock = new object();
        private readonly object _cfDomainsLock = new object();
        private readonly ConcurrentQueue<TelegramProxyLogEntry> _logs = new ConcurrentQueue<TelegramProxyLogEntry>();
        private readonly ConcurrentDictionary<(int Dc, bool IsMedia, bool IsTestDc), ConcurrentQueue<TelegramRawWebSocket>> _wsPool = new();
        private readonly ConcurrentDictionary<int, ConcurrentQueue<TelegramRawWebSocket>> _cfWsPool = new();
        private readonly ConcurrentDictionary<(int Dc, bool IsMedia, bool IsTestDc), int> _refillingKeys = new();
        private readonly ConcurrentDictionary<int, int> _refillingCfDcs = new();
        private readonly ConcurrentDictionary<(int Dc, bool IsMedia, bool IsTestDc), (int Failures, DateTime RetryAfterUtc)> _poolBackoff = new();
        private readonly ConcurrentDictionary<int, (int Failures, DateTime RetryAfterUtc)> _cfPoolBackoff = new();
        private readonly ConcurrentDictionary<(string Host, bool UseTls), DateTime> _cfCooldownUntil = new();
        private readonly ConcurrentDictionary<string, (int Failures, DateTime RetryAfterUtc)> _tcpBackoff = new();

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _acceptTask;
        private TelegramProxySettings _activeSettings = new TelegramProxySettings();
        private byte[] _secret16 = Array.Empty<byte>();
        private Dictionary<int, string> _dcRedirects = new Dictionary<int, string>();
        private List<string> _cfDomains = new List<string>();
        private volatile bool _preferFrontingFirst;

        private long _activeConnections;
        private long _totalConnections;
        private long _wsDirectConnections;
        private long _wsFrontingConnections;
        private long _cfFallbackConnections;
        private long _tcpFallbackConnections;
        private long _poolHits;
        private long _badHandshakes;
        private long _bytesUp;
        private long _bytesDown;

        public bool IsRunning => _listener != null && _cts != null && !_cts.IsCancellationRequested;
        public string? LastError { get; private set; }

        public event Action? LogUpdated;

        // ==================== SETTINGS & LINK HELPERS ====================

        public static string EnsureValidSecretHex(TelegramProxySettings settings)
        {
            string s = (settings.Secret ?? string.Empty).Trim().ToLowerInvariant();
            if (s.StartsWith("dd", StringComparison.OrdinalIgnoreCase) && s.Length == 34)
            {
                s = s.Substring(2);
            }

            if (IsHex32(s))
            {
                settings.Secret = s;
                return s;
            }

            byte[] rnd = new byte[16];
            RandomNumberGenerator.Fill(rnd);
            s = Convert.ToHexString(rnd).ToLowerInvariant();
            settings.Secret = s;
            return s;
        }

        public static string GenerateNewSecretHex()
        {
            byte[] rnd = new byte[16];
            RandomNumberGenerator.Fill(rnd);
            return Convert.ToHexString(rnd).ToLowerInvariant();
        }

        internal static bool IsHex32(string s)
        {
            if (s.Length != 32)
            {
                return false;
            }
            foreach (char c in s)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok) return false;
            }
            return true;
        }

        public static string BuildProxyLink(TelegramProxySettings settings)
        {
            string host = string.IsNullOrWhiteSpace(settings.ListenHost) ? "127.0.0.1" : settings.ListenHost.Trim();
            int port = settings.Port is > 0 and <= 65535 ? settings.Port : 1443;
            string hex = EnsureValidSecretHex(settings);
            string fullSecret = settings.UsePaddedSecretInLink ? "dd" + hex : hex;
            return $"tg://proxy?server={host}&port={port}&secret={fullSecret}";
        }

        internal static Dictionary<int, string> ParseDcRedirects(string? raw)
        {
            var dict = new Dictionary<int, string>();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return dict;
            }

            string[] tokens = raw.Split(new[] { ',', ';', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                int colon = token.IndexOf(':');
                if (colon <= 0) continue;
                if (!int.TryParse(token.Substring(0, colon).Trim(), out int dc) || dc <= 0) continue;
                string ipStr = token.Substring(colon + 1).Trim();
                if (IPAddress.TryParse(ipStr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    dict[dc] = ip.ToString();
                }
            }

            return dict;
        }

        internal static string DecodeCfDomain(string encoded)
        {
            if (string.IsNullOrWhiteSpace(encoded) || !encoded.EndsWith(".com", StringComparison.Ordinal))
            {
                return encoded;
            }

            string p = encoded.Substring(0, encoded.Length - 4);
            int n = p.Count(char.IsLetter);
            var sb = new StringBuilder(p.Length + 6);
            foreach (char c in p)
            {
                if (char.IsLetter(c))
                {
                    int baseCode = c > '`' ? 'a' : 'A';
                    int shifted = ((c - baseCode - n) % 26 + 26) % 26 + baseCode;
                    sb.Append((char)shifted);
                }
                else
                {
                    sb.Append(c);
                }
            }
            sb.Append(".co.uk");
            return sb.ToString();
        }

        internal static List<string> BuildCfDomainsList(string? customRaw)
        {
            if (!string.IsNullOrWhiteSpace(customRaw))
            {
                var custom = customRaw
                    .Split(new[] { ',', ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim().ToLowerInvariant())
                    .Where(s => s.Contains('.'))
                    .Distinct()
                    .ToList();
                if (custom.Count > 0)
                {
                    return custom;
                }
            }

            return DefaultEncodedCfDomains.Select(DecodeCfDomain).ToList();
        }

        // ==================== START / STOP ====================

        public bool Start(TelegramProxySettings settings)
        {
            lock (_lifecycleLock)
            {
                StopInternal();

                LastError = null;
                string hostStr = string.IsNullOrWhiteSpace(settings.ListenHost) ? "127.0.0.1" : settings.ListenHost.Trim();
                if (!IPAddress.TryParse(hostStr, out var listenIp))
                {
                    LastError = $"Некорректный IP для Telegram-прокси: {hostStr}";
                    return false;
                }

                if (settings.Port is < 1 or > 65535)
                {
                    LastError = $"Некорректный порт: {settings.Port}";
                    return false;
                }

                string hex = EnsureValidSecretHex(settings);
                _secret16 = Convert.FromHexString(hex);
                _dcRedirects = ParseDcRedirects(settings.DcRedirects);
                lock (_cfDomainsLock)
                {
                    _cfDomains = BuildCfDomainsList(settings.CustomCfDomains);
                }
                _activeSettings = new TelegramProxySettings
                {
                    Enabled = settings.Enabled,
                    ListenHost = hostStr,
                    Port = settings.Port,
                    Secret = hex,
                    DcRedirects = settings.DcRedirects,
                    PoolSize = Math.Clamp(settings.PoolSize, 0, 16),
                    EnableTlsFronting = settings.EnableTlsFronting,
                    FrontingSni = string.IsNullOrWhiteSpace(settings.FrontingSni) ? "sprinthost.ru" : settings.FrontingSni.Trim(),
                    EnableCfFallback = settings.EnableCfFallback,
                    CustomCfDomains = settings.CustomCfDomains,
                    EnableTcpFallback = settings.EnableTcpFallback,
                    UsePaddedSecretInLink = settings.UsePaddedSecretInLink
                };

                try
                {
                    var listener = new TcpListener(listenIp, _activeSettings.Port);
                    listener.Server.NoDelay = true;
                    listener.Start(128);

                    var cts = new CancellationTokenSource();
                    _listener = listener;
                    _cts = cts;
                    _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), cts.Token);

                    AddLog($"Telegram Proxy запущен на {hostStr}:{_activeSettings.Port} (пул WS={_activeSettings.PoolSize}, DC={string.Join(",", _dcRedirects.Keys)})");
                    WarmupPools(cts.Token);
                    _ = RefreshCfDomainsFromGitHubAsync(cts.Token);
                    return true;
                }
                catch (SocketException ex)
                {
                    LastError = $"Не удалось занять {hostStr}:{_activeSettings.Port} — {ex.Message}";
                    AddLog($"Ошибка старта: {LastError}");
                    StopInternal();
                    return false;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    AddLog($"Ошибка старта: {LastError}");
                    StopInternal();
                    return false;
                }
            }
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                bool wasRunning = _listener != null;
                StopInternal();
                if (wasRunning)
                {
                    AddLog("Telegram Proxy остановлен");
                }
            }
        }

        private void StopInternal()
        {
            var cts = _cts;
            var listener = _listener;
            _cts = null;
            _listener = null;

            try { cts?.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            try { cts?.Dispose(); } catch { }

            DrainWsPool();
        }

        public void ResetRouteCaches()
        {
            _poolBackoff.Clear();
            _cfPoolBackoff.Clear();
            _cfCooldownUntil.Clear();
            _tcpBackoff.Clear();
            _preferFrontingFirst = false;
            DrainWsPool();
            if (IsRunning && _cts != null)
            {
                WarmupPools(_cts.Token);
            }
            AddLog("Кэш маршрутов и пул WS сброшены");
        }

        public TelegramProxyStatsSnapshot GetStatsSnapshot()
        {
            return new TelegramProxyStatsSnapshot
            {
                IsRunning = IsRunning,
                ListenHost = _activeSettings.ListenHost,
                Port = _activeSettings.Port,
                ActiveConnections = Interlocked.Read(ref _activeConnections),
                TotalConnections = Interlocked.Read(ref _totalConnections),
                WsDirectConnections = Interlocked.Read(ref _wsDirectConnections),
                WsFrontingConnections = Interlocked.Read(ref _wsFrontingConnections),
                CfFallbackConnections = Interlocked.Read(ref _cfFallbackConnections),
                TcpFallbackConnections = Interlocked.Read(ref _tcpFallbackConnections),
                PoolHits = Interlocked.Read(ref _poolHits),
                BadHandshakes = Interlocked.Read(ref _badHandshakes),
                BytesUp = Interlocked.Read(ref _bytesUp),
                BytesDown = Interlocked.Read(ref _bytesDown)
            };
        }

        public List<TelegramProxyLogEntry> GetRecentLogs()
        {
            return _logs.ToArray().Reverse().ToList();
        }

        private void AddLog(string message)
        {
            _logs.Enqueue(new TelegramProxyLogEntry
            {
                Timestamp = DateTime.Now,
                Message = message
            });
            while (_logs.Count > MaxLogEntries)
            {
                _logs.TryDequeue(out _);
            }
            LogUpdated?.Invoke();
        }

        // ==================== ACCEPT & CLIENT SESSION ====================

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AddLog($"Accept error: {ex.Message}");
                    await Task.Delay(150, ct).ConfigureAwait(false);
                    continue;
                }

                _ = HandleClientAsync(client, ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            Interlocked.Increment(ref _totalConnections);
            Interlocked.Increment(ref _activeConnections);

            client.NoDelay = true;
            client.ReceiveBufferSize = SocketBufferSize;
            client.SendBufferSize = SocketBufferSize;
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            }
            catch
            {
                // Best-effort keepalive.
            }

            try
            {
                using (client)
                using (var clientStream = client.GetStream())
                {
                    byte[] handshake = new byte[MtProtoHandshake.HandshakeLen];
                    using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        hsCts.CancelAfter(10000);
                        if (!await ReadExactAsync(clientStream, handshake, hsCts.Token).ConfigureAwait(false))
                        {
                            return;
                        }
                    }

                    if (!MtProtoHandshake.TryParseClientHandshake(handshake, _secret16, out var info))
                    {
                        Interlocked.Increment(ref _badHandshakes);
                        AddLog("Отклонено соединение: неверный MTProto secret или формат");
                        return;
                    }

                    byte[] relayInit = MtProtoHandshake.GenerateRelayInit(info.ProtoTag, info.RawDcIdx);
                    using var crypto = MtProtoHandshake.BuildCryptoContext(info.ClientDecPrekeyIv48, _secret16, relayInit);
                    var splitter = new MtProtoMsgSplitter(info.ProtoTag);

                    string mediaTag = info.IsMedia ? "m" : string.Empty;
                    string testTag = info.IsTestDc ? "t" : string.Empty;

                    // 1. Try warm direct WS pool or fresh direct WS connect (only for configured redirect DCs to avoid blocked-IP hangs)
                    TelegramRawWebSocket? ws = await TryAcquireDirectWsAsync(info.Dc, info.IsMedia, info.IsTestDc, ct)
                        .ConfigureAwait(false);
                    if (ws != null)
                    {
                        await using (ws)
                        {
                            if (ws.UsedFronting)
                            {
                                Interlocked.Increment(ref _wsFrontingConnections);
                                AddLog($"DC{info.Dc}{testTag}{mediaTag} -> Fronting WS");
                            }
                            else
                            {
                                Interlocked.Increment(ref _wsDirectConnections);
                                AddLog($"DC{info.Dc}{testTag}{mediaTag} -> Direct WS");
                            }
                            await ws.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                            await BridgeWsAsync(clientStream, ws, crypto, splitter, ct).ConfigureAwait(false);
                            return;
                        }
                    }

                    // 2. Fallback: Warm CF WS pool or parallel CF wave racing (used directly for non-redirected DCs like DC1/DC3/DC5 media)
                    if (_activeSettings.EnableCfFallback && !info.IsTestDc)
                    {
                        var cfWs = await TryAcquireCfWsAsync(info.Dc, ct).ConfigureAwait(false);
                        if (cfWs != null)
                        {
                            await using (cfWs)
                            {
                                Interlocked.Increment(ref _cfFallbackConnections);
                                AddLog($"DC{info.Dc}{mediaTag} -> CF WS");
                                await cfWs.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                                await BridgeWsAsync(clientStream, cfWs, crypto, splitter, ct).ConfigureAwait(false);
                                return;
                            }
                        }
                    }

                    // 3. Fallback: Direct TCP:443 (and direct kws{dc} fallback if needed)
                    if (!_dcRedirects.ContainsKey(info.Dc))
                    {
                        var nonRedirectDirect = await TryConnectNonRedirectDirectWsAsync(info.Dc, info.IsMedia, info.IsTestDc, ct)
                            .ConfigureAwait(false);
                        if (nonRedirectDirect != null)
                        {
                            await using (nonRedirectDirect)
                            {
                                Interlocked.Increment(ref _wsDirectConnections);
                                AddLog($"DC{info.Dc}{testTag}{mediaTag} -> Direct kws fallback");
                                await nonRedirectDirect.SendBinaryAsync(relayInit, ct).ConfigureAwait(false);
                                await BridgeWsAsync(clientStream, nonRedirectDirect, crypto, splitter, ct).ConfigureAwait(false);
                                return;
                            }
                        }
                    }

                    if (_activeSettings.EnableTcpFallback)
                    {
                        var ipTable = info.IsTestDc ? DcTestIps : DcDefaultIps;
                        if (ipTable.TryGetValue(info.Dc, out string? fallbackIp))
                        {
                            bool ok = await TryBridgeDirectTcpAsync(clientStream, fallbackIp, 443, relayInit, crypto, info.Dc, ct)
                                .ConfigureAwait(false);
                            if (ok)
                            {
                                return;
                            }
                        }
                    }

                    AddLog($"DC{info.Dc}{testTag}{mediaTag}: не удалось установить соединение ни одним маршрутом");
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown
            }
            catch (Exception ex)
            {
                AddLog($"Ошибка сессии: {ex.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref _activeConnections);
            }
        }

        // ==================== WS POOL & DIRECT CONNECTIONS ====================

        private static string[] GetWsDomainsForDc(int dc, bool isMedia)
        {
            if (dc == 203)
            {
                dc = 2;
            }
            return isMedia
                ? new[] { $"kws{dc}-1.web.telegram.org", $"kws{dc}.web.telegram.org" }
                : new[] { $"kws{dc}.web.telegram.org" };
        }

        private void WarmupPools(CancellationToken ct)
        {
            if (_activeSettings.PoolSize <= 0)
            {
                return;
            }

            foreach (var kv in _dcRedirects)
            {
                foreach (bool isMedia in new[] { false, true })
                {
                    SchedulePoolRefill((kv.Key, isMedia, false), kv.Value, ct);
                }
            }

            if (_activeSettings.EnableCfFallback)
            {
                foreach (int dc in new[] { 1, 3, 5 })
                {
                    if (!_dcRedirects.ContainsKey(dc))
                    {
                        ScheduleCfPoolRefill(dc, ct);
                    }
                }
            }
        }

        private async Task<TelegramRawWebSocket?> TryAcquireDirectWsAsync(
            int dc,
            bool isMedia,
            bool isTestDc,
            CancellationToken ct)
        {
            if (!_dcRedirects.TryGetValue(dc, out string? targetIp) &&
                !(dc == 203 && _dcRedirects.TryGetValue(2, out targetIp)))
            {
                // Avoid multi-second blocked direct-IP timeouts for DC1/DC3/DC5 media:
                // go straight to the fast CF WS pool / parallel CF wave.
                return null;
            }

            var key = (dc, isMedia, isTestDc);
            string[] domains = GetWsDomainsForDc(dc, isMedia);
            string wsPath = isTestDc ? "/apiws_test" : "/apiws";

            if (_activeSettings.PoolSize > 0)
            {
                if (_wsPool.TryGetValue(key, out var queue))
                {
                    while (queue.TryDequeue(out var pooled))
                    {
                        if (pooled.IsStale(WsPoolMaxAge))
                        {
                            _ = pooled.DisposeAsync();
                            continue;
                        }
                        Interlocked.Increment(ref _poolHits);
                        SchedulePoolRefill(key, targetIp, ct);
                        return pooled;
                    }
                }

                SchedulePoolRefill(key, targetIp, ct);
            }

            return await ConnectDirectWsCandidateAsync(targetIp, domains, wsPath, ct).ConfigureAwait(false);
        }

        private async Task<TelegramRawWebSocket?> TryConnectNonRedirectDirectWsAsync(
            int dc,
            bool isMedia,
            bool isTestDc,
            CancellationToken ct)
        {
            string[] domains = GetWsDomainsForDc(dc, isMedia);
            string wsPath = isTestDc ? "/apiws_test" : "/apiws";
            var ipTable = isTestDc ? DcTestIps : DcDefaultIps;
            if (ipTable.TryGetValue(dc, out string? defaultIp) &&
                !string.Equals(domains[0], defaultIp, StringComparison.OrdinalIgnoreCase))
            {
                return await ConnectDirectWsCandidateAsync(defaultIp, domains, wsPath, ct).ConfigureAwait(false);
            }

            return await ConnectDirectWsCandidateAsync(domains[0], domains, wsPath, ct).ConfigureAwait(false);
        }

        private void SchedulePoolRefill((int Dc, bool IsMedia, bool IsTestDc) key, string targetIp, CancellationToken ct)
        {
            if (_activeSettings.PoolSize <= 0 || ct.IsCancellationRequested)
            {
                return;
            }

            if (_poolBackoff.TryGetValue(key, out var bo) && DateTime.UtcNow < bo.RetryAfterUtc)
            {
                return;
            }

            if (_refillingKeys.TryAdd(key, 1))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RefillPoolAsync(key, targetIp, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _refillingKeys.TryRemove(key, out _);
                    }
                }, ct);
            }
        }

        private async Task RefillPoolAsync((int Dc, bool IsMedia, bool IsTestDc) key, string targetIp, CancellationToken ct)
        {
            var queue = _wsPool.GetOrAdd(key, _ => new ConcurrentQueue<TelegramRawWebSocket>());

            // Purge stale connections
            int count = queue.Count;
            for (int i = 0; i < count; i++)
            {
                if (queue.TryDequeue(out var ws))
                {
                    if (ws.IsStale(WsPoolMaxAge))
                    {
                        await ws.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        queue.Enqueue(ws);
                    }
                }
            }

            int needed = _activeSettings.PoolSize - queue.Count;
            if (needed <= 0)
            {
                return;
            }

            string[] domains = GetWsDomainsForDc(key.Dc, key.IsMedia);
            string path = key.IsTestDc ? "/apiws_test" : "/apiws";

            var tasks = Enumerable.Range(0, needed)
                .Select(_ => ConnectDirectWsCandidateAsync(targetIp, domains, path, ct))
                .ToList();

            int connected = 0;
            foreach (var task in tasks)
            {
                try
                {
                    var ws = await task.ConfigureAwait(false);
                    if (ws != null)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            await ws.DisposeAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            queue.Enqueue(ws);
                            connected++;
                        }
                    }
                }
                catch
                {
                    // Handled below
                }
            }

            if (connected > 0)
            {
                _poolBackoff.TryRemove(key, out _);
            }
            else
            {
                int fails = _poolBackoff.TryGetValue(key, out var prev) ? prev.Failures + 1 : 1;
                double delaySec = Math.Min(Math.Pow(2, Math.Min(fails - 1, 8)), 300);
                _poolBackoff[key] = (fails, DateTime.UtcNow.AddSeconds(delaySec));
            }
        }

        private async Task<TelegramRawWebSocket?> ConnectDirectWsCandidateAsync(
            string connectHost,
            string[] domains,
            string wsPath,
            CancellationToken ct)
        {
            bool[] modes = _activeSettings.EnableTlsFronting
                ? (_preferFrontingFirst ? new[] { true, false } : new[] { false, true })
                : new[] { false };

            foreach (string domain in domains)
            {
                foreach (bool fronting in modes)
                {
                    try
                    {
                        string? sni = fronting ? _activeSettings.FrontingSni : null;
                        var ws = await TelegramRawWebSocket.ConnectAsync(
                            connectHost,
                            domain,
                            wsPath,
                            secure: true,
                            sniOverride: sni,
                            timeoutMs: fronting ? 3500 : 4000,
                            bufferSize: SocketBufferSize,
                            ct: ct).ConfigureAwait(false);

                        _preferFrontingFirst = fronting;
                        return ws;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Try next mode/domain
                    }
                }
            }

            return null;
        }

        // ==================== CF WS POOL, PARALLEL WAVES & TCP FALLBACK ====================

        private async Task<TelegramRawWebSocket?> TryAcquireCfWsAsync(int dc, CancellationToken ct)
        {
            if (_activeSettings.PoolSize > 0 && _cfWsPool.TryGetValue(dc, out var queue))
            {
                while (queue.TryDequeue(out var pooled))
                {
                    if (pooled.IsStale(TimeSpan.FromSeconds(90)))
                    {
                        _ = pooled.DisposeAsync();
                        continue;
                    }

                    Interlocked.Increment(ref _poolHits);
                    ScheduleCfPoolRefill(dc, ct);
                    return pooled;
                }
            }

            var fresh = await TryConnectCfWsAsync(dc, ct).ConfigureAwait(false);
            if (_activeSettings.PoolSize > 0 && !_dcRedirects.ContainsKey(dc))
            {
                ScheduleCfPoolRefill(dc, ct);
            }
            return fresh;
        }

        private void ScheduleCfPoolRefill(int dc, CancellationToken ct)
        {
            if (!_activeSettings.EnableCfFallback || _activeSettings.PoolSize <= 0 || ct.IsCancellationRequested)
            {
                return;
            }

            if (_cfPoolBackoff.TryGetValue(dc, out var bo) && DateTime.UtcNow < bo.RetryAfterUtc)
            {
                return;
            }

            if (_refillingCfDcs.TryAdd(dc, 1))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RefillCfPoolAsync(dc, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _refillingCfDcs.TryRemove(dc, out _);
                    }
                }, ct);
            }
        }

        private async Task RefillCfPoolAsync(int dc, CancellationToken ct)
        {
            var queue = _cfWsPool.GetOrAdd(dc, _ => new ConcurrentQueue<TelegramRawWebSocket>());
            int maxAgeCheck = queue.Count;
            for (int i = 0; i < maxAgeCheck; i++)
            {
                if (queue.TryDequeue(out var existing))
                {
                    if (existing.IsStale(TimeSpan.FromSeconds(90)))
                    {
                        await existing.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        queue.Enqueue(existing);
                    }
                }
            }

            int desired = Math.Min(2, _activeSettings.PoolSize);
            int needed = desired - queue.Count;
            if (needed <= 0)
            {
                return;
            }

            int added = 0;
            for (int i = 0; i < needed && !ct.IsCancellationRequested; i++)
            {
                var ws = await TryConnectCfWsAsync(dc, ct).ConfigureAwait(false);
                if (ws != null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        await ws.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        queue.Enqueue(ws);
                        added++;
                    }
                }
            }

            if (added > 0)
            {
                _cfPoolBackoff.TryRemove(dc, out _);
            }
            else
            {
                int fails = _cfPoolBackoff.TryGetValue(dc, out var prev) ? prev.Failures + 1 : 1;
                double delaySec = Math.Min(Math.Pow(2, Math.Min(fails - 1, 7)), 180);
                _cfPoolBackoff[dc] = (fails, DateTime.UtcNow.AddSeconds(delaySec));
            }
        }

        private async Task<TelegramRawWebSocket?> TryConnectCfWsAsync(int dc, CancellationToken ct)
        {
            List<string> domains;
            lock (_cfDomainsLock)
            {
                domains = _cfDomains.ToList();
            }

            if (domains.Count == 0)
            {
                return null;
            }

            var tlsWinner = await RaceCfWavesAsync(dc, domains, secure: true, ct).ConfigureAwait(false);
            if (tlsWinner != null)
            {
                return tlsWinner;
            }

            // Backup wave on port 80 if ISP throttles TLS SNI to Cloudflare endpoints
            return await RaceCfWavesAsync(dc, domains.Take(4).ToList(), secure: false, ct).ConfigureAwait(false);
        }

        private async Task<TelegramRawWebSocket?> RaceCfWavesAsync(
            int dc,
            List<string> domains,
            bool secure,
            CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;
            var available = domains
                .Where(d => !_cfCooldownUntil.TryGetValue((d, secure), out var until) || now >= until)
                .ToList();

            if (available.Count == 0)
            {
                available = domains;
            }

            const int waveSize = 4;
            const int maxCandidates = 8;
            var candidates = available.Take(maxCandidates).ToList();

            using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            overallCts.CancelAfter(6000);

            for (int offset = 0; offset < candidates.Count && !overallCts.IsCancellationRequested; offset += waveSize)
            {
                var wave = candidates.Skip(offset).Take(waveSize).ToList();
                using var waveCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);

                var pending = wave.Select(d => ConnectSingleCfDomainAsync(dc, d, secure, waveCts.Token)).ToList();
                TelegramRawWebSocket? winner = null;
                string? winnerDomain = null;

                while (pending.Count > 0)
                {
                    var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(finished);

                    var (baseDomain, ws) = await finished.ConfigureAwait(false);
                    if (ws != null)
                    {
                        if (winner == null)
                        {
                            winner = ws;
                            winnerDomain = baseDomain;
                            waveCts.Cancel();
                        }
                        else
                        {
                            _ = ws.DisposeAsync();
                        }
                    }
                }

                if (winner != null)
                {
                    if (!string.IsNullOrEmpty(winnerDomain))
                    {
                        PromoteCfDomain(winnerDomain);
                    }
                    return winner;
                }
            }

            return null;
        }

        private async Task<(string BaseDomain, TelegramRawWebSocket? Ws)> ConnectSingleCfDomainAsync(
            int dc,
            string baseDomain,
            bool secure,
            CancellationToken ct)
        {
            int wsDc = dc == 203 ? 2 : dc;
            string fullHost = $"kws{wsDc}.{baseDomain}";
            var key = (baseDomain, secure);
            try
            {
                var ws = await TelegramRawWebSocket.ConnectAsync(
                    fullHost,
                    fullHost,
                    "/apiws",
                    secure: secure,
                    sniOverride: null,
                    timeoutMs: 2500,
                    bufferSize: SocketBufferSize,
                    ct: ct).ConfigureAwait(false);

                _cfCooldownUntil.TryRemove(key, out _);
                return (baseDomain, ws);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (baseDomain, null);
            }
            catch
            {
                _cfCooldownUntil[key] = DateTime.UtcNow + CfCooldown;
                return (baseDomain, null);
            }
        }

        internal void PromoteCfDomain(string winningDomain)
        {
            lock (_cfDomainsLock)
            {
                int idx = _cfDomains.FindIndex(d => string.Equals(d, winningDomain, StringComparison.OrdinalIgnoreCase));
                if (idx <= 0)
                {
                    return;
                }

                var updated = new List<string>(_cfDomains.Count) { _cfDomains[idx] };
                for (int i = 0; i < _cfDomains.Count; i++)
                {
                    if (i != idx)
                    {
                        updated.Add(_cfDomains[i]);
                    }
                }
                _cfDomains = updated;
            }
        }

        private async Task<bool> TryBridgeDirectTcpAsync(
            NetworkStream clientStream,
            string dstIp,
            int port,
            byte[] relayInit,
            MtProtoCryptoContext crypto,
            int dc,
            CancellationToken ct)
        {
            string key = $"{dstIp}:{port}";
            if (_tcpBackoff.TryGetValue(key, out var bo) && DateTime.UtcNow < bo.RetryAfterUtc)
            {
                return false;
            }

            using var remote = new TcpClient
            {
                NoDelay = true,
                ReceiveBufferSize = SocketBufferSize,
                SendBufferSize = SocketBufferSize
            };

            try
            {
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(7000);
                await remote.ConnectAsync(dstIp, port, connCts.Token).ConfigureAwait(false);

                using var remoteStream = remote.GetStream();
                await remoteStream.WriteAsync(relayInit, ct).ConfigureAwait(false);
                await remoteStream.FlushAsync(ct).ConfigureAwait(false);

                _tcpBackoff.TryRemove(key, out _);
                Interlocked.Increment(ref _tcpFallbackConnections);
                AddLog($"DC{dc} -> TCP:{port} ({dstIp})");

                await BridgeTcpAsync(clientStream, remoteStream, crypto, ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                int fails = _tcpBackoff.TryGetValue(key, out var prev) ? prev.Failures + 1 : 1;
                double delaySec = Math.Min(30 * Math.Pow(2, Math.Min(fails - 1, 7)), 3600);
                _tcpBackoff[key] = (fails, DateTime.UtcNow.AddSeconds(delaySec));
                return false;
            }
        }

        // ==================== RE-ENCRYPTING DATA PUMPS ====================

        private async Task BridgeWsAsync(
            Stream clientStream,
            TelegramRawWebSocket ws,
            MtProtoCryptoContext crypto,
            MtProtoMsgSplitter splitter,
            CancellationToken ct)
        {
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            Task upTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                byte[] plain = new byte[65536];
                byte[] enc = new byte[65536];
                try
                {
                    while (!sessionCts.IsCancellationRequested)
                    {
                        int n = await clientStream.ReadAsync(buf, sessionCts.Token).ConfigureAwait(false);
                        if (n == 0)
                        {
                            byte[]? tail = splitter.Flush();
                            if (tail != null && tail.Length > 0)
                            {
                                await ws.SendBinaryAsync(tail, sessionCts.Token).ConfigureAwait(false);
                            }
                            break;
                        }

                        Interlocked.Add(ref _bytesUp, n);
                        crypto.ClientDec.Transform(buf.AsSpan(0, n), plain.AsSpan(0, n));
                        crypto.TgEnc.Transform(plain.AsSpan(0, n), enc.AsSpan(0, n));

                        var parts = splitter.Split(enc.AsSpan(0, n), plain.AsSpan(0, n));
                        if (parts.Count > 0)
                        {
                            await ws.SendBinaryBatchAsync(parts, sessionCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                    // Session ended
                }
                finally
                {
                    sessionCts.Cancel();
                }
            }, sessionCts.Token);

            Task downTask = Task.Run(async () =>
            {
                try
                {
                    while (!sessionCts.IsCancellationRequested)
                    {
                        byte[]? data = await ws.ReceiveMessageAsync(sessionCts.Token).ConfigureAwait(false);
                        if (data == null)
                        {
                            break;
                        }

                        if (data.Length == 0)
                        {
                            continue;
                        }

                        Interlocked.Add(ref _bytesDown, data.Length);
                        crypto.TgDec.Transform(data, data);
                        crypto.ClientEnc.Transform(data, data);

                        await clientStream.WriteAsync(data, sessionCts.Token).ConfigureAwait(false);
                        await clientStream.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Session ended
                }
                finally
                {
                    sessionCts.Cancel();
                }
            }, sessionCts.Token);

            await Task.WhenAll(upTask, downTask).ConfigureAwait(false);
        }

        private async Task BridgeTcpAsync(
            Stream clientStream,
            Stream remoteStream,
            MtProtoCryptoContext crypto,
            CancellationToken ct)
        {
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            Task upTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                byte[] plain = new byte[65536];
                byte[] enc = new byte[65536];
                try
                {
                    while (!sessionCts.IsCancellationRequested)
                    {
                        int n = await clientStream.ReadAsync(buf, sessionCts.Token).ConfigureAwait(false);
                        if (n == 0) break;

                        Interlocked.Add(ref _bytesUp, n);
                        crypto.ClientDec.Transform(buf.AsSpan(0, n), plain.AsSpan(0, n));
                        crypto.TgEnc.Transform(plain.AsSpan(0, n), enc.AsSpan(0, n));
                        await remoteStream.WriteAsync(enc.AsMemory(0, n), sessionCts.Token).ConfigureAwait(false);
                        await remoteStream.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Session ended
                }
                finally
                {
                    sessionCts.Cancel();
                }
            }, sessionCts.Token);

            Task downTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                byte[] plain = new byte[65536];
                byte[] outBuf = new byte[65536];
                try
                {
                    while (!sessionCts.IsCancellationRequested)
                    {
                        int n = await remoteStream.ReadAsync(buf, sessionCts.Token).ConfigureAwait(false);
                        if (n == 0) break;

                        Interlocked.Add(ref _bytesDown, n);
                        crypto.TgDec.Transform(buf.AsSpan(0, n), plain.AsSpan(0, n));
                        crypto.ClientEnc.Transform(plain.AsSpan(0, n), outBuf.AsSpan(0, n));
                        await clientStream.WriteAsync(outBuf.AsMemory(0, n), sessionCts.Token).ConfigureAwait(false);
                        await clientStream.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Session ended
                }
                finally
                {
                    sessionCts.Cancel();
                }
            }, sessionCts.Token);

            await Task.WhenAll(upTask, downTask).ConfigureAwait(false);
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buf, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buf.Length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(offset, buf.Length - offset), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    return false;
                }
                offset += n;
            }
            return true;
        }

        private void DrainWsPool()
        {
            foreach (var queue in _wsPool.Values)
            {
                while (queue.TryDequeue(out var ws))
                {
                    _ = ws.DisposeAsync();
                }
            }
            _wsPool.Clear();
            _refillingKeys.Clear();

            foreach (var queue in _cfWsPool.Values)
            {
                while (queue.TryDequeue(out var ws))
                {
                    _ = ws.DisposeAsync();
                }
            }
            _cfWsPool.Clear();
            _refillingCfDcs.Clear();
        }

        private async Task RefreshCfDomainsFromGitHubAsync(CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(_activeSettings.CustomCfDomains))
            {
                return;
            }

            try
            {
                string raw = await Http.GetStringAsync(
                    $"{CfDomainsRemoteUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
                    ct).ConfigureAwait(false);
                var decoded = raw
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
                    .Select(DecodeCfDomain)
                    .Where(d => Regex.IsMatch(d, @"^[a-z0-9.-]+\.[a-z]{2,}$", RegexOptions.IgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (decoded.Count >= 3)
                {
                    lock (_cfDomainsLock)
                    {
                        _cfDomains = decoded;
                    }
                }
            }
            catch
            {
                // Keep built-in CF domain fallback list.
            }
        }

        // ==================== DIAGNOSTIC WS PROBE ====================

        public static async Task<List<TelegramDcProbeResult>> ProbeConnectivityAsync(
            TelegramProxySettings settings,
            CancellationToken ct = default)
        {
            var redirects = ParseDcRedirects(settings.DcRedirects);
            if (redirects.Count == 0)
            {
                redirects = new Dictionary<int, string>
                {
                    [2] = "149.154.167.220",
                    [4] = "149.154.167.220"
                };
            }

            string sni = string.IsNullOrWhiteSpace(settings.FrontingSni) ? "sprinthost.ru" : settings.FrontingSni.Trim();
            var tasks = redirects.Select(async kv =>
            {
                int dc = kv.Key;
                string ip = kv.Value;
                string host = $"kws{(dc == 203 ? 2 : dc)}.web.telegram.org";

                var directTask = ProbeSingleWsAsync(ip, host, null, ct);
                var frontTask = ProbeSingleWsAsync(ip, host, sni, ct);
                await Task.WhenAll(directTask, frontTask).ConfigureAwait(false);

                var (dOk, dMs) = await directTask.ConfigureAwait(false);
                var (fOk, fMs) = await frontTask.ConfigureAwait(false);

                string summary = $"DC{dc} ({ip}): Direct " +
                                 (dOk ? $"OK {dMs}ms" : "ERR") +
                                 " · Fronting " +
                                 (fOk ? $"OK {fMs}ms" : "ERR");

                return new TelegramDcProbeResult
                {
                    Dc = dc,
                    Target = ip,
                    DirectWsOk = dOk,
                    DirectWsMs = dMs,
                    FrontingWsOk = fOk,
                    FrontingWsMs = fMs,
                    Summary = summary
                };
            }).ToList();

            var results = (await Task.WhenAll(tasks).ConfigureAwait(false)).OrderBy(r => r.Dc).ToList();

            if (settings.EnableCfFallback)
            {
                var cfDomains = BuildCfDomainsList(settings.CustomCfDomains);
                var cfSw = Stopwatch.StartNew();
                var (cfOk, cfWinner, cfUsedPlainHttp) = await ProbeCfMediaWaveAsync(cfDomains.Take(4).ToList(), secure: true, timeoutMs: 3500, ct)
                    .ConfigureAwait(false);
                if (!cfOk)
                {
                    (cfOk, cfWinner, cfUsedPlainHttp) = await ProbeCfMediaWaveAsync(cfDomains.Take(4).ToList(), secure: false, timeoutMs: 3000, ct)
                        .ConfigureAwait(false);
                }
                cfSw.Stop();

                results.Add(new TelegramDcProbeResult
                {
                    Dc = 1,
                    Target = cfOk ? cfWinner : "CF Media",
                    DirectWsOk = cfOk,
                    DirectWsMs = cfOk ? cfSw.ElapsedMilliseconds : null,
                    Summary = cfOk
                        ? $"CF Media (DC1/3/5): OK {cfSw.ElapsedMilliseconds}ms{(cfUsedPlainHttp ? " (HTTP:80)" : string.Empty)}"
                        : "CF Media (DC1/3/5): ERR"
                });
            }

            return results;
        }

        private static async Task<(bool Ok, string Winner, bool UsedPlainHttp)> ProbeCfMediaWaveAsync(
            List<string> domains,
            bool secure,
            int timeoutMs,
            CancellationToken ct)
        {
            if (domains.Count == 0)
            {
                return (false, string.Empty, !secure);
            }

            using var waveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = domains.Select(async baseDomain =>
            {
                string cfHost = $"kws1.{baseDomain}";
                var (ok, _) = await ProbeSingleWsAsync(cfHost, cfHost, null, waveCts.Token, secure, timeoutMs).ConfigureAwait(false);
                return (baseDomain, ok);
            }).ToList();

            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);
                var (dom, ok) = await finished.ConfigureAwait(false);
                if (ok)
                {
                    waveCts.Cancel();
                    return (true, dom, !secure);
                }
            }

            return (false, string.Empty, !secure);
        }

        private static async Task<(bool Ok, long? Ms)> ProbeSingleWsAsync(
            string ip,
            string hostHeader,
            string? sniOverride,
            CancellationToken ct,
            bool secure = true,
            int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await using var ws = await TelegramRawWebSocket.ConnectAsync(
                    ip,
                    hostHeader,
                    "/apiws",
                    secure: secure,
                    sniOverride: sniOverride,
                    timeoutMs: timeoutMs,
                    ct: ct).ConfigureAwait(false);
                sw.Stop();
                return (true, sw.ElapsedMilliseconds);
            }
            catch
            {
                return (false, null);
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
