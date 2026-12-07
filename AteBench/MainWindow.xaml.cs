using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AteBench
{
    /// <summary>主視窗: 開始擷取 -> 執行 ATE -> 停止並產生報告，擷取期間即時顯示儀表板。</summary>
    public partial class MainWindow : Window
    {
        enum State { Idle, Busy, Capturing }

        const int MaxStreamRows = 500;
        const string FilterSetting = "ProcessFilter";
        const string IdleHint = "按下按鈕開始擷取，再啟動 ATE 程式進行測試。";
        const string CapturingHint = "現在可以啟動 ATE 程式。測試結束後再按一次按鈕產生報告。";

        readonly ObservableCollection<InstrumentVm> _instruments = new ObservableCollection<InstrumentVm>();
        readonly ObservableCollection<StreamItem> _stream = new ObservableCollection<StreamItem>();
        readonly ObservableCollection<StreamFilterOption> _streamOptions = new ObservableCollection<StreamFilterOption>();
        static readonly StreamFilterOption AllInstruments = new StreamFilterOption { Name = "所有儀器", Idx = -1 };
        readonly Dictionary<int, InstrumentVm> _instByIdx = new Dictionary<int, InstrumentVm>();
        readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        readonly Stopwatch _frameWatch = Stopwatch.StartNew();
        readonly Stopwatch _bucketWatch = new Stopwatch();

        // KPI 數字以動畫方式逼近目標值
        readonly TextBlock[] _kpiText;
        readonly double[] _kpiShown = new double[6];
        readonly double[] _kpiTarget = new double[6];

        Session _session;
        State _state = State.Idle;
        int _lastEvent;                 // 已顯示到指令流的事件數
        double _bucketW, _bucketR;      // 這一秒累計的指令數 / 讀取數
        int _shownExcluded;             // 提示文字顯示的「略過其他程序」次數
        int _streamInst = -1;           // 指令流只顯示這台儀器 (Instrument.Idx)；-1 = 所有儀器
        Analyzer _viewAnalyzer;         // 儀表板目前顯示的分析結果 (切換指令流儀器時重建用)
        string _reportPath;

        public MainWindow()
        {
            InitializeComponent();
            ProcessFilterBox.Text = Settings.Get(FilterSetting) ?? "";
            (ThemeManager.Current == AppTheme.Light ? LightThemeButton : DarkThemeButton).IsChecked = true;
            ThemeManager.Changed += OnThemeChanged;
            _kpiText = new[] { KpiInstruments, KpiCommands, KpiUnique, KpiWrites, KpiReads, KpiErrors };
            InstrumentList.ItemsSource = _instruments;
            StreamList.ItemsSource = _stream;
            _streamOptions.Add(AllInstruments);
            StreamFilter.ItemsSource = _streamOptions;
            StreamFilter.SelectedItem = AllInstruments;
            _poll.Tick += (s, e) => PollTick();
            CompositionTarget.Rendering += OnFrame;
            StateChanged += (s, e) => OnWindowStateChanged();
            Closing += OnClosing;
            Closed += (s, e) =>
            {
                CompositionTarget.Rendering -= OnFrame;
                ThemeManager.Changed -= OnThemeChanged;
            };
        }

        // ------------------------------------------------------------------ 視窗外框
        void Minimize_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }
        void Maximize_Click(object sender, RoutedEventArgs e) { WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }
        void Close_Click(object sender, RoutedEventArgs e) { Close(); }

        void OnWindowStateChanged()
        {
            // 自訂外框的視窗最大化時會超出螢幕邊緣，補上邊界
            bool max = WindowState == WindowState.Maximized;
            Root.Margin = max ? new Thickness(7) : new Thickness(0);
            MaxButton.Tag = Geometry.Parse(max ? "M0,2 H8 V10 H0 Z M2,2 V0 H10 V8 H8" : "M0,0 H10 V10 H0 Z");
        }

        // ------------------------------------------------------------------ 主題
        void Theme_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded && ThemeManager.Current == (sender == LightThemeButton ? AppTheme.Light : AppTheme.Dark)) return;
            ThemeManager.Apply(sender == LightThemeButton ? AppTheme.Light : AppTheme.Dark);
        }

        void OnThemeChanged(object sender, EventArgs e)
        {
            foreach (InstrumentVm vm in _instruments) vm.RefreshTheme();
            Scope.InvalidateVisual();
        }

        // ------------------------------------------------------------------ 每個畫面: 動畫
        void OnFrame(object sender, EventArgs e)
        {
            double dt = Math.Min(0.1, _frameWatch.Elapsed.TotalSeconds);
            _frameWatch.Restart();
            Scope.Advance(dt);
            for (int i = 0; i < _kpiText.Length; i++)
            {
                double diff = _kpiTarget[i] - _kpiShown[i];
                if (diff == 0) continue;
                _kpiShown[i] = Math.Abs(diff) < 0.5 ? _kpiTarget[i] : _kpiShown[i] + diff * Math.Min(1, dt * 9);
                _kpiText[i].Text = Math.Round(_kpiShown[i]).ToString("N0");
            }
        }

        // ------------------------------------------------------------------ 狀態
        void SetState(State state, string title, string hint)
        {
            _state = state;
            CaptureButton.Tag = state == State.Capturing ? "capturing" : state == State.Busy ? "busy" : "idle";
            CaptureButton.IsHitTestVisible = state != State.Busy;
            StateText.Text = title;
            StateText.SetResourceReference(TextBlock.ForegroundProperty, state == State.Capturing ? "CoralBrush" : "InkBrush");
            ElapsedText.SetResourceReference(TextBlock.ForegroundProperty, state == State.Capturing ? "InkBrush" : "MutedBrush");
            HintText.Text = hint;
            NormalizeSwitch.IsEnabled = ProcessFilterBox.IsEnabled = AdvancedSwitch.IsEnabled = state == State.Idle;
            StreamFilter.IsEnabled = state != State.Busy;     // 產生報告時分析器仍在背景更新，不重建指令流
        }

        void ShowBanner(bool ok, string title, string detail, bool withReport)
        {
            Banner.SetResourceReference(Border.BackgroundProperty, ok ? "BannerOkBrush" : "BannerErrBrush");
            Banner.SetResourceReference(Border.BorderBrushProperty, ok ? "BannerOkBorderBrush" : "BannerErrBorderBrush");
            BannerTitle.Text = title;
            BannerTitle.SetResourceReference(TextBlock.ForegroundProperty, ok ? "GreenBrush" : "CoralBrush");
            BannerDetail.Text = detail;
            BannerDetail.ToolTip = detail;
            BannerOpenReport.Visibility = BannerOpenFolder.Visibility = withReport ? Visibility.Visible : Visibility.Collapsed;
            Banner.Visibility = Visibility.Visible;
        }

        void BannerClose_Click(object sender, RoutedEventArgs e) { Banner.Visibility = Visibility.Collapsed; }

        void ResetDashboard()
        {
            _instruments.Clear();
            _instByIdx.Clear();
            _stream.Clear();
            _viewAnalyzer = null;
            StreamFilter.SelectedItem = AllInstruments;
            _streamInst = -1;
            while (_streamOptions.Count > 1) _streamOptions.RemoveAt(_streamOptions.Count - 1);
            _lastEvent = 0;
            _shownExcluded = 0;
            _bucketW = _bucketR = 0;
            Array.Clear(_kpiTarget, 0, _kpiTarget.Length);
            Scope.Reset();
            RateText.Text = "最近 60 秒";
            ElapsedText.Text = "00:00:00";
            KpiErrors.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            EmptyInstruments.Visibility = EmptyStream.Visibility = Visibility.Visible;
            Banner.Visibility = Visibility.Collapsed;
        }

        // ------------------------------------------------------------------ 擷取
        async void Capture_Click(object sender, RoutedEventArgs e)
        {
            if (_state == State.Idle) await StartCapture();
            else if (_state == State.Capturing) await StopCapture();
        }

        async Task StartCapture()
        {
            ResetDashboard();
            SetState(State.Busy, "啟動中…", "正在啟動 NI I/O Trace。");
            Session session;
            try
            {
                session = new Session(null, ReadNormalize(), ReadFilter());
                await Task.Run(() => session.Start());
            }
            catch (Exception ex)
            {
                SetState(State.Idle, "待命", IdleHint);
                ShowBanner(false, "無法開始擷取", ex.Message, false);
                return;
            }
            _session = session;
            SetState(State.Capturing, "擷取中", CapturingHint);
            Scope.Active = true;
            _bucketWatch.Restart();
            _poll.Start();
        }

        // 進階設定只在 Advanced 開啟時套用；關閉時隱藏並使用預設值 (統計所有程序、不歸併)，
        // 已輸入的內容保留，再開啟 Advanced 即恢復。
        bool Advanced { get { return AdvancedSwitch.IsChecked == true; } }

        bool ReadNormalize() { return Advanced && NormalizeSwitch.IsChecked == true; }

        /// <summary>讀取程序篩選欄位 (空白 = 所有程序)，並記住輸入供下次啟動沿用。</summary>
        ProcessFilter ReadFilter()
        {
            if (!Advanced) return null;
            string text = ProcessFilterBox.Text.Trim();
            Settings.Set(FilterSetting, text);
            return ProcessFilter.Parse(text);
        }

        void PollTick()
        {
            Session s = _session;
            if (s == null || _state != State.Capturing) return;
            try
            {
                s.Poll();
                SyncDashboard(s.Analyzer, true);
            }
            catch (Exception ex)
            {
                AbortCapture(s, ex);
                return;
            }
            if (s.Analyzer.ExcludedCalls != _shownExcluded)
            {
                _shownExcluded = s.Analyzer.ExcludedCalls;
                HintText.Text = CapturingHint + "\n已略過其他程序的 " + _shownExcluded.ToString("N0") + " 次呼叫。";
            }
            int sec = (int)s.Elapsed;
            ElapsedText.Text = string.Format("{0:00}:{1:00}:{2:00}", sec / 3600, sec % 3600 / 60, sec % 60);

            if (_bucketWatch.Elapsed.TotalSeconds >= 1)
            {
                Scope.Push(_bucketW, _bucketR);
                RateText.Text = string.Format("目前 {0:N0} 指令 / 秒　·　最近 60 秒", _bucketW);
                _bucketW = _bucketR = 0;
                _bucketWatch.Restart();
            }
        }

        /// <summary>把分析器目前的狀態同步到儀表板 (擷取中即時更新與停止後的最終結果共用)。</summary>
        void SyncDashboard(Analyzer a, bool live)
        {
            long now = Environment.TickCount;
            _viewAnalyzer = a;

            // 指令流 (活動波形統計所有儀器；列表只加入選單選擇的儀器)
            var rows = new List<StreamItem>();
            for (; _lastEvent < a.Events.Count; _lastEvent++)
            {
                TraceEvent ev = a.Events[_lastEvent];
                if (ev.Dir == "W") _bucketW += ev.Cmds != null ? ev.Cmds.Count : 1;
                else if (ev.Dir == "R") _bucketR += 1;
                StreamItem row = ToStreamRow(a, ev);
                if (row == null) continue;
                rows.Add(row);
                if (rows.Count > MaxStreamRows * 2) rows.RemoveRange(0, rows.Count - MaxStreamRows);   // 載入舊檔只保留最後幾百筆
            }
            AppendStream(rows);

            // 儀器卡片
            foreach (Instrument inst in a.Instruments)
            {
                if (inst.Name == Analyzer.SystemName || !(inst.Writes > 0 || inst.Reads > 0 || inst.Errors > 0)) continue;
                InstrumentVm vm;
                if (!_instByIdx.TryGetValue(inst.Idx, out vm))
                {
                    vm = new InstrumentVm(inst.Name);
                    _instByIdx[inst.Idx] = vm;
                    _instruments.Add(vm);
                    _streamOptions.Add(new StreamFilterOption { Name = ShortName(inst.Name), Idx = inst.Idx });
                    EmptyInstruments.Visibility = Visibility.Collapsed;
                }
                int io = inst.Writes + inst.Reads;
                if (io != vm.SeenIo)
                {
                    vm.SeenIo = io;
                    vm.LastIoTick = now;
                }
                vm.Update(inst);
                vm.IsActive = live && now - vm.LastIoTick < 700;
            }

            LiveTotals t = a.Live();
            _kpiTarget[0] = t.Instruments;
            _kpiTarget[1] = t.Commands;
            _kpiTarget[2] = t.Unique;
            _kpiTarget[3] = t.Writes;
            _kpiTarget[4] = t.Reads;
            _kpiTarget[5] = t.Errors;
            KpiErrors.SetResourceReference(TextBlock.ForegroundProperty, t.Errors > 0 ? "CoralBrush" : "InkBrush");
        }

        static string ShortName(string name)
        {
            return name.EndsWith("::INSTR") ? name.Substring(0, name.Length - 7) : name;
        }

        /// <summary>事件轉成指令流的一列；不顯示 (成功的非 I/O 呼叫、不是選單選擇的儀器) 時回傳 null。</summary>
        StreamItem ToStreamRow(Analyzer a, TraceEvent ev)
        {
            if (ev.Dir.Length == 0 && ev.Ok) return null;
            if (_streamInst >= 0 && ev.Inst != _streamInst) return null;
            string text = ev.Text;
            if (!ev.Ok) text = (text.Length > 0 ? text + "   " : ev.Func + "   ") + "[" + (ev.Status.Length > 0 ? ev.Status : "ERR") + "]";
            return new StreamItem
            {
                Time = ev.Time.Length > 12 ? ev.Time.Substring(0, 12) : ev.Time,
                Dir = !ev.Ok ? "E" : ev.Dir,
                Inst = ShortName(a.Instruments[ev.Inst].Name),
                Text = text
            };
        }

        void AppendStream(List<StreamItem> rows)
        {
            int skip = Math.Max(0, rows.Count - MaxStreamRows);
            for (int i = skip; i < rows.Count; i++) _stream.Add(rows[i]);
            while (_stream.Count > MaxStreamRows) _stream.RemoveAt(0);
            EmptyStream.Visibility = _stream.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (rows.Count > 0 && !StreamList.IsMouseOver) StreamList.ScrollIntoView(_stream[_stream.Count - 1]);   // 滑鼠停在上面時不自動捲動
        }

        /// <summary>切換指令流顯示的儀器: 從已處理的事件重建最後幾百筆。</summary>
        void StreamFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var opt = StreamFilter.SelectedItem as StreamFilterOption;
            int inst = opt != null ? opt.Idx : -1;
            if (inst == _streamInst) return;
            _streamInst = inst;
            _stream.Clear();
            Analyzer a = _viewAnalyzer;
            if (a == null) return;
            var rows = new List<StreamItem>();
            for (int i = _lastEvent - 1; i >= 0 && rows.Count < MaxStreamRows; i--)
            {
                StreamItem row = ToStreamRow(a, a.Events[i]);
                if (row != null) rows.Add(row);
            }
            rows.Reverse();
            AppendStream(rows);
            if (rows.Count > 0) StreamList.ScrollIntoView(_stream[_stream.Count - 1]);
        }

        async Task StopCapture()
        {
            Session s = _session;
            if (s == null) return;
            _poll.Stop();
            SetState(State.Busy, "產生報告…", "正在停止擷取並整理資料。");
            string path = null;
            Exception error = null;
            try { path = await Task.Run(() => s.Stop()); }
            catch (Exception ex) { error = ex; }

            SyncDashboard(s.Analyzer, false);
            Scope.Push(_bucketW, _bucketR);
            Scope.Active = false;
            _session = null;
            SetState(State.Idle, "完成", "可以再按一次按鈕開始新的擷取。");
            if (error != null)
            {
                ShowBanner(false, "產生報告失敗", error.Message, false);
                return;
            }
            Finish(s.Analyzer, path);
        }

        /// <summary>擷取中處理紀錄時發生錯誤: 停止 I/O Trace (否則它會一直擷取下去)，trace.xml 保留供之後重新分析。</summary>
        void AbortCapture(Session s, Exception ex)
        {
            _poll.Stop();
            try { s.Trace.Stop(); }
            catch (Exception) { /* 已在錯誤處理中 */ }
            Scope.Active = false;
            _session = null;
            SetState(State.Idle, "待命", IdleHint);
            ShowBanner(false, "擷取時發生錯誤，已停止擷取",
                ex.Message + "　紀錄檔保留在 " + s.LogPath + "，可用命令列 AteBench.exe analyze 重新分析。", false);
        }

        void Finish(Analyzer a, string path)
        {
            _reportPath = path;
            LiveTotals t = a.Live();
            ShowBanner(true,
                string.Format("報告已產生　·　{0:N0} 台儀器　·　{1:N0} 個指令　·　{2:N0} 種不重複指令", t.Instruments, t.Commands, t.Unique),
                path, true);
            if (Environment.GetEnvironmentVariable("ATEBENCH_NO_OPEN") != "1") OpenPath(path);
        }

        // ------------------------------------------------------------------ 報告
        void OpenReport_Click(object sender, RoutedEventArgs e) { OpenPath(_reportPath); }

        void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_reportPath != null) OpenPath(Path.GetDirectoryName(_reportPath));
        }

        void OpenPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { Process.Start(path); }
            catch (Exception ex) { ShowBanner(false, "無法開啟", ex.Message + "　" + path, false); }
        }

        // ------------------------------------------------------------------ 關閉
        void OnClosing(object sender, CancelEventArgs e)
        {
            if (_state == State.Busy)
            {
                e.Cancel = true;    // 正在啟動或產生報告，等它完成
                return;
            }
            if (_session == null) return;
            if (MessageBox.Show(this, "擷取仍在進行，要停止並結束嗎？（不會產生報告）", "ATE Bench",
                                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _poll.Stop();
            try { _session.Trace.Stop(); }
            catch (Exception) { /* 結束程式時忽略 */ }
        }
    }
}
