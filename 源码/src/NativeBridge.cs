using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BattleSceneSwitchHost
{
    internal static class NativeBridge
    {
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_CREATE_THREAD = 0x0002;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint PAGE_READWRITE = 0x04;
        private const uint MEM_RELEASE = 0x8000;
        private const uint TH32CS_SNAPMODULE = 0x00000008;
        private const uint TH32CS_SNAPMODULE32 = 0x00000010;
        private const uint WAIT_TIMEOUT = 0x102;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MODULEENTRY32W
        {
            public uint dwSize;
            public uint th32ModuleID;
            public uint th32ProcessID;
            public uint GlblcntUsage;
            public uint ProccntUsage;
            public IntPtr modBaseAddr;
            public uint modBaseSize;
            public IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint type);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr written);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, UIntPtr stackSize,
            IntPtr start, IntPtr parameter, uint flags, out uint threadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Module32FirstW(IntPtr snapshot, ref MODULEENTRY32W entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Module32NextW(IntPtr snapshot, ref MODULEENTRY32W entry);

        public static int FindGamePid()
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("LimbusCompany");
                foreach (Process p in procs)
                {
                    int pid = p.Id;
                    p.Dispose();
                    return pid;
                }
            }
            catch { }
            return 0;
        }

        public static bool IsModuleLoaded(int pid, string moduleName)
        {
            if (pid <= 0) return false;
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
            if (snap == new IntPtr(-1)) return false;
            try
            {
                MODULEENTRY32W entry = new MODULEENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                bool ok = Module32FirstW(snap, ref entry);
                while (ok)
                {
                    if (string.Equals(entry.szModule, moduleName, StringComparison.OrdinalIgnoreCase)) return true;
                    ok = Module32NextW(snap, ref entry);
                }
            }
            finally { CloseHandle(snap); }
            return false;
        }

        public static string GetModulePath(int pid, string moduleName)
        {
            if (pid <= 0) return "";
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
            if (snap == new IntPtr(-1)) return "";
            try
            {
                MODULEENTRY32W entry = new MODULEENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                bool ok = Module32FirstW(snap, ref entry);
                while (ok)
                {
                    if (string.Equals(entry.szModule, moduleName, StringComparison.OrdinalIgnoreCase))
                        return entry.szExePath ?? "";
                    ok = Module32NextW(snap, ref entry);
                }
            }
            finally { CloseHandle(snap); }
            return "";
        }

        public static long GetModuleBase(int pid, string moduleName)
        {
            if (pid <= 0) return 0;
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
            if (snap == new IntPtr(-1)) return 0;
            try
            {
                MODULEENTRY32W entry = new MODULEENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                bool ok = Module32FirstW(snap, ref entry);
                while (ok)
                {
                    if (string.Equals(entry.szModule, moduleName, StringComparison.OrdinalIgnoreCase))
                        return entry.modBaseAddr.ToInt64();
                    ok = Module32NextW(snap, ref entry);
                }
            }
            finally { CloseHandle(snap); }
            return 0;
        }

        /// <summary>Call kernel32!FreeLibrary in the target process for this module.</summary>
        public static bool TryUnloadModule(int pid, string moduleName, out string error)
        {
            error = null;
            long moduleBase = GetModuleBase(pid, moduleName);
            if (moduleBase == 0) return true;
            uint access = PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_QUERY_INFORMATION;
            IntPtr process = OpenProcess(access, false, pid);
            if (process == IntPtr.Zero) { error = "OpenProcess 失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message; return false; }
            IntPtr thread = IntPtr.Zero;
            try
            {
                IntPtr kernel32 = GetModuleHandle("kernel32.dll");
                IntPtr freeLibrary = GetProcAddress(kernel32, "FreeLibrary");
                if (freeLibrary == IntPtr.Zero) { error = "找不到 FreeLibrary 地址"; return false; }
                uint tid;
                thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, freeLibrary, new IntPtr(moduleBase), 0, out tid);
                if (thread == IntPtr.Zero) { error = "CreateRemoteThread(FreeLibrary) 失败：" + new Win32Exception(Marshal.GetLastWin32Error()).Message; return false; }
                uint wait = WaitForSingleObject(thread, 5000);
                if (wait == WAIT_TIMEOUT) { error = "FreeLibrary 5 秒内未返回"; return false; }
                System.Threading.Thread.Sleep(200);
                if (IsModuleLoaded(pid, moduleName)) { error = "已调用 FreeLibrary，但模块仍在加载列表中"; return false; }
                return true;
            }
            finally
            {
                if (thread != IntPtr.Zero) CloseHandle(thread);
                CloseHandle(process);
            }
        }

        public static void Inject(int pid, string dllPath)
        {
            uint access = PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ |
                          PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION;
            IntPtr process = OpenProcess(access, false, pid);
            if (process == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcess failed");
            IntPtr remote = IntPtr.Zero;
            IntPtr thread = IntPtr.Zero;
            try
            {
                byte[] pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
                remote = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remote == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "VirtualAllocEx failed");
                UIntPtr written;
                if (!WriteProcessMemory(process, remote, pathBytes, (UIntPtr)pathBytes.Length, out written) ||
                    written.ToUInt64() != (ulong)pathBytes.Length)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "WriteProcessMemory failed");
                IntPtr kernel32 = GetModuleHandle("kernel32.dll");
                IntPtr loadLibrary = GetProcAddress(kernel32, "LoadLibraryW");
                if (loadLibrary == IntPtr.Zero) throw new Win32Exception("LoadLibraryW address unavailable");
                uint tid;
                thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, loadLibrary, remote, 0, out tid);
                if (thread == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateRemoteThread failed");
                uint wait = WaitForSingleObject(thread, 15000);
                if (wait == WAIT_TIMEOUT) throw new TimeoutException("LoadLibraryW did not finish within 15 seconds");
            }
            finally
            {
                if (thread != IntPtr.Zero) CloseHandle(thread);
                if (remote != IntPtr.Zero) VirtualFreeEx(process, remote, UIntPtr.Zero, MEM_RELEASE);
                CloseHandle(process);
            }
        }

        public static string ReadTail(string path, int maxBytes)
        {
            try
            {
                if (!File.Exists(path)) return "(日志尚未生成) " + path;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, fs.Length - maxBytes);
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] buffer = new byte[(int)(fs.Length - start)];
                    int read = fs.Read(buffer, 0, buffer.Length);
                    if (start > 0) read = Math.Min(read, buffer.Length);
                    return Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch (Exception ex) { return "(无法读取日志: " + ex.Message + ")"; }
        }

        public static void AppendLoaderLog(string root, string text)
        {
            try
            {
                string dir = Path.Combine(root, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "loader.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
