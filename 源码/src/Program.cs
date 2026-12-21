using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace BattleSceneSwitchHost
{
    internal static class Program
    {
        private const string SingleInstanceMutexName = @"Local\BattleSceneSwitch.ControlPanel.2.1";

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);

        [STAThread]
        private static void Main()
        {
            bool createdNew;
            using (Mutex instanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    RestoreExistingWindow();
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }

        /// <summary>
        /// A second launch just brings the running window (including one hidden
        /// in the notification area) back to the foreground, then exits.
        /// </summary>
        private static void RestoreExistingWindow()
        {
            try
            {
                Process current = Process.GetCurrentProcess();
                Process[] candidates = Process.GetProcessesByName("BattleSceneSwitch");
                IntPtr existing = IntPtr.Zero;
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if ((int)pid == current.Id) return true;
                    bool isCandidate = false;
                    foreach (Process p in candidates) { if (p.Id == (int)pid) { isCandidate = true; break; } }
                    if (!isCandidate) return true;
                    StringBuilder title = new StringBuilder(256);
                    GetWindowText(hWnd, title, title.Capacity);
                    if (title.ToString().IndexOf("BattleSceneSwitch", StringComparison.OrdinalIgnoreCase) < 0) return true;
                    existing = hWnd;
                    return false;
                }, IntPtr.Zero);
                if (existing != IntPtr.Zero)
                {
                    ShowWindow(existing, 5); // SW_SHOW
                    ShowWindow(existing, 9); // SW_RESTORE
                    BringWindowToTop(existing);
                    SetForegroundWindow(existing);
                }
                foreach (Process p in candidates) p.Dispose();
                current.Dispose();
            }
            catch { }
        }
    }
}
