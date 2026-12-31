using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Sill
{
    // System monitor: CPU, RAM, GPU, network with 60 s charts, battery, volume.
    // Shares one 1-second timer and PDH GPU query between the System tab and the Home tile.
    public class SystemMonTool : Module
    {
        // ---------- Win32 ----------
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        // ---------- PDH (performance counters, the same source Task Manager uses for GPU) ----------
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhOpenQuery(string source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhGetFormattedCounterArray(IntPtr counter, int format, ref int bufferSize, out int itemCount, IntPtr buffer);
        [DllImport("pdh.dll")] static extern int PdhGetFormattedCounterValue(IntPtr counter, int format, IntPtr type, out PDH_FMT_COUNTERVALUE val);
        [DllImport("pdh.dll")] static extern int PdhCloseQuery(IntPtr query);

        [StructLayout(LayoutKind.Explicit)]
        struct PDH_FMT_COUNTERVALUE { [FieldOffset(0)] public int CStatus; [FieldOffset(8)] public double doubleValue; }

        // ---------- Core Audio ----------
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float db);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        // ---------- 60 s area chart: fills the card width, scrolls right to left like Task Manager ----------
        class Chart
        {
            const int N = 60;
            readonly double[][] data; int count;
            readonly bool percent; readonly double minScale; readonly Func<double, string> scaleText;
            readonly Canvas canvas; readonly Polyline[] lines; readonly Polygon[] fills; readonly Line mid; readonly TextBlock label;
            public readonly Border Root;

            // percent: fixed 0-100 scale. Otherwise the scale follows the largest value shown (at least minScale).
            public Chart(double height, bool percent, double minScale, Func<double, string> scaleText, params Brush[] colors)
            {
                this.percent = percent; this.minScale = minScale; this.scaleText = scaleText;
                data = new double[colors.Length][]; lines = new Polyline[colors.Length]; fills = new Polygon[colors.Length];
                canvas = new Canvas { Height = height, ClipToBounds = true, Background = Brushes.Transparent };
                mid = new Line { Stroke = UI.Line, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 } };
                canvas.Children.Add(mid);
                for (int s = 0; s < colors.Length; s++)
                {
                    data[s] = new double[N];
                    var fill = new SolidColorBrush(((SolidColorBrush)colors[s]).Color) { Opacity = 0.16 }; fill.Freeze();
                    fills[s] = new Polygon { Fill = fill };
                    lines[s] = new Polyline { Stroke = colors[s], StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
                    canvas.Children.Add(fills[s]);
                }
                foreach (var l in lines) canvas.Children.Add(l);   // lines above every fill
                label = UI.T("", 10, UI.Muted); Canvas.SetLeft(label, 2); Canvas.SetTop(label, 0);
                canvas.Children.Add(label);
                canvas.SizeChanged += delegate { Draw(); };
                Root = new Border { Child = canvas, BorderBrush = UI.Line, BorderThickness = new Thickness(0, 0, 0, 1) };   // baseline
            }

            public void Push(bool draw, params double[] v)
            {
                for (int s = 0; s < data.Length; s++)
                {
                    double x = Math.Max(0, s < v.Length ? v[s] : 0);
                    if (count < N) data[s][count] = x;
                    else { Array.Copy(data[s], 1, data[s], 0, N - 1); data[s][N - 1] = x; }
                }
                if (count < N) count++;
                if (draw) Draw();
            }

            public void Redraw() { Draw(); }

            public void Clear()
            {
                count = 0;
                for (int s = 0; s < data.Length; s++) Array.Clear(data[s], 0, data[s].Length);
                Draw();
            }

            void Draw()
            {
                double w = canvas.ActualWidth, h = canvas.Height;
                if (w <= 0) return;
                mid.X1 = 0; mid.X2 = w; mid.Y1 = mid.Y2 = Math.Round(h / 2) + 0.5;
                double max = 100;
                if (!percent)
                {
                    max = minScale;
                    for (int s = 0; s < data.Length; s++) for (int i = 0; i < count; i++) if (data[s][i] > max) max = data[s][i];
                    max *= 1.15;   // headroom so a peak does not touch the top
                }
                label.Text = scaleText != null ? scaleText(max) : "";
                double dx = w / (N - 1), x0 = w - (count - 1) * dx;
                for (int s = 0; s < data.Length; s++)
                {
                    var pts = new PointCollection(count); var area = new PointCollection(count + 2);
                    for (int i = 0; i < count; i++)
                    {
                        var p = new Point(x0 + i * dx, h - 1 - (h - 2) * Math.Min(1, data[s][i] / max));
                        pts.Add(p); area.Add(p);
                    }
                    if (count > 0) { area.Add(new Point(w, h)); area.Add(new Point(x0, h)); }
                    lines[s].Points = pts; fills[s].Points = area;
                }
            }
        }

        // ---------- readers ----------
        static long prevIdle, prevTotal; static double lastCpu, lastGpu = -1;
        static string gpuName, cpuName, ssid;

        static double ReadCpuFallback()
        {
            long idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) return lastCpu;
            long total = kernel + user;
            if (!cpuPrimed)
            {
                prevIdle = idle; prevTotal = total; cpuPrimed = true;
                return lastCpu;   // bỏ qua mẫu trung bình từ lúc boot
            }
            long dt = total - prevTotal, di = idle - prevIdle;
            prevIdle = idle; prevTotal = total;
            if (dt <= 0) return lastCpu;
            lastCpu = Math.Max(0, Math.Min(100, 100.0 * (dt - di) / dt));
            return lastCpu;
        }

        static double ReadCpu()
        {
            if (pdhQuery != IntPtr.Zero)
            {
                PDH_FMT_COUNTERVALUE v;
                if (PdhGetFormattedCounterValue(cpuCounter, 0x200 /*PDH_FMT_DOUBLE*/, IntPtr.Zero, out v) == 0 && (v.CStatus == 0 || v.CStatus == 1))
                    return Math.Max(0, Math.Min(100, v.doubleValue));
            }
            return ReadCpuFallback();
        }

        static bool ReadRam(out double pct, out double usedGb, out double totalGb)
        {
            var m = new MEMORYSTATUSEX(); m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            pct = 0; usedGb = 0; totalGb = 0;
            if (!GlobalMemoryStatusEx(ref m)) return false;
            totalGb = m.ullTotalPhys / 1073741824.0; usedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            pct = m.ullTotalPhys == 0 ? 0 : 100.0 * (m.ullTotalPhys - m.ullAvailPhys) / m.ullTotalPhys;
            return true;
        }

        void OpenGpu()
        {
            CloseGpu();
            try
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out pdhQuery) != 0) { pdhQuery = IntPtr.Zero; return; }

                // CPU giống Task Manager Windows 10 (% Processor Utility - có tính xung nhịp)
                if (PdhAddEnglishCounter(pdhQuery, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out cpuCounter) != 0)
                    cpuCounter = IntPtr.Zero;

                // Quét toàn bộ GPU engine (3D, Video Decode, Video Processing, Copy...) thay vì chỉ 3D
                if (PdhAddEnglishCounter(pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out gpuCounter) != 0)
                    gpuCounter = IntPtr.Zero;

                if (cpuCounter == IntPtr.Zero && gpuCounter == IntPtr.Zero) { CloseGpu(); return; }
                PdhCollectQueryData(pdhQuery);   // rate counters need two samples: this is the first
            }
            catch (Exception e) { Store.Log(e); CloseGpu(); }
        }

        void CloseGpu()
        {
            if (pdhQuery != IntPtr.Zero) { PdhCloseQuery(pdhQuery); pdhQuery = IntPtr.Zero; cpuCounter = IntPtr.Zero; gpuCounter = IntPtr.Zero; }
        }

        // Cộng theo từng loại engine (engtype_xxx) rồi lấy max — giống cách Task Manager hiển thị GPU %
        double ReadGpu()
        {
            if (gpuCounter == IntPtr.Zero) return -1;
            int size = 0, n;
            int st = PdhGetFormattedCounterArray(gpuCounter, 0x200 /*PDH_FMT_DOUBLE*/, ref size, out n, IntPtr.Zero);
            if (st != unchecked((int)0x800007D2) /*PDH_MORE_DATA*/ || size <= 0) return st == 0 ? 0 : -1;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (PdhGetFormattedCounterArray(gpuCounter, 0x200, ref size, out n, buf) != 0) return -1;
                var byType = new System.Collections.Generic.Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < n; i++)
                {
                    var item = new IntPtr(buf.ToInt64() + i * 24L);
                    int status = Marshal.ReadInt32(item, 8);
                    if (status != 0 && status != 1) continue;
                    IntPtr pName = Marshal.ReadIntPtr(item, 0);
                    string name = pName != IntPtr.Zero ? Marshal.PtrToStringUni(pName) : "";
                    double val = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                    if (val <= 0) continue;

                    string eng = "other";
                    int idx = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0) eng = name.Substring(idx + 8);
                    double cur;
                    byType.TryGetValue(eng, out cur);
                    byType[eng] = cur + val;
                }
                double max = 0;
                foreach (var kv in byType) if (kv.Value > max) max = kv.Value;
                return Math.Min(100, max);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // Slow lookups (WMI, netsh) run once per tab open on a background thread.
        static void ReadNamesAsync()
        {
            System.Threading.Tasks.Task.Run(delegate
            {
                try
                {
                    if (cpuName == null)
                    {
                        using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                            cpuName = k != null ? ((k.GetValue("ProcessorNameString") as string) ?? "").Trim() : "";
                    }
                    if (gpuName == null)
                    {
                        // Real chips first: emulators and remote tools add virtual display adapters (MuMu, Parsec, Basic Display...)
                        string best = ""; int bestScore = int.MinValue;
                        using (var q = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
                            foreach (var o in q.Get())
                            {
                                var name = o["Name"] as string;
                                if (string.IsNullOrEmpty(name)) continue;
                                var low = name.ToLowerInvariant(); int score = 0;
                                foreach (var w in new[] { "intel", "nvidia", "geforce", "amd", "radeon" }) if (low.Contains(w)) score += 10;
                                foreach (var w in new[] { "virtual", "mumu", "basic", "microsoft", "remote", "parsec", "indirect", "citrix" }) if (low.Contains(w)) score -= 10;
                                if (score > bestScore) { bestScore = score; best = name; }
                            }
                        gpuName = best;
                    }
                }
                catch (Exception e) { Store.Log(e); gpuName = ""; }
                try
                {
                    var psi = new ProcessStartInfo("netsh", "wlan show interfaces") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                    using (var p = Process.Start(psi))
                    {
                        var output = p.StandardOutput.ReadToEnd(); p.WaitForExit(3000);
                        string found = "";
                        foreach (var raw in output.Split('\n'))
                        {
                            var t = raw.Trim();
                            if (!t.StartsWith("SSID", StringComparison.OrdinalIgnoreCase)) continue;   // BSSID lines start with B
                            int c = t.IndexOf(':');
                            if (c > 0) { found = t.Substring(c + 1).Trim(); break; }
                        }
                        ssid = found;
                    }
                }
                catch (Exception e) { Store.Log(e); ssid = ""; }
            });
        }

        // ---------- state ----------
        DispatcherTimer timer;
        bool tabVisible, homeVisible, syncQueued;
        bool hasSample, lastRamOk;
        double lastRamPct, lastRamUsed, lastRamTotal;
        DateTime lastSampleUtc = DateTime.MinValue;

        FrameworkElement homeTile;
        TextBlock hCpu, hRam, hGpu;

        Chart cCpuChart, cRamChart, cGpuChart, cNetChart;
        TextBlock tCpu, sCpu, dCpu, tRam, sRam, dRam, tGpu, sGpu, dGpu, tNet, sNet, dNet;
        Border batCard; TextBlock tBat, dBat; Grid batBar;
        NetworkInterface nic; long prevRx = -1, prevTx = -1; DateTime prevNetAt; int tick, netTick;
        double lastDown, lastUp; bool hasNetSample, netLost; string lastNetDetail = "", lastNetDesc = "";
        IAudioEndpointVolume vol; Slider slider; Button muteBtn, playBtn; TextBlock tVol; bool syncing;
        bool? lastMediaPlaying;
        static Guid ctx = Guid.Empty;

        static bool cpuPrimed;
        static IntPtr pdhQuery, cpuCounter, gpuCounter;
        static readonly Brush RamColor = UI.Accent, GpuColor = UI.Ok;

        public override string Title { get { return "System"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 10; } }
        public override string Keywords { get { return "hệ thống cpu ram gpu mạng pin âm lượng"; } }

        // ---------- shared lifecycle (System tab + Home tile) ----------
        void EnsureTimer()
        {
            if (timer != null) return;
            timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += delegate { Refresh(true); };
        }

        void SyncRuntime()
        {
            if (tabVisible || homeVisible)
            {
                EnsureTimer();
                if (gpuCounter == IntPtr.Zero) OpenGpu();
                if (!timer.IsEnabled) timer.Start();
            }
            else
            {
                if (timer != null && timer.IsEnabled) timer.Stop();
                CloseGpu();
            }
        }

        void ScheduleSync()
        {
            if (syncQueued) return;
            Dispatcher d = Application.Current != null ? Application.Current.Dispatcher : Dispatcher.CurrentDispatcher;
            if (d == null || d.HasShutdownStarted || d.HasShutdownFinished) return;
            syncQueued = true;
            d.BeginInvoke(DispatcherPriority.Background, (Action)delegate
            {
                syncQueued = false;
                SyncRuntime();
            });
        }

        void SetHomeVisible(bool visible)
        {
            if (homeVisible == visible) return;
            homeVisible = visible;
            if (visible)
            {
                SyncRuntime();
                UpdateHomeTile();
            }
            else
            {
                ScheduleSync();
            }
        }

        bool SampleMetrics(bool force)
        {
            DateTime now = DateTime.UtcNow;
            if (!force && hasSample && (now - lastSampleUtc).TotalMilliseconds < 250)
                return false;

            if (pdhQuery != IntPtr.Zero) PdhCollectQueryData(pdhQuery);   // sync both CPU and GPU counters once per tick
            lastCpu = ReadCpu();
            lastRamOk = ReadRam(out lastRamPct, out lastRamUsed, out lastRamTotal);

            double g = ReadGpu();
            if (g >= 0) lastGpu = g;

            hasSample = true;
            lastSampleUtc = now;
            return true;
        }

        // Card: big value + side note, a muted sub line, then the chart filling the rest.
        static Border Metric(string title, out TextBlock big, out TextBlock side, out TextBlock sub, Chart chart, bool last)
        {
            big = UI.T("--", 22, UI.Text, true);
            side = UI.T("", 12, UI.Muted);
            sub = UI.T("", 11, UI.Muted); sub.Margin = new Thickness(0, 1, 0, 6);
            var head = UI.Cols("auto,*", big, UI.Pad(side, 8, 4));
            var dock = new DockPanel();
            DockPanel.SetDock(head, Dock.Top); dock.Children.Add(head);
            DockPanel.SetDock(sub, Dock.Top); dock.Children.Add(sub);
            chart.Root.VerticalAlignment = VerticalAlignment.Bottom; dock.Children.Add(chart.Root);
            var card = UI.CardBox(dock, title);
            card.Height = 158;
            if (!last) card.Margin = new Thickness(0, 0, 8, 0);
            return card;
        }

        public override FrameworkElement CreateView()
        {
            cCpuChart = new Chart(56, true, 0, null, UI.Primary);
            cRamChart = new Chart(56, true, 0, null, RamColor);
            cGpuChart = new Chart(56, true, 0, null, GpuColor);
            cNetChart = new Chart(56, false, 64 * 1024, delegate(double max) { return Rate(max); }, UI.Primary, UI.Accent);

            var top = UI.Cols("*,*,*,*",
                Metric("CPU", out tCpu, out sCpu, out dCpu, cCpuChart, false),
                Metric("RAM", out tRam, out sRam, out dRam, cRamChart, false),
                Metric("GPU", out tGpu, out sGpu, out dGpu, cGpuChart, false),
                Metric("Mạng", out tNet, out sNet, out dNet, cNetChart, true));
            tNet.FontSize = 18;   // a rate is longer than a percentage

            tBat = UI.T("--", 20, UI.Text, true); dBat = UI.T("", 12, UI.Muted);
            batBar = UI.Cols("0*,100*",
                new Border { Background = UI.Primary, CornerRadius = new CornerRadius(3), Height = 6 },
                new Border { Background = UI.Card2, CornerRadius = new CornerRadius(3), Height = 6 });
            batCard = UI.CardBox(UI.Col(UI.Cols("auto,*", tBat, UI.Pad(dBat, 8, 4)), UI.Pad(batBar, 0, 10)), "Pin");
            batCard.Margin = new Thickness(0, 0, 8, 0);

            slider = new Slider { Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10, VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true };
            slider.ValueChanged += delegate
            {
                if (syncing || vol == null) return;
                try { vol.SetMasterVolumeLevelScalar((float)(slider.Value / 100.0), ref ctx); } catch (Exception e) { Store.Log(e); }
                tVol.Text = slider.Value.ToString("0");
            };
            tVol = UI.T("--", 12, UI.Muted); tVol.Width = 26; tVol.TextAlignment = TextAlignment.Right;
            muteBtn = UI.IconBtn("", "Tắt/bật tiếng", ToggleMute);
            var volRow = UI.Cols("auto,*,auto", muteBtn, UI.Pad(slider, 4, 0, 4), tVol);
            playBtn = UI.IconBtn("\uE768", "Phát", delegate { MediaAction(0xB3, 0); });
            lastMediaPlaying = null;
            var media = UI.Row(
                UI.IconBtn("\uE892", "Bài trước", delegate { MediaAction(0xB1, -1); }),
                playBtn,
                UI.IconBtn("\uE893", "Bài tiếp", delegate { MediaAction(0xB0, 1); }));
            var audioCard = UI.CardBox(UI.Cols("*,auto", volRow, UI.Pad(media, 12, 0)), "Âm thanh");

            var bottom = UI.Cols("200,*", batCard, audioCard);
            bottom.Margin = new Thickness(0, 8, 0, 0);

            return UI.Scroll(UI.Col(top, bottom));
        }

        static void Key(byte vk)
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, 2, UIntPtr.Zero);   // KEYEVENTF_KEYUP
        }

        static void MediaAction(byte fallbackVk, int cmd)
        {
            bool handled = false;
            try { handled = MusicTool.Control(cmd); } catch (Exception e) { Store.Log(e); }
            if (!handled) Key(fallbackVk);   // dự phòng khi tắt module Music hoặc không có phiên SMTC/legacy
        }

        void OnMediaStateChanged(bool playing)
        {
            if (!tabVisible || playBtn == null) return;
            Dispatcher d = playBtn.Dispatcher;
            if (d.CheckAccess()) UpdatePlayButton(playing);
            else d.BeginInvoke(DispatcherPriority.Normal, (Action)delegate { if (tabVisible) UpdatePlayButton(playing); });
        }

        void UpdatePlayButton(bool playing)
        {
            if (playBtn == null) return;
            if (lastMediaPlaying.HasValue && lastMediaPlaying.Value == playing) return;
            lastMediaPlaying = playing;
            playBtn.Content = UI.Icon(playing ? "\uE769" : "\uE768", 14, UI.Text);
            playBtn.ToolTip = playing ? "Tạm dừng" : "Phát";
        }

        public override void OnShow()
        {
            tabVisible = true;
            OpenAudio(); ReadNamesAsync();
            tick = 0;

            MusicTool.PlayStateChanged -= OnMediaStateChanged;
            MusicTool.PlayStateChanged += OnMediaStateChanged;
            UpdatePlayButton(MusicTool.IsPlaying);

            SyncRuntime();
            Refresh(false);
        }

        public override void OnHide()
        {
            tabVisible = false;
            MusicTool.PlayStateChanged -= OnMediaStateChanged;
            CloseAudio();
            ScheduleSync();
        }

        static Brush Load(double pct) { return pct >= 90 ? UI.Danger : UI.Text; }

        void Refresh(bool force)
        {
            try
            {
                bool sampled = SampleMetrics(force);

                if (sampled)
                {
                    if (cCpuChart != null) cCpuChart.Push(tabVisible, lastCpu);
                    if (lastRamOk && cRamChart != null) cRamChart.Push(tabVisible, lastRamPct);
                    if (lastGpu >= 0 && cGpuChart != null) cGpuChart.Push(tabVisible, lastGpu);
                    if (SampleNet() && cNetChart != null) cNetChart.Push(tabVisible, lastDown, lastUp);
                }
                else if (tabVisible)
                {
                    if (cCpuChart != null) cCpuChart.Redraw();
                    if (cRamChart != null) cRamChart.Redraw();
                    if (cGpuChart != null) cGpuChart.Redraw();
                    if (cNetChart != null) cNetChart.Redraw();
                }

                if (homeVisible) UpdateHomeTile();
                if (tabVisible) UpdateTabUI();
            }
            catch (Exception e) { Store.Log(e); }
        }

        void UpdateHomeTile()
        {
            if (hCpu == null || hRam == null || hGpu == null) return;
            if (hasSample)
            {
                hCpu.Text = lastCpu.ToString("0") + "%";
                hCpu.Foreground = Load(lastCpu);

                hRam.Text = lastRamOk ? lastRamPct.ToString("0") + "%" : "--";
                hRam.Foreground = lastRamOk ? Load(lastRamPct) : UI.Text;
            }
            else
            {
                hCpu.Text = "--"; hCpu.Foreground = UI.Text;
                hRam.Text = "--"; hRam.Foreground = UI.Text;
            }

            if (lastGpu >= 0)
            {
                hGpu.Text = lastGpu.ToString("0") + "%";
                hGpu.Foreground = Load(lastGpu);
            }
            else
            {
                hGpu.Text = "--";
                hGpu.Foreground = UI.Text;
            }
        }

        void UpdateTabUI()
        {
            if (!tabVisible || tCpu == null) return;
            tick++;

            if (hasSample)
            {
                tCpu.Text = lastCpu.ToString("0") + "%"; tCpu.Foreground = Load(lastCpu);
                sCpu.Text = Environment.ProcessorCount + " luồng"; dCpu.Text = cpuName ?? ""; dCpu.ToolTip = cpuName;

                if (lastRamOk)
                {
                    tRam.Text = lastRamPct.ToString("0") + "%"; tRam.Foreground = Load(lastRamPct);
                    sRam.Text = lastRamUsed.ToString("0.0") + " / " + lastRamTotal.ToString("0.0") + " GB";
                    dRam.Text = "Còn trống " + (lastRamTotal - lastRamUsed).ToString("0.0") + " GB";
                }
                else { tRam.Text = "--"; dRam.Text = "Không đọc được"; }
            }

            if (gpuCounter == IntPtr.Zero && lastGpu < 0)
            {
                tGpu.Text = "--"; tGpu.Foreground = UI.Text; dGpu.Text = "Không đọc được GPU";
            }
            else if (lastGpu >= 0)
            {
                tGpu.Text = lastGpu.ToString("0") + "%"; tGpu.Foreground = Load(lastGpu);
                dGpu.Text = gpuCounter == IntPtr.Zero ? "Không đọc được GPU" : (gpuName ?? "");
            }
            else
            {
                tGpu.Text = "--"; tGpu.Foreground = UI.Text; dGpu.Text = "Đang đo...";
            }
            dGpu.ToolTip = gpuName;

            RefreshBattery();
            RefreshNet();
            RefreshVolume();
        }

        void RefreshBattery()
        {
            SYSTEM_POWER_STATUS s;
            bool ok = GetSystemPowerStatus(out s);
            if (!ok || (s.BatteryFlag & 128) != 0 || s.BatteryFlag == 255 || s.BatteryLifePercent == 255)
            { batCard.Visibility = Visibility.Collapsed; return; }
            batCard.Visibility = Visibility.Visible;
            int p = s.BatteryLifePercent;
            bool low = p <= 20 && s.ACLineStatus != 1;
            tBat.Text = p + "%"; tBat.Foreground = low ? UI.Danger : UI.Text;
            dBat.Text = (s.BatteryFlag & 8) != 0 ? "Đang sạc" : s.ACLineStatus == 1 ? "Đã cắm sạc" : "Dùng pin";
            batBar.ColumnDefinitions[0].Width = new GridLength(p, GridUnitType.Star);
            batBar.ColumnDefinitions[1].Width = new GridLength(100 - p, GridUnitType.Star);
            ((Border)batBar.Children[0]).Background = low ? UI.Danger : UI.Primary;
        }

        // Real adapters first: VPN and virtual adapters (Radmin, Hyper-V, VirtualBox...) only when nothing else is up.
        static readonly string[] VirtualWords = { "virtual", "vpn", "radmin", "hyper-v", "vethernet", "tap-", "wireguard", "zerotier", "hamachi", "vmware", "virtualbox", "npcap", "bluetooth", "pseudo", "teredo" };

        static NetworkInterface PickNic()
        {
            NetworkInterface best = null; int bestScore = int.MinValue;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var text = (n.Name + " " + n.Description).ToLowerInvariant();
                int score = 0;
                if (VirtualWords.Any(v => text.Contains(v))) score -= 100;
                try
                {
                    if (n.GetIPProperties().GatewayAddresses.Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Address.Equals(System.Net.IPAddress.Any)))
                        score += 10;
                }
                catch { }
                if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 3;
                else if (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) score += 2;
                if (score > bestScore) { bestScore = score; best = n; }
            }
            return best;
        }

        // Bytes per second in, bits per second out (Kbps / Mbps, base 1000), the units Task Manager shows.
        static string Rate(double bytesPerSec)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            double bits = bytesPerSec * 8;
            if (bits < 1e6) { double k = bits / 1e3; return k.ToString(k < 10 ? "0.0" : "0", ci) + " Kbps"; }
            if (bits < 1e9) return (bits / 1e6).ToString("0.0", ci) + " Mbps";
            return (bits / 1e9).ToString("0.00", ci) + " Gbps";
        }

        static string LinkSpeed(long bits)
        {
            if (bits <= 0) return "";
            if (bits >= 1000000000) return (bits / 1e9).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " Gbps";
            return (bits / 1000000) + " Mbps";
        }

        bool SampleNet()
        {
            netTick++;
            if (nic == null || netTick % 10 == 0)
            {
                var n = PickNic();
                if (n == null || nic == null || n.Id != nic.Id)
                {
                    prevRx = prevTx = -1;
                    hasNetSample = false;
                    if (cNetChart != null) cNetChart.Clear();
                }
                nic = n;
            }
            if (nic == null) { netLost = true; lastNetDetail = ""; lastNetDesc = ""; hasNetSample = false; return false; }

            netLost = false;
            bool wifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            long speed = 0; try { speed = nic.Speed; } catch { }
            var parts = new System.Collections.Generic.List<string> { nic.Name };
            if (wifi && !string.IsNullOrEmpty(ssid)) parts.Add(ssid);
            var link = LinkSpeed(speed); if (link.Length > 0) parts.Add(link);
            lastNetDetail = string.Join(" · ", parts); lastNetDesc = nic.Description;

            long rx, tx;
            try { var st = nic.GetIPStatistics(); rx = st.BytesReceived; tx = st.BytesSent; }
            catch { nic = null; hasNetSample = false; return false; }

            var now = DateTime.UtcNow;
            if (prevRx >= 0)
            {
                double sec = (now - prevNetAt).TotalSeconds;
                if (sec > 5.0)
                {
                    // Đã dừng đo lâu (đóng cả Home & System hoặc máy sleep): xóa rác cũ khỏi chart
                    prevRx = rx; prevTx = tx; prevNetAt = now;
                    hasNetSample = false;
                    if (cNetChart != null) cNetChart.Clear();
                    return false;
                }
                if (sec < 0.2) sec = 0.2;
                lastDown = Math.Max(0, rx - prevRx) / sec;
                lastUp = Math.Max(0, tx - prevTx) / sec;
                prevRx = rx; prevTx = tx; prevNetAt = now;
                hasNetSample = true;
                return true;
            }
            prevRx = rx; prevTx = tx; prevNetAt = now;
            return false;
        }

        void RefreshNet()
        {
            if (netLost)
            {
                tNet.Text = "Mất mạng"; tNet.Foreground = UI.Danger; sNet.Text = ""; dNet.Text = ""; return;
            }
            tNet.Foreground = UI.Text;
            dNet.Text = lastNetDetail; dNet.ToolTip = lastNetDesc;
            if (hasNetSample) { tNet.Text = "↓ " + Rate(lastDown); sNet.Text = "↑ " + Rate(lastUp); }
            else { tNet.Text = "--"; sNet.Text = ""; }
        }

        void OpenAudio()
        {
            CloseAudio();
            object enumObj = null; IMMDevice dev = null;
            try
            {
                enumObj = new MMDeviceEnumeratorCo();
                var en = (IMMDeviceEnumerator)enumObj;
                if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out dev) != 0 || dev == null) return;
                var iid = typeof(IAudioEndpointVolume).GUID; object o;
                if (dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o) != 0 || o == null) return;
                vol = (IAudioEndpointVolume)o;
            }
            catch (Exception e) { Store.Log(e); vol = null; }
            finally
            {
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (enumObj != null) Marshal.ReleaseComObject(enumObj);
            }
        }

        void CloseAudio()
        {
            if (vol != null) { try { Marshal.ReleaseComObject(vol); } catch { } vol = null; }
        }

        void RefreshVolume()
        {
            bool has = vol != null;
            slider.IsEnabled = has; muteBtn.IsEnabled = has;
            if (!has) { tVol.Text = "--"; slider.ToolTip = "Không có thiết bị âm thanh"; return; }
            slider.ToolTip = null;
            float lv; bool muted;
            if (vol.GetMasterVolumeLevelScalar(out lv) != 0) return;
            vol.GetMute(out muted);
            if (!slider.IsMouseCaptureWithin)
            {
                syncing = true; slider.Value = Math.Round(lv * 100); syncing = false;
            }
            tVol.Text = Math.Round(lv * 100).ToString("0");
            muteBtn.Content = UI.Icon(muted ? "" : "", 14, muted ? UI.Danger : UI.Text);
        }

        void ToggleMute()
        {
            if (vol == null) return;
            try
            {
                bool m; vol.GetMute(out m);
                vol.SetMute(!m, ref ctx);
                RefreshVolume();
            }
            catch (Exception e) { Store.Log(e); }
        }

        public override FrameworkElement HomeTile()
        {
            TextBlock c, r, g;
            var tile = UI.Cols("*,*,*",
                Num("CPU", out c),
                Num("RAM", out r),
                Num("GPU", out g));

            homeTile = tile;
            hCpu = c; hRam = r; hGpu = g;

            SampleMetrics(false);
            UpdateHomeTile();

            tile.IsVisibleChanged += delegate
            {
                if (tile != homeTile) return;
                SetHomeVisible(tile.IsVisible);
            };
            tile.Loaded += delegate
            {
                if (tile != homeTile) return;
                if (tile.IsVisible) SetHomeVisible(true);
            };
            tile.Unloaded += delegate
            {
                if (tile != homeTile) return;
                SetHomeVisible(false);
            };

            return tile;
        }

        static FrameworkElement Num(string label, out TextBlock val)
        {
            val = UI.T("--", 20, UI.Text, true);
            return UI.Col(val, UI.T(label, 11, UI.Muted));
        }
    }
}