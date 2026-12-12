using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace QuickDnsSwitcher.Services
{
    public sealed record NrptRuleInfo(
        string KeyName,
        List<string> Namespaces,
        string GenericDnsServers,
        string Comment,
        string DisplayName,
        bool IsOwned,
        uint Version = 2,
        uint ConfigOptions = 8,
        string IpsecCaRestriction = "");

    public sealed record NrptInventory(
        List<NrptRuleInfo> OwnedRules,
        List<NrptRuleInfo> ForeignRules,
        bool GroupPolicyPresent);

    public sealed record NrptCompatibilityPlan(
        List<string> PlannedNamespaces,
        List<(string Namespace, string OwnerLabel)> SkippedConflicts,
        bool GroupPolicyPresent,
        List<NrptRuleInfo> ForeignRulesToTakeOver);

    public sealed class ForeignNrptBackupEntry
    {
        public string KeyName { get; set; } = string.Empty;
        public List<string> Namespaces { get; set; } = new List<string>();
        public string GenericDnsServers { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public uint Version { get; set; } = 2;
        public uint ConfigOptions { get; set; } = 8;
        public string IpsecCaRestriction { get; set; } = string.Empty;
    }

    public static class NrptService
    {
        public const string OwnedKeyPrefix = "QUICK_DNS_SWITCHER_";
        public const string OwnedComment = "QUICK-DNS-SWITCHER";
        public const string LocalNrptRegPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";
        public const string PolicyNrptRegPath = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";

        // Core Agent endpoints used by Antigravity Bypass; QuickDnsSwitcher must NEVER
        // automatically take over foreign NRPT rules covering these namespaces.
        private static readonly HashSet<string> ProtectedAgentNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".",
            "cloudcode-pa.googleapis.com",
            "daily-cloudcode-pa.googleapis.com",
            "aicode.googleapis.com",
            "generativelanguage.googleapis.com",
            ".generativelanguage.googleapis.com"
        };

        private static readonly JsonSerializerOptions BackupJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public static string DefaultForeignBackupPath =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuickDnsSwitcher",
                "nrpt_foreign_backup.json");

        public static string NormalizeNamespace(string ns)
        {
            if (string.IsNullOrWhiteSpace(ns))
            {
                return string.Empty;
            }

            string trimmed = ns.Trim();
            if (trimmed == ".")
            {
                return ".";
            }

            return trimmed.TrimEnd('.').ToLowerInvariant();
        }

        public static string? NormalizeCustomDomain(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            string s = raw.Trim();
            if (s.StartsWith("#", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal))
            {
                return null;
            }

            if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring("https://".Length);
            }
            else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring("http://".Length);
            }

            int slashIdx = s.IndexOfAny(new[] { '/', '?', '#' });
            if (slashIdx >= 0)
            {
                s = s.Substring(0, slashIdx);
            }

            int colonIdx = s.IndexOf(':');
            if (colonIdx >= 0)
            {
                s = s.Substring(0, colonIdx);
            }

            s = s.Trim();
            if (s.StartsWith("*.", StringComparison.Ordinal))
            {
                s = s.Substring(2);
            }
            else if (s.StartsWith(".", StringComparison.Ordinal))
            {
                s = s.Substring(1);
            }

            s = s.TrimEnd('.').Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(s) || !s.Contains('.') || !ProfileValidator.IsValidDnsHostname(s))
            {
                return null;
            }

            return s;
        }

        public static List<string> ExpandDomainToNamespaces(string normalizedDomain)
        {
            string norm = NormalizeNamespace(normalizedDomain).TrimStart('.');
            if (string.IsNullOrEmpty(norm))
            {
                return new List<string>();
            }

            return new List<string> { norm, "." + norm };
        }

        public static bool NamespaceCovers(string foreignNs, string requestedNs)
        {
            string f = NormalizeNamespace(foreignNs);
            string r = NormalizeNamespace(requestedNs);

            if (string.IsNullOrEmpty(f) || string.IsNullOrEmpty(r))
            {
                return false;
            }

            if (f == r || f == ".")
            {
                return true;
            }

            if (f.StartsWith(".", StringComparison.Ordinal))
            {
                string fBare = f.Substring(1);
                string rBare = r.TrimStart('.');
                return rBare == fBare || rBare.EndsWith(f, StringComparison.Ordinal);
            }

            return false;
        }

        public static string ComputeOwnedRuleKeyName(string normalizedNamespace)
        {
            string norm = NormalizeNamespace(normalizedNamespace);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
            string hex = Convert.ToHexString(hash).Substring(0, 16);
            return OwnedKeyPrefix + hex;
        }

        public static bool IsProtectedAgentNamespace(string ns)
        {
            string norm = NormalizeNamespace(ns);
            if (string.IsNullOrEmpty(norm))
            {
                return false;
            }

            return ProtectedAgentNamespaces.Contains(norm) ||
                   ProtectedAgentNamespaces.Any(p => p != "." && NamespaceCovers(norm, p));
        }

        public static NrptInventory GetInventory()
        {
            var owned = new List<NrptRuleInfo>();
            var foreign = new List<NrptRuleInfo>();
            bool gpoPresent = false;

            try
            {
                using var localKey = Registry.LocalMachine.OpenSubKey(LocalNrptRegPath, writable: false);
                if (localKey != null)
                {
                    foreach (string subName in localKey.GetSubKeyNames())
                    {
                        using var sub = localKey.OpenSubKey(subName, writable: false);
                        if (sub == null)
                        {
                            continue;
                        }

                        var namespaces = ReadNamespaces(sub);
                        string servers = sub.GetValue("GenericDNSServers") as string ?? string.Empty;
                        string comment = sub.GetValue("Comment") as string ?? string.Empty;
                        string displayName = sub.GetValue("DisplayName") as string ?? string.Empty;
                        string ipsec = sub.GetValue("IPSECCARestriction") as string ?? string.Empty;
                        uint version = ReadDword(sub.GetValue("Version"), 2);
                        uint configOptions = ReadDword(sub.GetValue("ConfigOptions"), 8);
                        bool isOwned = IsOwnedRule(subName, comment);

                        var info = new NrptRuleInfo(
                            subName,
                            namespaces,
                            servers,
                            comment,
                            displayName,
                            isOwned,
                            version,
                            configOptions,
                            ipsec);

                        if (isOwned)
                        {
                            owned.Add(info);
                        }
                        else if (namespaces.Count > 0)
                        {
                            foreign.Add(info);
                        }
                    }
                }
            }
            catch
            {
                // Return partial/empty inventory if registry read fails.
            }

            try
            {
                using var policyKey = Registry.LocalMachine.OpenSubKey(PolicyNrptRegPath, writable: false);
                if (policyKey != null && policyKey.GetSubKeyNames().Length > 0)
                {
                    gpoPresent = true;
                }
            }
            catch
            {
                // Ignore policy key access errors.
            }

            return new NrptInventory(owned, foreign, gpoPresent);
        }

        private static uint ReadDword(object? value, uint fallback)
        {
            if (value == null)
            {
                return fallback;
            }

            try
            {
                return unchecked((uint)Convert.ToInt64(value));
            }
            catch
            {
                return fallback;
            }
        }

        public static NrptCompatibilityPlan BuildCompatibilityPlan(
            NrptInventory inventory,
            IEnumerable<string> requestedNamespaces,
            bool takeOverConflictingWebRules = false)
        {
            var requestedNormalized = new List<string>();
            var requestedSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in requestedNamespaces)
            {
                string norm = NormalizeNamespace(raw);
                if (!string.IsNullOrEmpty(norm) && requestedSet.Add(norm))
                {
                    requestedNormalized.Add(norm);
                }
            }

            var planned = new List<string>();
            var conflicts = new List<(string Namespace, string OwnerLabel)>();
            var takeOverRules = new List<NrptRuleInfo>();
            var takeOverKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string norm in requestedNormalized)
            {
                if (inventory.GroupPolicyPresent)
                {
                    conflicts.Add((norm, "Групповая политика Windows (GPO)"));
                    continue;
                }

                var matchingForeign = inventory.ForeignRules
                    .Where(rule => rule.Namespaces.Any(fns => NamespaceCovers(fns, norm)))
                    .ToList();

                if (matchingForeign.Count == 0)
                {
                    planned.Add(norm);
                    continue;
                }

                bool canTakeOverAll = takeOverConflictingWebRules &&
                    !IsProtectedAgentNamespace(norm) &&
                    matchingForeign.All(rule => IsRuleSafeToTakeOver(rule, requestedSet));

                if (canTakeOverAll)
                {
                    planned.Add(norm);
                    foreach (var rule in matchingForeign)
                    {
                        if (takeOverKeySet.Add(rule.KeyName))
                        {
                            takeOverRules.Add(rule);
                        }
                    }
                }
                else
                {
                    var primary = matchingForeign[0];
                    string owner = !string.IsNullOrWhiteSpace(primary.Comment)
                        ? primary.Comment
                        : (!string.IsNullOrWhiteSpace(primary.DisplayName)
                            ? primary.DisplayName
                            : primary.KeyName);
                    conflicts.Add((norm, owner));
                }
            }

            return new NrptCompatibilityPlan(planned, conflicts, inventory.GroupPolicyPresent, takeOverRules);
        }

        private static bool IsRuleSafeToTakeOver(NrptRuleInfo rule, HashSet<string> requestedSet)
        {
            if (rule.IsOwned || rule.Namespaces.Count == 0 || string.IsNullOrWhiteSpace(rule.KeyName))
            {
                return false;
            }

            // Never modify rules covering protected Antigravity Agent endpoints or root wildcard.
            if (rule.Namespaces.Any(IsProtectedAgentNamespace))
            {
                return false;
            }

            // Only take over a foreign rule when ALL of its namespaces are covered by our
            // requested domain set, so unrelated domains are never accidentally disrupted.
            return rule.Namespaces.All(fns => requestedSet.Any(req => NamespaceCovers(req, fns)));
        }

        private static bool IsOwnedRule(string keyName, string? comment)
        {
            return keyName.StartsWith(OwnedKeyPrefix, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(comment?.Trim(), OwnedComment, StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> ReadNamespaces(RegistryKey key)
        {
            object? val = key.GetValue("Name");
            if (val is string[] arr)
            {
                return arr.Select(NormalizeNamespace).Where(s => !string.IsNullOrEmpty(s)).ToList();
            }

            if (val is string single && !string.IsNullOrWhiteSpace(single))
            {
                string norm = NormalizeNamespace(single);
                return string.IsNullOrEmpty(norm) ? new List<string>() : new List<string> { norm };
            }

            return new List<string>();
        }

        internal static List<ForeignNrptBackupEntry> LoadForeignBackups(string? backupFilePath = null)
        {
            string path = string.IsNullOrWhiteSpace(backupFilePath) ? DefaultForeignBackupPath : backupFilePath;
            try
            {
                if (!File.Exists(path))
                {
                    return new List<ForeignNrptBackupEntry>();
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<List<ForeignNrptBackupEntry>>(json, BackupJsonOptions)
                       ?? new List<ForeignNrptBackupEntry>();
            }
            catch
            {
                return new List<ForeignNrptBackupEntry>();
            }
        }

        internal static void SaveForeignBackups(IReadOnlyList<ForeignNrptBackupEntry> entries, string? backupFilePath = null)
        {
            string path = string.IsNullOrWhiteSpace(backupFilePath) ? DefaultForeignBackupPath : backupFilePath;
            if (entries.Count == 0)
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
                    // Best-effort backup file removal.
                }
                return;
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(entries, BackupJsonOptions);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }

        internal static (List<ForeignNrptBackupEntry> MergedBackups, List<ForeignNrptBackupEntry> EntriesToRestore) ReconcileBackupsForApply(
            IReadOnlyList<ForeignNrptBackupEntry> existingBackups,
            IReadOnlyList<NrptRuleInfo> newlyTakenOver,
            IReadOnlyList<string> targetNamespaces)
        {
            var merged = existingBackups
                .Select(b => new ForeignNrptBackupEntry
                {
                    KeyName = b.KeyName,
                    Namespaces = new List<string>(b.Namespaces),
                    GenericDnsServers = b.GenericDnsServers,
                    Comment = b.Comment,
                    DisplayName = b.DisplayName,
                    Version = b.Version,
                    ConfigOptions = b.ConfigOptions,
                    IpsecCaRestriction = b.IpsecCaRestriction
                })
                .ToList();

            var byKey = new HashSet<string>(merged.Select(m => m.KeyName), StringComparer.OrdinalIgnoreCase);
            foreach (var rule in newlyTakenOver)
            {
                if (!byKey.Add(rule.KeyName))
                {
                    continue;
                }

                merged.Add(new ForeignNrptBackupEntry
                {
                    KeyName = rule.KeyName,
                    Namespaces = new List<string>(rule.Namespaces),
                    GenericDnsServers = rule.GenericDnsServers,
                    Comment = rule.Comment,
                    DisplayName = rule.DisplayName,
                    Version = rule.Version,
                    ConfigOptions = rule.ConfigOptions,
                    IpsecCaRestriction = rule.IpsecCaRestriction
                });
            }

            var targetSet = new HashSet<string>(targetNamespaces.Select(NormalizeNamespace), StringComparer.OrdinalIgnoreCase);
            var stillBackedUp = new List<ForeignNrptBackupEntry>();
            var toRestore = new List<ForeignNrptBackupEntry>();

            foreach (var entry in merged)
            {
                bool stillCovered = entry.Namespaces.Any(bns =>
                    targetSet.Any(req => NamespaceCovers(req, bns)));
                if (stillCovered)
                {
                    stillBackedUp.Add(entry);
                }
                else
                {
                    toRestore.Add(entry);
                }
            }

            return (stillBackedUp, toRestore);
        }

        internal static string BuildApplyNrptScript(
            IReadOnlyList<string> namespaces,
            string listenIp,
            string errFile,
            string? registryBasePath = null,
            IReadOnlyList<string>? foreignKeysToTakeOver = null,
            IReadOnlyList<ForeignNrptBackupEntry>? foreignRulesToRestore = null)
        {
            string basePath = string.IsNullOrWhiteSpace(registryBasePath)
                ? $"HKLM:\\{LocalNrptRegPath}"
                : registryBasePath;
            string escBasePath = NetworkDnsService.EscapePowerShellSingleQuote(basePath);
            string escListenIp = NetworkDnsService.EscapePowerShellSingleQuote(listenIp);
            string escErrFile = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            string escPrefix = NetworkDnsService.EscapePowerShellSingleQuote(OwnedKeyPrefix);
            string escComment = NetworkDnsService.EscapePowerShellSingleQuote(OwnedComment);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine($"$basePath = '{escBasePath}'");
            sb.AppendLine($"$listenIp = '{escListenIp}'");
            sb.AppendLine($"$errFile = '{escErrFile}'");
            sb.AppendLine($"$ownedPrefix = '{escPrefix}'");
            sb.AppendLine($"$ownedComment = '{escComment}'");
            sb.AppendLine("try {");
            sb.AppendLine("  if (-not (Test-Path -LiteralPath $basePath)) { New-Item -Path $basePath -Force -ErrorAction Stop | Out-Null }");
            sb.AppendLine("  $parentProps = Get-ItemProperty -LiteralPath $basePath -ErrorAction SilentlyContinue");
            sb.AppendLine("  if ($null -ne $parentProps -and ([string]$parentProps.Comment -eq $ownedComment -or [string]$parentProps.DisplayName -like 'QuickDnsSwitcher*')) {");
            sb.AppendLine("    foreach ($prop in @('Version', 'Name', 'GenericDNSServers', 'IPSECCARestriction', 'ConfigOptions', 'Comment', 'DisplayName')) {");
            sb.AppendLine("      Remove-ItemProperty -LiteralPath $basePath -Name $prop -ErrorAction SilentlyContinue");
            sb.AppendLine("    }");
            sb.AppendLine("  }");

            if (foreignKeysToTakeOver != null && foreignKeysToTakeOver.Count > 0)
            {
                sb.AppendLine("  $takeOverKeys = @(");
                foreach (string key in foreignKeysToTakeOver.Where(k => !string.IsNullOrWhiteSpace(k)))
                {
                    sb.AppendLine($"    '{NetworkDnsService.EscapePowerShellSingleQuote(key.Trim())}'");
                }
                sb.AppendLine("  )");
                sb.AppendLine("  foreach ($tk in $takeOverKeys) {");
                sb.AppendLine("    if (-not [string]::IsNullOrWhiteSpace($tk)) {");
                sb.AppendLine("      $tp = Join-Path $basePath $tk");
                sb.AppendLine("      if (Test-Path -LiteralPath $tp) { Remove-Item -LiteralPath $tp -Recurse -Force -ErrorAction Stop }");
                sb.AppendLine("    }");
                sb.AppendLine("  }");
            }

            sb.AppendLine("  $desired = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)");
            sb.AppendLine("  $rules = @(");

            foreach (string rawNs in namespaces)
            {
                string ns = NormalizeNamespace(rawNs);
                if (string.IsNullOrEmpty(ns))
                {
                    continue;
                }

                string keyName = ComputeOwnedRuleKeyName(ns);
                string escKey = NetworkDnsService.EscapePowerShellSingleQuote(keyName);
                string escNs = NetworkDnsService.EscapePowerShellSingleQuote(ns);
                sb.AppendLine($"    @{{ K = '{escKey}'; N = '{escNs}' }}");
            }

            sb.AppendLine("  )");
            sb.AppendLine("  foreach ($r in $rules) {");
            sb.AppendLine("    $keyName = [string]$r.K; $ns = [string]$r.N");
            sb.AppendLine("    if ([string]::IsNullOrWhiteSpace($keyName) -or -not $keyName.StartsWith($ownedPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {");
            sb.AppendLine("      throw \"Invalid NRPT rule key: $keyName\"");
            sb.AppendLine("    }");
            sb.AppendLine("    $k = Join-Path $basePath $keyName");
            sb.AppendLine("    New-Item -Path $k -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'Version' -Value 2 -PropertyType DWord -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'Name' -Value ([string[]]@($ns)) -PropertyType MultiString -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'GenericDNSServers' -Value $listenIp -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'IPSECCARestriction' -Value '' -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'ConfigOptions' -Value 8 -PropertyType DWord -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'Comment' -Value $ownedComment -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    New-ItemProperty -Path $k -Name 'DisplayName' -Value \"QuickDnsSwitcher ($ns)\" -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    [void]$desired.Add($keyName)");
            sb.AppendLine("  }");

            sb.AppendLine("  Get-ChildItem -LiteralPath $basePath -ErrorAction SilentlyContinue | ForEach-Object {");
            sb.AppendLine("    $subName = $_.PSChildName");
            sb.AppendLine("    $props = Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction SilentlyContinue");
            sb.AppendLine("    $cmt = if ($null -ne $props) { [string]$props.Comment } else { '' }");
            sb.AppendLine("    if (($subName.StartsWith($ownedPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or $cmt -eq $ownedComment) -and -not $desired.Contains($subName)) {");
            sb.AppendLine("      Remove-Item -LiteralPath $_.PSPath -Recurse -Force -ErrorAction Stop");
            sb.AppendLine("    }");
            sb.AppendLine("  }");

            AppendRestoreRulesScriptBlock(sb, foreignRulesToRestore);

            if (string.IsNullOrWhiteSpace(registryBasePath))
            {
                sb.AppendLine("  ipconfig /flushdns | Out-Null");
            }
            sb.AppendLine("} catch {");
            sb.AppendLine("  Set-Content -LiteralPath $errFile -Value $_.Exception.Message -Encoding UTF8 -ErrorAction SilentlyContinue");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");

            return sb.ToString();
        }

        internal static string BuildRemoveNrptScript(
            string errFile,
            string? registryBasePath = null,
            IReadOnlyList<ForeignNrptBackupEntry>? foreignRulesToRestore = null)
        {
            string basePath = string.IsNullOrWhiteSpace(registryBasePath)
                ? $"HKLM:\\{LocalNrptRegPath}"
                : registryBasePath;
            string escBasePath = NetworkDnsService.EscapePowerShellSingleQuote(basePath);
            string escErrFile = NetworkDnsService.EscapePowerShellSingleQuote(errFile);
            string escPrefix = NetworkDnsService.EscapePowerShellSingleQuote(OwnedKeyPrefix);
            string escComment = NetworkDnsService.EscapePowerShellSingleQuote(OwnedComment);

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine($"$basePath = '{escBasePath}'");
            sb.AppendLine($"$errFile = '{escErrFile}'");
            sb.AppendLine($"$ownedPrefix = '{escPrefix}'");
            sb.AppendLine($"$ownedComment = '{escComment}'");
            sb.AppendLine("try {");
            sb.AppendLine("  if (Test-Path -LiteralPath $basePath) {");
            sb.AppendLine("    $parentProps = Get-ItemProperty -LiteralPath $basePath -ErrorAction SilentlyContinue");
            sb.AppendLine("    if ($null -ne $parentProps -and ([string]$parentProps.Comment -eq $ownedComment -or [string]$parentProps.DisplayName -like 'QuickDnsSwitcher*')) {");
            sb.AppendLine("      foreach ($prop in @('Version', 'Name', 'GenericDNSServers', 'IPSECCARestriction', 'ConfigOptions', 'Comment', 'DisplayName')) {");
            sb.AppendLine("        Remove-ItemProperty -LiteralPath $basePath -Name $prop -ErrorAction SilentlyContinue");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("    Get-ChildItem -LiteralPath $basePath -ErrorAction SilentlyContinue | ForEach-Object {");
            sb.AppendLine("      $subName = $_.PSChildName");
            sb.AppendLine("      $props = Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction SilentlyContinue");
            sb.AppendLine("      $cmt = if ($null -ne $props) { [string]$props.Comment } else { '' }");
            sb.AppendLine("      if ($subName.StartsWith($ownedPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or $cmt -eq $ownedComment) {");
            sb.AppendLine("        Remove-Item -LiteralPath $_.PSPath -Recurse -Force -ErrorAction Stop");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  }");

            AppendRestoreRulesScriptBlock(sb, foreignRulesToRestore);

            if (string.IsNullOrWhiteSpace(registryBasePath))
            {
                sb.AppendLine("  ipconfig /flushdns | Out-Null");
            }
            sb.AppendLine("} catch {");
            sb.AppendLine("  Set-Content -LiteralPath $errFile -Value $_.Exception.Message -Encoding UTF8 -ErrorAction SilentlyContinue");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");

            return sb.ToString();
        }

        private static void AppendRestoreRulesScriptBlock(
            StringBuilder sb,
            IReadOnlyList<ForeignNrptBackupEntry>? foreignRulesToRestore)
        {
            if (foreignRulesToRestore == null || foreignRulesToRestore.Count == 0)
            {
                return;
            }

            sb.AppendLine("  if (-not (Test-Path -LiteralPath $basePath)) { New-Item -Path $basePath -Force -ErrorAction Stop | Out-Null }");
            sb.AppendLine("  $restoreRules = @(");
            foreach (var entry in foreignRulesToRestore)
            {
                if (string.IsNullOrWhiteSpace(entry.KeyName) || entry.Namespaces.Count == 0)
                {
                    continue;
                }

                string escKey = NetworkDnsService.EscapePowerShellSingleQuote(entry.KeyName);
                string namesArray = string.Join(", ", entry.Namespaces.Select(n => $"'{NetworkDnsService.EscapePowerShellSingleQuote(n)}'"));
                string escSrv = NetworkDnsService.EscapePowerShellSingleQuote(entry.GenericDnsServers ?? string.Empty);
                string escCmt = NetworkDnsService.EscapePowerShellSingleQuote(entry.Comment ?? string.Empty);
                string escDisp = NetworkDnsService.EscapePowerShellSingleQuote(entry.DisplayName ?? string.Empty);
                string escIpsec = NetworkDnsService.EscapePowerShellSingleQuote(entry.IpsecCaRestriction ?? string.Empty);

                sb.AppendLine($"    @{{ K = '{escKey}'; Names = [string[]]@({namesArray}); Srv = '{escSrv}'; Cmt = '{escCmt}'; Disp = '{escDisp}'; Ver = {entry.Version}; Cfg = {entry.ConfigOptions}; Ipsec = '{escIpsec}' }}");
            }
            sb.AppendLine("  )");
            sb.AppendLine("  foreach ($rr in $restoreRules) {");
            sb.AppendLine("    $rk = Join-Path $basePath ([string]$rr.K)");
            sb.AppendLine("    if (-not (Test-Path -LiteralPath $rk)) {");
            sb.AppendLine("      New-Item -Path $rk -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'Version' -Value ([int]$rr.Ver) -PropertyType DWord -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'Name' -Value ([string[]]$rr.Names) -PropertyType MultiString -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'GenericDNSServers' -Value ([string]$rr.Srv) -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'IPSECCARestriction' -Value ([string]$rr.Ipsec) -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'ConfigOptions' -Value ([int]$rr.Cfg) -PropertyType DWord -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'Comment' -Value ([string]$rr.Cmt) -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("      New-ItemProperty -Path $rk -Name 'DisplayName' -Value ([string]$rr.Disp) -PropertyType String -Force -ErrorAction Stop | Out-Null");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
        }

        public static async Task<(bool Success, string Message)> ApplyRulesAsync(
            IReadOnlyList<string> plannedNamespaces,
            string listenIp,
            IReadOnlyList<NrptRuleInfo>? foreignRulesToTakeOver = null,
            string? backupFilePath = null)
        {
            if (!IPAddress.TryParse(listenIp?.Trim(), out var parsedIp) ||
                parsedIp.AddressFamily != AddressFamily.InterNetwork ||
                !IPAddress.IsLoopback(parsedIp))
            {
                return (false, "Некорректный loopback-адрес локального DNS-релея.");
            }

            var validNamespaces = plannedNamespaces
                .Select(NormalizeNamespace)
                .Where(ns => !string.IsNullOrEmpty(ns))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var takeOverList = foreignRulesToTakeOver?.ToList() ?? new List<NrptRuleInfo>();
            var existingBackups = LoadForeignBackups(backupFilePath);
            var (remainingBackups, entriesToRestore) = ReconcileBackupsForApply(existingBackups, takeOverList, validNamespaces);

            // Persist the merged backup BEFORE touching HKLM so no original foreign rule can be lost.
            if (takeOverList.Count > 0 || existingBackups.Count > 0)
            {
                var preApplySnapshot = new List<ForeignNrptBackupEntry>(remainingBackups.Count + entriesToRestore.Count);
                preApplySnapshot.AddRange(remainingBackups);
                preApplySnapshot.AddRange(entriesToRestore);
                SaveForeignBackups(preApplySnapshot, backupFilePath);
            }

            var takeOverKeys = takeOverList.Select(r => r.KeyName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string ipText = parsedIp.ToString();

            if (NetworkDnsService.IsRunningAsAdministrator())
            {
                try
                {
                    ApplyRulesDirectRegistry(validNamespaces, ipText, takeOverKeys, entriesToRestore);
                    await NetworkDnsService.FlushDnsCacheAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return (false, $"Не удалось записать правила NRPT: {ex.Message}");
                }
            }
            else
            {
                string errFile = NetworkDnsService.CreateTempErrorFilePath();
                string script = BuildApplyNrptScript(validNamespaces, ipText, errFile, null, takeOverKeys, entriesToRestore);
                var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
                if (!ok)
                {
                    return (false, err);
                }
            }

            if (validNamespaces.Count > 0)
            {
                var verified = GetInventory().OwnedRules.Count;
                if (verified == 0)
                {
                    return (false, "Правила NRPT не появились в реестре Windows.");
                }
            }

            if (entriesToRestore.Count > 0 || remainingBackups.Count != existingBackups.Count)
            {
                SaveForeignBackups(remainingBackups, backupFilePath);
            }

            return (true, $"Применено правил NRPT: {validNamespaces.Count} -> {ipText}");
        }

        public static async Task<(bool Success, string Message)> RemoveAllOwnedRulesAsync(string? backupFilePath = null)
        {
            var backups = LoadForeignBackups(backupFilePath);
            int removed;

            if (NetworkDnsService.IsRunningAsAdministrator())
            {
                try
                {
                    removed = RemoveAllOwnedDirectRegistry(backups);
                    await NetworkDnsService.FlushDnsCacheAsync().ConfigureAwait(false);
                    SaveForeignBackups(Array.Empty<ForeignNrptBackupEntry>(), backupFilePath);
                    string restoreSuffix = backups.Count > 0 ? $", возвращено сторонних: {backups.Count}" : string.Empty;
                    return (true, $"Split-DNS отключён (удалено правил NRPT: {removed}{restoreSuffix})");
                }
                catch (Exception ex)
                {
                    return (false, $"Не удалось удалить правила NRPT: {ex.Message}");
                }
            }

            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildRemoveNrptScript(errFile, null, backups);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            if (!ok)
            {
                return (false, err);
            }

            SaveForeignBackups(Array.Empty<ForeignNrptBackupEntry>(), backupFilePath);
            string msgSuffix = backups.Count > 0 ? $" (возвращено сторонних правил: {backups.Count})" : string.Empty;
            return (true, $"Split-DNS отключён, правила NRPT удалены{msgSuffix}");
        }

        private static void ScrubPoisonedParentValues(RegistryKey baseKey)
        {
            string? comment = baseKey.GetValue("Comment") as string;
            string? displayName = baseKey.GetValue("DisplayName") as string;
            if (!string.Equals(comment?.Trim(), OwnedComment, StringComparison.OrdinalIgnoreCase) &&
                (displayName == null || !displayName.StartsWith("QuickDnsSwitcher", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            foreach (string valName in new[]
            {
                "Version",
                "Name",
                "GenericDNSServers",
                "IPSECCARestriction",
                "ConfigOptions",
                "Comment",
                "DisplayName"
            })
            {
                baseKey.DeleteValue(valName, throwOnMissingValue: false);
            }
        }

        private static void RestoreForeignRulesDirectRegistry(
            RegistryKey baseKey,
            IReadOnlyList<ForeignNrptBackupEntry>? entries)
        {
            if (entries == null || entries.Count == 0)
            {
                return;
            }

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.KeyName) || entry.Namespaces.Count == 0)
                {
                    continue;
                }

                using (var existing = baseKey.OpenSubKey(entry.KeyName, writable: false))
                {
                    if (existing != null)
                    {
                        continue;
                    }
                }

                using var ruleKey = baseKey.CreateSubKey(entry.KeyName, writable: true);
                if (ruleKey == null)
                {
                    continue;
                }

                ruleKey.SetValue("Version", unchecked((int)entry.Version), RegistryValueKind.DWord);
                ruleKey.SetValue("Name", entry.Namespaces.ToArray(), RegistryValueKind.MultiString);
                ruleKey.SetValue("GenericDNSServers", entry.GenericDnsServers ?? string.Empty, RegistryValueKind.String);
                ruleKey.SetValue("IPSECCARestriction", entry.IpsecCaRestriction ?? string.Empty, RegistryValueKind.String);
                ruleKey.SetValue("ConfigOptions", unchecked((int)entry.ConfigOptions), RegistryValueKind.DWord);
                ruleKey.SetValue("Comment", entry.Comment ?? string.Empty, RegistryValueKind.String);
                ruleKey.SetValue("DisplayName", entry.DisplayName ?? string.Empty, RegistryValueKind.String);
            }
        }

        private static void ApplyRulesDirectRegistry(
            IReadOnlyList<string> namespaces,
            string listenIp,
            IReadOnlyList<string> takeOverKeys,
            IReadOnlyList<ForeignNrptBackupEntry> entriesToRestore)
        {
            using var baseKey = Registry.LocalMachine.CreateSubKey(LocalNrptRegPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть ключ реестра DnsPolicyConfig.");

            ScrubPoisonedParentValues(baseKey);

            foreach (string tk in takeOverKeys)
            {
                if (!string.IsNullOrWhiteSpace(tk))
                {
                    baseKey.DeleteSubKeyTree(tk, throwOnMissingSubKey: false);
                }
            }

            var desiredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string ns in namespaces)
            {
                string keyName = ComputeOwnedRuleKeyName(ns);
                desiredKeys.Add(keyName);

                using var ruleKey = baseKey.CreateSubKey(keyName, writable: true)
                    ?? throw new InvalidOperationException($"Не удалось создать правило NRPT {keyName}.");

                ruleKey.SetValue("Version", 2, RegistryValueKind.DWord);
                ruleKey.SetValue("Name", new[] { ns }, RegistryValueKind.MultiString);
                ruleKey.SetValue("GenericDNSServers", listenIp, RegistryValueKind.String);
                ruleKey.SetValue("IPSECCARestriction", string.Empty, RegistryValueKind.String);
                ruleKey.SetValue("ConfigOptions", 8, RegistryValueKind.DWord);
                ruleKey.SetValue("Comment", OwnedComment, RegistryValueKind.String);
                ruleKey.SetValue("DisplayName", $"QuickDnsSwitcher ({ns})", RegistryValueKind.String);
            }

            foreach (string existing in baseKey.GetSubKeyNames())
            {
                if (desiredKeys.Contains(existing))
                {
                    continue;
                }

                string? comment = null;
                using (var sub = baseKey.OpenSubKey(existing, writable: false))
                {
                    comment = sub?.GetValue("Comment") as string;
                }

                if (IsOwnedRule(existing, comment))
                {
                    baseKey.DeleteSubKeyTree(existing, throwOnMissingSubKey: false);
                }
            }

            RestoreForeignRulesDirectRegistry(baseKey, entriesToRestore);
        }

        private static int RemoveAllOwnedDirectRegistry(IReadOnlyList<ForeignNrptBackupEntry> entriesToRestore)
        {
            using var baseKey = Registry.LocalMachine.CreateSubKey(LocalNrptRegPath, writable: true);
            if (baseKey == null)
            {
                return 0;
            }

            ScrubPoisonedParentValues(baseKey);

            int removed = 0;
            foreach (string existing in baseKey.GetSubKeyNames())
            {
                string? comment = null;
                using (var sub = baseKey.OpenSubKey(existing, writable: false))
                {
                    comment = sub?.GetValue("Comment") as string;
                }

                if (IsOwnedRule(existing, comment))
                {
                    baseKey.DeleteSubKeyTree(existing, throwOnMissingSubKey: false);
                    removed++;
                }
            }

            RestoreForeignRulesDirectRegistry(baseKey, entriesToRestore);
            return removed;
        }
    }
}
