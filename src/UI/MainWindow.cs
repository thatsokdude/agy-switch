using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using AntigravitySwitcher.Core;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Providers;

namespace AntigravitySwitcher.UI
{
    /// <summary>
    /// Compact 420px Windows 11 Fluent WPF UI modeled directly after Codex-Account-Switcher,
    /// extended cleanly with a 3-way Desktop App segmented switcher (Antigravity · Codex · Qoder)
    /// and the embedded iOS Liquid Glass cat-paw icon.
    /// </summary>
    public sealed class MainWindow : Window
    {
        private const string DragAccountFormat = "AGYSwitch.AccountId";

        private enum PageKind
        {
            Accounts,
            Settings,
            EditNote,
            ConfirmSwitch,
            ConfirmRemove
        }

        private readonly SwitcherController _controller;
        private readonly TrayIconHelper _tray;
        private readonly ScrollViewer _scrollViewer;
        private readonly StackPanel _rootHost;
        private readonly DispatcherTimer _periodicRefreshTimer;
        private readonly BitmapImage _embeddedLogo;

        private ThemePalette _palette;
        private PageKind _page = PageKind.Accounts;
        private bool _manageMode;
        private AccountRowView _targetAccount;
        private string _localError = string.Empty;
        private bool _closingForExit;
        private bool _isDragging;
        private Point _dragStartPoint;
        private string _dragAccountId;

        public MainWindow(SwitcherController controller, TrayIconHelper tray)
        {
            _controller = controller;
            _tray = tray;
            _palette = ThemePalette.Resolve(_controller.Settings.Theme);
            _embeddedLogo = TryLoadEmbeddedLogo();

            Title = "AGY Switch";
            Width = 420;
            SizeToContent = SizeToContent.Height;
            MaxHeight = Math.Max(500, SystemParameters.WorkArea.Height - 24);
            ResizeMode = ResizeMode.CanMinimize;
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;
            Background = _palette.Surface;
            Foreground = _palette.Ink;

            TryLoadWindowIcon();

            _rootHost = new StackPanel();
            _scrollViewer = new ScrollViewer();
            _scrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _scrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _scrollViewer.Content = _rootHost;
            Content = _scrollViewer;

            SourceInitialized += delegate
            {
                ThemePalette.ApplyWindowTitleBarTheme(this, _palette.IsDark);
            };

            PreviewKeyDown += OnPreviewKeyDown;
            Closing += OnWindowClosing;
            IsVisibleChanged += OnIsVisibleChanged;

            _controller.StateChanged += OnControllerStateChanged;
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

            _periodicRefreshTimer = new DispatcherTimer();
            _periodicRefreshTimer.Interval = TimeSpan.FromMinutes(3);
            _periodicRefreshTimer.Tick += delegate
            {
                if (IsVisible && !_controller.GetSnapshot().IsBusy)
                {
                    TriggerUsageRefresh(false);
                }
            };
            _periodicRefreshTimer.Start();

            Render();
        }

        public void OpenWindow()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
            _controller.RefreshAllEnvironments();
            TriggerUsageRefresh(false);
        }

        public void OpenSettingsPage()
        {
            _page = PageKind.Settings;
            _manageMode = false;
            OpenWindow();
            Render();
        }

        public void TriggerQuickSwitchFromTray(string accountId)
        {
            SwitcherSnapshot snap = _controller.GetSnapshot();
            AccountRowView row = snap.AllAccounts.FirstOrDefault(a =>
                string.Equals(a.Profile.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (row == null) return;

            _controller.SelectProvider(row.Profile.ProviderId);

            if (snap.Settings.ConfirmBeforeSwitch)
            {
                _targetAccount = row;
                _page = PageKind.ConfirmSwitch;
                OpenWindow();
                Render();
            }
            else
            {
                ExecuteSwitchAsync(row.Profile.Id);
            }
        }

        public void TriggerUsageRefresh(bool force)
        {
            Task.Run(async delegate
            {
                try
                {
                    await _controller.RefreshUsageAllAsync(force, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }

        public void CloseForExit()
        {
            _closingForExit = true;
            _periodicRefreshTimer.Stop();
            _controller.StateChanged -= OnControllerStateChanged;
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            Close();
        }

        private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_closingForExit)
            {
                e.Cancel = true;
                Hide();
            }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                MaxHeight = Math.Max(500, SystemParameters.WorkArea.Height - 24);
                ThemePalette.ApplyWindowTitleBarTheme(this, _palette.IsDark);
                _controller.RefreshEnvironment();
                Render();
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (_page != PageKind.Accounts)
                {
                    Navigate(PageKind.Accounts);
                    e.Handled = true;
                }
                else if (_manageMode)
                {
                    _manageMode = false;
                    Render();
                    e.Handled = true;
                }
            }
        }

        private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    ApplyCurrentTheme();
                    Render();
                    _tray.Update(_controller.GetSnapshot());
                }));
            }
        }

        private void OnControllerStateChanged()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                ApplyCurrentTheme();
                SwitcherSnapshot snap = _controller.GetSnapshot();
                _tray.Update(snap);
                if (!_isDragging)
                {
                    Render(snap);
                }
            }));
        }

        private void ApplyCurrentTheme()
        {
            _palette = ThemePalette.Resolve(_controller.Settings.Theme);
            Background = _palette.Surface;
            Foreground = _palette.Ink;
            ThemePalette.ApplyWindowTitleBarTheme(this, _palette.IsDark);
        }

        private void Navigate(PageKind next)
        {
            _page = next;
            if (next != PageKind.Accounts) _manageMode = false;
            _localError = string.Empty;
            Render();
        }

        private void Render()
        {
            Render(_controller.GetSnapshot());
        }

        private void Render(SwitcherSnapshot snap)
        {
            double prevOffset = _scrollViewer.VerticalOffset;
            _rootHost.Children.Clear();

            string err = !string.IsNullOrWhiteSpace(_localError) ? _localError : snap.ErrorMessage;
            if (!string.IsNullOrWhiteSpace(err))
            {
                RenderBanner(err, true, delegate
                {
                    _localError = string.Empty;
                    _controller.DismissError();
                    Render();
                });
            }
            else if (!string.IsNullOrWhiteSpace(snap.StatusMessage))
            {
                RenderBanner(snap.StatusMessage, false, delegate
                {
                    _controller.DismissStatus();
                    Render();
                });
            }

            RenderHeader(snap);

            if (snap.IsBusy && !string.IsNullOrWhiteSpace(snap.BusyMessage))
            {
                Border busyBorder = new Border();
                busyBorder.Margin = new Thickness(20, 0, 20, 12);
                busyBorder.Padding = new Thickness(12, 8, 12, 8);
                busyBorder.CornerRadius = new CornerRadius(4);
                busyBorder.Background = _palette.Selected;
                busyBorder.BorderBrush = _palette.Accent;
                busyBorder.BorderThickness = new Thickness(1);

                StackPanel busyStack = new StackPanel();
                TextBlock busyText = MakeText(snap.BusyMessage, 12, _palette.Ink, true);
                busyText.TextWrapping = TextWrapping.Wrap;
                busyStack.Children.Add(busyText);

                if (snap.IsAddingAccount && !string.IsNullOrWhiteSpace(snap.PendingLoginUrl))
                {
                    StackPanel urlRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                    Button openLinkBtn = MakeSmallButton("\uE8A7", "Open Login Link", false, delegate
                    {
                        try { Process.Start(new ProcessStartInfo(snap.PendingLoginUrl) { UseShellExecute = true }); } catch { }
                    });
                    openLinkBtn.Margin = new Thickness(0, 0, 8, 0);
                    Button copyLinkBtn = MakeSmallButton("\uE8C8", "Copy URL", false, delegate
                    {
                        try { Clipboard.SetText(snap.PendingLoginUrl); } catch { }
                    });
                    urlRow.Children.Add(openLinkBtn);
                    urlRow.Children.Add(copyLinkBtn);
                    busyStack.Children.Add(urlRow);
                }

                busyBorder.Child = busyStack;
                _rootHost.Children.Add(busyBorder);
            }

            switch (_page)
            {
                case PageKind.Accounts:
                    RenderAccountsPage(snap);
                    break;
                case PageKind.Settings:
                    RenderSettingsPage(snap);
                    break;
                case PageKind.EditNote:
                    RenderEditNotePage(snap);
                    break;
                case PageKind.ConfirmSwitch:
                    RenderConfirmSwitchPage(snap);
                    break;
                case PageKind.ConfirmRemove:
                    RenderConfirmRemovePage(snap);
                    break;
            }

            _scrollViewer.ScrollToVerticalOffset(prevOffset);
        }

        private void RenderBanner(string message, bool isError, Action onDismiss)
        {
            Border bar = new Border();
            bar.Background = isError ? _palette.BannerBg : _palette.Selected;
            bar.Padding = new Thickness(16, 8, 12, 8);

            TextBlock txt = MakeText(message, 11.5, isError ? _palette.Warning : _palette.Ink, false);
            txt.TextWrapping = TextWrapping.Wrap;

            Button closeBtn = MakeIconOnlyButton("\uE711", "Dismiss", true, onDismiss);
            closeBtn.Margin = new Thickness(8, 0, 0, 0);

            bar.Child = MakePair(txt, closeBtn);
            _rootHost.Children.Add(bar);
            _rootHost.Children.Add(MakeRule());
        }

        private void RenderHeader(SwitcherSnapshot snap)
        {
            Grid header = new Grid();
            header.Margin = new Thickness(20, 14, 20, 12);
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (_page == PageKind.Accounts)
            {
                StackPanel brandRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                if (_embeddedLogo != null)
                {
                    Border iconHost = new Border();
                    iconHost.Width = 30;
                    iconHost.Height = 30;
                    iconHost.CornerRadius = new CornerRadius(7);
                    iconHost.ClipToBounds = true;
                    iconHost.Margin = new Thickness(0, 0, 10, 0);
                    iconHost.BorderBrush = _palette.Line;
                    iconHost.BorderThickness = new Thickness(1);
                    Image img = new Image();
                    img.Source = _embeddedLogo;
                    img.Stretch = Stretch.UniformToFill;
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    iconHost.Child = img;
                    brandRow.Children.Add(iconHost);
                }

                StackPanel titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                titleStack.Children.Add(MakeText("AGY Switch", 17.5, _palette.Ink, true));

                string sub = BuildProviderSubtitle(snap);
                TextBlock subtitle = MakeText(sub, 10.5, _palette.Muted, false);
                subtitle.Margin = new Thickness(0, 1, 0, 0);
                titleStack.Children.Add(subtitle);
                brandRow.Children.Add(titleStack);

                Grid.SetColumn(brandRow, 0);
                header.Children.Add(brandRow);

                StackPanel tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                if (snap.Accounts.Count > 0)
                {
                    Button manageBtn = MakeIconOnlyButton(
                        _manageMode ? "\uE73E" : "\uE70F",
                        _manageMode ? "Done managing" : "Manage accounts (reorder, notes, remove)",
                        !snap.IsBusy,
                        delegate
                        {
                            _manageMode = !_manageMode;
                            Render();
                        });
                    if (_manageMode)
                    {
                        manageBtn.Background = _palette.Selected;
                        manageBtn.BorderBrush = _palette.Accent;
                    }
                    manageBtn.Margin = new Thickness(0, 0, 6, 0);
                    tools.Children.Add(manageBtn);
                }

                Button refreshBtn = MakeIconOnlyButton("\uE72C", "Refresh quota & live login", !snap.IsBusy, delegate
                {
                    _controller.RefreshAllEnvironments();
                    TriggerUsageRefresh(true);
                });
                refreshBtn.Margin = new Thickness(0, 0, 6, 0);
                tools.Children.Add(refreshBtn);

                Button settingsBtn = MakeIconOnlyButton("\uE713", "Settings", true, delegate
                {
                    Navigate(PageKind.Settings);
                });
                tools.Children.Add(settingsBtn);

                Grid.SetColumn(tools, 1);
                header.Children.Add(tools);
            }
            else
            {
                StackPanel backRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                Button backBtn = MakeIconOnlyButton("\uE72B", "Back", true, delegate { Navigate(PageKind.Accounts); });
                backBtn.Margin = new Thickness(0, 0, 10, 0);
                backRow.Children.Add(backBtn);

                string pageTitle = _page == PageKind.Settings ? "Settings"
                    : _page == PageKind.EditNote ? "Edit Account Note"
                    : _page == PageKind.ConfirmSwitch ? "Switch Account"
                    : "Remove Account";
                backRow.Children.Add(MakeText(pageTitle, 17, _palette.Ink, true));
                Grid.SetColumn(backRow, 0);
                header.Children.Add(backRow);
            }

            _rootHost.Children.Add(header);
        }

        private static string BuildProviderSubtitle(SwitcherSnapshot snap)
        {
            if (!snap.Environment.DesktopAppInstalled)
            {
                return snap.ActiveProviderName + " not installed";
            }
            string ver = string.IsNullOrEmpty(snap.Environment.DesktopAppVersion)
                ? ""
                : (" v" + ShortVersion(snap.Environment.DesktopAppVersion));

            if (snap.ActiveProviderId == AntigravityUnifiedCredential.ProviderId)
            {
                return string.Format("Antigravity{0} · {1}", ver, snap.Environment.CliIsolatedFromDesktop ? "CLI Isolated" : "Desktop Unified");
            }
            return string.Format("{0}{1} · {2}", snap.ActiveProviderName, ver, snap.Environment.DesktopAppRunning ? "Running" : "Ready");
        }

        private static string ShortVersion(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return string.Empty;
            string[] parts = v.Trim().Split('.');
            if (parts.Length >= 3) return parts[0] + "." + parts[1] + "." + parts[2];
            return v.Trim();
        }

        private void RenderProviderTabs(SwitcherSnapshot snap)
        {
            Border bar = new Border();
            bar.Margin = new Thickness(20, 0, 20, 12);
            bar.Padding = new Thickness(3);
            bar.CornerRadius = new CornerRadius(6);
            bar.Background = _palette.ListSurface;
            bar.BorderBrush = _palette.Line;
            bar.BorderThickness = new Thickness(1);

            Grid tabs = new Grid();
            for (int i = 0; i < snap.Providers.Count; i++)
            {
                tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            for (int i = 0; i < snap.Providers.Count; i++)
            {
                ProviderSummaryItem item = snap.Providers[i];
                string provId = item.Id;
                bool selected = string.Equals(provId, snap.ActiveProviderId, StringComparison.OrdinalIgnoreCase);

                Button tab = new Button();
                tab.Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0);
                tab.Padding = new Thickness(6, 6, 6, 6);
                tab.Background = selected ? _palette.Selected : Brushes.Transparent;
                tab.BorderBrush = selected ? _palette.Accent : Brushes.Transparent;
                tab.BorderThickness = new Thickness(1);
                tab.Foreground = selected ? _palette.Ink : _palette.Muted;
                tab.Cursor = Cursors.Hand;
                tab.IsEnabled = !snap.IsBusy;
                tab.ToolTip = item.DesktopInstalled
                    ? (item.DisplayName + (string.IsNullOrEmpty(item.ActiveEmail) ? "" : (" (" + item.ActiveEmail + ")")))
                    : (item.DisplayName + " (not detected)");

                StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                sp.Children.Add(MakeText(item.ShortName, 12, selected ? _palette.Ink : _palette.Muted, selected));
                if (item.AccountCount > 0)
                {
                    Border countBadge = new Border();
                    countBadge.Margin = new Thickness(5, 0, 0, 0);
                    countBadge.Padding = new Thickness(5, 0, 5, 0);
                    countBadge.CornerRadius = new CornerRadius(8);
                    countBadge.Background = selected ? _palette.Accent : _palette.Track;
                    countBadge.Child = MakeText(item.AccountCount.ToString(), 9.5, selected ? _palette.AccentText : _palette.Muted, true);
                    sp.Children.Add(countBadge);
                }
                tab.Content = sp;

                ApplyFluentButtonTemplate(tab, false);
                tab.Click += delegate
                {
                    if (snap.IsBusy || selected) return;
                    _manageMode = false;
                    _controller.SelectProvider(provId);
                    TriggerUsageRefresh(false);
                };

                Grid.SetColumn(tab, i);
                tabs.Children.Add(tab);
            }

            bar.Child = tabs;
            _rootHost.Children.Add(bar);
        }

        private void RenderAccountsPage(SwitcherSnapshot snap)
        {
            RenderProviderTabs(snap);

            if (snap.Environment.SelfHostedInsideDesktopApp)
            {
                Border warn = new Border();
                warn.Margin = new Thickness(20, 0, 20, 12);
                warn.Padding = new Thickness(12, 9, 12, 9);
                warn.CornerRadius = new CornerRadius(4);
                warn.Background = _palette.BannerBg;
                warn.BorderBrush = _palette.Warning;
                warn.BorderThickness = new Thickness(1);
                TextBlock wt = MakeText(
                    string.Format("Running inside {0}. Launch AGY Switch directly from Windows Explorer to enable automatic Desktop App restarts.", snap.ActiveProviderName),
                    11, _palette.Warning, false);
                wt.TextWrapping = TextWrapping.Wrap;
                warn.Child = wt;
                _rootHost.Children.Add(warn);
            }

            // 1-click Register Current Account prompt when live Desktop login isn't in the vault yet
            if (!string.IsNullOrWhiteSpace(snap.UnregisteredLiveEmail))
            {
                Border regCard = new Border();
                regCard.Margin = new Thickness(20, 0, 20, 12);
                regCard.Padding = new Thickness(12, 10, 12, 10);
                regCard.CornerRadius = new CornerRadius(4);
                regCard.Background = _palette.ListSurface;
                regCard.BorderBrush = _palette.Accent;
                regCard.BorderThickness = new Thickness(1);

                StackPanel regStack = new StackPanel();
                TextBlock regHint = MakeText("Active in " + snap.ActiveProviderName + " (not saved yet):", 11, _palette.Muted, false);
                TextBlock regEmail = MakeText(snap.UnregisteredLiveEmail, 13, _palette.Ink, true);
                regEmail.Margin = new Thickness(0, 2, 0, 8);
                regStack.Children.Add(regHint);
                regStack.Children.Add(regEmail);

                Button regBtn = MakeActionButton("\uE74E", "Register Current Account", true, !snap.IsBusy, delegate
                {
                    ExecuteRegisterCurrentAsync();
                });
                regStack.Children.Add(regBtn);
                regCard.Child = regStack;
                _rootHost.Children.Add(regCard);
            }

            // Rounded account card (exact Codex-Account-Switcher card rhythm)
            Border card = new Border();
            card.Margin = new Thickness(20, 0, 20, 14);
            card.Background = _palette.ListSurface;
            card.BorderBrush = _palette.Line;
            card.BorderThickness = new Thickness(1);
            card.CornerRadius = new CornerRadius(4);

            StackPanel listPanel = new StackPanel();
            if (snap.Accounts.Count == 0)
            {
                StackPanel empty = new StackPanel { Margin = new Thickness(16, 22, 16, 22) };
                TextBlock emptyTitle = MakeText("No " + snap.ActiveProviderShortName + " accounts saved yet", 13, _palette.Ink, true);
                emptyTitle.HorizontalAlignment = HorizontalAlignment.Center;
                string emptyDesc = snap.ActiveProviderId == QoderDesktopProvider.ProviderId
                    ? "Register your current Qoder Desktop login above, or click '+ Add Account' to sign in through Qoder Desktop."
                    : "Register your current Desktop login above, or click '+ Add Account' to sign in via your browser without disturbing your active session.";
                TextBlock emptySub = MakeText(emptyDesc, 11.5, _palette.Muted, false);
                emptySub.TextWrapping = TextWrapping.Wrap;
                emptySub.TextAlignment = TextAlignment.Center;
                emptySub.Margin = new Thickness(0, 6, 0, 0);
                empty.Children.Add(emptyTitle);
                empty.Children.Add(emptySub);
                listPanel.Children.Add(empty);
            }
            else
            {
                for (int i = 0; i < snap.Accounts.Count; i++)
                {
                    if (i > 0) listPanel.Children.Add(MakeRule());
                    listPanel.Children.Add(BuildAccountRow(snap, snap.Accounts[i]));
                }
            }

            card.Child = listPanel;
            _rootHost.Children.Add(card);

            if (_manageMode && snap.Accounts.Count > 1)
            {
                TextBlock dragHint = MakeText("Drag \u2630 handles to reorder accounts. Click \u270E to add a note.", 11, _palette.Muted, false);
                dragHint.Margin = new Thickness(20, -6, 20, 12);
                _rootHost.Children.Add(dragHint);
            }

            // Footer: + Add Account + Launch Desktop App
            Grid footer = new Grid { Margin = new Thickness(20, 0, 20, 18) };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (snap.IsAddingAccount)
            {
                Button cancelBtn = MakeActionButton("\uE711", "Cancel Sign-In", false, true, delegate
                {
                    _controller.CancelAddAccount();
                });
                Grid.SetColumn(cancelBtn, 0);
                footer.Children.Add(cancelBtn);
            }
            else
            {
                Button addBtn = MakeActionButton("\uE710", "Add " + snap.ActiveProviderShortName + " Account", true, !snap.IsBusy, delegate
                {
                    ExecuteAddAccountAsync();
                });
                Grid.SetColumn(addBtn, 0);
                footer.Children.Add(addBtn);
            }

            if (snap.Environment.DesktopAppInstalled)
            {
                Button openDeskBtn = MakeIconOnlyButton(
                    "\uE8A7",
                    "Launch " + snap.ActiveProviderName,
                    !snap.IsBusy,
                    delegate
                    {
                        try { _controller.ActiveProvider.LaunchDesktopApp(); }
                        catch (Exception ex) { _localError = ex.Message; Render(); }
                    });
                openDeskBtn.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(openDeskBtn, 1);
                footer.Children.Add(openDeskBtn);
            }

            _rootHost.Children.Add(footer);
        }

        private UIElement BuildAccountRow(SwitcherSnapshot snap, AccountRowView row)
        {
            string accountId = row.Profile.Id;

            Border rowBorder = new Border();
            rowBorder.Background = row.IsActive ? _palette.Selected : Brushes.Transparent;
            rowBorder.Padding = new Thickness(16, 12, 16, 12);
            rowBorder.Tag = accountId;

            if (_manageMode)
            {
                rowBorder.AllowDrop = true;
                rowBorder.DragOver += delegate(object s, DragEventArgs e)
                {
                    if (e.Data.GetDataPresent(DragAccountFormat))
                    {
                        e.Effects = DragDropEffects.Move;
                        rowBorder.Background = _palette.Hover;
                    }
                    else
                    {
                        e.Effects = DragDropEffects.None;
                    }
                    e.Handled = true;
                };
                rowBorder.DragLeave += delegate
                {
                    rowBorder.Background = row.IsActive ? _palette.Selected : Brushes.Transparent;
                };
                rowBorder.Drop += delegate(object s, DragEventArgs e)
                {
                    rowBorder.Background = row.IsActive ? _palette.Selected : Brushes.Transparent;
                    if (e.Data.GetDataPresent(DragAccountFormat))
                    {
                        string srcId = e.Data.GetData(DragAccountFormat) as string;
                        if (!string.IsNullOrEmpty(srcId) && !string.Equals(srcId, accountId, StringComparison.OrdinalIgnoreCase))
                        {
                            _controller.MoveAccount(srcId, accountId);
                        }
                    }
                    e.Handled = true;
                };
            }

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel leftPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            if (_manageMode)
            {
                TextBlock dragHandle = MakeText("\u2630", 13, _palette.Muted, false);
                dragHandle.Margin = new Thickness(0, 6, 10, 0);
                dragHandle.Cursor = Cursors.SizeAll;
                dragHandle.ToolTip = "Drag to reorder";
                dragHandle.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    _dragStartPoint = e.GetPosition(null);
                    _dragAccountId = accountId;
                };
                dragHandle.PreviewMouseMove += delegate(object s, MouseEventArgs e)
                {
                    if (e.LeftButton == MouseButtonState.Pressed && !string.IsNullOrEmpty(_dragAccountId))
                    {
                        Point pos = e.GetPosition(null);
                        if (Math.Abs(pos.X - _dragStartPoint.X) > 4 || Math.Abs(pos.Y - _dragStartPoint.Y) > 4)
                        {
                            _isDragging = true;
                            try
                            {
                                DataObject data = new DataObject(DragAccountFormat, _dragAccountId);
                                DragDrop.DoDragDrop(dragHandle, data, DragDropEffects.Move);
                            }
                            finally
                            {
                                _isDragging = false;
                                _dragAccountId = null;
                                Render();
                            }
                        }
                    }
                };
                leftPanel.Children.Add(dragHandle);
            }

            Border avatar = new Border();
            avatar.Width = 32;
            avatar.Height = 32;
            avatar.CornerRadius = new CornerRadius(4);
            avatar.Background = row.IsActive ? _palette.Accent : _palette.Track;
            avatar.Margin = new Thickness(0, 1, 12, 0);
            TextBlock initials = MakeText(row.Profile.GetInitials(), 11, row.IsActive ? _palette.AccentText : _palette.Ink, true);
            initials.HorizontalAlignment = HorizontalAlignment.Center;
            initials.VerticalAlignment = VerticalAlignment.Center;
            avatar.Child = initials;
            leftPanel.Children.Add(avatar);

            Grid.SetColumn(leftPanel, 0);
            grid.Children.Add(leftPanel);

            StackPanel center = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            string primaryLine = row.Profile.GetPreferredTitle();
            TextBlock titleText = MakeText(primaryLine, 14, _palette.Ink, row.IsActive);
            titleText.ToolTip = row.Profile.Email;
            center.Children.Add(titleText);

            List<string> subParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(row.Profile.Note) && !string.Equals(row.Profile.Note, row.Profile.Email, StringComparison.OrdinalIgnoreCase))
            {
                subParts.Add(row.Profile.Email);
            }
            if (!string.IsNullOrWhiteSpace(row.Profile.UserTier))
            {
                subParts.Add(row.Profile.UserTier);
            }
            if (row.IsActive)
            {
                subParts.Add("Active");
            }
            if (subParts.Count > 0)
            {
                TextBlock subText = MakeText(string.Join(" · ", subParts.ToArray()), 10.5, row.IsActive ? _palette.Accent : _palette.Muted, false);
                subText.Margin = new Thickness(0, 1, 0, 0);
                center.Children.Add(subText);
            }

            AppendUsageLines(center, snap, row.Usage);

            Grid.SetColumn(center, 1);
            grid.Children.Add(center);

            if (_manageMode)
            {
                StackPanel actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                Button noteBtn = MakeIconOnlyButton("\uE70F", "Edit note", !snap.IsBusy, delegate
                {
                    _targetAccount = row;
                    Navigate(PageKind.EditNote);
                });
                noteBtn.Margin = new Thickness(0, 0, 4, 0);
                Button removeBtn = MakeIconOnlyButton("\uE711", "Remove account from vault", !snap.IsBusy, delegate
                {
                    _targetAccount = row;
                    Navigate(PageKind.ConfirmRemove);
                });
                actions.Children.Add(noteBtn);
                actions.Children.Add(removeBtn);
                Grid.SetColumn(actions, 2);
                grid.Children.Add(actions);
            }
            else if (row.IsActive)
            {
                TextBlock check = new TextBlock();
                check.Text = "\uE73E";
                check.FontFamily = new FontFamily("Segoe MDL2 Assets");
                check.FontSize = 13;
                check.Foreground = _palette.Accent;
                check.VerticalAlignment = VerticalAlignment.Center;
                check.Margin = new Thickness(10, 0, 0, 0);
                Grid.SetColumn(check, 2);
                grid.Children.Add(check);
            }

            rowBorder.Child = grid;

            if (!_manageMode)
            {
                Button btn = new Button();
                btn.Content = rowBorder;
                btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                btn.Padding = new Thickness(0);
                btn.BorderThickness = new Thickness(0);
                btn.Background = Brushes.Transparent;
                btn.Cursor = row.IsActive ? Cursors.Arrow : Cursors.Hand;
                btn.IsEnabled = !snap.IsBusy;
                btn.ToolTip = row.IsActive
                    ? ("Currently active in " + snap.ActiveProviderName)
                    : ("Click to switch " + snap.ActiveProviderName + " to " + row.Profile.Email);

                ControlTemplate tpl = new ControlTemplate(typeof(Button));
                FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
                bd.Name = "RowHost";
                bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
                FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
                bd.AppendChild(cp);
                tpl.VisualTree = bd;

                if (!row.IsActive)
                {
                    Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
                    hover.Setters.Add(new Setter(Border.BackgroundProperty, _palette.Hover, "RowHost"));
                    tpl.Triggers.Add(hover);
                }
                Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
                disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.55));
                tpl.Triggers.Add(disabled);

                btn.Template = tpl;
                btn.Click += delegate
                {
                    if (row.IsActive || snap.IsBusy) return;
                    if (snap.Settings.ConfirmBeforeSwitch)
                    {
                        _targetAccount = row;
                        Navigate(PageKind.ConfirmSwitch);
                    }
                    else
                    {
                        ExecuteSwitchAsync(accountId);
                    }
                };
                return btn;
            }

            return rowBorder;
        }

        private void AppendUsageLines(StackPanel container, SwitcherSnapshot snap, UsageSnapshot usage)
        {
            if (usage == null || usage.Status == "idle") return;

            if (usage.Status == "info" && !string.IsNullOrWhiteSpace(usage.InfoLine))
            {
                TextBlock info = MakeText(usage.InfoLine, 10.5, _palette.Muted, false);
                info.Margin = new Thickness(0, 4, 0, 0);
                container.Children.Add(info);
                return;
            }

            if (usage.Status == "loading" && (usage.Groups == null || usage.Groups.Count == 0))
            {
                TextBlock loading = MakeText("Checking quota...", 10.5, _palette.Muted, false);
                loading.Margin = new Thickness(0, 5, 0, 0);
                container.Children.Add(loading);
                return;
            }

            if (usage.Status == "error" && (usage.Groups == null || usage.Groups.Count == 0))
            {
                TextBlock err = MakeText(string.IsNullOrEmpty(usage.ErrorMessage) ? "Quota unavailable" : usage.ErrorMessage, 10.5, _palette.Muted, false);
                err.Margin = new Thickness(0, 5, 0, 0);
                err.TextWrapping = TextWrapping.Wrap;
                container.Children.Add(err);
                return;
            }

            if (usage.Groups == null || usage.Groups.Count == 0) return;

            bool isStale = usage.Status == "stale";
            bool showFiveHour = snap.Settings.ShowFiveHourUsage;
            int lowThreshold = snap.Settings.LowUsageThresholdPercent;

            foreach (QuotaGroup grp in usage.Groups)
            {
                string prefix = usage.Groups.Count > 1 ? (grp.ShortName + " ") : string.Empty;
                if (showFiveHour && grp.FiveHour != null && !grp.FiveHour.Disabled)
                {
                    container.Children.Add(BuildUsageLine(prefix + "5h", grp.FiveHour, isStale, lowThreshold));
                }
                if (grp.Weekly != null && !grp.Weekly.Disabled)
                {
                    container.Children.Add(BuildUsageLine(prefix + "Weekly", grp.Weekly, isStale, lowThreshold));
                }
            }
        }

        private Grid BuildUsageLine(string label, QuotaBucket bucket, bool isStale, int lowThreshold)
        {
            Grid g = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock lbl = MakeText(label, 10.5, _palette.Muted, false);
            lbl.MinWidth = 46;
            Grid.SetColumn(lbl, 0);
            g.Children.Add(lbl);

            int pct = bucket.RemainingPercent;
            bool isWarn = isStale || (lowThreshold > 0 && pct <= lowThreshold) || pct == 0;
            Brush fillBrush = isWarn ? _palette.Warning : _palette.Accent;

            Grid barHost = new Grid { Height = 4, Margin = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            barHost.Children.Add(new Border { Background = _palette.Track, CornerRadius = new CornerRadius(2) });

            if (pct > 0)
            {
                Grid fillGrid = new Grid();
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1, pct), GridUnitType.Star) });
                if (pct < 100)
                {
                    fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - pct, GridUnitType.Star) });
                }
                Border fill = new Border { Background = fillBrush, CornerRadius = new CornerRadius(2) };
                Grid.SetColumn(fill, 0);
                fillGrid.Children.Add(fill);
                barHost.Children.Add(fillGrid);
            }

            Grid.SetColumn(barHost, 1);
            g.Children.Add(barHost);

            string resetLabel = FormatResetTime(bucket.ResetTimeUtc);
            string rightStr = string.IsNullOrEmpty(resetLabel) ? (pct + "%") : (pct + "% · " + resetLabel);
            TextBlock right = MakeText(rightStr, 10.5, isWarn ? _palette.Warning : _palette.Muted, false);
            Typography.SetNumeralAlignment(right, FontNumeralAlignment.Tabular);
            Grid.SetColumn(right, 2);
            g.Children.Add(right);

            return g;
        }

        private void RenderSettingsPage(SwitcherSnapshot snap)
        {
            StackPanel sp = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };

            sp.Children.Add(MakeSectionHeader("Desktop App Switching", false));
            sp.Children.Add(MakeSettingsCard(new UIElement[]
            {
                MakeCheckRow(
                    "Auto-restart Desktop App on switch",
                    "Cleanly stops the target app (Antigravity / Codex / Qoder), swaps its credential, verifies, and relaunches.",
                    snap.Settings.AutoRestartDesktopApp,
                    delegate(bool v) { _controller.UpdateSettings(s => s.AutoRestartDesktopApp = v); }),
                MakeRule(),
                MakeCheckRow(
                    "Confirm before switching",
                    "Turn off for instant 1-click account switching (recommended).",
                    snap.Settings.ConfirmBeforeSwitch,
                    delegate(bool v) { _controller.UpdateSettings(s => s.ConfirmBeforeSwitch = v); }),
                MakeRule(),
                MakeCheckRow(
                    "Separate agy CLI from Antigravity Desktop",
                    CliIsolationManager.IsCliIsolated()
                        ? "Isolated (AGY_UNIFIED_LOGIN=0): agy CLI uses gemini:antigravity separately from Desktop App."
                        : "Unified: agy CLI v1.6+ shares gemini:antigravity-unified. Enable to keep CLI & Desktop accounts separate.",
                    CliIsolationManager.IsCliIsolated(),
                    delegate(bool v)
                    {
                        try { _controller.SetCliIsolated(v); }
                        catch (Exception ex) { _localError = ex.Message; Render(); }
                    })
            }));

            sp.Children.Add(MakeSectionHeader("General & System Tray", true));
            sp.Children.Add(MakeSettingsCard(new UIElement[]
            {
                MakeComboRow("Theme", new[] { "System", "Light", "Dark" },
                    snap.Settings.Theme == "light" ? 1 : (snap.Settings.Theme == "dark" ? 2 : 0),
                    delegate(int idx)
                    {
                        string t = idx == 1 ? "light" : (idx == 2 ? "dark" : "system");
                        _controller.UpdateSettings(s => s.Theme = t);
                    }),
                MakeRule(),
                MakeCheckRow(
                    "Launch at Windows login",
                    "Starts quietly in the system tray when you sign in to Windows.",
                    StartupManager.IsEnabled(),
                    delegate(bool v)
                    {
                        try { _controller.SetLaunchAtLogin(v); }
                        catch (Exception ex) { _localError = ex.Message; Render(); }
                    }),
                MakeRule(),
                MakeCheckRow(
                    "Show quota percentage in system tray",
                    "Displays live remaining quota on the taskbar tray icon.",
                    snap.Settings.ShowTrayPercentage,
                    delegate(bool v) { _controller.UpdateSettings(s => s.ShowTrayPercentage = v); }),
                MakeRule(),
                MakeComboRow("Tray & alert quota window", new[] { "5-hour window", "Weekly window" },
                    snap.Settings.StatusBarUsageWindow == "weekly" ? 1 : 0,
                    delegate(int idx) { _controller.UpdateSettings(s => s.StatusBarUsageWindow = idx == 1 ? "weekly" : "fiveHour"); }),
                MakeRule(),
                MakeCheckRow(
                    "Show 5-hour usage bars",
                    "Display 5-hour quota alongside weekly quota on account rows.",
                    snap.Settings.ShowFiveHourUsage,
                    delegate(bool v) { _controller.UpdateSettings(s => s.ShowFiveHourUsage = v); }),
                MakeRule(),
                MakeComboRow("Low usage reminder", new[] { "Off", "10%", "15%", "20%", "25%" },
                    snap.Settings.LowUsageThresholdPercent == 0 ? 0 :
                    snap.Settings.LowUsageThresholdPercent == 10 ? 1 :
                    snap.Settings.LowUsageThresholdPercent == 15 ? 2 :
                    snap.Settings.LowUsageThresholdPercent == 20 ? 3 : 4,
                    delegate(int idx)
                    {
                        int[] vals = new[] { 0, 10, 15, 20, 25 };
                        _controller.UpdateSettings(s => s.LowUsageThresholdPercent = vals[idx]);
                    })
            }));

            sp.Children.Add(MakeSectionHeader("Vault & Diagnostics", true));
            sp.Children.Add(MakeSettingsCard(new UIElement[]
            {
                MakeSettingsActionRow("Import " + snap.ActiveProviderShortName + " credential file", "Import", delegate { HandleImportTokenFile(); }),
                MakeRule(),
                MakeSettingsActionRow("Open encrypted vault folder", "Open", delegate
                {
                    try { Process.Start("explorer.exe", _controller.Vault.DataHome); } catch { }
                }),
                MakeRule(),
                MakeSettingsActionRow("Run built-in self-tests", "Run", delegate
                {
                    string report;
                    int code = SelfTestRunner.RunAll(out report);
                    MessageBox.Show(this, report, code == 0 ? "Self-Tests Passed (11/11)" : "Self-Tests Failed", MessageBoxButton.OK, code == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
                })
            }));

            sp.Children.Add(MakeSectionHeader("Supported & Upcoming Desktop Apps", true));
            List<UIElement> agentRows = new List<UIElement>();
            IReadOnlyList<IAgentProvider> all = _controller.Registry.All;
            for (int i = 0; i < all.Count; i++)
            {
                if (i > 0) agentRows.Add(MakeRule());
                IAgentProvider p = all[i];
                Grid row = new Grid { Margin = new Thickness(12, 9, 12, 9) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                StackPanel info = new StackPanel();
                info.Children.Add(MakeText(p.DisplayName, 12.5, _palette.Ink, p.IsImplemented));
                info.Children.Add(MakeText(p.IsImplemented ? p.TargetCredentialName : p.Description, 10.5, _palette.Muted, false));
                Grid.SetColumn(info, 0);
                row.Children.Add(info);

                TextBlock badge = MakeText(p.IsImplemented ? "Active" : "Planned", 10.5, p.IsImplemented ? _palette.Success : _palette.Muted, p.IsImplemented);
                badge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(badge, 1);
                row.Children.Add(badge);

                agentRows.Add(row);
            }
            sp.Children.Add(MakeSettingsCard(agentRows.ToArray()));

            _rootHost.Children.Add(sp);
        }

        private void RenderEditNotePage(SwitcherSnapshot snap)
        {
            if (_targetAccount == null) { Navigate(PageKind.Accounts); return; }

            StackPanel sp = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
            sp.Children.Add(MakeText("Label or note for " + _targetAccount.Profile.Email, 12.5, _palette.Ink, true));

            TextBox box = new TextBox();
            box.Text = _targetAccount.Profile.Note ?? string.Empty;
            box.Margin = new Thickness(0, 8, 0, 6);
            box.Padding = new Thickness(8, 6, 8, 6);
            box.MinHeight = 32;
            box.Background = _palette.ListSurface;
            box.Foreground = _palette.Ink;
            box.BorderBrush = _palette.Line;
            box.CaretBrush = _palette.Ink;
            sp.Children.Add(box);

            TextBlock hint = MakeText("Example: Personal Ultra, Work Plus, Team Workspace. Leave blank to display the email address.", 11, _palette.Muted, false);
            hint.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(hint);

            StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            Button cancel = MakeActionButton(null, "Cancel", false, true, delegate { Navigate(PageKind.Accounts); });
            cancel.Margin = new Thickness(0, 0, 8, 0);
            Button save = MakeActionButton("\uE73E", "Save", true, true, delegate
            {
                _controller.SetAccountNote(_targetAccount.Profile.Id, box.Text);
                Navigate(PageKind.Accounts);
            });
            save.IsDefault = true;
            btns.Children.Add(cancel);
            btns.Children.Add(save);
            sp.Children.Add(btns);

            _rootHost.Children.Add(sp);
            box.Loaded += delegate { box.Focus(); box.SelectAll(); };
        }

        private void RenderConfirmSwitchPage(SwitcherSnapshot snap)
        {
            if (_targetAccount == null) { Navigate(PageKind.Accounts); return; }

            StackPanel sp = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
            sp.Children.Add(MakeText(_targetAccount.Profile.Email, 14, _palette.Ink, true));

            string body = snap.Settings.AutoRestartDesktopApp
                ? string.Format("Closes {0}, syncs your outgoing session, updates {1}, and immediately reopens {0}.", snap.ActiveProviderName, snap.ActiveProviderTargetName)
                : string.Format("Updates {0}. Close and reopen {1} manually to activate.", snap.ActiveProviderTargetName, snap.ActiveProviderName);
            TextBlock desc = MakeText(body, 12.5, _palette.Muted, false);
            desc.TextWrapping = TextWrapping.Wrap;
            desc.Margin = new Thickness(0, 8, 0, 16);
            sp.Children.Add(desc);

            StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button cancel = MakeActionButton(null, "Cancel", false, true, delegate { Navigate(PageKind.Accounts); });
            cancel.Margin = new Thickness(0, 0, 8, 0);
            Button confirm = MakeActionButton("\uE8AB", "Switch Account", true, !snap.IsBusy, delegate
            {
                string id = _targetAccount.Profile.Id;
                Navigate(PageKind.Accounts);
                ExecuteSwitchAsync(id);
            });
            confirm.IsDefault = true;
            btns.Children.Add(cancel);
            btns.Children.Add(confirm);
            sp.Children.Add(btns);

            _rootHost.Children.Add(sp);
        }

        private void RenderConfirmRemovePage(SwitcherSnapshot snap)
        {
            if (_targetAccount == null) { Navigate(PageKind.Accounts); return; }

            StackPanel sp = new StackPanel { Margin = new Thickness(20, 0, 20, 20) };
            sp.Children.Add(MakeText(_targetAccount.Profile.Email, 14, _palette.Ink, true));

            TextBlock desc = MakeText(
                "Removes this account's DPAPI-encrypted credential file from the local switcher vault. Your active Desktop App login is not signed out.",
                12.5, _palette.Muted, false);
            desc.TextWrapping = TextWrapping.Wrap;
            desc.Margin = new Thickness(0, 8, 0, 16);
            sp.Children.Add(desc);

            StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button cancel = MakeActionButton(null, "Cancel", false, true, delegate { Navigate(PageKind.Accounts); });
            cancel.Margin = new Thickness(0, 0, 8, 0);
            Button remove = MakeActionButton("\uE74D", "Remove", true, true, delegate
            {
                _controller.RemoveAccount(_targetAccount.Profile.Id);
                Navigate(PageKind.Accounts);
            });
            btns.Children.Add(cancel);
            btns.Children.Add(remove);
            sp.Children.Add(btns);

            _rootHost.Children.Add(sp);
        }

        private void ExecuteSwitchAsync(string accountId)
        {
            Task.Run(async delegate
            {
                await _controller.SwitchAccountAsync(accountId, CancellationToken.None).ConfigureAwait(false);
                await _controller.RefreshUsageAllAsync(false, CancellationToken.None).ConfigureAwait(false);
            });
        }

        private void ExecuteRegisterCurrentAsync()
        {
            Task.Run(async delegate
            {
                try
                {
                    await _controller.RegisterCurrentAccountAsync(CancellationToken.None).ConfigureAwait(false);
                    await _controller.RefreshUsageAllAsync(true, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }

        private void ExecuteAddAccountAsync()
        {
            Task.Run(async delegate
            {
                AccountProfile added = await _controller.AddAccountViaBrowserAsync().ConfigureAwait(false);
                if (added != null)
                {
                    await _controller.RefreshUsageAllAsync(true, CancellationToken.None).ConfigureAwait(false);
                }
            });
        }

        private void HandleImportTokenFile()
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "Select " + _controller.ActiveProvider.DisplayName + " Credential File";
            dlg.Filter = "All files (*.*)|*.*|JSON/DAT files (*.json;*.dat)|*.json;*.dat";
            if (dlg.ShowDialog(this) == true)
            {
                string path = dlg.FileName;
                Task.Run(async delegate
                {
                    try
                    {
                        await _controller.ImportTokenFileAsync(path, CancellationToken.None).ConfigureAwait(false);
                        await _controller.RefreshUsageAllAsync(true, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                });
            }
        }

        private TextBlock MakeText(string text, double fontSize, Brush foreground, bool semiBold)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text ?? string.Empty;
            tb.FontSize = fontSize;
            tb.Foreground = foreground;
            tb.FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal;
            tb.VerticalAlignment = VerticalAlignment.Center;
            tb.TextTrimming = TextTrimming.CharacterEllipsis;
            return tb;
        }

        private Border MakeRule() { return new Border { Height = 1, Background = _palette.Line }; }

        private Grid MakePair(UIElement left, UIElement right)
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            g.Children.Add(left);
            g.Children.Add(right);
            return g;
        }

        private TextBlock MakeSectionHeader(string title, bool topGap)
        {
            TextBlock tb = MakeText(title, 13, _palette.Ink, true);
            tb.Margin = new Thickness(0, topGap ? 16 : 0, 0, 8);
            return tb;
        }

        private Border MakeSettingsCard(UIElement[] children)
        {
            Border b = new Border
            {
                Background = _palette.ListSurface,
                BorderBrush = _palette.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4)
            };
            StackPanel sp = new StackPanel();
            foreach (UIElement el in children) sp.Children.Add(el);
            b.Child = sp;
            return b;
        }

        private UIElement MakeCheckRow(string title, string subtitle, bool isChecked, Action<bool> onChanged)
        {
            Grid g = new Grid { Margin = new Thickness(12, 10, 12, 10) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel text = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            text.Children.Add(MakeText(title, 12.5, _palette.Ink, false));
            if (!string.IsNullOrEmpty(subtitle))
            {
                TextBlock sub = MakeText(subtitle, 10.5, _palette.Muted, false);
                sub.TextWrapping = TextWrapping.Wrap;
                sub.Margin = new Thickness(0, 2, 0, 0);
                text.Children.Add(sub);
            }

            CheckBox cb = new CheckBox { IsChecked = isChecked, VerticalAlignment = VerticalAlignment.Center };
            cb.Checked += delegate { onChanged(true); };
            cb.Unchecked += delegate { onChanged(false); };

            Grid.SetColumn(text, 0);
            Grid.SetColumn(cb, 1);
            g.Children.Add(text);
            g.Children.Add(cb);
            return g;
        }

        private UIElement MakeComboRow(string title, string[] items, int selectedIndex, Action<int> onChanged)
        {
            Grid g = new Grid { Margin = new Thickness(12, 9, 12, 9) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock lbl = MakeText(title, 12.5, _palette.Ink, false);
            ComboBox box = new ComboBox { MinWidth = 128, VerticalAlignment = VerticalAlignment.Center };
            foreach (string item in items) box.Items.Add(item);
            box.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, selectedIndex));
            box.SelectionChanged += delegate { if (box.SelectedIndex >= 0) onChanged(box.SelectedIndex); };

            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(box, 1);
            g.Children.Add(lbl);
            g.Children.Add(box);
            return g;
        }

        private UIElement MakeSettingsActionRow(string title, string buttonLabel, Action onClick)
        {
            Grid g = new Grid { Margin = new Thickness(12, 9, 12, 9) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock lbl = MakeText(title, 12.5, _palette.Ink, false);
            Button btn = MakeSmallButton(null, buttonLabel, false, onClick);

            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(btn, 1);
            g.Children.Add(lbl);
            g.Children.Add(btn);
            return g;
        }

        private Button MakeIconOnlyButton(string glyph, string tooltip, bool enabled, Action onClick)
        {
            Button btn = new Button
            {
                MinWidth = 32,
                MinHeight = 32,
                Padding = new Thickness(8, 6, 8, 6),
                Background = _palette.ButtonBg,
                BorderBrush = _palette.Line,
                BorderThickness = new Thickness(1),
                Foreground = _palette.Ink,
                IsEnabled = enabled,
                ToolTip = tooltip,
                Cursor = Cursors.Hand
            };

            btn.Content = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            ApplyFluentButtonTemplate(btn, false);
            btn.Click += delegate { if (onClick != null) onClick(); };
            return btn;
        }

        private Button MakeActionButton(string glyph, string label, bool primary, bool enabled, Action onClick)
        {
            Button btn = new Button
            {
                MinHeight = 32,
                Padding = new Thickness(12, 6, 12, 6),
                Background = primary ? _palette.Accent : _palette.ButtonBg,
                BorderBrush = primary ? _palette.Accent : _palette.Line,
                BorderThickness = new Thickness(1),
                Foreground = primary ? _palette.AccentText : _palette.Ink,
                IsEnabled = enabled,
                Cursor = Cursors.Hand
            };

            StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            if (!string.IsNullOrEmpty(glyph))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = glyph,
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 7, 0)
                });
            }
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13,
                FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            });
            btn.Content = sp;

            ApplyFluentButtonTemplate(btn, primary);
            btn.Click += delegate { if (onClick != null) onClick(); };
            return btn;
        }

        private Button MakeSmallButton(string glyph, string label, bool primary, Action onClick)
        {
            Button b = MakeActionButton(glyph, label, primary, true, onClick);
            b.MinHeight = 26;
            b.Padding = new Thickness(10, 4, 10, 4);
            return b;
        }

        private void ApplyFluentButtonTemplate(Button btn, bool primary)
        {
            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "Chrome";
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            if (primary) hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.90));
            else hover.Setters.Add(new Setter(Border.BackgroundProperty, _palette.ButtonHover, "Chrome"));
            tpl.Triggers.Add(hover);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
            tpl.Triggers.Add(disabled);

            btn.Template = tpl;
        }

        private static string FormatResetTime(string isoUtc)
        {
            if (string.IsNullOrWhiteSpace(isoUtc)) return string.Empty;
            DateTimeOffset dto;
            if (!DateTimeOffset.TryParse(isoUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
            {
                return string.Empty;
            }
            DateTimeOffset local = dto.ToLocalTime();
            return local.Date == DateTimeOffset.Now.Date
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
                : local.ToString("MMM d HH:mm", CultureInfo.InvariantCulture);
        }

        private static BitmapImage TryLoadEmbeddedLogo()
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream("logo-256.png"))
                {
                    if (s == null) return null;
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = s;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { return null; }
        }

        private void TryLoadWindowIcon()
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                using (System.Drawing.Icon ico = System.Drawing.Icon.ExtractAssociatedIcon(exe))
                {
                    if (ico != null)
                    {
                        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                            ico.Handle,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                    }
                }
            }
            catch { }
        }
    }
}
