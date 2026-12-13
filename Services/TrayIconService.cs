using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using QuickDnsSwitcher.Models;

namespace QuickDnsSwitcher.Services
{
    public enum TrayBadgeState
    {
        Dhcp,
        Public,
        SmartAi
    }

    public sealed class TrayIconService : IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly Font _boldMenuFont = new Font("Segoe UI", 9F, FontStyle.Bold);
        private Icon? _currentIcon;
        private bool _disposed;

        public event Action? ShowWindowRequested;
        public event Action<DnsProfile>? ApplyProfileRequested;
        public event Action? ToggleSplitDnsRequested;
        public event Action? ToggleZapretRequested;
        public event Action? ToggleTelegramProxyRequested;
        public event Action<string>? SwitchZapretStrategyRequested;
        public event Action? ResetDhcpRequested;
        public event Action? FlushDnsRequested;
        public event Action? ExitRequested;

        public TrayIconService()
        {
            _menu = new ContextMenuStrip
            {
                Renderer = new MonochromeMenuRenderer(),
                ShowImageMargin = false
            };

            _notifyIcon = new NotifyIcon
            {
                Text = "QuickDnsSwitcher",
                ContextMenuStrip = _menu,
                Visible = true
            };

            _notifyIcon.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ShowWindowRequested?.Invoke();
                }
            };
            _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();

            UpdateIcon(TrayBadgeState.Dhcp);
        }

        public void RebuildMenu(
            IReadOnlyList<DnsProfile> profiles,
            string activeStatusText,
            TrayBadgeState badgeState,
            bool isSplitDnsActive = false,
            int splitServiceCount = 0,
            bool isZapretInstalled = false,
            bool isZapretActive = false,
            string? zapretStrategyName = null,
            IReadOnlyList<ZapretStrategyInfo>? zapretStrategies = null,
            bool isTelegramProxyActive = false,
            int telegramProxyPort = 1443)
        {
            if (_disposed)
            {
                return;
            }

            UpdateIcon(badgeState);
            _notifyIcon.Text = TruncateTrayText($"QuickDnsSwitcher — {activeStatusText}");

            DisposeMenuItems(_menu.Items);

            var header = new ToolStripMenuItem(activeStatusText)
            {
                Enabled = false,
                Font = _boldMenuFont
            };
            _menu.Items.Add(header);
            _menu.Items.Add(new ToolStripSeparator());

            string splitLabel = isSplitDnsActive
                ? $"● Split-DNS: Вкл ({splitServiceCount}) — отключить"
                : $"Split-DNS: Выкл ({splitServiceCount}) — включить";
            var splitItem = new ToolStripMenuItem(splitLabel)
            {
                Checked = isSplitDnsActive
            };
            splitItem.Click += (_, _) => ToggleSplitDnsRequested?.Invoke();
            _menu.Items.Add(splitItem);

            if (isZapretInstalled)
            {
                string stratSuffix = string.IsNullOrWhiteSpace(zapretStrategyName) ? "" : $" · {zapretStrategyName}";
                string zapretLabel = isZapretActive
                    ? $"● Zapret: Вкл{stratSuffix} — остановить"
                    : $"Zapret: Выкл{stratSuffix} — запустить";
                var zapretToggleItem = new ToolStripMenuItem(zapretLabel)
                {
                    Checked = isZapretActive
                };
                zapretToggleItem.Click += (_, _) => ToggleZapretRequested?.Invoke();
                _menu.Items.Add(zapretToggleItem);

                if (zapretStrategies != null && zapretStrategies.Count > 0)
                {
                    var stratSubmenu = new ToolStripMenuItem("Zapret стратегии");
                    foreach (var s in zapretStrategies)
                    {
                        bool isCurrent = string.Equals(s.DisplayName, zapretStrategyName, StringComparison.OrdinalIgnoreCase);
                        var item = new ToolStripMenuItem(isCurrent ? $"● {s.DisplayName}" : s.DisplayName)
                        {
                            Checked = isCurrent
                        };
                        string capturedFile = s.FileName;
                        item.Click += (_, _) => SwitchZapretStrategyRequested?.Invoke(capturedFile);
                        stratSubmenu.DropDownItems.Add(item);
                    }
                    _menu.Items.Add(stratSubmenu);
                }
            }

            string tgLabel = isTelegramProxyActive
                ? $"● Telegram Proxy: Вкл (:{telegramProxyPort}) — отключить"
                : $"Telegram Proxy: Выкл (:{telegramProxyPort}) — включить";
            var tgItem = new ToolStripMenuItem(tgLabel)
            {
                Checked = isTelegramProxyActive
            };
            tgItem.Click += (_, _) => ToggleTelegramProxyRequested?.Invoke();
            _menu.Items.Add(tgItem);

            _menu.Items.Add(new ToolStripSeparator());

            AddCategorySubmenu("Избранное", profiles.Where(p => p.IsFavorite));
            AddCategorySubmenu("Smart DNS", profiles.Where(p => p.Category == DnsCategory.SmartAi));
            AddCategorySubmenu("Публичные", profiles.Where(p => p.Category == DnsCategory.Public));
            AddCategorySubmenu("AdBlock", profiles.Where(p => p.Category == DnsCategory.PrivacyAdBlock));

            var customList = profiles.Where(p => p.IsCustom).ToList();
            if (customList.Count > 0)
            {
                AddCategorySubmenu("Мои профили", customList);
            }

            _menu.Items.Add(new ToolStripSeparator());

            var resetItem = new ToolStripMenuItem("Сбросить (DHCP)");
            resetItem.Click += (_, _) => ResetDhcpRequested?.Invoke();
            _menu.Items.Add(resetItem);

            var flushItem = new ToolStripMenuItem("Очистить кэш");
            flushItem.Click += (_, _) => FlushDnsRequested?.Invoke();
            _menu.Items.Add(flushItem);

            _menu.Items.Add(new ToolStripSeparator());

            var showItem = new ToolStripMenuItem("Открыть")
            {
                Font = _boldMenuFont
            };
            showItem.Click += (_, _) => ShowWindowRequested?.Invoke();
            _menu.Items.Add(showItem);

            var exitItem = new ToolStripMenuItem("Выход");
            exitItem.Click += (_, _) => ExitRequested?.Invoke();
            _menu.Items.Add(exitItem);
        }

        private static void DisposeMenuItems(ToolStripItemCollection items)
        {
            var snapshot = items.Cast<ToolStripItem>().ToList();
            items.Clear();

            foreach (var item in snapshot)
            {
                if (item is ToolStripDropDownItem dropDown && dropDown.HasDropDownItems)
                {
                    DisposeMenuItems(dropDown.DropDownItems);
                }
                item.Dispose();
            }
        }

        public void ShowNotification(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
        {
            if (!_disposed)
            {
                _notifyIcon.ShowBalloonTip(2500, title, message, icon);
            }
        }

        private void AddCategorySubmenu(string title, IEnumerable<DnsProfile> items)
        {
            var list = items.ToList();
            if (list.Count == 0)
            {
                return;
            }

            var parent = new ToolStripMenuItem(title);
            foreach (var profile in list)
            {
                string label = profile.IsActive
                    ? $"● {profile.Name} ({profile.PrimaryIpv4})"
                    : $"{profile.Name} ({profile.PrimaryIpv4})";

                var item = new ToolStripMenuItem(label)
                {
                    Checked = profile.IsActive
                };
                var captured = profile;
                item.Click += (_, _) => ApplyProfileRequested?.Invoke(captured);
                parent.DropDownItems.Add(item);
            }
            _menu.Items.Add(parent);
        }

        private void UpdateIcon(TrayBadgeState state)
        {
            Color ringColor = state switch
            {
                TrayBadgeState.Dhcp => Color.FromArgb(115, 115, 115),
                _ => Color.FromArgb(212, 212, 212)
            };

            Color dotColor = state switch
            {
                TrayBadgeState.SmartAi => Color.FromArgb(74, 222, 128),
                TrayBadgeState.Public => Color.FromArgb(229, 229, 229),
                _ => Color.FromArgb(102, 102, 102)
            };

            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using var bgBrush = new SolidBrush(Color.FromArgb(22, 22, 22));
                g.FillEllipse(bgBrush, 1, 1, 30, 30);

                using var ringPen = new Pen(ringColor, 2.2f);
                g.DrawEllipse(ringPen, 2.5f, 2.5f, 27, 27);

                using var glyphPen = new Pen(Color.FromArgb(230, 230, 230), 1.5f);
                g.DrawEllipse(glyphPen, 8, 8, 16, 16);
                g.DrawEllipse(glyphPen, 12, 8, 8, 16);
                g.DrawLine(glyphPen, 8, 16, 24, 16);

                using var dotBrush = new SolidBrush(dotColor);
                g.FillEllipse(dotBrush, 21, 21, 8, 8);
            }

            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var cloned = Icon.FromHandle(hIcon);
                var newIcon = (Icon)cloned.Clone();
                var oldIcon = _currentIcon;
                _currentIcon = newIcon;
                _notifyIcon.Icon = newIcon;
                oldIcon?.Dispose();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private static string TruncateTrayText(string text)
        {
            return text.Length <= 63 ? text : text.Substring(0, 60) + "...";
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            DisposeMenuItems(_menu.Items);
            _menu.Dispose();
            _boldMenuFont.Dispose();
            _currentIcon?.Dispose();
            _currentIcon = null;
        }

        private sealed class MonochromeMenuRenderer : ToolStripProfessionalRenderer
        {
            public MonochromeMenuRenderer() : base(new MonochromeColorTable()) { }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled
                    ? Color.FromArgb(234, 234, 234)
                    : Color.FromArgb(138, 138, 138);
                base.OnRenderItemText(e);
            }
        }

        private sealed class MonochromeColorTable : ProfessionalColorTable
        {
            public override Color MenuStripGradientBegin => Color.FromArgb(24, 24, 24);
            public override Color MenuStripGradientEnd => Color.FromArgb(24, 24, 24);
            public override Color ToolStripDropDownBackground => Color.FromArgb(24, 24, 24);
            public override Color MenuBorder => Color.FromArgb(48, 48, 48);
            public override Color MenuItemBorder => Color.FromArgb(68, 68, 68);
            public override Color MenuItemSelected => Color.FromArgb(38, 38, 38);
            public override Color MenuItemSelectedGradientBegin => Color.FromArgb(38, 38, 38);
            public override Color MenuItemSelectedGradientEnd => Color.FromArgb(38, 38, 38);
            public override Color SeparatorDark => Color.FromArgb(42, 42, 42);
            public override Color SeparatorLight => Color.FromArgb(42, 42, 42);
            public override Color ImageMarginGradientBegin => Color.FromArgb(24, 24, 24);
            public override Color ImageMarginGradientMiddle => Color.FromArgb(24, 24, 24);
            public override Color ImageMarginGradientEnd => Color.FromArgb(24, 24, 24);
        }
    }
}
