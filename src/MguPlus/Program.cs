using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using MguPlus.Core;
using MguPlus.UI;

namespace MguPlus
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (Array.IndexOf(args, "--diagnostica") >= 0)
            {
                return Diagnostica(args);
            }
            using var single = new Mutex(true, "MGU-Plus-DeathWalkeR", out bool first);
            if (!first && Array.IndexOf(args, SelfUpdate.UpdatedArg) >= 0)
            {
                // started by the self-update: the previous instance is closing, wait for it
                try
                {
                    first = single.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (AbandonedMutexException)
                {
                    first = true;
                }
            }
            if (!first)
            {
                MessageBox.Show("MGU Plus " + L.T("e' gia' aperto.", "is already open."), "MGU Plus", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            SelfUpdate.Cleanup();
            // the window is laid out in 96 dpi pixels: Windows scales it as a whole at 125%, 150%...
            Application.SetHighDpiMode(HighDpiMode.DpiUnawareGdiScaled);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                Log.Write("ERROR (window): " + e.Exception);
                MessageBox.Show(e.Exception.Message, "MGU Plus", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("ERROR: " + e.ExceptionObject);
            Application.Run(new MainForm());
            return 0;
        }

        /// <summary>
        /// Headless full diagnostics (read only), as MGU Plus 1.x with --diagnostica (Diagnostica-e-Cattura-ESys.bat):
        /// writes the report, opens its folder; exit 0 report written, 1 not even connected.
        /// </summary>
        private static int Diagnostica(string[] args)
        {
            string gw = "auto";
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--gateway")
                {
                    gw = args[i + 1];
                }
            }
            Diagnose.Outcome outcome = Diagnose.Run(gw);
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + (Path.GetDirectoryName(outcome.Path) ?? AppPaths.Diagnostics) + "\"") { UseShellExecute = true });
            }
            catch (Exception)
            {
                // the report is written anyway
            }
            return outcome.Code;
        }
    }
}
