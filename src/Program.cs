using System;
using System.Threading;
using System.Windows.Forms;

namespace FishMacro
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                string reportPath = (args.Length > 1) ? args[1] : null;
                return SelfTest.RunAll(reportPath);
            }

            Native.EnablePerMonitorDpi();

            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, "Local\\StealAnEggFishMacro_Adaptive_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "FishMacro is already running.",
                        "Steal An Egg -- Macro Recorder",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }

            return 0;
        }
    }
}

