using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using QuickDnsSwitcher.Data;
using QuickDnsSwitcher.Models;
using QuickDnsSwitcher.Services;

namespace QuickDnsSwitcher.ViewModels
{
    public enum ProfileFilterCategory
    {
        All,
        Favorites,
        SmartAi,
        Public,
        PrivacyAdBlock,
        Custom
    }

    public class MainViewModel
    {
        public AppSettings Settings { get; }
        public List<DnsProfile> AllProfiles { get; } = new List<DnsProfile>();
        public ObservableCollection<DnsProfile> FilteredProfiles { get; } = new ObservableCollection<DnsProfile>();
        public ObservableCollection<ServiceGroupItem> SplitServices { get; } = new ObservableCollection<ServiceGroupItem>();
        public ObservableCollection<PoolProviderItem> SplitPoolProviders { get; } = new ObservableCollection<PoolProviderItem>();

        public ProfileFilterCategory ActiveCategory { get; set; } = ProfileFilterCategory.All;
        public string SearchQuery { get; set; } = string.Empty;
        public bool SortByPing { get; set; }

        public MainViewModel()
        {
            Settings = ProfileStorageService.Load();
            LoadProfiles();
            LoadSplitDnsState();
        }

        public void LoadProfiles()
        {
            AllProfiles.Clear();
            var favSet = new HashSet<string>(Settings.FavoriteIds, StringComparer.OrdinalIgnoreCase);

            foreach (var preset in PresetCatalog.GetDefaultPresets())
            {
                if (Settings.IpOverrides.TryGetValue(preset.Id, out var ov))
                {
                    if (ProfileValidator.IsValidIpv4(ov.PrimaryIpv4))
                    {
                        preset.PrimaryIpv4 = ov.PrimaryIpv4;
                    }
                    if (ProfileValidator.IsValidIpv4(ov.SecondaryIpv4))
                    {
                        preset.SecondaryIpv4 = ov.SecondaryIpv4;
                    }
                }

                preset.IsFavorite = favSet.Contains(preset.Id);
                AllProfiles.Add(preset);
            }

            foreach (var custom in Settings.CustomProfiles)
            {
                var copy = custom.Clone();
                copy.IsCustom = true;
                copy.IsFavorite = favSet.Contains(copy.Id);
                AllProfiles.Add(copy);
            }
        }

        public void ApplyFilters()
        {
            IEnumerable<DnsProfile> seq = ActiveCategory switch
            {
                ProfileFilterCategory.Favorites => AllProfiles.Where(p => p.IsFavorite),
                ProfileFilterCategory.SmartAi => AllProfiles.Where(p => p.Category == DnsCategory.SmartAi),
                ProfileFilterCategory.Public => AllProfiles.Where(p => p.Category == DnsCategory.Public),
                ProfileFilterCategory.PrivacyAdBlock => AllProfiles.Where(p => p.Category == DnsCategory.PrivacyAdBlock),
                ProfileFilterCategory.Custom => AllProfiles.Where(p => p.IsCustom),
                _ => AllProfiles
            };

            string q = SearchQuery.Trim();
            if (!string.IsNullOrWhiteSpace(q))
            {
                seq = seq.Where(p =>
                    p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.PrimaryIpv4.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.SecondaryIpv4.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.DohUrl.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.DotHost.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            if (SortByPing)
            {
                seq = seq
                    .OrderBy(p => p.LatencyMs.HasValue ? 0 : 1)
                    .ThenBy(p => p.LatencyMs ?? int.MaxValue);
            }

            FilteredProfiles.Clear();
            foreach (var item in seq)
            {
                FilteredProfiles.Add(item);
            }
        }

        public void SaveSettings()
        {
            Settings.FavoriteIds = AllProfiles.Where(p => p.IsFavorite).Select(p => p.Id).ToList();
            Settings.CustomProfiles = AllProfiles.Where(p => p.IsCustom).Select(p => p.Clone()).ToList();
            ProfileStorageService.Save(Settings);
        }

        public void ToggleFavorite(DnsProfile profile)
        {
            profile.IsFavorite = !profile.IsFavorite;
            SaveSettings();
        }

        public void AddCustomProfile(DnsProfile profile)
        {
            AllProfiles.Add(profile);
            SyncSplitPoolProviders();
            SaveSettings();
        }

        public void UpdateCustomProfile(DnsProfile original, DnsProfile updated)
        {
            int idx = AllProfiles.IndexOf(original);
            if (idx >= 0)
            {
                AllProfiles[idx] = updated;
            }
            SyncSplitPoolProviders();
            SaveSettings();
        }

        public void DeleteCustomProfile(DnsProfile profile)
        {
            AllProfiles.Remove(profile);
            SyncSplitPoolProviders();
            SaveSettings();
        }

        public int ImportCustomProfiles(List<DnsProfile> imported)
        {
            foreach (var p in imported)
            {
                if (AllProfiles.Any(existing => string.Equals(existing.Id, p.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    p.Id = $"custom-{Guid.NewGuid():N}";
                }
                AllProfiles.Add(p);
            }

            SyncSplitPoolProviders();
            SaveSettings();
            return imported.Count;
        }

        public int ResetIpOverrides()
        {
            int count = Settings.IpOverrides.Count;
            if (count == 0)
            {
                return 0;
            }

            Settings.IpOverrides.Clear();
            var defaultsById = PresetCatalog.GetDefaultPresets().ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var profile in AllProfiles)
            {
                if (!profile.IsCustom && defaultsById.TryGetValue(profile.Id, out var def))
                {
                    profile.PrimaryIpv4 = def.PrimaryIpv4;
                    profile.SecondaryIpv4 = def.SecondaryIpv4;
                }
            }

            SyncSplitPoolProviders();
            SaveSettings();
            return count;
        }

        public void LoadSplitDnsState()
        {
            Settings.SplitDns ??= new SplitDnsSettings();

            SplitServices.Clear();
            var enabledSet = new HashSet<string>(Settings.SplitDns.EnabledServiceIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var svc in ServiceCatalog.GetDefaultServices())
            {
                SplitServices.Add(new ServiceGroupItem(svc, enabledSet.Contains(svc.Id)));
            }

            SyncSplitPoolProviders();
        }

        public void SyncSplitPoolProviders()
        {
            Settings.SplitDns ??= new SplitDnsSettings();
            var selectedIds = new HashSet<string>(Settings.SplitDns.PoolProfileIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var existingHealth = SplitPoolProviders.ToDictionary(p => p.Id, p => p.HealthText, StringComparer.OrdinalIgnoreCase);

            var candidates = AllProfiles
                .Where(p => p.Category == DnsCategory.SmartAi || p.IsCustom)
                .ToList();

            SplitPoolProviders.Clear();
            foreach (var p in candidates)
            {
                var item = new PoolProviderItem(p, selectedIds.Contains(p.Id));
                if (existingHealth.TryGetValue(p.Id, out var health))
                {
                    item.HealthText = health;
                }
                SplitPoolProviders.Add(item);
            }
        }

        public List<DnsProfile> GetAllSplitUpstreamCandidates()
        {
            return AllProfiles
                .Where(p => p.Category == DnsCategory.SmartAi || p.IsCustom)
                .ToList();
        }

        public List<DnsProfile> GetActiveSplitPoolProfiles()
        {
            return SplitPoolProviders
                .Where(item => item.IsInPool)
                .Select(item => item.Profile)
                .ToList();
        }

        public DnsProfile? GetSelectedSingleSplitProfile()
        {
            string? id = Settings.SplitDns?.SingleProfileId;
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return AllProfiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public static (List<string> ValidDomains, List<string> InvalidLines) ParseCustomDomains(string? rawText)
        {
            var valid = new List<string>();
            var invalid = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(rawText))
            {
                return (valid, invalid);
            }

            string[] lines = rawText.Split(new[] { "\r\n", "\n", ",", ";" }, StringSplitOptions.None);
            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed) ||
                    trimmed.StartsWith("#", StringComparison.Ordinal) ||
                    trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                string? normalized = NrptService.NormalizeCustomDomain(trimmed);
                if (normalized != null)
                {
                    if (seen.Add(normalized))
                    {
                        valid.Add(normalized);
                    }
                }
                else
                {
                    invalid.Add(trimmed);
                }
            }

            return (valid, invalid);
        }

        public List<string> CollectRequestedSplitNamespaces()
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var svc in SplitServices.Where(s => s.IsEnabled))
            {
                foreach (string ns in svc.Domains)
                {
                    string norm = NrptService.NormalizeNamespace(ns);
                    if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                    {
                        result.Add(norm);
                    }
                }
            }

            foreach (string customDomain in Settings.SplitDns.CustomDomains ?? Enumerable.Empty<string>())
            {
                string? normDomain = NrptService.NormalizeCustomDomain(customDomain);
                if (normDomain == null)
                {
                    continue;
                }

                foreach (string ns in NrptService.ExpandDomainToNamespaces(normDomain))
                {
                    if (seen.Add(ns))
                    {
                        result.Add(ns);
                    }
                }
            }

            return result;
        }

        public (int All, int Favorites, int SmartAi, int Public, int Privacy, int Custom) GetCategoryCounts()
        {
            return (
                AllProfiles.Count,
                AllProfiles.Count(p => p.IsFavorite),
                AllProfiles.Count(p => p.Category == DnsCategory.SmartAi),
                AllProfiles.Count(p => p.Category == DnsCategory.Public),
                AllProfiles.Count(p => p.Category == DnsCategory.PrivacyAdBlock),
                AllProfiles.Count(p => p.IsCustom)
            );
        }
    }
}
