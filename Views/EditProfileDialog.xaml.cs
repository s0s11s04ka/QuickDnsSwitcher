using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using QuickDnsSwitcher.Helpers;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Views
{
    public partial class EditProfileDialog : Window
    {
        private readonly DnsProfile? _existing;

        public DnsProfile? ResultProfile { get; private set; }

        public EditProfileDialog(DnsProfile? existing = null)
        {
            InitializeComponent();
            DarkTitleBarHelper.ApplyDarkTitleBar(this);
            _existing = existing;

            if (_existing != null)
            {
                TitleHeader.Text = "Редактировать DNS профиль";
                NameBox.Text = _existing.Name;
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
            string name = NameBox.Text.Trim();
            string v4Primary = PrimaryIpv4Box.Text.Trim();
            string v4Secondary = SecondaryIpv4Box.Text.Trim();
            string v6Primary = PrimaryIpv6Box.Text.Trim();
            string v6Secondary = SecondaryIpv6Box.Text.Trim();
            string doh = DohUrlBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                ShowError("Введите название профиля.");
                return;
            }

            if (!IsValidIp(v4Primary, AddressFamily.InterNetwork))
            {
                ShowError("Введите корректный основной IPv4-адрес (например, 1.1.1.1).");
                return;
            }

            if (!string.IsNullOrWhiteSpace(v4Secondary) && !IsValidIp(v4Secondary, AddressFamily.InterNetwork))
            {
                ShowError("Некорректный резервный IPv4-адрес.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(v6Primary) && !IsValidIp(v6Primary, AddressFamily.InterNetworkV6))
            {
                ShowError("Некорректный основной IPv6-адрес.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(v6Secondary) && !IsValidIp(v6Secondary, AddressFamily.InterNetworkV6))
            {
                ShowError("Некорректный резервный IPv6-адрес.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(doh) &&
                (!Uri.TryCreate(doh, UriKind.Absolute, out var dohUri) || dohUri.Scheme != Uri.UriSchemeHttps))
            {
                ShowError("DoH URL должен начинаться с https://.");
                return;
            }

            var category = DnsCategory.Custom;
            if (CategoryBox.SelectedItem is ComboBoxItem selected &&
                Enum.TryParse<DnsCategory>(selected.Tag?.ToString(), out var parsed))
            {
                category = parsed;
            }

            ResultProfile = new DnsProfile
            {
                Id = _existing?.Id ?? $"custom-{Guid.NewGuid():N}",
                Name = name,
                Category = category,
                PrimaryIpv4 = v4Primary,
                SecondaryIpv4 = v4Secondary,
                PrimaryIpv6 = v6Primary,
                SecondaryIpv6 = v6Secondary,
                DohUrl = doh,
                DotHost = DotHostBox.Text.Trim(),
                ResolveHost = ResolveHostBox.Text.Trim(),
                PreferDoH = PreferDohCheck.IsChecked == true,
                Description = string.IsNullOrWhiteSpace(DescriptionBox.Text)
                    ? "Пользовательский DNS-профиль."
                    : DescriptionBox.Text.Trim(),
                Tags = _existing?.Tags ?? new List<string> { "Свой" },
                IsCustom = true,
                IsFavorite = _existing?.IsFavorite ?? true
            };

            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private static bool IsValidIp(string input, AddressFamily family)
        {
            return IPAddress.TryParse(input, out var ip) && ip.AddressFamily == family;
        }

        private void ShowError(string msg)
        {
            ErrorText.Text = msg;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
