// Orphan Sweeper - a tray utility that counts and cleans leftover Git Bash
// processes (tail, sleep, bash, sh) whose owning session has gone away.
//
// Build with build.ps1 (uses the C# compiler that ships with Windows).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Orphan Sweeper")]
[assembly: AssemblyProduct("Orphan Sweeper")]
[assembly: AssemblyDescription("Counts and cleans leftover Git Bash processes")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace OrphanSweeper
{
    static class Native
    {
        public const uint TH32CS_SNAPPROCESS = 0x2;
        public const uint PROCESS_TERMINATE = 0x1;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessTimes(IntPtr handle, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr handle, uint flags, StringBuilder buffer, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(IntPtr handle, uint exitCode);

        // Class 60 = ProcessCommandLineInformation (Windows 8.1+). Works with
        // PROCESS_QUERY_LIMITED_INFORMATION, so no memory reading is needed.
        public const int ProcessCommandLineInformation = 60;

        [DllImport("ntdll.dll")]
        public static extern int NtQueryInformationProcess(IntPtr handle, int infoClass, IntPtr buffer, int length, out int returnLength);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();
    }

    // ---------------------------------------------------------------- scanning

    sealed class Proc
    {
        public int Pid;
        public int ParentPid;
        public string Name;
        public string Path;
        public long Created;
        public bool Inspected;
        public bool Accessible;
    }

    sealed class Leftover
    {
        public int Pid;
        public long Created;
        public string Name;
        public string Command; // full command line, or null if it could not be read
    }

    // Reads and tidies process command lines for display.
    static class CommandText
    {
        // The command line of a process, or null. created guards against a
        // reused PID: a different process is never reported.
        public static string Read(int pid, long created)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                long c, exit, kernel, user;
                if (!Native.GetProcessTimes(h, out c, out exit, out kernel, out user) || c != created) return null;
                int needed;
                Native.NtQueryInformationProcess(h, Native.ProcessCommandLineInformation, IntPtr.Zero, 0, out needed);
                if (needed <= 0 || needed > (1 << 20)) return null;
                IntPtr buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (Native.NtQueryInformationProcess(h, Native.ProcessCommandLineInformation, buffer, needed, out needed) != 0) return null;
                    // UNICODE_STRING { ushort Length; ushort MaximumLength; [padding] IntPtr Buffer; }
                    int bytes = Marshal.ReadInt16(buffer) & 0xFFFF;
                    IntPtr text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                    if (bytes == 0 || text == IntPtr.Zero) return "";
                    return Marshal.PtrToStringUni(text, bytes / 2);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            catch (Exception) { return null; }
            finally { Native.CloseHandle(h); }
        }

        // A short, readable form of a command line:
        //  - a Claude Code Bash command (bash -c "source snapshot ... eval '<cmd>' < /dev/null ...")
        //    becomes just <cmd>
        //  - otherwise the program path is shortened to its name: bash ./zs up
        public static string Friendly(string command)
        {
            if (command == null) return "(could not read the command)";
            string s = command.Trim();
            if (s.Length == 0) return "(no command line)";

            string unescaped = s.Replace("\\\"", "\"");
            int start = unescaped.IndexOf("eval '", StringComparison.Ordinal);
            int end = unescaped.LastIndexOf("' < /dev/null", StringComparison.Ordinal);
            if (start >= 0 && end > start + 6)
            {
                string inner = unescaped.Substring(start + 6, end - start - 6).Replace("'\"'\"'", "'");
                return Collapse(inner);
            }

            string program, rest;
            if (s[0] == '"')
            {
                int close = s.IndexOf('"', 1);
                if (close < 0) return Collapse(s);
                program = s.Substring(1, close - 1);
                rest = s.Substring(close + 1);
            }
            else
            {
                int space = s.IndexOf(' ');
                program = space < 0 ? s : s.Substring(0, space);
                rest = space < 0 ? "" : s.Substring(space);
            }
            string name = program;
            int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
            if (slash >= 0) name = name.Substring(slash + 1);
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            return Collapse(name + rest);
        }

        static string Collapse(string s)
        {
            return Regex.Replace(s, @"\s+", " ").Trim();
        }

        // "14 min", "6 h 12 min", "3 days"
        public static string Age(long created)
        {
            TimeSpan t = DateTime.UtcNow - DateTime.FromFileTimeUtc(created);
            if (t.TotalDays >= 2) return ((int)t.TotalDays).ToString("N0") + " days";
            if (t.TotalHours >= 1) return string.Format("{0} h {1} min", (int)t.TotalHours, t.Minutes);
            return Math.Max(0, (int)t.TotalMinutes) + " min";
        }
    }

    sealed class ScanResult
    {
        public readonly List<Leftover> Items = new List<Leftover>();
        public string Error;

        public int Count { get { return Items.Count; } }

        public static ScanResult Failed(string message)
        {
            ScanResult r = new ScanResult();
            r.Error = message;
            return r;
        }

        // "tail 2,106  ·  bash 73"
        public string Breakdown()
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (Leftover item in Items)
            {
                string name = item.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? item.Name.Substring(0, item.Name.Length - 4) : item.Name;
                int n;
                counts.TryGetValue(name, out n);
                counts[name] = n + 1;
            }
            List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>(counts);
            list.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b) { return b.Value.CompareTo(a.Value); });
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, int> pair in list)
            {
                if (sb.Length > 0) sb.Append("  ·  ");
                sb.Append(pair.Key.ToLowerInvariant()).Append(' ').Append(pair.Value.ToString("N0"));
            }
            return sb.ToString();
        }
    }

    // What Git Bash's own "ps" knows: the real (MSYS) parent of each process.
    // Windows cannot be trusted for this, because Git Bash starts programs
    // through a short-lived helper, so a perfectly live "sleep" already has a
    // Windows parent that no longer exists.
    sealed class MsysTable
    {
        public readonly Dictionary<int, int> ParentByPid = new Dictionary<int, int>();
        public readonly Dictionary<int, int> WinPidByPid = new Dictionary<int, int>();
        public readonly Dictionary<int, int> PidByWinPid = new Dictionary<int, int>();
    }

    sealed class Scanner
    {
        static readonly string[] Watched = { "tail.exe", "sleep.exe", "bash.exe", "sh.exe" };
        static readonly Regex PsLine = new Regex(@"^\s*[A-Z]?\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s", RegexOptions.Compiled);

        readonly Dictionary<int, Proc> all = new Dictionary<int, Proc>();
        readonly Dictionary<string, string> familyByDir = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, MsysTable> tables = new Dictionary<string, MsysTable>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<int, bool> verdicts = new Dictionary<int, bool>();
        readonly Dictionary<int, string> reasons;

        public readonly List<string> Trace;

        public Scanner(bool trace)
        {
            if (trace)
            {
                Trace = new List<string>();
                reasons = new Dictionary<int, string>();
            }
        }

        public ScanResult Scan(int minAgeSeconds)
        {
            ScanResult result = new ScanResult();
            Snapshot();

            List<Proc> candidates = new List<Proc>();
            foreach (Proc p in all.Values)
            {
                if (!IsWatched(p.Name)) continue;
                Inspect(p);
                if (p.Accessible && Family(p.Path) != null) candidates.Add(p);
            }
            if (candidates.Count == 0) return result;

            // The Windows snapshot is taken before ps runs, so anything old
            // enough to count that ps does not list is genuinely not an MSYS
            // process (a launcher or an exec stub), not merely "too new".
            foreach (Proc p in candidates)
            {
                string family = Family(p.Path);
                if (tables.ContainsKey(family)) continue;
                MsysTable table = LoadTable(family);
                tables[family] = table;
                if (table == null) result.Error = "Could not run ps.exe in " + family;
            }

            long now = DateTime.UtcNow.ToFileTimeUtc();
            long minAge = (long)minAgeSeconds * 10000000L;
            foreach (Proc p in candidates)
            {
                bool oldEnough = now - p.Created >= minAge;
                if (!oldEnough && Trace == null) continue;
                bool leftover = IsLeftover(p.Pid, 0);
                if (Trace != null)
                {
                    string why;
                    reasons.TryGetValue(p.Pid, out why);
                    string line = string.Format("{0,7}  {1,-10} age {2,6:N0}s  {3,-8} {4}",
                        p.Pid, p.Name, (now - p.Created) / 10000000L,
                        leftover ? (oldEnough ? "LEFTOVER" : "young") : "live", why);
                    if (leftover) line += "  |  " + CommandText.Friendly(CommandText.Read(p.Pid, p.Created));
                    Trace.Add(line);
                }
                if (leftover && oldEnough)
                {
                    Leftover item = new Leftover();
                    item.Pid = p.Pid;
                    item.Created = p.Created;
                    item.Name = p.Name;
                    item.Command = CommandText.Read(p.Pid, p.Created);
                    result.Items.Add(item);
                }
            }
            return result;
        }

        public static int Kill(List<Leftover> items)
        {
            int killed = 0;
            foreach (Leftover item in items)
            {
                IntPtr h = Native.OpenProcess(Native.PROCESS_TERMINATE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, item.Pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    long created, exit, kernel, user;
                    // Same creation time means it is still the process we scanned,
                    // not a new one that happened to reuse the PID.
                    if (Native.GetProcessTimes(h, out created, out exit, out kernel, out user) && created == item.Created)
                    {
                        if (Native.TerminateProcess(h, 1)) killed++;
                    }
                }
                finally { Native.CloseHandle(h); }
            }
            return killed;
        }

        static bool IsWatched(string name)
        {
            foreach (string w in Watched)
                if (string.Equals(w, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        void Snapshot()
        {
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
            if (snap == Native.InvalidHandle) throw new InvalidOperationException("Could not list processes.");
            try
            {
                Native.PROCESSENTRY32 entry = new Native.PROCESSENTRY32();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32));
                if (!Native.Process32FirstW(snap, ref entry)) return;
                do
                {
                    Proc p = new Proc();
                    p.Pid = (int)entry.th32ProcessID;
                    p.ParentPid = (int)entry.th32ParentProcessID;
                    p.Name = entry.szExeFile;
                    all[p.Pid] = p;
                }
                while (Native.Process32NextW(snap, ref entry));
            }
            finally { Native.CloseHandle(snap); }
        }

        void Inspect(Proc p)
        {
            if (p.Inspected) return;
            p.Inspected = true;
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Pid);
            if (h == IntPtr.Zero) return;
            try
            {
                long created, exit, kernel, user;
                if (!Native.GetProcessTimes(h, out created, out exit, out kernel, out user)) return;
                p.Created = created;
                StringBuilder sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (Native.QueryFullProcessImageNameW(h, 0, sb, ref size)) p.Path = sb.ToString(0, (int)size);
                p.Accessible = true;
            }
            finally { Native.CloseHandle(h); }
        }

        // The folder holding msys-2.0.dll if this exe belongs to a Git Bash /
        // MSYS2 install (either a real MSYS program or its bin\ launcher).
        string Family(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string dir;
            try { dir = System.IO.Path.GetDirectoryName(path); }
            catch (ArgumentException) { return null; }
            if (string.IsNullOrEmpty(dir)) return null;

            string family;
            if (familyByDir.TryGetValue(dir, out family)) return family;
            family = null;
            try
            {
                if (File.Exists(System.IO.Path.Combine(dir, "msys-2.0.dll")))
                {
                    family = dir;
                }
                else
                {
                    string alt = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, @"..\usr\bin"));
                    if (File.Exists(System.IO.Path.Combine(alt, "msys-2.0.dll"))) family = alt;
                }
            }
            catch (Exception) { family = null; }
            familyByDir[dir] = family;
            return family;
        }

        static MsysTable LoadTable(string familyDir)
        {
            string exe = System.IO.Path.Combine(familyDir, "ps.exe");
            if (!File.Exists(exe)) return null;
            string output = RunPs(exe);
            if (output == null) return null;

            MsysTable table = new MsysTable();
            foreach (string line in output.Split('\n'))
            {
                Match m = PsLine.Match(line);
                if (!m.Success) continue;
                int pid, ppid, winPid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;
                if (!int.TryParse(m.Groups[2].Value, out ppid)) continue;
                if (!int.TryParse(m.Groups[4].Value, out winPid)) continue;
                table.ParentByPid[pid] = ppid;
                table.WinPidByPid[pid] = winPid;
                table.PidByWinPid[winPid] = pid;
            }
            return table;
        }

        static string RunPs(string exe)
        {
            ProcessStartInfo info = new ProcessStartInfo(exe);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            StringBuilder sb = new StringBuilder();
            try
            {
                using (Process p = new Process())
                {
                    p.StartInfo = info;
                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (sb) sb.Append(e.Data).Append('\n');
                    };
                    p.ErrorDataReceived += delegate { };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(30000))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        return null;
                    }
                    p.WaitForExit();
                    if (p.ExitCode != 0) return null;
                }
            }
            catch (Exception) { return null; }
            lock (sb) return sb.ToString();
        }

        bool IsLeftover(int winPid, int depth)
        {
            bool known;
            if (verdicts.TryGetValue(winPid, out known)) return known;
            verdicts[winPid] = false;
            bool verdict = depth <= 64 && Evaluate(winPid, depth);
            verdicts[winPid] = verdict;
            return verdict;
        }

        // Every "cannot tell" answer here is false: when in doubt, leave it alone.
        bool Evaluate(int winPid, int depth)
        {
            Proc p;
            if (!all.TryGetValue(winPid, out p)) return Because(winPid, false, "not in snapshot");
            Inspect(p);
            if (!p.Accessible) return Because(winPid, false, "cannot inspect");
            if (string.Equals(p.Name, "mintty.exe", StringComparison.OrdinalIgnoreCase))
                return Because(winPid, false, "interactive terminal");

            string family = Family(p.Path);
            if (family != null)
            {
                MsysTable table;
                if (!tables.TryGetValue(family, out table))
                {
                    table = LoadTable(family);
                    tables[family] = table;
                }
                if (table == null) return Because(winPid, false, "ps unavailable");

                int pid, parentPid, parentWinPid;
                if (table.PidByWinPid.TryGetValue(winPid, out pid)
                    && table.ParentByPid.TryGetValue(pid, out parentPid)
                    && parentPid > 1
                    && table.WinPidByPid.TryGetValue(parentPid, out parentWinPid))
                {
                    bool viaParent = IsLeftover(parentWinPid, depth + 1);
                    return Because(winPid, viaParent, "bash parent " + parentWinPid + (viaParent ? " is leftover" : " is live"));
                }
            }

            // Top of a Git Bash chain (or a native launcher / exec stub): here
            // the Windows parent is the truth.
            Proc parent;
            if (!all.TryGetValue(p.ParentPid, out parent)) return Because(winPid, true, "owner " + p.ParentPid + " is gone");
            Inspect(parent);
            if (!parent.Accessible) return Because(winPid, false, "owner " + parent.Name + " cannot be inspected");
            if (parent.Created > p.Created) return Because(winPid, true, "owner is gone (pid reused by " + parent.Name + ")");
            if (Family(parent.Path) == null) return Because(winPid, false, "owned by live " + parent.Name);

            bool viaOwner = IsLeftover(parent.Pid, depth + 1);
            return Because(winPid, viaOwner, "launcher " + parent.Pid + (viaOwner ? " is leftover" : " is live"));
        }

        bool Because(int winPid, bool verdict, string why)
        {
            if (reasons != null) reasons[winPid] = why;
            return verdict;
        }
    }

    // ---------------------------------------------------------------- settings

    static class Settings
    {
        const string KeyPath = @"Software\OrphanSweeper";
        const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "OrphanSweeper";

        public static bool AutoClean = false;
        public static int Threshold = 200;
        public static int MinAgeMinutes = 10;
        public static bool IsFirstRun = true;

        public static void Load()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (key == null) return;
                    IsFirstRun = false;
                    AutoClean = ReadInt(key, "AutoClean", 0) != 0;
                    Threshold = Clamp(ReadInt(key, "Threshold", 200), 1, 100000);
                    MinAgeMinutes = Clamp(ReadInt(key, "MinAgeMinutes", 10), 1, 1440);
                }
            }
            catch (Exception) { }
        }

        public static void Save()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    key.SetValue("AutoClean", AutoClean ? 1 : 0, RegistryValueKind.DWord);
                    key.SetValue("Threshold", Threshold, RegistryValueKind.DWord);
                    key.SetValue("MinAgeMinutes", MinAgeMinutes, RegistryValueKind.DWord);
                }
                IsFirstRun = false;
            }
            catch (Exception) { }
        }

        static string RunCommand
        {
            get { return "\"" + Application.ExecutablePath + "\" --tray"; }
        }

        public static bool StartWithWindows
        {
            get
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunPath))
                        return key != null && key.GetValue(RunName) != null;
                }
                catch (Exception) { return false; }
            }
            set
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunPath))
                    {
                        if (value) key.SetValue(RunName, RunCommand, RegistryValueKind.String);
                        else key.DeleteValue(RunName, false);
                    }
                }
                catch (Exception) { }
            }
        }

        // Keeps the startup entry pointing at this exe if it was moved.
        public static void RefreshStartupPath()
        {
            if (StartWithWindows) StartWithWindows = true;
        }

        static int ReadInt(RegistryKey key, string name, int fallback)
        {
            object value = key.GetValue(name);
            return value is int ? (int)value : fallback;
        }

        static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }
    }

    // ---------------------------------------------------------------- errors

    // Unexpected errors are written to %LOCALAPPDATA%\OrphanSweeper\error.log
    // rather than shown as a raw .NET exception dialog.
    static class ErrorLog
    {
        const long StartOverAboveBytes = 256 * 1024;
        static readonly object Gate = new object();

        // Called (on the window thread) after an error has been logged.
        public static Action Logged;

        // Set by the --diag self-test so it does not write to the real log.
        public static string OverridePath;

        public static string FilePath
        {
            get
            {
                if (OverridePath != null) return OverridePath;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(Path.Combine(local, "OrphanSweeper"), "error.log");
            }
        }

        public static void Write(string where, Exception error)
        {
            lock (Gate)
            {
                try
                {
                    string file = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    if (File.Exists(file) && new FileInfo(file).Length > StartOverAboveBytes) File.Delete(file);
                    string entry = string.Format("{0:yyyy-MM-dd HH:mm:ss}  [{1}]{2}{3}{2}{2}",
                        DateTime.Now, where, Environment.NewLine, error);
                    File.AppendAllText(file, entry, new UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }
    }

    // ---------------------------------------------------------------- history

    sealed class HistoryEntry
    {
        public DateTime When;
        public bool Auto;
        public int Removed;
        public string Detail;
    }

    // One line per cleanup in %LOCALAPPDATA%\OrphanSweeper\history.tsv:
    //   time <tab> auto|manual <tab> removed <tab> breakdown
    static class History
    {
        const long TrimAboveBytes = 256 * 1024;
        static readonly object Gate = new object();
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        public static string FilePath
        {
            get
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(Path.Combine(local, "OrphanSweeper"), "history.tsv");
            }
        }

        public static void Add(HistoryEntry entry)
        {
            lock (Gate)
            {
                try
                {
                    string file = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    string line = string.Join("\t", new string[] {
                        entry.When.ToString("o", CultureInfo.InvariantCulture),
                        entry.Auto ? "auto" : "manual",
                        entry.Removed.ToString(CultureInfo.InvariantCulture),
                        (entry.Detail ?? "").Replace('\t', ' ') });
                    File.AppendAllText(file, line + Environment.NewLine, Utf8);

                    // Keep the file small forever: drop the older half when it grows.
                    if (new FileInfo(file).Length > TrimAboveBytes)
                    {
                        string[] lines = File.ReadAllLines(file, Utf8);
                        string[] newer = new string[lines.Length / 2];
                        Array.Copy(lines, lines.Length - newer.Length, newer, 0, newer.Length);
                        File.WriteAllLines(file, newer, Utf8);
                    }
                }
                catch (Exception) { }
            }
        }

        // Newest first.
        public static List<HistoryEntry> Load()
        {
            List<HistoryEntry> list = new List<HistoryEntry>();
            lock (Gate)
            {
                try
                {
                    string file = FilePath;
                    if (!File.Exists(file)) return list;
                    foreach (string line in File.ReadAllLines(file, Utf8))
                    {
                        string[] parts = line.Split('\t');
                        if (parts.Length < 3) continue;
                        DateTime when;
                        int removed;
                        if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when)) continue;
                        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out removed)) continue;
                        HistoryEntry entry = new HistoryEntry();
                        entry.When = when.ToLocalTime();
                        entry.Auto = parts[1] == "auto";
                        entry.Removed = removed;
                        entry.Detail = parts.Length > 3 ? parts[3] : "";
                        list.Add(entry);
                    }
                }
                catch (Exception) { }
            }
            list.Reverse();
            return list;
        }
    }

    // ---------------------------------------------------------------- drawing

    static class Ui
    {
        public static readonly Color Blue = Color.FromArgb(37, 99, 235);
        public static readonly Color Green = Color.FromArgb(22, 163, 74);
        public static readonly Color Red = Color.FromArgb(220, 38, 38);
        public static readonly Color Slate = Color.FromArgb(100, 116, 139);
        public static readonly Color Text = Color.FromArgb(31, 41, 55);
        public static readonly Color Muted = Color.FromArgb(107, 114, 128);
        public static readonly Color Line = Color.FromArgb(229, 231, 235);
        public static readonly Color Border = Color.FromArgb(203, 213, 225);

        public static Color StateColor(ScanResult r)
        {
            if (r == null || r.Error != null) return Slate;
            if (r.Count == 0) return Green;
            return r.Count >= Settings.Threshold ? Red : Blue;
        }

        public static string BadgeText(ScanResult r)
        {
            if (r == null) return "…";
            if (r.Error != null) return "!";
            int n = r.Count;
            if (n < 1000) return n.ToString();
            return n < 100000 ? (n / 1000) + "k" : "99k";
        }

        // "Last cleanup: today 5:56 PM  ·  2,184 removed (auto)"
        public static string DescribeCleanup(HistoryEntry entry)
        {
            if (entry == null) return "No cleanups yet";
            DateTime today = DateTime.Now.Date;
            string day;
            if (entry.When.Date == today) day = "today";
            else if (entry.When.Date == today.AddDays(-1)) day = "yesterday";
            else day = entry.When.ToString(entry.When.Year == today.Year ? "MMM d" : "MMM d, yyyy");
            return string.Format("Last cleanup: {0} {1:t}  ·  {2:N0} removed{3}",
                day, entry.When, entry.Removed, entry.Auto ? " (auto)" : "");
        }

        // Secondary (white, outlined) button.
        public static void Outline(Button button)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = Border;
            button.BackColor = Color.White;
            button.UseVisualStyleBackColor = false;
        }

        public static GraphicsPath Rounded(RectangleF rect, float radius)
        {
            float d = radius * 2;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // The tray icon: a rounded tile with the count written on it.
        public static Bitmap Badge(int size, string text, Color background)
        {
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (GraphicsPath path = Rounded(new RectangleF(0, 0, size, size), size * 0.22f))
                using (SolidBrush fill = new SolidBrush(background))
                    g.FillPath(fill, path);

                StringFormat format = StringFormat.GenericTypographic;
                float em = size * 0.80f;
                float width;
                using (Font probe = new Font("Segoe UI", em, FontStyle.Bold, GraphicsUnit.Pixel))
                    width = g.MeasureString(text, probe, PointF.Empty, format).Width;
                float room = size * 0.90f;
                if (width > room) em = em * room / width;

                using (Font font = new Font("Segoe UI", em, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    SizeF measured = g.MeasureString(text, font, PointF.Empty, format);
                    float x = (size - measured.Width) / 2f;
                    float y = (size - measured.Height) / 2f - em * 0.04f;
                    g.DrawString(text, font, Brushes.White, x, y, format);
                }
            }
            return bmp;
        }
    }

    // ---------------------------------------------------------------- window

    enum BusyState { Idle, Checking, Cleaning }

    // A borderless button that looks like a hyperlink. It is a real button
    // rather than a LinkLabel so the keyboard and accessibility tools treat
    // it exactly like the other buttons.
    sealed class LinkButton : Button
    {
        public LinkButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            FlatAppearance.MouseOverBackColor = Color.White;
            FlatAppearance.MouseDownBackColor = Color.White;
            BackColor = Color.White;
            ForeColor = Ui.Blue;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            TextAlign = ContentAlignment.MiddleRight;
        }

        // Never draw the heavy "default button" outline.
        public override void NotifyDefault(bool value) { base.NotifyDefault(false); }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            Font = new Font(Font, FontStyle.Underline);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            Font = new Font(Font, FontStyle.Regular);
        }
    }

    sealed class MainForm : Form
    {
        public event EventHandler CleanRequested;
        public event EventHandler RecheckRequested;
        public event EventHandler HistoryRequested;
        public event EventHandler DetailsRequested;
        public event EventHandler SettingsChanged;
        public bool AllowClose;

        readonly Label countLabel = new Label();
        readonly Label captionLabel = new Label();
        readonly Label detailLabel = new Label();
        readonly Label statusLabel = new Label();
        readonly Label cleanupLabel = new Label();
        readonly LinkButton historyLink = new LinkButton();
        readonly LinkButton detailsLink = new LinkButton();
        readonly Button cleanButton = new Button();
        readonly Button recheckButton = new Button();
        readonly CheckBox autoBox = new CheckBox();
        readonly NumericUpDown thresholdBox = new NumericUpDown();
        readonly Label ageLabel = new Label();
        readonly NumericUpDown ageBox = new NumericUpDown();
        readonly CheckBox startBox = new CheckBox();
        bool loading;
        BusyState busy = BusyState.Idle;
        int shownCount;
        readonly float scale;

        // Layout is written in 96-DPI pixels and scaled by hand. WinForms'
        // own auto-scaling sizes labels that inherit the form font twice.
        int S(int value) { return (int)Math.Round(value * scale); }

        void Place(Control control, int x, int y, int width, int height)
        {
            control.SetBounds(S(x), S(y), Math.Max(1, S(width)), Math.Max(1, S(height)));
        }

        public MainForm()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Text = "Orphan Sweeper";
            Font = new Font("Segoe UI", 9F);
            BackColor = Color.White;
            ForeColor = Ui.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(S(360), S(392));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            Place(countLabel, 0, 14, 360, 76);
            countLabel.Font = new Font("Segoe UI Semilight", 40F);
            countLabel.TextAlign = ContentAlignment.MiddleCenter;
            countLabel.Text = "…";
            countLabel.ForeColor = Ui.Slate;

            Place(captionLabel, 0, 92, 360, 22);
            captionLabel.Font = new Font("Segoe UI", 10F);
            captionLabel.TextAlign = ContentAlignment.MiddleCenter;
            captionLabel.Text = "leftover Git Bash processes";

            Place(detailLabel, 12, 116, 336, 20);
            detailLabel.ForeColor = Ui.Muted;
            detailLabel.TextAlign = ContentAlignment.MiddleCenter;
            detailLabel.Text = "Checking…";

            Place(cleanButton, 24, 152, 204, 40);
            cleanButton.FlatStyle = FlatStyle.Flat;
            cleanButton.FlatAppearance.BorderSize = 0;
            cleanButton.Font = new Font("Segoe UI Semibold", 10F);
            cleanButton.Text = "Clean now";
            cleanButton.UseVisualStyleBackColor = false;
            cleanButton.Click += delegate { if (CleanRequested != null) CleanRequested(this, EventArgs.Empty); };

            Place(recheckButton, 236, 152, 100, 40);
            Ui.Outline(recheckButton);
            recheckButton.Font = new Font("Segoe UI", 10F);
            recheckButton.Text = "Re-check";
            recheckButton.Click += delegate { if (RecheckRequested != null) RecheckRequested(this, EventArgs.Empty); };

            Label rule1 = new Label();
            Place(rule1, 24, 212, 312, 1);
            rule1.BackColor = Ui.Line;

            autoBox.AutoSize = true;
            autoBox.Location = new Point(S(24), S(230));
            autoBox.Text = "Auto-clean when the count reaches";
            autoBox.CheckedChanged += OnOptionChanged;

            Place(thresholdBox, 266, 228, 70, 23);
            thresholdBox.Minimum = 1;
            thresholdBox.Maximum = 100000;
            thresholdBox.Increment = 50;
            thresholdBox.TextAlign = HorizontalAlignment.Right;
            thresholdBox.ValueChanged += OnOptionChanged;

            ageLabel.AutoSize = true;
            ageLabel.Location = new Point(S(21), S(264));
            ageLabel.Text = "Ignore processes newer than (minutes)";

            Place(ageBox, 266, 261, 70, 23);
            ageBox.Minimum = 1;
            ageBox.Maximum = 1440;
            ageBox.TextAlign = HorizontalAlignment.Right;
            ageBox.ValueChanged += OnOptionChanged;

            startBox.AutoSize = true;
            startBox.Location = new Point(S(24), S(296));
            startBox.Text = "Start with Windows";
            startBox.CheckedChanged += OnOptionChanged;

            Label rule2 = new Label();
            Place(rule2, 24, 330, 312, 1);
            rule2.BackColor = Ui.Line;

            Place(statusLabel, 21, 338, 180, 20);
            statusLabel.Font = new Font("Segoe UI", 8.25F);
            statusLabel.ForeColor = Ui.Muted;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.AutoEllipsis = true;

            Place(historyLink, 268, 336, 72, 24);
            historyLink.Font = new Font("Segoe UI", 8.25F);
            historyLink.Text = "History";
            historyLink.Click += delegate { if (HistoryRequested != null) HistoryRequested(this, EventArgs.Empty); };

            Place(detailsLink, 204, 336, 68, 24);
            detailsLink.Font = new Font("Segoe UI", 8.25F);
            detailsLink.Text = "Details";
            detailsLink.Click += delegate { if (DetailsRequested != null) DetailsRequested(this, EventArgs.Empty); };

            Place(cleanupLabel, 21, 358, 318, 20);
            cleanupLabel.Font = new Font("Segoe UI", 8.25F);
            cleanupLabel.ForeColor = Ui.Muted;
            cleanupLabel.TextAlign = ContentAlignment.MiddleLeft;
            cleanupLabel.AutoEllipsis = true;

            Controls.AddRange(new Control[] {
                countLabel, captionLabel, detailLabel, cleanButton, recheckButton, rule1,
                autoBox, thresholdBox, ageLabel, ageBox, startBox, rule2,
                statusLabel, detailsLink, historyLink, cleanupLabel });

            LoadOptions();
            StyleButtons();
            ResumeLayout(false);
            PerformLayout();
        }

        public void LoadOptions()
        {
            loading = true;
            autoBox.Checked = Settings.AutoClean;
            thresholdBox.Value = Settings.Threshold;
            ageBox.Value = Settings.MinAgeMinutes;
            startBox.Checked = Settings.StartWithWindows;
            loading = false;
        }

        void OnOptionChanged(object sender, EventArgs e)
        {
            if (loading) return;
            Settings.AutoClean = autoBox.Checked;
            Settings.Threshold = (int)thresholdBox.Value;
            Settings.MinAgeMinutes = (int)ageBox.Value;
            Settings.Save();
            if (sender == startBox) Settings.StartWithWindows = startBox.Checked;
            if (SettingsChanged != null) SettingsChanged(this, EventArgs.Empty);
        }

        public void SetBusy(BusyState state)
        {
            busy = state;
            StyleButtons();
        }

        void StyleButtons()
        {
            bool idle = busy == BusyState.Idle;
            bool canClean = idle && shownCount > 0;
            cleanButton.Enabled = canClean;
            cleanButton.Text = busy == BusyState.Cleaning ? "Cleaning…" : "Clean now";
            cleanButton.BackColor = canClean ? Ui.Blue : Ui.Line;
            cleanButton.ForeColor = canClean ? Color.White : Ui.Muted;
            cleanButton.Cursor = canClean ? Cursors.Hand : Cursors.Default;

            recheckButton.Enabled = idle;
            recheckButton.Text = busy == BusyState.Checking ? "Checking…" : "Re-check";
            recheckButton.ForeColor = idle ? Ui.Text : Ui.Muted;
            recheckButton.Cursor = idle ? Cursors.Hand : Cursors.Default;
        }

        public void Apply(ScanResult result, string status)
        {
            shownCount = result.Error == null ? result.Count : 0;
            countLabel.Text = result.Error != null && result.Count == 0 ? "?" : result.Count.ToString("N0");
            countLabel.ForeColor = Ui.StateColor(result);
            captionLabel.Text = result.Count == 1 ? "leftover Git Bash process" : "leftover Git Bash processes";
            if (result.Error != null) detailLabel.Text = result.Error;
            else if (result.Count == 0) detailLabel.Text = "Nothing to clean up";
            else detailLabel.Text = result.Breakdown();
            statusLabel.Text = status;
            StyleButtons();
        }

        public void SetLastCleanup(string text)
        {
            cleanupLabel.Text = text;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the visible window (X, Alt+F4, or a close request from another
            // program) only hides it; the app keeps living in the tray. A close
            // request while it is already hidden (taskkill, an installer) or Windows
            // shutting down really closes it, and TrayApp then exits the whole app.
            // This deliberately keys off Visible, not CloseReason: WinForms keeps
            // reporting a stale UserClosing after an earlier cancelled close.
            bool shuttingDown = e.CloseReason == CloseReason.WindowsShutDown
                || e.CloseReason == CloseReason.ApplicationExitCall;
            if (!AllowClose && !shuttingDown && Visible)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }
    }

    // ---------------------------------------------------------------- history window

    // Lists past cleanups, newest first: the latest ten, then ten more per click.
    sealed class HistoryForm : Form
    {
        const int PageSize = 10;

        readonly ListView list = new ListView();
        readonly Label emptyLabel = new Label();
        readonly Label summaryLabel = new Label();
        readonly Button moreButton = new Button();
        readonly List<HistoryEntry> preset;
        readonly float scale;
        List<HistoryEntry> entries = new List<HistoryEntry>();
        int shown = PageSize;

        int S(int value) { return (int)Math.Round(value * scale); }

        // preset: entries to show instead of the saved history (previews only).
        public HistoryForm(List<HistoryEntry> preset)
        {
            this.preset = preset;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Text = "Cleanup history";
            Font = new Font("Segoe UI", 9F);
            BackColor = Color.White;
            ForeColor = Ui.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(S(500), S(340));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            list.SetBounds(S(16), S(14), S(468), S(262));
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.BorderStyle = BorderStyle.None;
            list.Columns.Add("When", S(176));
            list.Columns.Add("Type", S(64));
            list.Columns.Add("Removed", S(68), HorizontalAlignment.Right);
            list.Columns.Add("What", S(140));

            emptyLabel.SetBounds(S(16), S(14), S(468), S(262));
            emptyLabel.ForeColor = Ui.Muted;
            emptyLabel.TextAlign = ContentAlignment.MiddleCenter;
            emptyLabel.Text = "No cleanups yet.\nEvery manual and automatic cleanup will be listed here.";

            Label rule = new Label();
            rule.SetBounds(S(16), S(284), S(468), Math.Max(1, S(1)));
            rule.BackColor = Ui.Line;

            summaryLabel.SetBounds(S(13), S(295), S(330), S(30));
            summaryLabel.ForeColor = Ui.Muted;
            summaryLabel.TextAlign = ContentAlignment.MiddleLeft;

            moreButton.SetBounds(S(364), S(295), S(120), S(30));
            Ui.Outline(moreButton);
            moreButton.Cursor = Cursors.Hand;
            moreButton.Click += delegate { LoadMore(); };

            Controls.AddRange(new Control[] { list, emptyLabel, rule, summaryLabel, moreButton });
            ResumeLayout(false);
            PerformLayout();
        }

        // Re-reads the saved history, keeping however many rows are already shown.
        public void Reload()
        {
            entries = preset != null ? preset : History.Load();
            Render();
        }

        public void LoadMore()
        {
            shown += PageSize;
            Render();
            if (list.Items.Count > 0) list.EnsureVisible(list.Items.Count - 1);
        }

        void Render()
        {
            int count = Math.Min(shown, entries.Count);
            list.BeginUpdate();
            list.Items.Clear();
            for (int i = 0; i < count; i++)
            {
                HistoryEntry entry = entries[i];
                ListViewItem item = new ListViewItem(entry.When.ToString("MMM d, yyyy") + "   " + entry.When.ToString("T"));
                item.SubItems.Add(entry.Auto ? "Auto" : "Manual");
                item.SubItems.Add(entry.Removed.ToString("N0"));
                item.SubItems.Add(entry.Detail);
                list.Items.Add(item);
            }
            list.EndUpdate();

            bool any = entries.Count > 0;
            int remaining = entries.Count - count;
            list.Visible = any;
            emptyLabel.Visible = !any;
            moreButton.Visible = remaining > 0;
            if (remaining > 0) moreButton.Text = "Load " + Math.Min(PageSize, remaining) + " more";
            if (!any) summaryLabel.Text = "";
            else if (remaining > 0) summaryLabel.Text = string.Format("Showing the latest {0:N0} of {1:N0} cleanups", count, entries.Count);
            else if (entries.Count == 1) summaryLabel.Text = "1 cleanup";
            else summaryLabel.Text = string.Format("All {0:N0} cleanups shown", entries.Count);
        }
    }

    // ---------------------------------------------------------------- details window

    // Lists the leftovers the latest scan found, with what each one is
    // running, so a job someone started in the background on purpose can be
    // spotted before cleaning. Purely a view: it never ends anything.
    sealed class DetailsForm : Form
    {
        readonly ListView list = new ListView();
        readonly Label emptyLabel = new Label();
        readonly TextBox fullText = new TextBox();
        readonly Label summaryLabel = new Label();
        readonly float scale;
        List<Leftover> items = new List<Leftover>();

        int S(int value) { return (int)Math.Round(value * scale); }

        public DetailsForm()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Text = "Leftover processes";
            Font = new Font("Segoe UI", 9F);
            BackColor = Color.White;
            ForeColor = Ui.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(S(640), S(402));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            list.SetBounds(S(16), S(14), S(608), S(226));
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.BorderStyle = BorderStyle.None;
            list.ShowItemToolTips = true;
            list.Columns.Add("PID", S(64), HorizontalAlignment.Right);
            list.Columns.Add("Program", S(70));
            list.Columns.Add("Age", S(88));
            list.Columns.Add("Running", S(366));
            list.SelectedIndexChanged += delegate { ShowSelected(); };

            emptyLabel.SetBounds(S(16), S(14), S(608), S(226));
            emptyLabel.ForeColor = Ui.Muted;
            emptyLabel.TextAlign = ContentAlignment.MiddleCenter;

            Label rule = new Label();
            rule.SetBounds(S(16), S(248), S(608), Math.Max(1, S(1)));
            rule.BackColor = Ui.Line;

            Label fullCaption = new Label();
            fullCaption.SetBounds(S(13), S(256), S(400), S(18));
            fullCaption.Font = new Font("Segoe UI", 8.25F);
            fullCaption.ForeColor = Ui.Muted;
            fullCaption.Text = "Full command line of the selected process";

            fullText.SetBounds(S(16), S(276), S(608), S(72));
            fullText.Multiline = true;
            fullText.ReadOnly = true;
            fullText.WordWrap = true;
            fullText.ScrollBars = ScrollBars.Vertical;
            fullText.BackColor = Color.FromArgb(247, 247, 247);
            fullText.BorderStyle = BorderStyle.None;
            fullText.Font = new Font("Consolas", 8.25F);

            summaryLabel.SetBounds(S(13), S(354), S(614), S(40));
            summaryLabel.Font = new Font("Segoe UI", 8.25F);
            summaryLabel.ForeColor = Ui.Muted;
            summaryLabel.TextAlign = ContentAlignment.MiddleLeft;

            Controls.AddRange(new Control[] { list, emptyLabel, rule, fullCaption, fullText, summaryLabel });
            ResumeLayout(false);
            PerformLayout();
        }

        public int RowCount { get { return list.Items.Count; } }

        public void Apply(ScanResult result, DateTime checkedAt)
        {
            int selectedPid = list.SelectedItems.Count > 0 ? (int)list.SelectedItems[0].Tag : -1;

            items = result == null ? new List<Leftover>() : new List<Leftover>(result.Items);
            // Oldest first, which also keeps a parent next to what it started.
            items.Sort(delegate(Leftover a, Leftover b)
            {
                int byAge = a.Created.CompareTo(b.Created);
                return byAge != 0 ? byAge : a.Pid.CompareTo(b.Pid);
            });

            list.BeginUpdate();
            list.Items.Clear();
            ListViewItem reselect = null;
            foreach (Leftover leftover in items)
            {
                string program = leftover.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? leftover.Name.Substring(0, leftover.Name.Length - 4) : leftover.Name;
                string running = CommandText.Friendly(leftover.Command);
                ListViewItem row = new ListViewItem(leftover.Pid.ToString());
                row.Tag = leftover.Pid;
                row.SubItems.Add(program);
                row.SubItems.Add(leftover.Created == 0 ? "" : CommandText.Age(leftover.Created));
                row.SubItems.Add(running);
                row.ToolTipText = running;
                list.Items.Add(row);
                if (leftover.Pid == selectedPid) reselect = row;
            }
            list.EndUpdate();

            bool any = items.Count > 0;
            list.Visible = any;
            emptyLabel.Visible = !any;
            if (result != null && result.Error != null) emptyLabel.Text = "The last check failed:\n" + result.Error;
            else emptyLabel.Text = "No leftover Git Bash processes right now.\nAnything still owned by an open session is not listed.";

            if (reselect == null && any) reselect = list.Items[0];
            if (reselect != null) { reselect.Selected = true; reselect.Focused = true; }
            ShowSelected();

            string when = checkedAt == DateTime.MinValue ? "" : "  ·  checked " + checkedAt.ToString("T");
            if (!any) summaryLabel.Text = "Nothing to clean up" + when;
            else summaryLabel.Text = string.Format(
                "{0:N0} leftover process{1}{2}\nA job started in the background on purpose looks the same. Check before pressing Clean now, which ends all of these.",
                items.Count, items.Count == 1 ? "" : "es", when);
        }

        void ShowSelected()
        {
            if (list.SelectedItems.Count == 0) { fullText.Text = ""; return; }
            int pid = (int)list.SelectedItems[0].Tag;
            foreach (Leftover leftover in items)
            {
                if (leftover.Pid != pid) continue;
                fullText.Text = leftover.Command ?? "(the command line could not be read)";
                return;
            }
        }
    }

    // ---------------------------------------------------------------- tray app

    sealed class TrayApp : ApplicationContext
    {
        const int ScanIntervalMs = 30000;

        readonly NotifyIcon tray = new NotifyIcon();
        readonly MainForm form = new MainForm();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly RegisteredWaitHandle showRegistration;
        readonly RegisteredWaitHandle quitRegistration;

        // Scan state. Only touched on the window thread: every caller of
        // RequestScan runs there, and the worker hands its result back with
        // BeginInvoke, so no locking is needed.
        bool scanning;
        bool cleanQueued;
        bool recheckQueued;
        ScanResult last;
        DateTime lastChecked;
        HistoryEntry latestCleanup;
        HistoryForm historyForm;
        DetailsForm detailsForm;
        string badgeKey;
        Icon badgeIcon;
        IntPtr badgeHandle;
        bool quitting;
        bool mainFormClosed;
        DateTime lastErrorNotice;

        public TrayApp(bool showWindow, EventWaitHandle showSignal, EventWaitHandle quitSignal)
        {
            IntPtr handle = form.Handle; // needed so background scans can post back

            // The main window normally only hides. If it is ever really closed
            // (Windows shutting down, a close request from another program), exit
            // the whole app rather than linger in the tray with no window to show.
            form.FormClosed += delegate
            {
                mainFormClosed = true;
                Quit();
            };
            ErrorLog.Logged = OnErrorLogged;
            form.CleanRequested += delegate { RequestScan(true, true); };
            form.RecheckRequested += delegate { RequestScan(false, true); };
            form.HistoryRequested += delegate { ShowHistory(); };
            form.DetailsRequested += delegate { ShowDetails(); };
            form.SettingsChanged += delegate
            {
                if (last != null) Present(last);
                RequestScan(false, false);
            };

            List<HistoryEntry> saved = History.Load();
            if (saved.Count > 0) latestCleanup = saved[0];
            form.SetLastCleanup(Ui.DescribeCleanup(latestCleanup));

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, delegate { ShowWindow(); });
            menu.Items.Add("Re-check", null, delegate { RequestScan(false, true); });
            menu.Items.Add("Clean now", null, delegate { RequestScan(true, true); });
            menu.Items.Add("Details", null, delegate { ShowDetails(); });
            menu.Items.Add("History", null, delegate { ShowHistory(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Quit(); });

            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowWindow();
            };
            UpdateTray(null);
            tray.Visible = true;

            // A second launch of the exe signals this one to show its window.
            showRegistration = ThreadPool.RegisterWaitForSingleObject(showSignal, delegate
            {
                try { form.BeginInvoke(new MethodInvoker(ShowWindow)); }
                catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, false);

            // "OrphanSweeper.exe --quit" asks this one to exit cleanly.
            quitRegistration = ThreadPool.RegisterWaitForSingleObject(quitSignal, delegate
            {
                try { form.BeginInvoke(new MethodInvoker(Quit)); }
                catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, true);

            timer.Interval = ScanIntervalMs;
            timer.Tick += delegate { RequestScan(false, false); };
            timer.Start();

            if (showWindow) ShowWindow();
            else RequestScan(false, false);
        }

        void OnErrorLogged()
        {
            if (quitting || (DateTime.Now - lastErrorNotice).TotalMinutes < 10) return;
            lastErrorNotice = DateTime.Now;
            tray.ShowBalloonTip(8000, "Orphan Sweeper",
                "Something went wrong, but Orphan Sweeper is still running. Details were saved to error.log.",
                ToolTipIcon.Warning);
        }

        void ShowWindow()
        {
            if (quitting || form.IsDisposed) return;
            if (!form.Visible)
            {
                Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                form.Location = new Point(area.Right - form.Width - 16, area.Bottom - form.Height - 16);
                form.LoadOptions();
                form.Show();
            }
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
            RequestScan(false, false);
        }

        // Where a secondary window opens: beside the main window when it is
        // showing, otherwise in the corner near the tray.
        Point SideLocation(Form window)
        {
            Rectangle area = form.Visible
                ? Screen.FromControl(form).WorkingArea
                : Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = area.Right - window.Width - 16;
            int y = area.Bottom - window.Height - 16;
            if (form.Visible)
            {
                int beside = form.Left - window.Width - 12;
                if (beside >= area.Left)
                {
                    x = beside;
                    y = Math.Max(area.Top, form.Bottom - window.Height);
                }
            }
            return new Point(x, y);
        }

        void ShowDetails()
        {
            if (quitting) return;
            if (detailsForm == null)
            {
                detailsForm = new DetailsForm();
                detailsForm.FormClosed += delegate { detailsForm = null; };
                detailsForm.Location = SideLocation(detailsForm);
                detailsForm.Apply(last, last == null ? DateTime.MinValue : lastChecked);
                detailsForm.Show();
            }
            if (detailsForm.WindowState == FormWindowState.Minimized) detailsForm.WindowState = FormWindowState.Normal;
            detailsForm.Activate();
            // Show the current state, not the one from up to 30 seconds ago.
            RequestScan(false, false);
        }

        void ShowHistory()
        {
            if (quitting) return;
            if (historyForm == null)
            {
                historyForm = new HistoryForm(null);
                historyForm.FormClosed += delegate { historyForm = null; };
                historyForm.Location = SideLocation(historyForm);
                historyForm.Reload();
                historyForm.Show();
            }
            if (historyForm.WindowState == FormWindowState.Minimized) historyForm.WindowState = FormWindowState.Normal;
            historyForm.Activate();
        }

        void Quit()
        {
            if (quitting) return;
            quitting = true;
            timer.Stop();
            showRegistration.Unregister(null);
            quitRegistration.Unregister(null);
            if (historyForm != null) historyForm.Close();
            if (detailsForm != null) detailsForm.Close();
            tray.Visible = false;
            form.AllowClose = true;
            if (!mainFormClosed) form.Close();
            ExitThread();
        }

        // clean: also remove what the scan finds. manual: the user asked for
        // it, so show progress on the buttons (timer scans stay silent).
        void RequestScan(bool clean, bool manual)
        {
            if (quitting) return;
            if (scanning)
            {
                // A scan is already running (often the silent one that opening
                // the window or the 30-second timer starts). Its result may
                // predate the click, so queue a fresh scan to run right after it
                // and show the user their click was taken.
                if (clean)
                {
                    cleanQueued = true;
                    form.SetBusy(BusyState.Cleaning);
                }
                else if (manual)
                {
                    recheckQueued = true;
                    if (!cleanQueued) form.SetBusy(BusyState.Checking);
                }
                return;
            }
            scanning = true;
            if (clean) form.SetBusy(BusyState.Cleaning);
            else if (manual) form.SetBusy(BusyState.Checking);

            int minAgeSeconds = Settings.MinAgeMinutes * 60;
            bool auto = Settings.AutoClean;
            int threshold = Settings.Threshold;

            ThreadPool.QueueUserWorkItem(delegate
            {
                ScanResult result;
                HistoryEntry cleaned = null;
                try
                {
                    result = new Scanner(false).Scan(minAgeSeconds);
                    bool wanted = clean || (auto && result.Count >= threshold);
                    if (wanted && result.Error == null && result.Count > 0)
                    {
                        HistoryEntry entry = new HistoryEntry();
                        entry.Auto = !clean;
                        entry.Detail = result.Breakdown();
                        entry.Removed = Scanner.Kill(result.Items);
                        entry.When = DateTime.Now;
                        History.Add(entry);
                        cleaned = entry;
                        Thread.Sleep(500);
                        result = new Scanner(false).Scan(minAgeSeconds);
                    }
                }
                catch (Exception ex)
                {
                    result = ScanResult.Failed(ex.Message);
                }
                try
                {
                    form.BeginInvoke(new MethodInvoker(delegate { OnScanDone(result, cleaned); }));
                }
                catch (InvalidOperationException) { }
            });
        }

        // cleaned: the cleanup this scan performed, or null if it only looked.
        void OnScanDone(ScanResult result, HistoryEntry cleaned)
        {
            scanning = false;
            if (quitting) return;
            last = result;
            lastChecked = DateTime.Now;
            if (cleaned != null)
            {
                latestCleanup = cleaned;
                if (historyForm != null) historyForm.Reload();
                if (cleaned.Auto)
                {
                    tray.ShowBalloonTip(5000, "Orphan Sweeper",
                        string.Format("Auto-cleaned {0:N0} leftover Git Bash process{1}.", cleaned.Removed, cleaned.Removed == 1 ? "" : "es"),
                        ToolTipIcon.Info);
                }
            }
            // Run whatever the user asked for while this scan was running. A
            // clean scans afresh too, so it also covers a queued re-check.
            if (cleanQueued)
            {
                cleanQueued = false;
                recheckQueued = false;
                RequestScan(true, true);
            }
            else if (recheckQueued)
            {
                recheckQueued = false;
                RequestScan(false, true);
            }
            else
            {
                form.SetBusy(BusyState.Idle);
            }
            Present(result);
        }

        void Present(ScanResult result)
        {
            form.Apply(result, "Last checked " + lastChecked.ToString("T"));
            form.SetLastCleanup(Ui.DescribeCleanup(latestCleanup));
            if (detailsForm != null) detailsForm.Apply(result, lastChecked);
            UpdateTray(result);
        }

        void UpdateTray(ScanResult result)
        {
            int size = SystemInformation.SmallIconSize.Width;
            string text = Ui.BadgeText(result);
            Color color = Ui.StateColor(result);
            string key = text + "|" + color.ToArgb() + "|" + size;
            if (key != badgeKey)
            {
                using (Bitmap bmp = Ui.Badge(size, text, color))
                {
                    IntPtr handle = bmp.GetHicon();
                    Icon icon = Icon.FromHandle(handle);
                    tray.Icon = icon;
                    if (badgeIcon != null) badgeIcon.Dispose();
                    if (badgeHandle != IntPtr.Zero) Native.DestroyIcon(badgeHandle);
                    badgeIcon = icon;
                    badgeHandle = handle;
                    badgeKey = key;
                }
            }
            tray.Text = TipText(result);
        }

        // NotifyIcon tooltips are limited to 63 characters.
        static string TipText(ScanResult result)
        {
            if (result == null) return "Orphan Sweeper: checking…";
            string tip;
            if (result.Error != null) tip = "Orphan Sweeper: " + result.Error;
            else if (result.Count == 1) tip = "Orphan Sweeper: 1 leftover process";
            else tip = string.Format("Orphan Sweeper: {0:N0} leftover processes", result.Count);
            if (result.Error == null && result.Count > 0)
            {
                string detail = result.Breakdown().Replace("  ·  ", ", ");
                if (tip.Length + 1 + detail.Length <= 63) tip += "\n" + detail;
            }
            return tip.Length <= 63 ? tip : tip.Substring(0, 63);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tray.Dispose();
                timer.Dispose();
                if (badgeHandle != IntPtr.Zero) Native.DestroyIcon(badgeHandle);
            }
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- diagnostics

    // "OrphanSweeper.exe --diag <folder>" writes a scan report and preview
    // images without touching the tray, the startup entry or any process.
    static class Diag
    {
        public static void Run(string folder)
        {
            Directory.CreateDirectory(folder);
            Scanner scanner = new Scanner(true);
            ScanResult result;
            try { result = scanner.Scan(Settings.MinAgeMinutes * 60); }
            catch (Exception ex) { result = ScanResult.Failed(ex.ToString()); }

            List<string> lines = new List<string>();
            lines.Add(string.Format("count={0} error={1} minAgeMinutes={2}", result.Count, result.Error, Settings.MinAgeMinutes));
            lines.Add("breakdown: " + result.Breakdown());
            if (scanner.Trace != null) lines.AddRange(scanner.Trace);
            File.WriteAllLines(Path.Combine(folder, "report.txt"), lines.ToArray());

            int[] sizes = { 16, 24, 32 };
            int[] counts = { 0, 7, 42, 356, 2184, 15000 };
            using (Bitmap sheet = new Bitmap(40 * counts.Length + 8, 40 * sizes.Length * 2 + 8))
            {
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(243, 243, 243));
                    g.FillRectangle(Brushes.Black, 0, sheet.Height / 2, sheet.Width, sheet.Height / 2);
                    for (int half = 0; half < 2; half++)
                        for (int row = 0; row < sizes.Length; row++)
                            for (int col = 0; col < counts.Length; col++)
                            {
                                ScanResult fake = Fake(counts[col]);
                                using (Bitmap badge = Ui.Badge(sizes[row], Ui.BadgeText(fake), Ui.StateColor(fake)))
                                    g.DrawImageUnscaled(badge, 8 + col * 40, 8 + (half * sizes.Length + row) * 40);
                            }
                }
                sheet.Save(Path.Combine(folder, "badges.png"), ImageFormat.Png);
            }

            List<HistoryEntry> history = FakeHistory(27);
            string status = "Last checked " + DateTime.Now.ToString("T");
            Capture(result, status, Ui.DescribeCleanup(null), Path.Combine(folder, "window-now.png"));
            Capture(Fake(2184), status, Ui.DescribeCleanup(history[1]), Path.Combine(folder, "window-busy.png"));
            Capture(Fake(0), status, Ui.DescribeCleanup(history[0]), Path.Combine(folder, "window-clean.png"));

            CaptureHistory(history, 0, Path.Combine(folder, "history-10.png"));
            CaptureHistory(history, 1, Path.Combine(folder, "history-20.png"));
            CaptureHistory(history, 2, Path.Combine(folder, "history-all.png"));
            CaptureHistory(new List<HistoryEntry>(), 0, Path.Combine(folder, "history-empty.png"));

            CaptureDetails(result, Path.Combine(folder, "details-now.png"));
            CaptureDetails(SampleDetails(), Path.Combine(folder, "details-sample.png"));
            CaptureDetails(new ScanResult(), Path.Combine(folder, "details-empty.png"));

            // Self-test of the error handling: raise an error the same way an
            // unexpected one would arrive. It must be logged, with no dialog.
            ErrorLog.OverridePath = Path.Combine(folder, "error-selftest.log");
            Application.OnThreadException(new InvalidOperationException("diag self-test: this entry is expected"));
            ErrorLog.OverridePath = null;
        }

        static List<HistoryEntry> FakeHistory(int count)
        {
            int[] removed = { 2184, 6, 512, 43, 207, 1, 388 };
            List<HistoryEntry> list = new List<HistoryEntry>();
            DateTime when = DateTime.Now.AddMinutes(-3);
            for (int i = 0; i < count; i++)
            {
                HistoryEntry entry = new HistoryEntry();
                entry.When = when;
                entry.Auto = i % 3 == 0;
                entry.Removed = removed[i % removed.Length];
                entry.Detail = Fake(entry.Removed).Breakdown();
                list.Add(entry);
                when = when.AddHours(-7 - i * 3).AddMinutes(-11 * i);
            }
            return list;
        }

        static void CaptureHistory(List<HistoryEntry> entries, int loadMoreClicks, string file)
        {
            using (HistoryForm form = new HistoryForm(entries))
            {
                form.ShowInTaskbar = false;
                form.Location = new Point(-30000, -30000);
                form.Reload();
                form.Show();
                for (int i = 0; i < loadMoreClicks; i++) form.LoadMore();
                Application.DoEvents();
                using (Bitmap bmp = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    bmp.Save(file, ImageFormat.Png);
                }
                form.Close();
            }
        }

        // Real-world shaped command lines, to check how they are shown.
        static ScanResult SampleDetails()
        {
            string bash = "\"C:\\Program Files\\Git\\usr\\bin\\bash.exe\"";
            string[][] rows = {
                new string[] { "bash.exe", "\"C:\\Program Files\\Git\\bin\\..\\usr\\bin\\bash.exe\" -c \"source '/c/Users/me/.claude/shell-snapshots/snapshot-bash-1.sh' 2>/dev/null || true && shopt -u extglob 2>/dev/null || true && eval 'cd \\\"/c/Users/me/Documents/GitHub/Example\\\" && docker ps --format '\"'\"'{{.Names}}'\"'\"' | head -5; (./zs up > /tmp/up.log 2>&1) & sleep 1' < /dev/null && pwd -P >| '/tmp/claude-cwd'\"" },
                new string[] { "bash.exe", bash + " ./zs up" },
                new string[] { "tail.exe", "/usr/bin/tail -f /dev/null" },
                new string[] { "sleep.exe", "\"C:\\Program Files\\Git\\usr\\bin\\sleep.exe\" 30" },
                new string[] { "sh.exe", null },
            };
            ScanResult r = new ScanResult();
            long now = DateTime.UtcNow.ToFileTimeUtc();
            int[] minutes = { 382, 382, 95, 14, 12 };
            for (int i = 0; i < rows.Length; i++)
            {
                Leftover item = new Leftover();
                item.Pid = 12000 + i * 731;
                item.Name = rows[i][0];
                item.Command = rows[i][1];
                item.Created = now - minutes[i] * 600000000L;
                r.Items.Add(item);
            }
            return r;
        }

        static void CaptureDetails(ScanResult result, string file)
        {
            using (DetailsForm form = new DetailsForm())
            {
                form.ShowInTaskbar = false;
                form.Location = new Point(-30000, -30000);
                form.Apply(result, DateTime.Now);
                form.Show();
                Application.DoEvents();
                using (Bitmap bmp = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    bmp.Save(file, ImageFormat.Png);
                }
                form.Close();
            }
        }

        static ScanResult Fake(int count)
        {
            ScanResult r = new ScanResult();
            for (int i = 0; i < count; i++)
            {
                Leftover item = new Leftover();
                item.Name = i % 30 == 0 ? "bash.exe" : "tail.exe";
                r.Items.Add(item);
            }
            return r;
        }

        static void Capture(ScanResult result, string status, string lastCleanup, string file)
        {
            using (MainForm form = new MainForm())
            {
                form.AllowClose = true;
                form.ShowInTaskbar = false;
                form.Location = new Point(-30000, -30000);
                form.Apply(result, status);
                form.SetLastCleanup(lastCleanup);
                form.Show();
                Application.DoEvents();
                using (Bitmap bmp = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                    bmp.Save(file, ImageFormat.Png);
                }
                form.Close();
            }
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            try { Native.SetProcessDPIAware(); }
            catch (Exception) { }

            // Log unexpected errors and keep running, instead of the stock
            // "Unhandled exception has occurred" dialog.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                ErrorLog.Write("window", e.Exception);
                Action notify = ErrorLog.Logged;
                if (notify != null)
                {
                    try { notify(); }
                    catch (Exception) { }
                }
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                ErrorLog.Write("background", e.ExceptionObject as Exception);
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Settings.Load();

            if (args.Length >= 2 && args[0] == "--diag")
            {
                Diag.Run(args[1]);
                return 0;
            }

            if (Array.IndexOf(args, "--quit") >= 0)
            {
                try
                {
                    using (EventWaitHandle running = EventWaitHandle.OpenExisting(@"Local\OrphanSweeper.Quit"))
                        running.Set();
                }
                catch (Exception) { }
                return 0;
            }

            bool startHidden = Array.IndexOf(args, "--tray") >= 0;
            bool isFirstInstance;
            using (Mutex mutex = new Mutex(true, @"Local\OrphanSweeper.Instance", out isFirstInstance))
            {
                if (!isFirstInstance)
                {
                    if (!startHidden)
                    {
                        try
                        {
                            using (EventWaitHandle running = EventWaitHandle.OpenExisting(@"Local\OrphanSweeper.Show"))
                                running.Set();
                        }
                        catch (Exception) { }
                    }
                    return 0;
                }

                using (EventWaitHandle showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OrphanSweeper.Show"))
                using (EventWaitHandle quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OrphanSweeper.Quit"))
                {
                    if (Settings.IsFirstRun)
                    {
                        Settings.StartWithWindows = true;
                        Settings.Save();
                    }
                    else
                    {
                        Settings.RefreshStartupPath();
                    }
                    Application.Run(new TrayApp(!startHidden, showSignal, quitSignal));
                }
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }
}
