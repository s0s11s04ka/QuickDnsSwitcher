using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using QuickDnsSwitcher.Helpers;
using QuickDnsSwitcher.Models;
using QuickDnsSwitcher.Services;

namespace QuickDnsSwitcher.Views
{
    public partial class EditProfileDialog : Window
    {
        private readonly DnsProfile? _existing;
        private readonly bool _isClone;

        public DnsProfile? ResultProfile { get; private set; }

        public EditProfileDialog(DnsProfile? existing = null, bool isClone = false)
        {
            InitializeComponent();
            DarkTitleBarHelper.ApplyDarkTitleBar(this);
            _existing = existing;
            _isClone = isClone;

            if (_existing != null)
            {
                TitleHeader.Text = _isClone ? "Клонировать DNS профиль" : "Редактировать DNS профиль";
                NameBox.Text = _isClone ? $"{_existing.Name} (Копия)" : _existing.Name;
                PrimaryIpv4Box.Text = _existing.PrimaryIpv4;
                SecondaryIpv4Box.Text = _existing.SecondaryIpv4;
                PrimaryIpv6Box.Text = _existing.PrimaryIpv6;
                SecondaryIpv6Box.Text = _existing.SecondaryIpv6;
                DohUrlBox.Text = _existing.DohUrl;
                DotHostBox.Text = _existing.DotHost;
                ResolveHostBox.Text = _existing.ResolveHost;
                PreferDohCheck.IsChecked = _existing.PreferDoH;
                DescriptionBox.Text = _existing.Description;

                string tag = _existing.Category.ToString();
                foreach (ComboBoxItem item in CategoryBox.Items)
                {
                    if (item.Tag?.ToString() == tag)
                    {
                        CategoryBox.SelectedItem = item;
                        break;
                    }
                }
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var category = DnsCategory.Custom;
            if (CategoryBox.SelectedItem is ComboBoxItem selected &&
                Enum.TryParse<DnsCategory>(selected.Tag?.ToString(), out var parsed))
            {
                category = parsed;
            }

            var candidate = new DnsProfile
            {
                Id = (_existing == null || _isClone) ? $"custom-{Guid.NewGuid():N}" : _existing.Id,
                Name = NameBox.Text,
                Category = category,
                PrimaryIpv4 = PrimaryIpv4Box.Text,
                SecondaryIpv4 = SecondaryIpv4Box.Text,
                PrimaryIpv6 = PrimaryIpv6Box.Text,
                SecondaryIpv6 = SecondaryIpv6Box.Text,
                DohUrl = DohUrlBox.Text,
                DotHost = DotHostBox.Text,
                ResolveHost = ResolveHostBox.Text,
                PreferDoH = PreferDohCheck.IsChecked == true,
                Description = DescriptionBox.Text,
                Tags = _existing?.Tags ?? new List<string> { "Свой" },
                WebsiteUrl = _existing?.WebsiteUrl ?? string.Empty,
                IsCustom = true,
                IsFavorite = _isClone ? true : (_existing?.IsFavorite ?? true)
            };

            if (!ProfileValidator.ValidateAndNormalizeProfile(candidate, out string error))
            {
                ShowError(error);
                return;
            }

            ResultProfile = candidate;
            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void ShowError(string msg)
        {
            ErrorText.Text = msg;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
