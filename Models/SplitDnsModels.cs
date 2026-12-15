using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace QuickDnsSwitcher.Models
{
    public enum SplitUpstreamMode
    {
        AutoPool,
        SingleProfile
    }

    public class SplitDnsSettings
    {
        public bool Enabled { get; set; }
        public SplitUpstreamMode UpstreamMode { get; set; } = SplitUpstreamMode.AutoPool;
        public List<string> PoolProfileIds { get; set; } = new List<string>
        {
            "magic-dns",
            "pereval-top",
            "malw-link"
        };
        public string? SingleProfileId { get; set; } = "magic-dns";
        public List<string> EnabledServiceIds { get; set; } = new List<string>
        {
            "chatgpt",
            "claude"
        };
        public List<string> CustomDomains { get; set; } = new List<string>();
        public bool SuppressIpv6AndHttpsRecords { get; set; } = true;
        public bool VerifyTcp443Liveness { get; set; } = true;
        public bool PreferSubstitutedOverPassthrough { get; set; } = true;
        public bool TakeOverConflictingWebRules { get; set; } = true;
    }

    public class ServiceGroup
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ProbeDomain { get; set; } = string.Empty;
        public bool IsDpiBypassService { get; set; }
        public List<string> Domains { get; set; } = new List<string>();
    }

    public enum RelayVerdict
    {
        Substituted,
        Passthrough,
        Unknown,
        Rejected
    }

    public sealed record RelayQueryLogEntry(
        DateTime Timestamp,
        string Domain,
        ushort QType,
        string ResultSummary,
        string ProviderName,
        RelayVerdict Verdict,
        int LatencyMs);

    public sealed record ServiceDiagnosticResult(
        string ServiceId,
        string ServiceName,
        string ProbeDomain,
        bool Success,
        string StatusText,
        string DetailText,
        DnsTestState State);

    public class ServiceGroupItem : INotifyPropertyChanged
    {
        private bool _isEnabled;
        private string _diagStatusText = "—";
        private string _diagTooltip = string.Empty;
        private DnsTestState _diagState = DnsTestState.Unknown;
        private bool _hasForeignConflict;
        private string _foreignConflictNote = string.Empty;

        public ServiceGroup Group { get; }

        public ServiceGroupItem(ServiceGroup group, bool isEnabled)
        {
            Group = group;
            _isEnabled = isEnabled;
        }

        public string Id => Group.Id;
        public string Name => Group.Name;
        public string Description => Group.Description;
        public string ProbeDomain => Group.ProbeDomain;
        public IReadOnlyList<string> Domains => Group.Domains;

        public string DomainsPreview
        {
            get
            {
                var apex = Group.Domains
                    .Where(d => !d.StartsWith(".", StringComparison.Ordinal))
                    .Take(3)
                    .ToList();
                return apex.Count > 0 ? string.Join(", ", apex) : Group.ProbeDomain;
            }
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set => SetField(ref _isEnabled, value);
        }

        public string DiagStatusText
        {
            get => _diagStatusText;
            set => SetField(ref _diagStatusText, value);
        }

        public string DiagTooltip
        {
            get => _diagTooltip;
            set => SetField(ref _diagTooltip, value);
        }

        public DnsTestState DiagState
        {
            get => _diagState;
            set => SetField(ref _diagState, value);
        }

        public bool HasForeignConflict
        {
            get => _hasForeignConflict;
            set => SetField(ref _hasForeignConflict, value);
        }

        public string ForeignConflictNote
        {
            get => _foreignConflictNote;
            set => SetField(ref _foreignConflictNote, value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }

    public class PoolProviderItem : INotifyPropertyChanged
    {
        private bool _isInPool;
        private string _healthText = string.Empty;

        public DnsProfile Profile { get; }

        public PoolProviderItem(DnsProfile profile, bool isInPool)
        {
            Profile = profile;
            _isInPool = isInPool;
        }

        public string Id => Profile.Id;
        public string Name => Profile.Name;

        public bool IsInPool
        {
            get => _isInPool;
            set => SetField(ref _isInPool, value);
        }

        public string HealthText
        {
            get => _healthText;
            set
            {
                if (SetField(ref _healthText, value))
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasHealthText)));
                }
            }
        }

        public bool HasHealthText => !string.IsNullOrWhiteSpace(HealthText);

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
