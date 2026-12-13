using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace QuickDnsSwitcher.Models
{
    public enum DnsCategory
    {
        SmartAi,
        Public,
        PrivacyAdBlock,
        Custom
    }

    public enum DnsTestState
    {
        Unknown,
        Good,
        Medium,
        Warning,
        Error
    }

    public class DnsProfile : INotifyPropertyChanged
    {
        private string _id = string.Empty;
        private string _name = string.Empty;
        private string _description = string.Empty;
        private DnsCategory _category = DnsCategory.Public;
        private string _primaryIpv4 = string.Empty;
        private string _secondaryIpv4 = string.Empty;
        private string _primaryIpv6 = string.Empty;
        private string _secondaryIpv6 = string.Empty;
        private string _dohUrl = string.Empty;
        private string _dotHost = string.Empty;
        private string _resolveHost = string.Empty;
        private bool _preferDoH;
        private List<string> _tags = new List<string>();
        private string _websiteUrl = string.Empty;
        private bool _isCustom;

        private bool _isFavorite;
        private bool _isActive;
        private bool _isTesting;
        private int? _latencyMs;
        private string _testStatusText = "—";
        private DnsTestState _testState = DnsTestState.Unknown;
        private string _resolvedSampleIp = string.Empty;

        public string Id
        {
            get => _id;
            set => SetField(ref _id, value);
        }

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }

        public string Description
        {
            get => _description;
            set => SetField(ref _description, value);
        }

        public DnsCategory Category
        {
            get => _category;
            set
            {
                if (SetField(ref _category, value))
                {
                    OnPropertyChanged(nameof(CategoryDisplay));
                }
            }
        }

        public string PrimaryIpv4
        {
            get => _primaryIpv4;
            set
            {
                if (SetField(ref _primaryIpv4, value))
                {
                    OnPropertyChanged(nameof(Ipv4Display));
                }
            }
        }

        public string SecondaryIpv4
        {
            get => _secondaryIpv4;
            set
            {
                if (SetField(ref _secondaryIpv4, value))
                {
                    OnPropertyChanged(nameof(Ipv4Display));
                    OnPropertyChanged(nameof(HasSecondaryIpv4));
                }
            }
        }

        public string PrimaryIpv6
        {
            get => _primaryIpv6;
            set => SetField(ref _primaryIpv6, value);
        }

        public string SecondaryIpv6
        {
            get => _secondaryIpv6;
            set => SetField(ref _secondaryIpv6, value);
        }

        public string DohUrl
        {
            get => _dohUrl;
            set
            {
                if (SetField(ref _dohUrl, value))
                {
                    OnPropertyChanged(nameof(HasDoh));
                }
            }
        }

        public string DotHost
        {
            get => _dotHost;
            set
            {
                if (SetField(ref _dotHost, value))
                {
                    OnPropertyChanged(nameof(HasDot));
                }
            }
        }

        public string ResolveHost
        {
            get => _resolveHost;
            set
            {
                if (SetField(ref _resolveHost, value))
                {
                    OnPropertyChanged(nameof(HasResolveHost));
                }
            }
        }

        public bool PreferDoH
        {
            get => _preferDoH;
            set => SetField(ref _preferDoH, value);
        }

        public List<string> Tags
        {
            get => _tags;
            set => SetField(ref _tags, value ?? new List<string>());
        }

        public string WebsiteUrl
        {
            get => _websiteUrl;
            set
            {
                if (SetField(ref _websiteUrl, value))
                {
                    OnPropertyChanged(nameof(HasWebsiteUrl));
                }
            }
        }

        public bool IsCustom
        {
            get => _isCustom;
            set => SetField(ref _isCustom, value);
        }

        [JsonIgnore]
        public bool IsFavorite
        {
            get => _isFavorite;
            set => SetField(ref _isFavorite, value);
        }

        [JsonIgnore]
        public bool IsActive
        {
            get => _isActive;
            set => SetField(ref _isActive, value);
        }

        [JsonIgnore]
        public bool IsTesting
        {
            get => _isTesting;
            set => SetField(ref _isTesting, value);
        }

        [JsonIgnore]
        public int? LatencyMs
        {
            get => _latencyMs;
            set => SetField(ref _latencyMs, value);
        }

        [JsonIgnore]
        public string TestStatusText
        {
            get => _testStatusText;
            set => SetField(ref _testStatusText, value);
        }

        [JsonIgnore]
        public DnsTestState TestState
        {
            get => _testState;
            set => SetField(ref _testState, value);
        }

        [JsonIgnore]
        public string ResolvedSampleIp
        {
            get => _resolvedSampleIp;
            set
            {
                if (SetField(ref _resolvedSampleIp, value))
                {
                    OnPropertyChanged(nameof(TestTooltip));
                }
            }
        }

        [JsonIgnore]
        public string Ipv4Display =>
            string.IsNullOrWhiteSpace(SecondaryIpv4)
                ? PrimaryIpv4
                : $"{PrimaryIpv4}  •  {SecondaryIpv4}";

        [JsonIgnore]
        public string CategoryDisplay => Category switch
        {
            DnsCategory.SmartAi => "Smart DNS (ИИ)",
            DnsCategory.Public => "Публичный DNS",
            DnsCategory.PrivacyAdBlock => "Приватность / AdBlock",
            DnsCategory.Custom => "Свой профиль",
            _ => "DNS"
        };

        [JsonIgnore]
        public bool HasSecondaryIpv4 => !string.IsNullOrWhiteSpace(SecondaryIpv4);

        [JsonIgnore]
        public bool HasDoh => !string.IsNullOrWhiteSpace(DohUrl);

        [JsonIgnore]
        public bool HasDot => !string.IsNullOrWhiteSpace(DotHost);

        [JsonIgnore]
        public bool HasResolveHost => !string.IsNullOrWhiteSpace(ResolveHost);

        [JsonIgnore]
        public bool HasWebsiteUrl => QuickDnsSwitcher.Services.ProfileValidator.IsValidWebsiteUrl(WebsiteUrl);

        [JsonIgnore]
        public string TestTooltip =>
            string.IsNullOrWhiteSpace(ResolvedSampleIp)
                ? TestStatusText
                : $"{TestStatusText}\nОтвет DNS: {ResolvedSampleIp}";

        public DnsProfile Clone()
        {
            return new DnsProfile
            {
                Id = Id,
                Name = Name,
                Description = Description,
                Category = Category,
                PrimaryIpv4 = PrimaryIpv4,
                SecondaryIpv4 = SecondaryIpv4,
                PrimaryIpv6 = PrimaryIpv6,
                SecondaryIpv6 = SecondaryIpv6,
                DohUrl = DohUrl,
                DotHost = DotHost,
                ResolveHost = ResolveHost,
                PreferDoH = PreferDoH,
                Tags = new List<string>(Tags),
                WebsiteUrl = WebsiteUrl,
                IsCustom = IsCustom,
                IsFavorite = IsFavorite
            };
        }

        public override string ToString() => Name;

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }
}
