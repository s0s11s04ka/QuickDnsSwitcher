using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public static class ZapretBundleService
    {
        public const string FlowsealRepo = "Flowseal/zapret-discord-youtube";
        private const string LatestReleaseApiUrl = "https://api.github.com/repos/Flowseal/zapret-discord-youtube/releases/latest";

        public static string DefaultManagedDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QuickDnsSwitcher",
            "zapret");

        private static readonly HttpClient Http = CreateHttpClient();

        private static readonly string[] PreservedRelativePaths =
        {
            Path.Combine("lists", "list-general-user.txt"),
            Path.Combine("lists", "list-exclude-user.txt"),
            Path.Combine("lists", "ipset-exclude-user.txt"),
            Path.Combine("utils", "game_filter.enabled"),
            Path.Combine("utils", "youtube_ws.enabled"),
            Path.Combine("utils", "check_updates.enabled")
        };

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(45)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"QuickDnsSwitcher/{UpdateService.GetCurrentVersionDisplay()}");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public static int GetZapretMajorVersion(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return 0;
            }

            try
            {
                if (!Directory.Exists(dir))
                {
                    return 0;
                }

                string listsDir = Path.Combine(dir, "lists");
                if (!Directory.Exists(listsDir))
                {
                    return 0;
                }

                string winws2 = Path.Combine(dir, "bin", "winws2.exe");
                string luaDir = Path.Combine(dir, "lua");
                if (File.Exists(winws2) && Directory.Exists(luaDir))
                {
                    return 2;
                }

                string winws1 = Path.Combine(dir, "bin", "winws.exe");
                if (File.Exists(winws1))
                {
                    return 1;
                }

                return 0;
            }
            catch
            {
                return 0;
            }
        }

        public static string? GetWinwsExecutablePath(string? dir)
        {
            int major = GetZapretMajorVersion(dir);
            if (major == 2)
            {
                return Path.Combine(dir!, "bin", "winws2.exe");
            }
            if (major == 1)
            {
                return Path.Combine(dir!, "bin", "winws.exe");
            }
            return null;
        }

        public static bool IsValidZapretDirectory(string? dir)
        {
            if (GetZapretMajorVersion(dir) == 0)
            {
                return false;
            }

            try
            {
                return Directory.EnumerateFiles(dir!, "*.bat", SearchOption.TopDirectoryOnly)
                    .Any(f => !Path.GetFileName(f).StartsWith("service", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        public static string ResolveActiveDirectory(ZapretSettings? settings)
        {
            if (settings != null &&
                !string.IsNullOrWhiteSpace(settings.CustomDirectory) &&
                IsValidZapretDirectory(settings.CustomDirectory))
            {
                return Path.GetFullPath(settings.CustomDirectory);
            }

            if (IsValidZapretDirectory(DefaultManagedDirectory))
            {
                return Path.GetFullPath(DefaultManagedDirectory);
            }

            return string.Empty;
        }

        public static string GetLocalVersion(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return string.Empty;
            }

            try
            {
                string serviceBat = Path.Combine(dir, "service.bat");
                if (File.Exists(serviceBat))
                {
                    foreach (string line in File.ReadLines(serviceBat).Take(30))
                    {
                        var match = Regex.Match(line, @"LOCAL_VERSION\s*=\s*([0-9A-Za-z.\-_]+)", RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            return match.Groups[1].Value.Trim();
                        }
                    }
                }

                string verFile = Path.Combine(dir, ".service", "version.txt");
                if (File.Exists(verFile))
                {
                    string v = File.ReadAllText(verFile).Trim();
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        return v;
                    }
                }
            }
            catch
            {
                // Ignore read failure.
            }

            return "unknown";
        }

        public static string? DetectExternalZapretDirectory(string? excludeDir = null)
        {
            string? normalizedExclude = string.IsNullOrWhiteSpace(excludeDir)
                ? null
                : NormalizeDirPath(excludeDir);

            // 1. Registered Windows service "zapret" ImagePath
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\zapret");
                string? imagePath = key?.GetValue("ImagePath")?.ToString();
                string? extractedExe = ExtractExePathFromCommandLine(imagePath);
                string? candidate = GetZapretRootFromWinwsPath(extractedExe);
                if (candidate != null && !PathsEqual(candidate, normalizedExclude))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore registry failure.
            }

            // 2. Running winws2.exe or winws.exe process
            foreach (string procName in new[] { "winws2", "winws" })
            {
                try
                {
                    foreach (var proc in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            string? exePath = proc.MainModule?.FileName;
                            string? candidate = GetZapretRootFromWinwsPath(exePath);
                            if (candidate != null && !PathsEqual(candidate, normalizedExclude))
                            {
                                return candidate;
                            }
                        }
                        catch
                        {
                            // Process elevated while app isn't - ignore MainModule access denied.
                        }
                        finally
                        {
                            proc.Dispose();
                        }
                    }
                }
                catch
                {
                    // Ignore process enumeration error.
                }
            }

            return null;
        }

        internal static string? ExtractExePathFromCommandLine(string? commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
            {
                return null;
            }

            string trimmed = commandLine.Trim();
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int closing = trimmed.IndexOf('"', 1);
                if (closing > 1)
                {
                    return trimmed.Substring(1, closing - 1);
                }
            }

            int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx >= 0)
            {
                return trimmed.Substring(0, exeIdx + 4);
            }

            return null;
        }

        internal static string? GetZapretRootFromWinwsPath(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            try
            {
                string? binDir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrWhiteSpace(binDir))
                {
                    return null;
                }

                string? rootDir = Path.GetDirectoryName(binDir);
                return IsValidZapretDirectory(rootDir) ? Path.GetFullPath(rootDir!) : null;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<ZapretBundleUpdateInfo?> CheckForBundleUpdateAsync(
            string? currentDir,
            CancellationToken ct = default)
        {
            try
            {
                using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string tagName = root.TryGetProperty("tag_name", out var tagEl)
                    ? (tagEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                string latestVer = tagName.TrimStart('v', 'V');
                if (string.IsNullOrWhiteSpace(latestVer))
                {
                    return null;
                }

                string releaseUrl = root.TryGetProperty("html_url", out var htmlEl)
                    ? (htmlEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;

                string downloadUrl = string.Empty;
                string expectedSha = string.Empty;
                long assetSize = 0;

                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var nEl)
                            ? (nEl.GetString() ?? string.Empty)
                            : string.Empty;
                        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        downloadUrl = asset.TryGetProperty("browser_download_url", out var urlEl)
                            ? (urlEl.GetString() ?? string.Empty)
                            : string.Empty;
                        assetSize = asset.TryGetProperty("size", out var sizeEl) ? sizeEl.GetInt64() : 0;

                        if (asset.TryGetProperty("digest", out var digEl) && digEl.ValueKind == JsonValueKind.String)
                        {
                            string rawDigest = digEl.GetString() ?? string.Empty;
                            if (rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            {
                                expectedSha = rawDigest.Substring("sha256:".Length).Trim().ToLowerInvariant();
                            }
                        }
                        break;
                    }
                }

                string localVer = GetLocalVersion(currentDir);
                bool isInstalled = IsValidZapretDirectory(currentDir);
                bool isNewer = !isInstalled ||
                               string.Equals(localVer, "unknown", StringComparison.OrdinalIgnoreCase) ||
                               CompareVersions(latestVer, localVer) > 0;

                return new ZapretBundleUpdateInfo
                {
                    LocalVersion = string.IsNullOrWhiteSpace(localVer) ? "не установлен" : localVer,
                    LatestVersion = latestVer,
                    IsUpdateAvailable = isNewer,
                    DownloadUrl = downloadUrl,
                    ExpectedSha256 = expectedSha,
                    ReleaseUrl = releaseUrl,
                    AssetSizeBytes = assetSize
                };
            }
            catch
            {
                return null;
            }
        }

        public static async Task<(bool Success, string Message, string Version)> DownloadAndInstallBundleAsync(
            string targetDir,
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                targetDir = DefaultManagedDirectory;
            }

            string fullTargetDir = Path.GetFullPath(targetDir);
            string appDataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDnsSwitcher");
            Directory.CreateDirectory(appDataRoot);

            string tempZip = Path.Combine(appDataRoot, $"zapret_bundle_{Guid.NewGuid():N}.zip");
            var preservedFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            try
            {
                progress?.Report("Получаю информацию о последнем релизе Flowseal/zapret-discord-youtube...");
                var info = await CheckForBundleUpdateAsync(fullTargetDir, ct).ConfigureAwait(false);
                if (info == null || string.IsNullOrWhiteSpace(info.DownloadUrl))
                {
                    return (false, "Не удалось получить ссылку на ZIP-архив Zapret с GitHub.", string.Empty);
                }

                if (!Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out var dlUri) ||
                    !dlUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                    !(dlUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                      dlUri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                {
                    return (false, $"Отклонён недоверенный URL загрузки: {info.DownloadUrl}", string.Empty);
                }

                // Backup user lists & mode files before overwriting bundle.
                foreach (string rel in PreservedRelativePaths)
                {
                    string existing = Path.Combine(fullTargetDir, rel);
                    if (File.Exists(existing))
                    {
                        preservedFiles[rel] = await File.ReadAllBytesAsync(existing, ct).ConfigureAwait(false);
                    }
                }

                string sizeText = info.AssetSizeBytes > 0
                    ? $" ({info.AssetSizeBytes / 1024d / 1024d:F1} МБ)"
                    : string.Empty;
                progress?.Report($"Скачиваю Zapret v{info.LatestVersion}{sizeText}...");

                using (var resp = await Http.GetAsync(dlUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        return (false, $"Ошибка загрузки архива: HTTP {(int)resp.StatusCode}", string.Empty);
                    }

                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(info.ExpectedSha256))
                {
                    progress?.Report("Проверяю SHA-256 архива...");
                    string actualSha = await ComputeSha256HexAsync(tempZip, ct).ConfigureAwait(false);
                    if (!string.Equals(actualSha, info.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, "Контрольная сумма SHA-256 архива не совпала! Установка отменена.", string.Empty);
                    }
                }

                progress?.Report("Распаковываю файлы Zapret...");
                ExtractZipSafely(tempZip, fullTargetDir);

                // Restore user lists & flags.
                foreach (var kv in preservedFiles)
                {
                    string dest = Path.Combine(fullTargetDir, kv.Key);
                    string? parent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    await File.WriteAllBytesAsync(dest, kv.Value, ct).ConfigureAwait(false);
                }

                ZapretService.EnsureUserListsExist(fullTargetDir);

                if (!IsValidZapretDirectory(fullTargetDir))
                {
                    return (false, "Архив распакован, но структура Zapret (bin/winws2.exe, lists, lua) неполная.", string.Empty);
                }

                string installedVer = GetLocalVersion(fullTargetDir);
                return (true, $"Zapret v{installedVer} установлен в {fullTargetDir}", installedVer);
            }
            catch (OperationCanceledException)
            {
                return (false, "Загрузка Zapret отменена.", string.Empty);
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка установки Zapret: {ex.Message}", string.Empty);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempZip))
                    {
                        File.Delete(tempZip);
                    }
                }
                catch
                {
                    // Ignore cleanup error.
                }
            }
        }

        internal static void ExtractZipSafely(string zipPath, string targetDir)
        {
            string fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(fullTarget);

            using var archive = ZipFile.OpenRead(zipPath);
            string? commonRoot = DetectCommonTopDirectory(archive.Entries);

            foreach (var entry in archive.Entries)
            {
                string rawRel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (!string.IsNullOrEmpty(commonRoot) &&
                    rawRel.StartsWith(commonRoot, StringComparison.OrdinalIgnoreCase))
                {
                    rawRel = rawRel.Substring(commonRoot.Length);
                }

                rawRel = rawRel.TrimStart(Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(rawRel))
                {
                    continue;
                }

                string destPath = Path.GetFullPath(Path.Combine(fullTarget, rawRel));
                if (!destPath.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Небезопасный путь в архиве: {entry.FullName}");
                }

                if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                    entry.FullName.EndsWith("\\", StringComparison.Ordinal) ||
                    string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrWhiteSpace(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }

                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        private static string? DetectCommonTopDirectory(IReadOnlyCollection<ZipArchiveEntry> entries)
        {
            var fileEntries = entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .ToList();
            if (fileEntries.Count == 0)
            {
                return null;
            }

            string? candidate = null;
            foreach (var e in fileEntries)
            {
                string norm = e.FullName.Replace('\\', '/');
                int slash = norm.IndexOf('/');
                if (slash <= 0)
                {
                    return null;
                }

                string top = norm.Substring(0, slash);
                if (candidate == null)
                {
                    candidate = top;
                }
                else if (!string.Equals(candidate, top, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            if (candidate == null)
            {
                return null;
            }

            // Only strip top folder if archive actually wraps Flowseal root inside a folder
            bool looksLikeWrappedRoot = fileEntries.Any(e =>
                e.FullName.Replace('\\', '/').Equals($"{candidate}/bin/winws2.exe", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.Replace('\\', '/').Equals($"{candidate}/bin/winws.exe", StringComparison.OrdinalIgnoreCase) ||
                e.FullName.Replace('\\', '/').Equals($"{candidate}/service.bat", StringComparison.OrdinalIgnoreCase));

            return looksLikeWrappedRoot ? candidate + Path.DirectorySeparatorChar : null;
        }

        private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
        {
            using var sha = SHA256.Create();
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            byte[] hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        internal static int CompareVersions(string left, string right)
        {
            var lp = ParseNumericParts(left);
            var rp = ParseNumericParts(right);
            int max = Math.Max(lp.Count, rp.Count);
            for (int i = 0; i < max; i++)
            {
                int l = i < lp.Count ? lp[i] : 0;
                int r = i < rp.Count ? rp[i] : 0;
                if (l != r)
                {
                    return l.CompareTo(r);
                }
            }
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static List<int> ParseNumericParts(string ver)
        {
            var list = new List<int>();
            foreach (Match m in Regex.Matches(ver ?? string.Empty, @"\d+"))
            {
                if (int.TryParse(m.Value, out int n))
                {
                    list.Add(n);
                }
            }
            return list;
        }

        private static string NormalizeDirPath(string dir)
        {
            return Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool PathsEqual(string a, string? b)
        {
            if (string.IsNullOrWhiteSpace(b))
            {
                return false;
            }

            return string.Equals(NormalizeDirPath(a), NormalizeDirPath(b), StringComparison.OrdinalIgnoreCase);
        }
    }
}
