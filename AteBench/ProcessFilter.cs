using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace AteBench
{
    /// <summary>
    /// 只統計指定程序的呼叫。NI I/O Trace 會記錄本機所有程序，同時開著 NI VISA Interactive、NI MAX
    /// 等工具時，它們的 I/O 也會混進統計；篩選只影響統計，trace.xml 仍保留所有程序的呼叫。
    /// </summary>
    public sealed class ProcessFilter
    {
        readonly HashSet<string> _names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<int> _pids = new HashSet<int>();
        ProcessTreeWatcher _tree;

        /// <summary>顯示在報告與 session.json 的說明。</summary>
        public string Description { get; private set; }

        ProcessFilter() { }

        /// <summary>
        /// 解析以逗號或分號分隔的程序名稱 / PID (名稱不分大小寫、可省略 .exe；純數字視為 PID)。
        /// 空白回傳 null，表示不篩選。
        /// </summary>
        public static ProcessFilter Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var f = new ProcessFilter();
            var parts = new List<string>();
            foreach (string raw in text.Split(',', ';'))
            {
                string p = raw.Trim().Trim('"').Trim();
                if (p.Length == 0) continue;
                int pid;
                if (int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out pid)) f._pids.Add(pid);
                else f._names.Add(BaseName(p));
                parts.Add(p);
            }
            if (parts.Count == 0) return null;
            f.Description = string.Join(", ", parts);
            return f;
        }

        /// <summary>只統計 tree 追蹤到的程序 (命令列 --run 啟動的程序及其子程序)。</summary>
        public static ProcessFilter ForTree(ProcessTreeWatcher tree)
        {
            return new ProcessFilter { _tree = tree, Description = "--run 啟動的程序及其子程序" };
        }

        /// <summary>"C:\x\ATE.exe" -> "ATE"</summary>
        static string BaseName(string name)
        {
            int slash = name.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0) name = name.Substring(slash + 1);
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
        }

        /// <summary>此程序是否列入統計。name 為空字串表示名稱不明 (程序已結束)。</summary>
        public bool Matches(int pid, string name)
        {
            if (_pids.Contains(pid)) return true;
            if (_tree != null) return _tree.Contains(pid);
            return !string.IsNullOrEmpty(name) && _names.Contains(BaseName(name));
        }
    }

    /// <summary>
    /// 追蹤某程序及其所有子孫程序，包含之後已結束的。
    /// I/O Trace 的紀錄稍後才讀到，那時 ATE 啟動的短暫程序可能已結束、查不到父程序，
    /// 所以從啟動起就定期拍攝程序快照，記下曾經出現過的每個子孫 PID。
    /// </summary>
    public sealed class ProcessTreeWatcher : IDisposable
    {
        const uint SnapProcess = 0x2;   // TH32CS_SNAPPROCESS

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ProcessEntry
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
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
        static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
        static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        readonly HashSet<int> _members = new HashSet<int>();
        readonly Timer _timer;

        public ProcessTreeWatcher(int rootPid, int intervalMs = 100)
        {
            _members.Add(rootPid);
            Refresh();
            _timer = new Timer(_ => Refresh(), null, intervalMs, intervalMs);
        }

        /// <summary>目前所有程序: PID -> 父程序 PID。</summary>
        static Dictionary<int, int> Snapshot()
        {
            var map = new Dictionary<int, int>();
            IntPtr snap = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
            try
            {
                var e = new ProcessEntry { dwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                    map[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
            }
            finally { CloseHandle(snap); }
            return map;
        }

        void Refresh()
        {
            Dictionary<int, int> parents = Snapshot();
            lock (_members)
            {
                // 父程序是成員的程序也是成員；重複到沒有新成員 (孫程序可能排在父程序之前)
                bool added = true;
                while (added)
                {
                    added = false;
                    foreach (var p in parents)
                        if (!_members.Contains(p.Key) && _members.Contains(p.Value))
                        {
                            _members.Add(p.Key);
                            added = true;
                        }
                }
            }
        }

        /// <summary>pid 是否為根程序或其子孫 (含已結束的)。</summary>
        public bool Contains(int pid)
        {
            lock (_members)
                if (_members.Contains(pid)) return true;
            Refresh();      // 剛啟動、定期快照還沒看到的程序
            lock (_members)
                return _members.Contains(pid);
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}
