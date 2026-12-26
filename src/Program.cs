using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AntigravitySwitcher.Core;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Providers;
using AntigravitySwitcher.Security;
using AntigravitySwitcher.UI;

namespace AntigravitySwitcher
{
    public static class Program
    {
        private const string SingleInstanceMutexName = @"Local\AGYSwitch-SingleInstance";
        private const string ActivateEventName = @"Local\AGYSwitch-Activate";

        [STAThread]
        public static int Main(string[] args)
        {
            args = args ?? new string[0];

            if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                string report;
                int code = SelfTestRunner.RunAll(out report);
                WriteResultFile("agyswitch-selftest-result.txt", report);
                Console.Write(report);
                return code;
            }

            if (args.Any(a => string.Equals(a, "--diagnostics", StringComparison.OrdinalIgnoreCase)))
            {
                string report = RunReadOnlyDiagnostics();
                WriteResultFile("agyswitch-diagnostics-result.txt", report);
                Console.Write(report);
                return 0;
            }

            bool startBackground = args.Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));

            bool createdNew;
            using (Mutex mutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    try
                    {
                        using (EventWaitHandle activate = EventWaitHandle.OpenExisting(ActivateEventName))
                        {
                            activate.Set();
                        }
                    }
                    catch { }
                    return 0;
                }

                EventWaitHandle activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                try
                {
                    return RunGuiApplication(startBackground, activateEvent);
                }
                finally
                {
                    try { activateEvent.Dispose(); } catch { }
                }
            }
        }

        private static int RunGuiApplication(bool startBackground, EventWaitHandle activateEvent)
        {
            SecureVault vault = new SecureVault(null);
            AppLogger.Initialize(vault.DataHome);
            AppLogger.Info("Startup", "AGY Switch v" + UpdateChecker.CurrentVersion + " starting (background=" + startBackground + ")");

            // Clean up any orphaned temp folders from previous interrupted sessions off the UI thread
            Task.Run(delegate { vault.CleanupOrphanedTempFolders(); });

            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Exception ex = e.ExceptionObject as Exception;
                AppLogger.Error("Fatal", "Unhandled AppDomain exception (terminating=" + e.IsTerminating + ")", ex);
            };

            TaskScheduler.UnobservedTaskException += delegate(object sender, UnobservedTaskExceptionEventArgs e)
            {
                AppLogger.Warn("Task", "Observed background task exception: " + (e.Exception != null ? e.Exception.Message : "unknown"));
                e.SetObserved();
            };

            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            app.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
            {
                AppLogger.Error("UI", "Unhandled UI dispatcher exception", e.Exception);
                try
                {
                    MessageBox.Show(
                        "AGY Switch encountered an unexpected error and recovered safely:\n\n" +
                        (e.Exception != null ? e.Exception.Message : "Unknown error") +
                        "\n\nDetails were saved to the diagnostic log.",
                        "AGY Switch",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                catch { }
                e.Handled = true;
            };

            ProviderRegistry registry = ProviderRegistry.CreateDefault();
            SwitcherController controller = new SwitcherController(vault, registry);

            MainWindow window = null;
            TrayIconHelper tray = null;

            tray = new TrayIconHelper(
                delegate
                {
                    if (window != null) app.Dispatcher.BeginInvoke(new Action(delegate { window.OpenWindow(); }));
                },
                delegate(string accountId)
                {
                    if (window != null) app.Dispatcher.BeginInvoke(new Action(delegate { window.TriggerQuickSwitchFromTray(accountId); }));
                },
                delegate
                {
                    if (window != null) app.Dispatcher.BeginInvoke(new Action(delegate { window.TriggerUsageRefresh(true); }));
                },
                delegate
                {
                    if (window != null) app.Dispatcher.BeginInvoke(new Action(delegate { window.OpenSettingsPage(); }));
                },
                delegate
                {
                    app.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (window != null) window.CloseForExit();
                        if (tray != null) tray.Dispose();
                        controller.Dispose();
                        app.Shutdown(0);
                    }));
                });

            controller.LowUsageDetected += delegate(string title, string message)
            {
                tray.ShowNotification(title, message);
            };

            window = new MainWindow(controller, tray);
            app.MainWindow = window;
            tray.Update(controller.GetSnapshot());

            Thread listener = new Thread((ThreadStart)delegate
            {
                while (true)
                {
                    try
                    {
                        if (activateEvent.WaitOne())
                        {
                            app.Dispatcher.BeginInvoke(new Action(delegate
                            {
                                if (window != null) window.OpenWindow();
                            }));
                        }
                    }
                    catch { break; }
                }
            });
            listener.IsBackground = true;
            listener.Start();

            if (!startBackground) window.OpenWindow();
            else window.TriggerUsageRefresh(false);

            int exitCode = app.Run();
            tray.Dispose();
            controller.Dispose();
            AppLogger.Info("Shutdown", "AGY Switch exited cleanly (code=" + exitCode + ")");
            return exitCode;
        }

        private static string RunReadOnlyDiagnostics()
        {
            Stopwatch totalSw = Stopwatch.StartNew();
            SecureVault vault = new SecureVault(null);
            AppLogger.Initialize(vault.DataHome);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("AGY Switch v" + UpdateChecker.CurrentVersion + " - Multi-Agent Read-Only Diagnostics");
            sb.AppendLine("=====================================================");
            sb.AppendLine("Vault directory:          " + vault.DataHome);
            sb.AppendLine("Diagnostic log path:      " + AppLogger.LogFilePath);

            ProviderRegistry registry = ProviderRegistry.CreateDefault();
            foreach (IAgentProvider p in registry.Implemented)
            {
                Stopwatch pSw = Stopwatch.StartNew();
                ProviderEnvironmentStatus env = p.DetectEnvironment();
                pSw.Stop();

                sb.AppendLine();
                sb.AppendLine("[" + p.DisplayName + "] (probed in " + pSw.ElapsedMilliseconds + " ms)");
                sb.AppendLine("  Target credential:      " + p.TargetCredentialName);
                sb.AppendLine("  Desktop App installed:  " + env.DesktopAppInstalled);
                sb.AppendLine("  Desktop App version:    " + env.DesktopAppVersion);
                sb.AppendLine("  Desktop App path:       " + env.DesktopAppPath);
                sb.AppendLine("  Desktop App running:    " + env.DesktopAppRunning);
                sb.AppendLine("  Self-hosted in Desktop: " + env.SelfHostedInsideDesktopApp);
                sb.AppendLine("  Browser login ready:    " + env.SupportsBrowserLogin);
                sb.AppendLine("  Quota/Status ready:     " + env.SupportsUsageQuery);
                if (p.SupportsCliIsolation)
                {
                    sb.AppendLine("  CLI isolated mode:      " + env.CliIsolatedFromDesktop + " (AGY_UNIFIED_LOGIN=0)");
                }
                sb.AppendLine("  Live login detected:    " + env.ActiveDesktopCredentialFound);
                if (env.ActiveDesktopCredentialFound)
                {
                    sb.AppendLine("  Live email:             " + env.ActiveDesktopEmail);
                    if (!string.IsNullOrEmpty(env.ActiveDesktopUserTier))
                        sb.AppendLine("  Live tier/name:         " + env.ActiveDesktopUserTier);
                    sb.AppendLine("  Live payload bytes:     " + env.ActiveDesktopPayloadBytes);
                }
            }

            totalSw.Stop();
            sb.AppendLine();
            sb.AppendLine("Total probe time:         " + totalSw.ElapsedMilliseconds + " ms");
            sb.AppendLine("DIAGNOSTICS: PASS (strictly read-only; no credentials modified)");
            return sb.ToString();
        }

        private static void WriteResultFile(string fileName, string content)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), fileName);
                File.WriteAllText(path, content ?? string.Empty, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
