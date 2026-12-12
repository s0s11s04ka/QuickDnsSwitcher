using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
        bool IsOwned);

    public sealed record NrptInventory(
        List<NrptRuleInfo> OwnedRules,
        List<NrptRuleInfo> ForeignRules,
        bool GroupPolicyPresent);

    public sealed record NrptCompatibilityPlan(
        List<string> PlannedNamespaces,
        List<(string Namespace, string OwnerLabel)> SkippedConflicts,
        bool GroupPolicyPresent);

    public static class NrptService
    {
        public const string OwnedKeyPrefix = "QUICK_DNS_SWITCHER_";
        public const string OwnedComment = "QUICK-DNS-SWITCHER";
        public const string LocalNrptRegPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";
        public const string PolicyNrptRegPath = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";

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
                        bool isOwned = IsOwnedRule(subName, comment);

                        var info = new NrptRuleInfo(subName, namespaces, servers, comment, displayName, isOwned);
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

        public static NrptCompatibilityPlan BuildCompatibilityPlan(
            NrptInventory inventory,
            IEnumerable<string> requestedNamespaces)
        {
            var planned = new List<string>();
            var conflicts = new List<(string Namespace, string OwnerLabel)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (string raw in requestedNamespaces)
            {
                string norm = NormalizeNamespace(raw);
                if (string.IsNullOrEmpty(norm) || !seen.Add(norm))
                {
                    continue;
                }

                if (inventory.GroupPolicyPresent)
                {
                    conflicts.Add((norm, "Групповая политика Windows (GPO)"));
                    continue;
                }

                var matchingForeign = inventory.ForeignRules.FirstOrDefault(rule =>
                    rule.Namespaces.Any(fns => NamespaceCovers(fns, norm)));

                if (matchingForeign != null)
                {
                    string owner = !string.IsNullOrWhiteSpace(matchingForeign.Comment)
                        ? matchingForeign.Comment
                        : (!string.IsNullOrWhiteSpace(matchingForeign.DisplayName)
                            ? matchingForeign.DisplayName
                            : matchingForeign.KeyName);
                    conflicts.Add((norm, owner));
                }
                else
                {
                    planned.Add(norm);
                }
            }

            return new NrptCompatibilityPlan(planned, conflicts, inventory.GroupPolicyPresent);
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

        internal static string BuildApplyNrptScript(
            IReadOnlyList<string> namespaces,
            string listenIp,
            string errFile,
            string? registryBasePath = null)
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

        internal static string BuildRemoveNrptScript(string errFile, string? registryBasePath = null)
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

        public static async Task<(bool Success, string Message)> ApplyRulesAsync(
            IReadOnlyList<string> plannedNamespaces,
            string listenIp)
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

            string ipText = parsedIp.ToString();

            if (NetworkDnsService.IsRunningAsAdministrator())
            {
                try
                {
                    ApplyRulesDirectRegistry(validNamespaces, ipText);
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
                string script = BuildApplyNrptScript(validNamespaces, ipText, errFile);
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

            return (true, $"Применено правил NRPT: {validNamespaces.Count} -> {ipText}");
        }

        public static async Task<(bool Success, string Message)> RemoveAllOwnedRulesAsync()
        {
            if (NetworkDnsService.IsRunningAsAdministrator())
            {
                try
                {
                    int removed = RemoveAllOwnedDirectRegistry();
                    await NetworkDnsService.FlushDnsCacheAsync().ConfigureAwait(false);
                    return (true, $"Split-DNS отключён (удалено правил NRPT: {removed})");
                }
                catch (Exception ex)
                {
                    return (false, $"Не удалось удалить правила NRPT: {ex.Message}");
                }
            }

            string errFile = NetworkDnsService.CreateTempErrorFilePath();
            string script = BuildRemoveNrptScript(errFile);
            var (ok, err) = await NetworkDnsService.RunElevatedPowerShellAsync(script, errFile).ConfigureAwait(false);
            return ok
                ? (true, "Split-DNS отключён, правила NRPT удалены")
                : (false, err);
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

        private static void ApplyRulesDirectRegistry(IReadOnlyList<string> namespaces, string listenIp)
        {
            using var baseKey = Registry.LocalMachine.CreateSubKey(LocalNrptRegPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть ключ реестра DnsPolicyConfig.");

            ScrubPoisonedParentValues(baseKey);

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
        }

        private static int RemoveAllOwnedDirectRegistry()
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(LocalNrptRegPath, writable: true);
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

            return removed;
        }
    }
}
