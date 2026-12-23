using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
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
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            SecureVault vault = new SecureVault(null);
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
            return exitCode;
        }

        private static string RunReadOnlyDiagnostics()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("AGY Switch - Multi-Agent Read-Only Diagnostics");
            sb.AppendLine("==============================================");

            ProviderRegistry registry = ProviderRegistry.CreateDefault();
            foreach (IAgentProvider p in registry.Implemented)
            {
                ProviderEnvironmentStatus env = p.DetectEnvironment();
                sb.AppendLine();
                sb.AppendLine("[" + p.DisplayName + "]");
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

            sb.AppendLine();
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
