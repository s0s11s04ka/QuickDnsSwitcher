using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    internal sealed class ProviderCircuitBreaker
    {
        public const int FailureThreshold = 3;
        public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(120);

        private sealed class State
        {
            public int ConsecutiveFailures;
            public DateTime? CooldownUntilUtc;
            public int? LastLatencyMs;
            public string? LastError;
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, State> _states = new Dictionary<string, State>(StringComparer.OrdinalIgnoreCase);

        public bool IsInCooldown(string providerId, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return false;
            }

            lock (_sync)
            {
                if (!_states.TryGetValue(providerId, out var st) || st.CooldownUntilUtc == null)
                {
                    return false;
                }

                if (nowUtc >= st.CooldownUntilUtc.Value)
                {
                    st.CooldownUntilUtc = null;
                    st.ConsecutiveFailures = 0;
                    return false;
                }

                return true;
            }
        }

        public void RecordSuccess(string providerId, int latencyMs)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return;
            }

            lock (_sync)
            {
                if (!_states.TryGetValue(providerId, out var st))
                {
                    st = new State();
                    _states[providerId] = st;
                }

                st.ConsecutiveFailures = 0;
                st.CooldownUntilUtc = null;
                st.LastLatencyMs = latencyMs;
                st.LastError = null;
            }
        }

        public void RecordFailure(string providerId, DateTime nowUtc, string error)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return;
            }

            lock (_sync)
            {
                if (!_states.TryGetValue(providerId, out var st))
                {
                    st = new State();
                    _states[providerId] = st;
                }

                st.ConsecutiveFailures++;
                st.LastError = error;
                if (st.ConsecutiveFailures >= FailureThreshold)
                {
                    st.CooldownUntilUtc = nowUtc + Cooldown;
                }
            }
        }

        public string GetStatusText(string providerId, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return string.Empty;
            }

            lock (_sync)
            {
                if (!_states.TryGetValue(providerId, out var st))
                {
                    return string.Empty;
                }

                if (st.CooldownUntilUtc != null && nowUtc < st.CooldownUntilUtc.Value)
                {
                    int secs = Math.Max(1, (int)Math.Ceiling((st.CooldownUntilUtc.Value - nowUtc).TotalSeconds));
                    return $"кулдаун {secs}с";
                }

                if (st.LastLatencyMs.HasValue)
                {
                    return $"{st.LastLatencyMs.Value}ms";
                }

                if (!string.IsNullOrWhiteSpace(st.LastError))
                {
                    return $"сбой ({st.ConsecutiveFailures})";
                }

                return string.Empty;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _states.Clear();
            }
        }
    }

    public sealed class SmartRelayResolver : IDisposable
    {
        private static readonly HashSet<string> KnownStubIpv4 = new HashSet<string>(StringComparer.Ordinal)
        {
            "0.0.0.0",
            "8.6.112.0",
            "8.47.69.0"
        };

        private static readonly HashSet<string> KnownRuRelayIpv4 = new HashSet<string>(StringComparer.Ordinal)
        {
            "31.31.207.68",
            "152.228.98.30",
            "193.233.112.67",
            "193.233.112.68",
            "193.233.112.88",
            "159.194.200.33"
        };

        private static readonly IPAddress[] DefaultTelegramEdgeIpv4 =
        {
            IPAddress.Parse("149.154.167.220")
        };

        private static readonly string[] TelegramEdgeSuffixes =
        {
            "telegram.org",
            "t.me",
            "telegram.me",
            "telesco.pe"
        };

        private static readonly IPAddress[] CloudflareBootstrap =
        {
            IPAddress.Parse("1.1.1.1"),
            IPAddress.Parse("1.0.0.1")
        };

        private static readonly IPAddress[] GoogleBootstrap =
        {
            IPAddress.Parse("8.8.8.8"),
            IPAddress.Parse("8.8.4.4")
        };

        private static readonly TimeSpan ReferenceSuccessTtl = TimeSpan.FromSeconds(300);
        private static readonly TimeSpan ReferenceFailureTtl = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan LivenessAliveTtl = TimeSpan.FromSeconds(600);
        private static readonly TimeSpan LivenessDeadTtl = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan FreshAnswerTtl = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan StaleAnswerLimit = TimeSpan.FromSeconds(3600);
        private static readonly TimeSpan PreferenceGrace = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan PassthroughGrace = TimeSpan.FromMilliseconds(1400);
        private const int MaxLogEntries = 60;

        private sealed record ReferenceCacheEntry(List<IPAddress> Addresses, bool Success, DateTime CreatedUtc, long Generation);
        private sealed record LivenessCacheEntry(bool Alive, DateTime CreatedUtc, long Generation);
        private sealed record CachedAnswer(
            List<IPAddress>? Addresses,
            byte[]? RawReply,
            string ProviderName,
            RelayVerdict Verdict,
            DateTime CreatedUtc,
            long Generation,
            long ConfigVersion);

        private sealed class UpstreamCandidateResult
        {
            public int PriorityIndex { get; init; }
            public DnsProfile Provider { get; init; } = null!;
            public List<IPAddress> AllUsableAddresses { get; init; } = new List<IPAddress>();
            public List<IPAddress> VerifiedAddresses { get; set; } = new List<IPAddress>();
            public byte[]? RawReply { get; init; }
            public RelayVerdict Verdict { get; init; }
            public int LatencyMs { get; init; }
        }

        private readonly object _configSync = new object();
        private readonly object _logSync = new object();
        private readonly Queue<RelayQueryLogEntry> _logEntries = new Queue<RelayQueryLogEntry>();
        private readonly ProviderCircuitBreaker _circuitBreaker = new ProviderCircuitBreaker();
        private readonly ConcurrentDictionary<string, ReferenceCacheEntry> _referenceCache = new ConcurrentDictionary<string, ReferenceCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, LivenessCacheEntry> _livenessCache = new ConcurrentDictionary<string, LivenessCacheEntry>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CachedAnswer> _answerCache = new ConcurrentDictionary<string, CachedAnswer>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Task<CachedAnswer?>> _inFlight = new ConcurrentDictionary<string, Task<CachedAnswer?>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _backgroundRefreshes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        private SplitUpstreamMode _mode = SplitUpstreamMode.AutoPool;
        private List<DnsProfile> _providers = new List<DnsProfile>();
        private List<IPAddress> _telegramEdgeCandidates = DefaultTelegramEdgeIpv4.ToList();
        private long _configVersion = 1;
        private long _networkGeneration = 1;
        private bool _disposed;

        public bool SuppressIpv6AndHttpsRecords { get; private set; } = true;
        public bool VerifyTcp443Liveness { get; private set; } = true;
        public bool PreferSubstitutedOverPassthrough { get; private set; } = true;

        public event Action? LogUpdated;

        public SmartRelayResolver()
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }

        private void OnNetworkAddressChanged(object? sender, EventArgs e)
        {
            InvalidateNetworkCaches();
        }

        public void Configure(
            SplitUpstreamMode mode,
            IReadOnlyList<DnsProfile> activePoolProviders,
            DnsProfile? singleProfile,
            bool suppressIpv6AndHttps,
            bool verifyTcp443Liveness,
            bool preferSubstitutedOverPassthrough)
        {
            lock (_configSync)
            {
                _mode = mode;
                SuppressIpv6AndHttpsRecords = suppressIpv6AndHttps;
                VerifyTcp443Liveness = verifyTcp443Liveness;
                PreferSubstitutedOverPassthrough = preferSubstitutedOverPassthrough;

                if (mode == SplitUpstreamMode.SingleProfile)
                {
                    _providers = singleProfile != null
                        ? new List<DnsProfile> { singleProfile.Clone() }
                        : new List<DnsProfile>();
                }
                else
                {
                    _providers = activePoolProviders
                        .Where(p => p != null)
                        .Select(p => p.Clone())
                        .ToList();
                }

                Interlocked.Increment(ref _configVersion);
                _answerCache.Clear();
                _circuitBreaker.Clear();
            }
        }

        public void ClearCache()
        {
            _answerCache.Clear();
            _referenceCache.Clear();
            _livenessCache.Clear();
            _circuitBreaker.Clear();
        }

        public void SetTelegramEdgeCandidates(IEnumerable<IPAddress>? extraIps)
        {
            var merged = new List<IPAddress>();
            var seen = new HashSet<IPAddress>();

            if (extraIps != null)
            {
                foreach (var ip in extraIps)
                {
                    if (ip != null &&
                        ip.AddressFamily == AddressFamily.InterNetwork &&
                        !IsBlockedOrStubIpv4(ip) &&
                        seen.Add(ip))
                    {
                        merged.Add(ip);
                    }
                }
            }

            foreach (var ip in DefaultTelegramEdgeIpv4)
            {
                if (seen.Add(ip))
                {
                    merged.Add(ip);
                }
            }

            lock (_configSync)
            {
                _telegramEdgeCandidates = merged;
                Interlocked.Increment(ref _configVersion);
                _answerCache.Clear();
            }
        }

        internal static bool IsTelegramEdgeCompatibleDomain(string? domain)
        {
            if (string.IsNullOrWhiteSpace(domain))
            {
                return false;
            }

            string norm = domain.Trim().Trim('.').ToLowerInvariant();
            foreach (string suffix in TelegramEdgeSuffixes)
            {
                if (norm.Equals(suffix, StringComparison.Ordinal) ||
                    norm.EndsWith("." + suffix, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private List<IPAddress> GetTelegramEdgeCandidatesSnapshot()
        {
            lock (_configSync)
            {
                return _telegramEdgeCandidates.ToList();
            }
        }

        public void InvalidateNetworkCaches()
        {
            Interlocked.Increment(ref _networkGeneration);
            _answerCache.Clear();
            _referenceCache.Clear();
            _livenessCache.Clear();
            _circuitBreaker.Clear();
            DnsWireClient.ResetBootstrapClients();
        }

        public List<RelayQueryLogEntry> GetRecentLogs()
        {
            lock (_logSync)
            {
                return _logEntries.Reverse().ToList();
            }
        }

        public string GetProviderHealthText(string providerId)
        {
            return _circuitBreaker.GetStatusText(providerId, DateTime.UtcNow);
        }

        public static bool IsBlockedOrStubIpv4(IPAddress? ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                return true;
            }

            string text = ip.ToString();
            if (!SmartDnsRefresher.IsPublicRoutableIpv4(text))
            {
                return true;
            }

            return KnownStubIpv4.Contains(text) || KnownRuRelayIpv4.Contains(text);
        }

        public static List<IPAddress> FilterUsableIpv4(IEnumerable<IPAddress> ips)
        {
            var seen = new HashSet<IPAddress>();
            var list = new List<IPAddress>();
            foreach (var ip in ips)
            {
                if (!IsBlockedOrStubIpv4(ip) && seen.Add(ip))
                {
                    list.Add(ip);
                }
            }
            return list;
        }

        public static RelayVerdict ClassifyVerdict(
            IReadOnlyList<IPAddress> rawCandidateIps,
            IReadOnlyList<IPAddress> referenceIps)
        {
            var usable = FilterUsableIpv4(rawCandidateIps);
            if (usable.Count == 0)
            {
                return RelayVerdict.Rejected;
            }

            var usableReference = referenceIps
                .Where(ip => ip != null && ip.AddressFamily == AddressFamily.InterNetwork && !KnownStubIpv4.Contains(ip.ToString()))
                .ToList();

            if (usableReference.Count == 0)
            {
                return RelayVerdict.Unknown;
            }

            var refBlocks = new HashSet<(byte, byte)>(usableReference.Select(ip =>
            {
                byte[] b = ip.GetAddressBytes();
                return (b[0], b[1]);
            }));

            bool allMatchReference = usable.All(ip =>
            {
                byte[] b = ip.GetAddressBytes();
                return refBlocks.Contains((b[0], b[1]));
            });

            return allMatchReference ? RelayVerdict.Passthrough : RelayVerdict.Substituted;
        }

        public async Task<byte[]?> ResolveAsync(string domain, ushort qtype, byte[] rawQuery, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(domain) || rawQuery == null || rawQuery.Length < 12)
            {
                return null;
            }

            string domainLower = domain.Trim().TrimEnd('.').ToLowerInvariant();
            ushort callerTxId = (ushort)((rawQuery[0] << 8) | rawQuery[1]);

            long cfgVer;
            SplitUpstreamMode mode;
            List<DnsProfile> providers;
            lock (_configSync)
            {
                cfgVer = Interlocked.Read(ref _configVersion);
                mode = _mode;
                providers = _providers.Select(p => p.Clone()).ToList();
            }

            if (providers.Count == 0)
            {
                return null;
            }

            long netGen = Interlocked.Read(ref _networkGeneration);
            string cacheKey = $"{cfgVer}|{netGen}|{domainLower}|{qtype}";
            DateTime now = DateTime.UtcNow;

            if (_answerCache.TryGetValue(cacheKey, out var cached) &&
                cached.ConfigVersion == cfgVer &&
                cached.Generation == netGen)
            {
                TimeSpan age = now - cached.CreatedUtc;
                if (age <= FreshAnswerTtl)
                {
                    return MaterializeReply(rawQuery, callerTxId, qtype, cached, ttlSeconds: 120);
                }

                if (age <= StaleAnswerLimit)
                {
                    TriggerBackgroundRefresh(cacheKey, domainLower, qtype, rawQuery, cfgVer, netGen, mode, providers);
                    return MaterializeReply(rawQuery, callerTxId, qtype, cached, ttlSeconds: 5);
                }
            }

            var sw = Stopwatch.StartNew();
            var flightTask = _inFlight.GetOrAdd(
                cacheKey,
                _ => ResolveUpstreamAndCacheAsync(cacheKey, domainLower, qtype, rawQuery, cfgVer, netGen, mode, providers, ct));

            CachedAnswer? answer;
            try
            {
                answer = await flightTask.ConfigureAwait(false);
            }
            finally
            {
                _inFlight.TryRemove(cacheKey, out _);
            }

            sw.Stop();
            if (answer == null)
            {
                AppendLog(new RelayQueryLogEntry(
                    DateTime.Now,
                    domainLower,
                    qtype,
                    "SERVFAIL",
                    "—",
                    RelayVerdict.Rejected,
                    (int)sw.ElapsedMilliseconds));
                return null;
            }

            string summary = answer.Addresses is { Count: > 0 }
                ? string.Join(", ", answer.Addresses.Take(2).Select(ip => ip.ToString()))
                : $"RAW ({answer.RawReply?.Length ?? 0}B)";

            AppendLog(new RelayQueryLogEntry(
                DateTime.Now,
                domainLower,
                qtype,
                summary,
                answer.ProviderName,
                answer.Verdict,
                (int)sw.ElapsedMilliseconds));

            return MaterializeReply(rawQuery, callerTxId, qtype, answer, ttlSeconds: 120);
        }

        private void TriggerBackgroundRefresh(
            string cacheKey,
            string domainLower,
            ushort qtype,
            byte[] rawQuery,
            long cfgVer,
            long netGen,
            SplitUpstreamMode mode,
            List<DnsProfile> providers)
        {
            if (!_backgroundRefreshes.TryAdd(cacheKey, 0))
            {
                return;
            }

            byte[] rawCopy = (byte[])rawQuery.Clone();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await ResolveUpstreamAndCacheAsync(cacheKey, domainLower, qtype, rawCopy, cfgVer, netGen, mode, providers, cts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Stale refresh is best-effort.
                }
                finally
                {
                    _backgroundRefreshes.TryRemove(cacheKey, out _);
                }
            });
        }

        private async Task<CachedAnswer?> ResolveUpstreamAndCacheAsync(
            string cacheKey,
            string domainLower,
            ushort qtype,
            byte[] rawQuery,
            long cfgVer,
            long netGen,
            SplitUpstreamMode mode,
            List<DnsProfile> providers,
            CancellationToken ct)
        {
            CachedAnswer? resolved = qtype == 1
                ? await ResolveARecordAsync(domainLower, rawQuery, cfgVer, netGen, mode, providers, ct).ConfigureAwait(false)
                : await ForwardRawRecordAsync(rawQuery, cfgVer, netGen, providers, ct).ConfigureAwait(false);

            if (resolved != null &&
                Interlocked.Read(ref _configVersion) == cfgVer &&
                Interlocked.Read(ref _networkGeneration) == netGen)
            {
                _answerCache[cacheKey] = resolved;
            }

            return resolved;
        }

        private async Task<CachedAnswer?> TryResolveTelegramEdgeFallbackAsync(
            string domainLower,
            long cfgVer,
            long netGen,
            CancellationToken ct)
        {
            if (!IsTelegramEdgeCompatibleDomain(domainLower))
            {
                return null;
            }

            var candidates = GetTelegramEdgeCandidatesSnapshot();
            if (candidates.Count == 0)
            {
                return null;
            }

            var alive = await FilterAlive443Async(candidates, ct).ConfigureAwait(false);
            var selected = alive.Count > 0 ? alive : candidates.Take(1).ToList();

            return new CachedAnswer(
                selected,
                null,
                "Telegram Edge",
                RelayVerdict.Substituted,
                DateTime.UtcNow,
                netGen,
                cfgVer);
        }

        private async Task<CachedAnswer?> ResolveARecordAsync(
            string domainLower,
            byte[] rawQuery,
            long cfgVer,
            long netGen,
            SplitUpstreamMode mode,
            List<DnsProfile> providers,
            CancellationToken ct)
        {
            bool isTelegramEdge = IsTelegramEdgeCompatibleDomain(domainLower);
            bool requireTcp443 = VerifyTcp443Liveness || isTelegramEdge;

            if (mode == SplitUpstreamMode.SingleProfile)
            {
                var p = providers[0];
                var (ok, reply, latency, err) = await QueryProviderAsync(p, rawQuery, 3000, ct).ConfigureAwait(false);
                if (!ok || reply == null)
                {
                    _circuitBreaker.RecordFailure(p.Id, DateTime.UtcNow, err ?? "Ошибка");
                    return isTelegramEdge
                        ? await TryResolveTelegramEdgeFallbackAsync(domainLower, cfgVer, netGen, ct).ConfigureAwait(false)
                        : null;
                }

                var rawIps = DnsWireClient.ParseIpv4Addresses(reply);
                var filtered = PreferSubstitutedOverPassthrough
                    ? FilterUsableIpv4(rawIps)
                    : rawIps.Where(ip => !KnownStubIpv4.Contains(ip.ToString()) && !KnownRuRelayIpv4.Contains(ip.ToString())).ToList();

                if (filtered.Count == 0)
                {
                    _circuitBreaker.RecordFailure(p.Id, DateTime.UtcNow, "Заглушка / блок");
                    return isTelegramEdge
                        ? await TryResolveTelegramEdgeFallbackAsync(domainLower, cfgVer, netGen, ct).ConfigureAwait(false)
                        : null;
                }

                if (requireTcp443)
                {
                    var alive = await FilterAlive443Async(filtered, ct).ConfigureAwait(false);
                    if (alive.Count > 0)
                    {
                        filtered = alive;
                    }
                    else
                    {
                        _circuitBreaker.RecordFailure(p.Id, DateTime.UtcNow, "Нет TCP:443");
                        return isTelegramEdge
                            ? await TryResolveTelegramEdgeFallbackAsync(domainLower, cfgVer, netGen, ct).ConfigureAwait(false)
                            : null;
                    }
                }

                var reference = await GetReferenceIpv4Async(domainLower, ct).ConfigureAwait(false);
                var verdict = ClassifyVerdict(filtered, reference);
                _circuitBreaker.RecordSuccess(p.Id, latency);

                return new CachedAnswer(filtered, null, p.Name, verdict, DateTime.UtcNow, netGen, cfgVer);
            }

            DateTime now = DateTime.UtcNow;
            var activeProviders = providers
                .Select((p, idx) => (Provider: p, Index: idx))
                .Where(x => !_circuitBreaker.IsInCooldown(x.Provider.Id, now))
                .ToList();

            // Half-open recovery: if all providers are in cooldown, probe all of them.
            if (activeProviders.Count == 0)
            {
                activeProviders = providers.Select((p, idx) => (Provider: p, Index: idx)).ToList();
            }

            var refTask = PreferSubstitutedOverPassthrough
                ? GetReferenceIpv4Async(domainLower, ct)
                : Task.FromResult(new List<IPAddress>());

            var queryTasks = activeProviders.Select(async item =>
            {
                var (ok, reply, latency, err) = await QueryProviderAsync(item.Provider, rawQuery, 2800, ct).ConfigureAwait(false);
                if (!ok || reply == null)
                {
                    _circuitBreaker.RecordFailure(item.Provider.Id, DateTime.UtcNow, err ?? "Ошибка");
                    return (UpstreamCandidateResult?)null;
                }

                var rawIps = DnsWireClient.ParseIpv4Addresses(reply);
                var usable = FilterUsableIpv4(rawIps);
                if (usable.Count == 0)
                {
                    _circuitBreaker.RecordFailure(item.Provider.Id, DateTime.UtcNow, "Заглушка / 0.0.0.0");
                    return null;
                }

                var reference = await refTask.ConfigureAwait(false);
                var verdict = PreferSubstitutedOverPassthrough
                    ? ClassifyVerdict(usable, reference)
                    : RelayVerdict.Unknown;

                if (verdict == RelayVerdict.Rejected)
                {
                    return null;
                }

                return new UpstreamCandidateResult
                {
                    PriorityIndex = item.Index,
                    Provider = item.Provider,
                    AllUsableAddresses = usable,
                    VerifiedAddresses = usable,
                    Verdict = verdict,
                    LatencyMs = latency
                };
            }).ToList();

            var pending = new List<Task<UpstreamCandidateResult?>>(queryTasks);
            var completed = new List<UpstreamCandidateResult>();
            DateTime? graceDeadline = null;

            while (pending.Count > 0)
            {
                Task<UpstreamCandidateResult?> finished;
                if (graceDeadline.HasValue)
                {
                    var remaining = graceDeadline.Value - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    var delayTask = Task.Delay(remaining, ct);
                    var any = await Task.WhenAny(pending.Cast<Task>().Append(delayTask)).ConfigureAwait(false);
                    if (any == delayTask)
                    {
                        break;
                    }
                    finished = (Task<UpstreamCandidateResult?>)any;
                }
                else
                {
                    finished = await Task.WhenAny(pending).ConfigureAwait(false);
                }

                pending.Remove(finished);
                UpstreamCandidateResult? candidate = null;
                try
                {
                    candidate = await finished.ConfigureAwait(false);
                }
                catch
                {
                    // Individual provider failure should not fail the race.
                }

                if (candidate == null)
                {
                    continue;
                }

                if (requireTcp443)
                {
                    var alive = await FilterAlive443Async(candidate.AllUsableAddresses, ct).ConfigureAwait(false);
                    if (alive.Count == 0)
                    {
                        _circuitBreaker.RecordFailure(candidate.Provider.Id, DateTime.UtcNow, "Нет TCP:443");
                        continue;
                    }
                    candidate.VerifiedAddresses = alive;
                }

                _circuitBreaker.RecordSuccess(candidate.Provider.Id, candidate.LatencyMs);
                completed.Add(candidate);

                if (candidate.Verdict == RelayVerdict.Substituted && candidate.PriorityIndex == 0)
                {
                    break;
                }

                if (candidate.Verdict == RelayVerdict.Substituted)
                {
                    DateTime subDeadline = DateTime.UtcNow + PreferenceGrace;
                    if (!graceDeadline.HasValue || subDeadline < graceDeadline.Value)
                    {
                        graceDeadline = subDeadline;
                    }
                }
                else if (!graceDeadline.HasValue)
                {
                    graceDeadline = DateTime.UtcNow + PassthroughGrace;
                }
            }

            if (completed.Count == 0)
            {
                return isTelegramEdge
                    ? await TryResolveTelegramEdgeFallbackAsync(domainLower, cfgVer, netGen, ct).ConfigureAwait(false)
                    : null;
            }

            var winner = completed
                .OrderBy(c => VerdictRank(c.Verdict))
                .ThenBy(c => c.PriorityIndex)
                .ThenBy(c => c.LatencyMs)
                .First();

            return new CachedAnswer(
                winner.VerifiedAddresses,
                null,
                winner.Provider.Name,
                winner.Verdict,
                DateTime.UtcNow,
                netGen,
                cfgVer);
        }

        private async Task<CachedAnswer?> ForwardRawRecordAsync(
            byte[] rawQuery,
            long cfgVer,
            long netGen,
            List<DnsProfile> providers,
            CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;
            var ordered = providers
                .Where(p => !_circuitBreaker.IsInCooldown(p.Id, now))
                .ToList();

            if (ordered.Count == 0)
            {
                ordered = providers;
            }

            foreach (var p in ordered)
            {
                var (ok, reply, latency, err) = await QueryProviderAsync(p, rawQuery, 2500, ct).ConfigureAwait(false);
                if (ok && reply != null)
                {
                    _circuitBreaker.RecordSuccess(p.Id, latency);
                    return new CachedAnswer(null, reply, p.Name, RelayVerdict.Unknown, DateTime.UtcNow, netGen, cfgVer);
                }

                _circuitBreaker.RecordFailure(p.Id, DateTime.UtcNow, err ?? "Ошибка");
            }

            return null;
        }

        private static int VerdictRank(RelayVerdict verdict) => verdict switch
        {
            RelayVerdict.Substituted => 0,
            RelayVerdict.Unknown => 1,
            RelayVerdict.Passthrough => 2,
            _ => 3
        };

        private static byte[]? MaterializeReply(
            byte[] rawQuery,
            ushort callerTxId,
            ushort qtype,
            CachedAnswer cached,
            uint ttlSeconds)
        {
            if (qtype == 1 && cached.Addresses is { Count: > 0 })
            {
                return DnsWireClient.BuildARecordResponse(rawQuery, cached.Addresses, ttlSeconds);
            }

            if (cached.RawReply != null)
            {
                return DnsWireClient.RewriteTxId(cached.RawReply, callerTxId);
            }

            return null;
        }

        private async Task<List<IPAddress>> FilterAlive443Async(IReadOnlyList<IPAddress> candidates, CancellationToken ct)
        {
            var checks = await Task.WhenAll(candidates.Select(async ip =>
            {
                bool alive = await IsTcp443AliveAsync(ip, ct).ConfigureAwait(false);
                return (ip, alive);
            })).ConfigureAwait(false);

            return checks.Where(x => x.alive).Select(x => x.ip).ToList();
        }

        private async Task<bool> IsTcp443AliveAsync(IPAddress ip, CancellationToken ct)
        {
            long gen = Interlocked.Read(ref _networkGeneration);
            string key = ip.ToString();
            DateTime now = DateTime.UtcNow;

            if (_livenessCache.TryGetValue(key, out var cached) && cached.Generation == gen)
            {
                TimeSpan ttl = cached.Alive ? LivenessAliveTtl : LivenessDeadTtl;
                if (now - cached.CreatedUtc <= ttl)
                {
                    return cached.Alive;
                }
            }

            bool alive = false;
            try
            {
                using var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(2000);
                await socket.ConnectAsync(new IPEndPoint(ip, 443), linked.Token).ConfigureAwait(false);
                alive = true;
            }
            catch
            {
                alive = false;
            }

            if (Interlocked.Read(ref _networkGeneration) == gen)
            {
                _livenessCache[key] = new LivenessCacheEntry(alive, DateTime.UtcNow, gen);
            }

            return alive;
        }

        private async Task<List<IPAddress>> GetReferenceIpv4Async(string domain, CancellationToken ct)
        {
            long gen = Interlocked.Read(ref _networkGeneration);
            DateTime now = DateTime.UtcNow;

            if (_referenceCache.TryGetValue(domain, out var cached) && cached.Generation == gen)
            {
                TimeSpan ttl = cached.Success ? ReferenceSuccessTtl : ReferenceFailureTtl;
                if (now - cached.CreatedUtc <= ttl)
                {
                    return cached.Addresses;
                }
            }

            byte[] query = DnsWireClient.BuildQueryPacket(domain, 0x0000);
            var (ok, reply, _, _) = await DnsWireClient
                .SendRawDohWithBootstrapAsync("https://cloudflare-dns.com/dns-query", CloudflareBootstrap, query, 2200, ct)
                .ConfigureAwait(false);

            if (!ok || reply == null)
            {
                (ok, reply, _, _) = await DnsWireClient
                    .SendRawDohWithBootstrapAsync("https://dns.google/dns-query", GoogleBootstrap, query, 2200, ct)
                    .ConfigureAwait(false);
            }

            var addrs = (ok && reply != null)
                ? DnsWireClient.ParseIpv4Addresses(reply)
                : new List<IPAddress>();

            bool success = addrs.Count > 0;
            if (Interlocked.Read(ref _networkGeneration) == gen)
            {
                _referenceCache[domain] = new ReferenceCacheEntry(addrs, success, DateTime.UtcNow, gen);
            }

            return addrs;
        }

        private static async Task<(bool Success, byte[]? Response, int LatencyMs, string? Error)> QueryProviderAsync(
            DnsProfile provider,
            byte[] rawQuery,
            int timeoutMs,
            CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(provider.DohUrl))
            {
                var bootstrap = new List<IPAddress>();
                if (IPAddress.TryParse(provider.PrimaryIpv4, out var p4) && p4.AddressFamily == AddressFamily.InterNetwork)
                {
                    bootstrap.Add(p4);
                }
                if (IPAddress.TryParse(provider.SecondaryIpv4, out var s4) && s4.AddressFamily == AddressFamily.InterNetwork)
                {
                    bootstrap.Add(s4);
                }

                var dohResult = await DnsWireClient
                    .SendRawDohWithBootstrapAsync(provider.DohUrl, bootstrap, rawQuery, timeoutMs, ct)
                    .ConfigureAwait(false);
                if (dohResult.Success || string.IsNullOrWhiteSpace(provider.PrimaryIpv4))
                {
                    return dohResult;
                }
            }

            if (IPAddress.TryParse(provider.PrimaryIpv4, out var udpIp))
            {
                var first = await DnsWireClient.SendRawUdpAsync(udpIp, rawQuery, Math.Min(timeoutMs, 1500), ct).ConfigureAwait(false);
                if (first.Success)
                {
                    return first;
                }

                if (IPAddress.TryParse(provider.SecondaryIpv4, out var udpIp2))
                {
                    return await DnsWireClient.SendRawUdpAsync(udpIp2, rawQuery, Math.Min(timeoutMs, 1500), ct).ConfigureAwait(false);
                }

                return first;
            }

            return (false, null, 0, "Нет адреса провайдера");
        }

        public async Task<(bool RelayHealthy, string RelayError, List<ServiceDiagnosticResult> Results)> VerifyServicesAsync(
            string listenIp,
            IReadOnlyList<ServiceGroup> services,
            CancellationToken ct = default)
        {
            bool relayHealthy = false;
            string relayError = string.Empty;

            if (IPAddress.TryParse(listenIp, out var bindIp))
            {
                byte[] healthQuery = DnsWireClient.BuildQueryPacket(LocalDnsRelayServer.HealthDomain, 0x7101);
                var (ok, reply, _, err) = await DnsWireClient
                    .SendRawUdpAsync(bindIp, healthQuery, 1500, ct)
                    .ConfigureAwait(false);

                if (ok && reply != null && DnsWireClient.ParseIpv4Addresses(reply).Any(ip => ip.Equals(IPAddress.Loopback)))
                {
                    relayHealthy = true;
                }
                else
                {
                    relayError = string.IsNullOrWhiteSpace(err)
                        ? "Локальный релей не ответил (возможно, блокировка VPN/файрвола)"
                        : $"Локальный релей недоступен: {err}";
                }
            }
            else
            {
                relayError = "Некорректный адрес локального релея";
            }

            using var semaphore = new SemaphoreSlim(4);
            var tasks = services.Select(async svc =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await VerifySingleServiceAsync(svc, ct).ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            var results = (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
            return (relayHealthy, relayError, results);
        }

        private async Task<ServiceDiagnosticResult> VerifySingleServiceAsync(ServiceGroup svc, CancellationToken ct)
        {
            string host = svc.ProbeDomain;
            var sw = Stopwatch.StartNew();

            IPAddress[] resolved;
            try
            {
                resolved = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Ошибка DNS", ex.Message, DnsTestState.Error);
            }

            var v4 = resolved.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork).ToList();
            if (v4.Count == 0)
            {
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Нет IPv4", "Системный DNS не вернул IPv4", DnsTestState.Error);
            }

            IPAddress targetIp = v4[0];
            string ipStr = targetIp.ToString();

            if (KnownStubIpv4.Contains(ipStr))
            {
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, $"Заглушка {ipStr}", $"Системный DNS вернул заглушку {ipStr}", DnsTestState.Error);
            }

            if (KnownRuRelayIpv4.Contains(ipStr))
            {
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "RU релей", $"Выдан проблемный релей {ipStr}", DnsTestState.Warning);
            }

            var refTask = GetReferenceIpv4Async(host, ct);

            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork);
                using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tcpCts.CancelAfter(3000);
                await tcp.ConnectAsync(targetIp, 443, tcpCts.Token).ConfigureAwait(false);

                using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tlsCts.CancelAfter(3500);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, tlsCts.Token).ConfigureAwait(false);

                string reqStr = $"HEAD / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: QuickDnsSwitcher/{UpdateService.GetCurrentVersionDisplay()}\r\nConnection: close\r\n\r\n";
                byte[] reqBytes = Encoding.ASCII.GetBytes(reqStr);
                await ssl.WriteAsync(reqBytes, tlsCts.Token).ConfigureAwait(false);

                byte[] respBuf = new byte[1024];
                int read = await ssl.ReadAsync(respBuf, tlsCts.Token).ConfigureAwait(false);
                sw.Stop();

                string respHead = Encoding.ASCII.GetString(respBuf, 0, read);
                int statusCode = ParseHttpStatusCode(respHead);
                var refIps = await refTask.ConfigureAwait(false);
                var verdict = ClassifyVerdict(new[] { targetIp }, refIps);

                if (IsGoogleSorryRedirect(respHead))
                {
                    return new ServiceDiagnosticResult(
                        svc.Id,
                        svc.Name,
                        host,
                        false,
                        "Google /sorry",
                        $"{host} -> {ipStr} (Google /sorry/index — смените прокси на MagicDNS)",
                        DnsTestState.Warning);
                }

                if (statusCode >= 500)
                {
                    return new ServiceDiagnosticResult(
                        svc.Id,
                        svc.Name,
                        host,
                        false,
                        $"Релей {statusCode}",
                        $"{host} -> {ipStr}, сервер вернул HTTP {statusCode}",
                        DnsTestState.Warning);
                }

                string codeTag = statusCode > 0 ? $"HTTP {statusCode}" : "TLS OK";

                bool isTelegramEdgeHit = IsTelegramEdgeCompatibleDomain(host) &&
                                         GetTelegramEdgeCandidatesSnapshot().Any(e => e.Equals(targetIp)) &&
                                         !refIps.Any(r => r.Equals(targetIp));
                if (isTelegramEdgeHit)
                {
                    return new ServiceDiagnosticResult(
                        svc.Id,
                        svc.Name,
                        host,
                        true,
                        $"OK · {(int)sw.ElapsedMilliseconds}ms",
                        $"{host} -> {ipStr} ({codeTag}, Telegram Edge)",
                        DnsTestState.Good);
                }

                if (verdict == RelayVerdict.Passthrough)
                {
                    if (svc.IsDpiBypassService)
                    {
                        return new ServiceDiagnosticResult(
                            svc.Id,
                            svc.Name,
                            host,
                            true,
                            $"OK · {(int)sw.ElapsedMilliseconds}ms",
                            $"{host} -> {ipStr} ({codeTag}, прямой IP + DPI-обход активен)",
                            DnsTestState.Good);
                    }

                    return new ServiceDiagnosticResult(
                        svc.Id,
                        svc.Name,
                        host,
                        true,
                        $"Прямой · {(int)sw.ElapsedMilliseconds}ms",
                        $"{host} -> {ipStr} (прямой IP без подмены SNI-прокси)",
                        DnsTestState.Medium);
                }

                return new ServiceDiagnosticResult(
                    svc.Id,
                    svc.Name,
                    host,
                    true,
                    $"OK · {(int)sw.ElapsedMilliseconds}ms",
                    $"{host} -> {ipStr} ({codeTag}, подмена подтверждена)",
                    DnsTestState.Good);
            }
            catch (AuthenticationException ex)
            {
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Ошибка сертификата", $"{ipStr}: {ex.Message}", DnsTestState.Error);
            }
            catch (IOException ex)
            {
                if (svc.IsDpiBypassService && !IsAnyWinwsRunning())
                {
                    return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Нужен Zapret", $"{ipStr}: обрыв TLS ({ex.Message}) — включите Zapret во вкладке Zapret (DPI)", DnsTestState.Warning);
                }
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Обрыв TLS", $"{ipStr}: {ex.Message}", DnsTestState.Error);
            }
            catch (SocketException ex)
            {
                if (svc.IsDpiBypassService && !IsAnyWinwsRunning())
                {
                    return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Нужен Zapret", $"{ipStr}: нет доступа ({ex.Message}) — включите Zapret во вкладке Zapret (DPI)", DnsTestState.Warning);
                }
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Нет TCP:443", $"{ipStr}: {ex.Message}", DnsTestState.Error);
            }
            catch (OperationCanceledException)
            {
                if (svc.IsDpiBypassService && !IsAnyWinwsRunning())
                {
                    return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Нужен Zapret", $"{ipStr}: таймаут TLS — включите Zapret во вкладке Zapret (DPI)", DnsTestState.Warning);
                }
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Таймаут TLS", $"{ipStr}: превышено время ожидания", DnsTestState.Error);
            }
            catch (Exception ex)
            {
                return new ServiceDiagnosticResult(svc.Id, svc.Name, host, false, "Ошибка", $"{ipStr}: {ex.Message}", DnsTestState.Error);
            }
        }

        private static bool IsAnyWinwsRunning()
        {
            foreach (string name in new[] { "winws2", "winws" })
            {
                var procs = Process.GetProcessesByName(name);
                bool any = procs.Length > 0;
                foreach (var p in procs)
                {
                    p.Dispose();
                }
                if (any)
                {
                    return true;
                }
            }
            return false;
        }

        private static int ParseHttpStatusCode(string responseHead)
        {
            if (string.IsNullOrWhiteSpace(responseHead))
            {
                return 0;
            }

            int lineEnd = responseHead.IndexOf('\n');
            string statusLine = lineEnd > 0 ? responseHead.Substring(0, lineEnd) : responseHead;
            string[] parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) && int.TryParse(parts[1], out int code))
            {
                return code;
            }

            return 0;
        }

        private static bool IsGoogleSorryRedirect(string responseHead)
        {
            if (string.IsNullOrWhiteSpace(responseHead))
            {
                return false;
            }

            foreach (string line in responseHead.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("Location:", StringComparison.OrdinalIgnoreCase) &&
                    (trimmed.Contains("google.com/sorry", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Contains("/sorry/index", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private void AppendLog(RelayQueryLogEntry entry)
        {
            lock (_logSync)
            {
                _logEntries.Enqueue(entry);
                while (_logEntries.Count > MaxLogEntries)
                {
                    _logEntries.Dequeue();
                }
            }

            LogUpdated?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _answerCache.Clear();
            _referenceCache.Clear();
            _livenessCache.Clear();
        }
    }
}
