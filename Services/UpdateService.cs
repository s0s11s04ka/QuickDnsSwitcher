using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
        string? ChecksumUrl,
        string ReleasePageUrl,
        string Notes);

    public static class UpdateService
    {
        private const string LatestReleaseApiUrl =
            "https://api.github.com/repos/s0s11s04ka/QuickDnsSwitcher/releases/latest";

        private static readonly HttpClient HttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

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
                cts.CancelAfter(TimeSpan.FromSeconds(6));

                using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

                using var resp = await HttpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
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

                string releaseUrl = root.TryGetProperty("html_url", out var htmlProp)
                    ? (htmlProp.GetString() ?? string.Empty)
                    : "https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/latest";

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

                        if (!IsTrustedGitHubUrl(url))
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

                if (string.IsNullOrWhiteSpace(exeUrl))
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
                try
                {
                    Process.Start(new ProcessStartInfo(update.ReleasePageUrl) { UseShellExecute = true });
                    return (true, false, "Открыта страница релиза (dev-сборка)");
                }
                catch (Exception ex)
                {
                    return (false, false, $"Не удалось открыть браузер: {ex.Message}");
                }
            }

            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe))
            {
                return (false, false, "Не удалось определить путь к текущему .exe");
            }

            string safeTag = Regex.Replace(update.TagName, @"[^A-Za-z0-9._-]", "_");
            string downloadedExe = Path.Combine(Path.GetTempPath(), $"QuickDnsSwitcher_update_{safeTag}.exe");
            string updaterScript = Path.Combine(Path.GetTempPath(), "QuickDnsSwitcher_updater.ps1");

            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, update.ExeDownloadUrl))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                    using var resp = await HttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    long? totalBytes = resp.Content.Headers.ContentLength;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = File.Create(downloadedExe);

                    byte[] buffer = new byte[65536];
                    long readTotal = 0;
                    int read;
                    int lastReported = -1;

                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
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

                if (!string.IsNullOrWhiteSpace(update.ChecksumUrl))
                {
                    string? expectedHash = await FetchExpectedSha256Async(update.ChecksumUrl, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(expectedHash))
                    {
                        string actualHash = ComputeFileSha256(downloadedExe);
                        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDeleteFile(downloadedExe);
                            return (false, false, "Ошибка проверки SHA256 скачанного обновления");
                        }
                    }
                }

                bool canWriteDirect = CanWriteToDirectory(Path.GetDirectoryName(currentExe)!);
                int pid = Environment.ProcessId;

                string psScript = BuildUpdaterScript(pid, downloadedExe, currentExe);
                await File.WriteAllTextAsync(updaterScript, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct)
                    .ConfigureAwait(false);

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{updaterScript}\"",
                    UseShellExecute = !canWriteDirect,
                    Verb = canWriteDirect ? string.Empty : "runas",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                Process.Start(psi);
                return (true, true, $"Устанавливаю {update.TagName}...");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                TryDeleteFile(downloadedExe);
                return (false, false, "Обновление отменено пользователем (UAC)");
            }
            catch (Exception ex)
            {
                TryDeleteFile(downloadedExe);
                return (false, false, $"Ошибка обновления: {ex.Message}");
            }
        }

        private static string BuildUpdaterScript(int pid, string downloadedExe, string targetExe)
        {
            string escSrc = downloadedExe.Replace("'", "''");
            string escDst = targetExe.Replace("'", "''");

            return $@"$ErrorActionPreference = 'Stop'
$src = '{escSrc}'
$dst = '{escDst}'
Wait-Process -Id {pid} -Timeout 15 -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300
for ($i = 0; $i -lt 8; $i++) {{
    try {{
        Copy-Item -LiteralPath $src -Destination $dst -Force
        break
    }} catch {{
        if ($i -eq 7) {{ throw }}
        Start-Sleep -Milliseconds 400
    }}
}}
Remove-Item -LiteralPath $src -Force -ErrorAction SilentlyContinue
Start-Process -FilePath $dst -ArgumentList '--wait-mutex'
Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
";
        }

        private static async Task<string?> FetchExpectedSha256Async(string checksumUrl, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, checksumUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", $"QuickDnsSwitcher/{GetCurrentVersion()}");
                using var resp = await HttpClient.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }

                string content = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Contains("QuickDnsSwitcher.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var match = Regex.Match(line, @"\b([A-Fa-f0-9]{64})\b");
                        if (match.Success)
                        {
                            return match.Groups[1].Value;
                        }
                    }
                }

                return null;
            }
            catch
            {
                return null;
            }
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

        private static bool TryParseTagVersion(string tag, out Version version)
        {
            version = new Version(0, 0, 0);
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            string clean = tag.TrimStart('v', 'V');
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

        private static bool IsTrustedGitHubUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            string host = uri.Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }
    }
}
