using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuickDnsSwitcher.Services
{
    public record UpdateInfo(
        Version Version,
        string TagName,
        string ExeDownloadUrl,
        string ChecksumUrl,
        string ReleasePageUrl,
        string Notes);

    public static class UpdateService
    {
        private const string RepoOwnerAndName = "s0s11s04ka/QuickDnsSwitcher";
        private const string LatestReleaseApiUrl =
            "https://api.github.com/repos/" + RepoOwnerAndName + "/releases/latest";
        private const string DefaultReleasePageUrl =
            "https://github.com/" + RepoOwnerAndName + "/releases/latest";
        private const string TrustedDownloadPrefix =
            "https://github.com/" + RepoOwnerAndName + "/releases/download/";
        private const string TrustedRepoPagePrefix =
            "https://github.com/" + RepoOwnerAndName + "/";

        private static readonly HttpClient HttpClient = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };

            return new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        public static string UpdatesStagingRoot =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDnsSwitcher",
                "updates");

        public static Version GetCurrentVersion()
        {
            var raw = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            return new Version(raw.Major, raw.Minor, Math.Max(0, raw.Build));
        }

        public static string GetCurrentVersionDisplay()
        {
            var v = GetCurrentVersion();
            return $"v{v.Major}.{v.Minor}.{v.Build}";
        }

        public static bool IsStandaloneExecutable()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) ||
                !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(dir))
            {
                return false;
            }

            return !File.Exists(Path.Combine(dir, "QuickDnsSwitcher.dll"));
        }

        public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));

                using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

                using var resp = await SendWithValidatedRedirectsAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }

                using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
                var root = doc.RootElement;

                if (root.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean())
                {
                    return null;
                }

                if (root.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean())
                {
                    return null;
                }

                string tagName = root.TryGetProperty("tag_name", out var tagProp)
                    ? (tagProp.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                if (!TryParseTagVersion(tagName, out var latestVersion))
                {
                    return null;
                }

                if (latestVersion <= GetCurrentVersion())
                {
                    return null;
                }

                string rawReleaseUrl = root.TryGetProperty("html_url", out var htmlProp)
                    ? (htmlProp.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                string releaseUrl = IsTrustedReleasePageUrl(rawReleaseUrl)
                    ? rawReleaseUrl
                    : DefaultReleasePageUrl;

                string notes = root.TryGetProperty("body", out var bodyProp)
                    ? (bodyProp.GetString() ?? string.Empty)
                    : string.Empty;

                string? exeUrl = null;
                string? checksumUrl = null;

                if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsProp.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? string.Empty) : string.Empty;
                        string url = asset.TryGetProperty("browser_download_url", out var uProp) ? (uProp.GetString() ?? string.Empty) : string.Empty;

                        if (!IsTrustedReleaseAssetUrl(url))
                        {
                            continue;
                        }

                        if (string.Equals(name, "QuickDnsSwitcher.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            exeUrl = url;
                        }
                        else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            checksumUrl = url;
                        }
                    }
                }

                // Fail-closed: both the binary and SHA256SUMS.txt must be present on the trusted repo URL.
                if (string.IsNullOrWhiteSpace(exeUrl) || string.IsNullOrWhiteSpace(checksumUrl))
                {
                    return null;
                }

                return new UpdateInfo(latestVersion, tagName, exeUrl, checksumUrl, releaseUrl, notes);
            }
            catch
            {
                return null;
            }
        }

        public static async Task<(bool Success, bool ShouldExit, string Message)> DownloadAndInstallUpdateAsync(
            UpdateInfo update,
            IProgress<int>? progress = null,
            CancellationToken ct = default)
        {
            if (!IsStandaloneExecutable())
            {
                string targetPage = IsTrustedReleasePageUrl(update.ReleasePageUrl)
                    ? update.ReleasePageUrl
                    : DefaultReleasePageUrl;

                try
                {
                    Process.Start(new ProcessStartInfo(targetPage) { UseShellExecute = true });
                    return (true, false, "Открыта страница релиза (dev-сборка)");
                }
                catch (Exception ex)
                {
                    return (false, false, $"Не удалось открыть браузер: {ex.Message}");
                }
            }

            if (!IsTrustedReleaseAssetUrl(update.ExeDownloadUrl) ||
                !IsTrustedReleaseAssetUrl(update.ChecksumUrl))
            {
                return (false, false, "Недоверенный или отсутствующий URL обновления");
            }

            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe))
            {
                return (false, false, "Не удалось определить путь к текущему .exe");
            }

            string stagingDir = Path.Combine(UpdatesStagingRoot, Guid.NewGuid().ToString("N"));
            string stagedExe = Path.Combine(stagingDir, "QuickDnsSwitcher.exe");

            try
            {
                Directory.CreateDirectory(stagingDir);

                // Overall 10-minute cap for slow links, plus per-chunk 30s inactivity timeout.
                using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                overallCts.CancelAfter(TimeSpan.FromMinutes(10));

                using (var req = new HttpRequestMessage(HttpMethod.Get, update.ExeDownloadUrl))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                    using var resp = await SendWithValidatedRedirectsAsync(req, HttpCompletionOption.ResponseHeadersRead, overallCts.Token)
                        .ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    long? totalBytes = resp.Content.Headers.ContentLength;
                    await using var src = await resp.Content.ReadAsStreamAsync(overallCts.Token).ConfigureAwait(false);
                    await using var dst = File.Create(stagedExe);

                    byte[] buffer = new byte[65536];
                    long readTotal = 0;
                    int lastReported = -1;

                    while (true)
                    {
                        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
                        chunkCts.CancelAfter(TimeSpan.FromSeconds(30));

                        int read = await src.ReadAsync(buffer, chunkCts.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        await dst.WriteAsync(buffer.AsMemory(0, read), overallCts.Token).ConfigureAwait(false);
                        readTotal += read;

                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            int pct = (int)Math.Clamp(readTotal * 100L / totalBytes.Value, 0, 100);
                            if (pct != lastReported)
                            {
                                lastReported = pct;
                                progress?.Report(pct);
                            }
                        }
                    }
                }

                // Fail-closed SHA256 verification.
                using var sumCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sumCts.CancelAfter(TimeSpan.FromSeconds(10));

                string? expectedHash = await FetchExpectedSha256Async(update.ChecksumUrl, sumCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(expectedHash))
                {
                    TryDeleteDirectory(stagingDir);
                    return (false, false, "Не удалось получить SHA256SUMS.txt для проверки целостности");
                }

                string actualHash = ComputeFileSha256(stagedExe);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(stagingDir);
                    return (false, false, "Ошибка проверки SHA256 скачанного обновления");
                }

                bool canWriteDirect = CanWriteToDirectory(Path.GetDirectoryName(currentExe)!);
                int pid = Environment.ProcessId;

                var psi = new ProcessStartInfo
                {
                    FileName = stagedExe,
                    Arguments = $"--apply-update {pid} \"{currentExe}\"",
                    UseShellExecute = !canWriteDirect,
                    Verb = canWriteDirect ? string.Empty : "runas",
                    WorkingDirectory = stagingDir
                };

                Process.Start(psi);
                return (true, true, $"Устанавливаю {update.TagName}...");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                TryDeleteDirectory(stagingDir);
                return (false, false, "Обновление отменено пользователем (UAC)");
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stagingDir);
                return (false, false, $"Ошибка обновления: {ex.Message}");
            }
        }

        public static (bool Success, string Error) ApplyStagedUpdate(int parentPid, string targetExePath)
        {
            string? stagedExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(stagedExe) || !File.Exists(stagedExe))
            {
                return (false, "Файл обновления не найден.");
            }

            if (string.IsNullOrWhiteSpace(targetExePath))
            {
                return (false, "Не указан целевой путь обновления.");
            }

            try
            {
                if (parentPid > 0)
                {
                    try
                    {
                        using var parentProc = Process.GetProcessById(parentPid);
                        if (!parentProc.HasExited)
                        {
                            parentProc.WaitForExit(15000);
                        }
                    }
                    catch (ArgumentException)
                    {
                        // Parent already exited.
                    }
                }

                Thread.Sleep(300);

                string fullTarget = Path.GetFullPath(targetExePath);
                string newPath = fullTarget + ".new";
                string bakPath = fullTarget + ".bak";

                TryDeleteFile(newPath);

                for (int attempt = 0; attempt < 8; attempt++)
                {
                    try
                    {
                        File.Copy(stagedExe, newPath, overwrite: true);
                        break;
                    }
                    catch when (attempt < 7)
                    {
                        Thread.Sleep(350);
                    }
                }

                TryDeleteFile(bakPath);

                bool movedOld = false;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    try
                    {
                        if (File.Exists(fullTarget))
                        {
                            File.Move(fullTarget, bakPath);
                            movedOld = true;
                        }
                        break;
                    }
                    catch when (attempt < 7)
                    {
                        Thread.Sleep(350);
                    }
                }

                try
                {
                    File.Move(newPath, fullTarget);
                }
                catch
                {
                    if (movedOld && File.Exists(bakPath) && !File.Exists(fullTarget))
                    {
                        try
                        {
                            File.Move(bakPath, fullTarget);
                        }
                        catch
                        {
                            // Best effort rollback
                        }
                    }
                    TryDeleteFile(newPath);
                    throw;
                }

                TryDeleteFile(bakPath);

                string stagingDir = Path.GetDirectoryName(stagedExe) ?? string.Empty;
                Process.Start(new ProcessStartInfo
                {
                    FileName = fullTarget,
                    Arguments = $"--wait-mutex --cleanup-update \"{stagingDir}\"",
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(fullTarget) ?? string.Empty
                });

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public static void CleanupStagedUpdate(string? stagingDir)
        {
            string? currentExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(currentExe))
            {
                TryDeleteFile(currentExe + ".bak");
                TryDeleteFile(currentExe + ".new");
            }

            if (string.IsNullOrWhiteSpace(stagingDir))
            {
                return;
            }

            try
            {
                string rootFull = Path.GetFullPath(UpdatesStagingRoot)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string candidateFull = Path.GetFullPath(stagingDir);

                if (!candidateFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                Task.Run(async () =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        await Task.Delay(350).ConfigureAwait(false);
                        try
                        {
                            if (!Directory.Exists(candidateFull))
                            {
                                return;
                            }
                            Directory.Delete(candidateFull, recursive: true);
                            return;
                        }
                        catch
                        {
                            // Staged exe might still be shutting down.
                        }
                    }
                });
            }
            catch
            {
                // Ignore invalid cleanup paths.
            }
        }

        private static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
            HttpRequestMessage initialRequest,
            HttpCompletionOption completionOption,
            CancellationToken ct)
        {
            HttpRequestMessage currentReq = initialRequest;
            for (int redirectCount = 0; redirectCount < 6; redirectCount++)
            {
                var response = await HttpClient.SendAsync(currentReq, completionOption, ct).ConfigureAwait(false);
                int status = (int)response.StatusCode;

                if (status is >= 300 and <= 399 && response.Headers.Location != null)
                {
                    Uri nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentReq.RequestUri!, response.Headers.Location);

                    if (!IsTrustedGitHubRedirectHost(nextUri))
                    {
                        response.Dispose();
                        throw new HttpRequestException($"Отклонён недоверенный редирект: {nextUri.Host}");
                    }

                    if (!ReferenceEquals(currentReq, initialRequest))
                    {
                        currentReq.Dispose();
                    }
                    response.Dispose();

                    currentReq = new HttpRequestMessage(HttpMethod.Get, nextUri);
                    currentReq.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                    continue;
                }

                if (!ReferenceEquals(currentReq, initialRequest))
                {
                    currentReq.Dispose();
                }

                return response;
            }

            if (!ReferenceEquals(currentReq, initialRequest))
            {
                currentReq.Dispose();
            }

            throw new HttpRequestException("Превышен лимит перенаправлений при обращении к GitHub.");
        }

        private static async Task<string?> FetchExpectedSha256Async(string checksumUrl, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, checksumUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                using var resp = await SendWithValidatedRedirectsAsync(req, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }

                string content = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return TryParseSha256Sums(content, "QuickDnsSwitcher.exe", out var hash) ? hash : null;
            }
            catch
            {
                return null;
            }
        }

        internal static bool TryParseSha256Sums(string? content, string fileName, out string hash)
        {
            hash = string.Empty;
            if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            foreach (var rawLine in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                var match = Regex.Match(line, @"^([A-Fa-f0-9]{64})\s+\*?(.+)$");
                if (!match.Success)
                {
                    continue;
                }

                string entryName = Path.GetFileName(match.Groups[2].Value.Trim());
                if (string.Equals(entryName, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    hash = match.Groups[1].Value.ToUpperInvariant();
                    return true;
                }
            }

            return false;
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }

        private static bool CanWriteToDirectory(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, $".qds_write_probe_{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(probe, Array.Empty<byte>());
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore cleanup failure
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup failure
            }
        }

        internal static bool TryParseTagVersion(string tag, out Version version)
        {
            version = new Version(0, 0, 0);
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            string clean = tag.Trim().TrimStart('v', 'V');
            int dashIdx = clean.IndexOf('-');
            if (dashIdx >= 0)
            {
                clean = clean.Substring(0, dashIdx);
            }

            if (!Version.TryParse(clean, out var parsed))
            {
                return false;
            }

            version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
            return true;
        }

        internal static bool IsTrustedReleaseAssetUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Any(char.IsControl))
            {
                return false;
            }

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            return uri.AbsoluteUri.StartsWith(TrustedDownloadPrefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsTrustedReleasePageUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Any(char.IsControl))
            {
                return false;
            }

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            return uri.AbsoluteUri.StartsWith(TrustedRepoPagePrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTrustedGitHubRedirectHost(Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            string host = uri.Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                   host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }
    }
}
