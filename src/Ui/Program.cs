// Entry point: DPI, single instance, --startup / --background.
using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SoundBalancer
{
    static class Program
    {
        /// <summary>SOUNDBALANCER_ALLOW_MULTI=1: run beside another copy and never touch the Windows Run key (for testing).</summary>
        public static readonly bool TestMode = Environment.GetEnvironmentVariable("SOUNDBALANCER_ALLOW_MULTI") == "1";

        [STAThread]
        static int Main(string[] args)
        {
            bool background = args.Contains("--background"), startup = args.Contains("--startup");
            Updater.AfterUpdate(args);
            Native.SetDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) Theme.Scale = Math.Max(1f, g.DpiX / 96f);

            if (!TestMode)
            {
                var others = Processes.OtherInstances();
                if (others.Count > 0)
                {
                    if (startup) return 0;      // automatic start while a copy already runs: leave that one alone
                    var names = others.Select(o => o.Value.Substring(0, o.Value.Length - 4)).Distinct()
                                      .OrderBy(n => n, StringComparer.Ordinal);
                    var answer = MessageBox.Show(
                        "사운드 밸런서가 이미 실행 중입니다.\n(" + string.Join(", ", names) + ")\n\n" +
                        "두 개가 동시에 실행되면 서로 볼륨을 움직여 이상하게 동작합니다.\n\n" +
                        "실행 중인 것을 종료하고 이 버전으로 실행할까요?\n" +
                        "(아니요를 누르면 지금 연 창이 닫힙니다.)", AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (answer != DialogResult.Yes) return 0;
                    Processes.Kill(others.Select(o => o.Key));  // their reduced volumes are restored from the recovery journal
                }
            }

            Application.AddMessageFilter(new WheelFilter());
            Application.AddMessageFilter(new ClickAwayFilter());
            var form = new MainForm();
            var context = new ApplicationContext();
            form.FormClosed += (s, e) => context.ExitThread();
            if (background && (form.S.StartupEnabled || form.S.BackgroundEnabled)) form.EnsureTray();
            else form.Show();
            if (startup || args.Contains("--resume")) Ui.After(1500, () => form.AutoStartMonitoring());
            Application.Run(context);
            return 0;
        }
    }
}
