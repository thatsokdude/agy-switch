using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AntigravitySwitcher.Core;
using AntigravitySwitcher.Models;

namespace AntigravitySwitcher.UI
{
    /// <summary>
    /// Native Windows system tray icon:
    /// - Shows live remaining quota percentage (when enabled & available) OR the embedded iOS glass cat-paw app icon
    /// - Right-click menu supports 1-click Smart Switch ("Best Quota") and direct switching across Antigravity, Codex, and Qoder
    /// </summary>
    public sealed class TrayIconHelper : IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private readonly NotifyIcon _notifyIcon;
        private readonly Action _onOpenWindow;
        private readonly Action<string> _onQuickSwitch;
        private readonly Action _onRefresh;
        private readonly Action _onOpenSettings;
        private readonly Action _onQuit;
        private readonly Icon _baseAppIcon;

        private Icon _currentDynamicIcon;
        private bool _disposed;

        public TrayIconHelper(
            Action onOpenWindow,
            Action<string> onQuickSwitch,
            Action onRefresh,
            Action onOpenSettings,
            Action onQuit)
        {
            _onOpenWindow = onOpenWindow;
            _onQuickSwitch = onQuickSwitch;
            _onRefresh = onRefresh;
            _onOpenSettings = onOpenSettings;
            _onQuit = onQuit;
            _baseAppIcon = TryExtractAppIcon();

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Text = "AGY Switch v" + UpdateChecker.CurrentVersion;
            _notifyIcon.Visible = true;
            _notifyIcon.MouseClick += OnMouseClick;
            _notifyIcon.MouseDoubleClick += delegate { if (_onOpenWindow != null) _onOpenWindow(); };

            UpdateIcon(null, false);
        }

        private void OnMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_onOpenWindow != null) _onOpenWindow();
            }
        }

        public void Update(SwitcherSnapshot snapshot)
        {
            if (_disposed || snapshot == null) return;

            int? activePct = null;
            string activeEmail = string.Empty;

            if (snapshot.Accounts != null)
            {
                foreach (AccountRowView row in snapshot.Accounts)
                {
                    if (row.IsActive)
                    {
                        activeEmail = row.Profile.Email;
                        if (row.Usage != null && (row.Usage.Status == "ok" || row.Usage.Status == "stale"))
                        {
                            activePct = row.Usage.GetPreferredPercent(snapshot.Settings.StatusBarUsageWindow);
                        }
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(activeEmail) && snapshot.Environment != null && snapshot.Environment.ActiveDesktopCredentialFound)
            {
                activeEmail = snapshot.Environment.ActiveDesktopEmail;
            }

            bool showPct = snapshot.Settings != null && snapshot.Settings.ShowTrayPercentage && activePct.HasValue;
            bool isWarn = showPct && snapshot.Settings.LowUsageThresholdPercent > 0 && activePct.Value <= snapshot.Settings.LowUsageThresholdPercent;
            UpdateIcon(showPct ? activePct : null, isWarn);

            string tip = "AGY Switch v" + UpdateChecker.CurrentVersion;
            if (!string.IsNullOrEmpty(activeEmail))
            {
                tip = activePct.HasValue
                    ? string.Format("{0}: {1} ({2}%)", snapshot.ActiveProviderShortName, activeEmail, activePct.Value)
                    : string.Format("{0}: {1}", snapshot.ActiveProviderShortName, activeEmail);
            }
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _notifyIcon.Text = tip;

            RebuildContextMenu(snapshot);
        }

        public void ShowNotification(string title, string message)
        {
            if (_disposed) return;
            try { _notifyIcon.ShowBalloonTip(5000, title, message, ToolTipIcon.Info); } catch { }
        }

        private void RebuildContextMenu(SwitcherSnapshot snapshot)
        {
            ContextMenuStrip oldMenu = _notifyIcon.ContextMenuStrip;
            ContextMenuStrip menu = new ContextMenuStrip();

            ToolStripMenuItem openItem = new ToolStripMenuItem("Open AGY Switch");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { if (_onOpenWindow != null) _onOpenWindow(); };
            menu.Items.Add(openItem);

            // Smart Switch shortcut when a non-active account in the current provider has highest quota
            AccountRowView bestRow = FindBestNonActive(snapshot);
            if (bestRow != null)
            {
                string bestId = bestRow.Profile.Id;
                int? bestPct = bestRow.Usage.GetPreferredPercent(snapshot.Settings.StatusBarUsageWindow);
                string smartText = string.Format("Smart Switch: {0} ({1}%)", bestRow.Profile.GetPreferredTitle(), bestPct.HasValue ? bestPct.Value : 0);
                ToolStripMenuItem smartItem = new ToolStripMenuItem(smartText);
                smartItem.Enabled = !snapshot.IsBusy;
                smartItem.Click += delegate { if (_onQuickSwitch != null) _onQuickSwitch(bestId); };
                menu.Items.Add(smartItem);
            }

            // Group quick-switch items by provider (Antigravity, Codex, Qoder)
            if (snapshot.Providers != null && snapshot.AllAccounts != null && snapshot.AllAccounts.Count > 0)
            {
                foreach (ProviderSummaryItem prov in snapshot.Providers)
                {
                    List<AccountRowView> provAccounts = snapshot.AllAccounts
                        .Where(a => string.Equals(a.Profile.ProviderId, prov.Id, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (provAccounts.Count == 0) continue;

                    menu.Items.Add(new ToolStripSeparator());
                    ToolStripMenuItem header = new ToolStripMenuItem(prov.DisplayName);
                    header.Enabled = false;
                    menu.Items.Add(header);

                    foreach (AccountRowView row in provAccounts)
                    {
                        string acctId = row.Profile.Id;
                        string label = string.IsNullOrWhiteSpace(row.Profile.Note)
                            ? row.Profile.Email
                            : (row.Profile.Note + " (" + row.Profile.Email + ")");
                        int? pct = (row.Usage != null && (row.Usage.Status == "ok" || row.Usage.Status == "stale"))
                            ? row.Usage.GetPreferredPercent(snapshot.Settings.StatusBarUsageWindow)
                            : null;
                        if (pct.HasValue) label += "  —  " + pct.Value + "%";

                        ToolStripMenuItem item = new ToolStripMenuItem(label);
                        item.Checked = row.IsActive;
                        item.Enabled = !snapshot.IsBusy && !row.IsActive;
                        item.Click += delegate { if (_onQuickSwitch != null) _onQuickSwitch(acctId); };
                        menu.Items.Add(item);
                    }
                }
            }

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem refreshItem = new ToolStripMenuItem("Refresh Quota");
            refreshItem.Enabled = !snapshot.IsBusy;
            refreshItem.Click += delegate { if (_onRefresh != null) _onRefresh(); };
            menu.Items.Add(refreshItem);

            ToolStripMenuItem settingsItem = new ToolStripMenuItem("Settings");
            settingsItem.Click += delegate { if (_onOpenSettings != null) _onOpenSettings(); };
            menu.Items.Add(settingsItem);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem quitItem = new ToolStripMenuItem("Quit");
            quitItem.Click += delegate { if (_onQuit != null) _onQuit(); };
            menu.Items.Add(quitItem);

            _notifyIcon.ContextMenuStrip = menu;
            if (oldMenu != null)
            {
                try { oldMenu.Dispose(); } catch { }
            }
        }

        private static AccountRowView FindBestNonActive(SwitcherSnapshot snapshot)
        {
            if (snapshot == null || snapshot.Accounts == null || snapshot.Accounts.Count < 2) return null;
            string prefWindow = snapshot.Settings != null ? snapshot.Settings.StatusBarUsageWindow : "fiveHour";

            AccountRowView best = null;
            int bestPct = 0;
            foreach (AccountRowView row in snapshot.Accounts)
            {
                if (row.IsActive) continue;
                if (row.Usage == null || (row.Usage.Status != "ok" && row.Usage.Status != "stale")) continue;
                int? pct = row.Usage.GetPreferredPercent(prefWindow);
                if (pct.HasValue && pct.Value > bestPct)
                {
                    bestPct = pct.Value;
                    best = row;
                }
            }
            return best;
        }

        private void UpdateIcon(int? percent, bool isWarning)
        {
            if (!percent.HasValue && _baseAppIcon != null)
            {
                Icon prev = _currentDynamicIcon;
                _currentDynamicIcon = null;
                _notifyIcon.Icon = _baseAppIcon;
                if (prev != null) { try { prev.Dispose(); } catch { } }
                return;
            }

            bool darkTaskbar = ThemePalette.IsSystemTaskbarDark();
            Icon next = RenderPercentageIcon(percent ?? 0, isWarning, darkTaskbar);
            Icon old = _currentDynamicIcon;
            _currentDynamicIcon = next;
            _notifyIcon.Icon = next;
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        private static Icon TryExtractAppIcon()
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                return Icon.ExtractAssociatedIcon(exe);
            }
            catch { return null; }
        }

        private static Icon RenderPercentageIcon(int percent, bool isWarning, bool darkTaskbar)
        {
            const int size = 32;
            using (Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                Color fg = isWarning
                    ? (darkTaskbar ? Color.FromArgb(255, 183, 77) : Color.FromArgb(178, 89, 0))
                    : (darkTaskbar ? Color.White : Color.FromArgb(26, 26, 26));
                Color border = isWarning
                    ? fg
                    : (darkTaskbar ? Color.FromArgb(96, 205, 255) : Color.FromArgb(0, 103, 192));
                Color bg = darkTaskbar ? Color.FromArgb(220, 32, 36, 44) : Color.FromArgb(240, 255, 255, 255);

                using (GraphicsPath pill = RoundedRect(new RectangleF(1.5f, 2.5f, size - 3f, size - 5f), 7f))
                using (SolidBrush bgBrush = new SolidBrush(bg))
                using (Pen borderPen = new Pen(border, 2.0f))
                {
                    g.FillPath(bgBrush, pill);
                    g.DrawPath(borderPen, pill);
                }

                string text = percent >= 100 ? "99" : Math.Max(0, percent).ToString();
                using (Font font = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush textBrush = new SolidBrush(fg))
                using (StringFormat fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawString(text, font, textBrush, new RectangleF(0, 1, size, size), fmt);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally { DestroyIcon(hIcon); }
            }
        }

        private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _notifyIcon.Visible = false;
                if (_notifyIcon.ContextMenuStrip != null) _notifyIcon.ContextMenuStrip.Dispose();
                _notifyIcon.Dispose();
            }
            catch { }
            if (_currentDynamicIcon != null) { try { _currentDynamicIcon.Dispose(); } catch { } }
            if (_baseAppIcon != null) { try { _baseAppIcon.Dispose(); } catch { } }
        }
    }
}
