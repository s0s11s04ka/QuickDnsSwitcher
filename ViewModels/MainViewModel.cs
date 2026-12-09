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

        public ProfileFilterCategory ActiveCategory { get; set; } = ProfileFilterCategory.All;
        public string SearchQuery { get; set; } = string.Empty;
        public bool SortByPing { get; set; }

        public MainViewModel()
        {
            Settings = ProfileStorageService.Load();
            LoadProfiles();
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
            SaveSettings();
        }

        public void UpdateCustomProfile(DnsProfile original, DnsProfile updated)
        {
            int idx = AllProfiles.IndexOf(original);
            if (idx >= 0)
            {
                AllProfiles[idx] = updated;
            }
            SaveSettings();
        }

        public void DeleteCustomProfile(DnsProfile profile)
        {
            AllProfiles.Remove(profile);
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

            SaveSettings();
            return count;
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
