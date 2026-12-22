using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Rectangle = System.Drawing.Rectangle;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace QuickDrawCapture
{
    public partial class App : Application
    {
        const int HOTKEY_ID = 0xD12F;
        const int CONFIRM1_ID = 0xD130, CONFIRM2_ID = 0xD131;
        const uint MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
        [DllImport("user32.dll")] static extern bool ClipCursor(IntPtr rect);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        [DllImport("kernel32.dll")] static extern bool SetProcessMitigationPolicy(int policy, ref uint flags, IntPtr size);

        Mutex _mutex;
        static Forms.NotifyIcon _tray;
        HwndSource _source;
        OverlayWindow _overlay;
        IntPtr _previous;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // only Microsoft-signed DLLs may load (ProcessSignaturePolicy): injected overlay DLLs crashed the app
            uint msSignedOnly = 1;
            SetProcessMitigationPolicy(8, ref msSignedOnly, (IntPtr)sizeof(uint));
            // no Direct3D: GPU overlays (e.g. ASUS GPU Tweak OSD, GTIII-OSD64.dll) hook D3D apps and crashed this one
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            bool selfTest = Array.IndexOf(e.Args, "--selftest") >= 0;
            _mutex = new Mutex(true, selfTest ? "QuickDrawCapture_SelfTest" : "QuickDrawCapture_SingleInstance", out bool created);
            if (!created) { Shutdown(); return; }

            // never let an error freeze or kill the background app
            DispatcherUnhandledException += (s, a) =>
            {
                Log.Write("UI error: " + a.Exception);
                a.Handled = true;
                ResetOverlay();
            };
            AppDomain.CurrentDomain.UnhandledException += (s, a) => Log.Write("Fatal error: " + a.ExceptionObject);
            Log.Write("Started, version 0.3.1");

            // Hidden message window for the global hotkey: AltGr+F12 == Ctrl+Alt+F12
            var p = new HwndSourceParameters("QDCHotkey") { Width = 0, Height = 0, WindowStyle = 0 };
            p.ParentWindow = new IntPtr(-3); // HWND_MESSAGE
            _source = new HwndSource(p);
            _source.AddHook(WndProc);
            _settings = HotkeySettings.Load();
            bool ok = RegisterHotKey(_source.Handle, HOTKEY_ID, _settings.Modifiers | MOD_NOREPEAT, _settings.Vk);
            if (!ok) Log.Write("Capture hotkey could not be registered: " + _settings);

            _tray = new Forms.NotifyIcon
            {
                Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath) ?? SystemIcons.Application,
                Visible = true
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Capture now", null, (s, a) => Capture());
            menu.Items.Add(BuildRecentMenu(menu));
            menu.Items.Add("Settings", null, (s, a) => OpenSettings());
            menu.Items.Add("Help", null, (s, a) => OpenHelp());
            menu.Items.Add("Exit", null, (s, a) => Shutdown());
            _tray.ContextMenuStrip = menu;
            UpdateTrayText(ok);
            if (selfTest)
            {
                // diagnostic run: capture, draw nothing, confirm, quit (log shows what happened)
                Log.Write("Self-test start");
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                int step = 0;
                timer.Tick += (s, a) =>
                {
                    step++;
                    if (step == 1) Capture();
                    else if (step == 2)
                    {
                        var pts = new System.Windows.Input.StylusPointCollection { new System.Windows.Input.StylusPoint(300, 300), new System.Windows.Input.StylusPoint(500, 420) };
                        _overlay?.AddStroke(new System.Windows.Ink.Stroke(pts));
                    }
                    else if (step == 3) { if (_overlay != null) _overlay.CopyAndClose(); else Log.Write("Self-test: no overlay open"); }
                    else if (step == 6)
                    {
                        Log.Write($"Self-test history: {History.Items.Count} entry, {(History.Items.Count > 0 ? History.Items[0].Width + "x" + History.Items[0].Height : "-")}");
                        if (History.Items.Count > 0) { CopyFromHistory(History.Items[0]); Edit(History.Items[0]); }
                    }
                    else if (step == 8) { if (_overlay != null) _overlay.CopyAndClose(); else Log.Write("Self-test: edit did not open"); }
                    else if (step == 10) Capture();
                    else if (step == 11) _overlay?.ShowHistory(true);
                    else if (step == 13)
                    {
                        if (_overlay != null) { Snapshot(_overlay); _overlay.OpenEarlier?.Invoke(History.Items[0]); }
                    }
                    else if (step == 15) { if (_overlay != null) _overlay.CopyAndClose(); else Log.Write("Self-test: earlier shot did not open"); }
                    else if (step == 17)
                    {
                        timer.Stop();
                        var h = History.Items.Count > 0 ? History.Items[0] : null;
                        Log.Write($"Self-test end, clipboard has image: {Clipboard.ContainsImage()}, history {History.Items.Count}, strokes {h?.Strokes.Count}, {h?.Width}x{h?.Height}");
                        Shutdown();
                    }
                };
                timer.Start();
                return;
            }
            if (!ok)
                _tray.ShowBalloonTip(4000, "QuickDrawCapture", _settings + " is already used by another program. Change it in Settings.", Forms.ToolTipIcon.Warning);
        }

        // self-test only: save what the overlay shows, to check the layout
        static void Snapshot(Window w)
        {
            var path = Environment.GetEnvironmentVariable("QDC_SNAPSHOT");
            if (string.IsNullOrEmpty(path)) return;
            var root = (FrameworkElement)w.Content;
            root.UpdateLayout();
            var rtb = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var f = System.IO.File.Create(path)) enc.Save(f);
        }

        public static void Notify(string text)
        {
            try { _tray?.ShowBalloonTip(3000, "QuickDrawCapture", text, Forms.ToolTipIcon.Warning); } catch { }
        }

        HotkeySettings _settings { get => Settings; set => Settings = value; }
        public static HotkeySettings Settings = new HotkeySettings();
        SettingsWindow _settingsWin;
        HelpWindow _helpWin;

        void OpenHelp()
        {
            if (_helpWin != null) { _helpWin.Activate(); return; }
            _helpWin = new HelpWindow(_settings);
            _helpWin.Closed += (s, a) => _helpWin = null;
            _helpWin.Show();
        }

        void UpdateTrayText(bool ok)
        {
            string t = ok ? "QuickDrawCapture - " + _settings : "QuickDrawCapture - hotkey in use!";
            _tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        void OpenSettings()
        {
            if (_settingsWin != null) { _settingsWin.Activate(); return; }
            _settingsWin = new SettingsWindow(_settings);
            bool? saved = _settingsWin.ShowDialog();
            var result = _settingsWin.Result;
            _settingsWin = null;
            if (saved != true || result == null) return;

            UnregisterHotKey(_source.Handle, HOTKEY_ID);
            if (RegisterHotKey(_source.Handle, HOTKEY_ID, result.Modifiers | MOD_NOREPEAT, result.Vk))
            {
                _settings = result;
                _settings.Save();
                History.Trim();
                UpdateTrayText(true);
            }
            else
            {
                // shortcut taken by another program: restore the previous one
                RegisterHotKey(_source.Handle, HOTKEY_ID, _settings.Modifiers | MOD_NOREPEAT, _settings.Vk);
                MessageBox.Show("The shortcut " + result + " is already used by another program.\nThe old shortcut stays active.",
                    "QuickDrawCapture", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg != 0x0312) return IntPtr.Zero;
            int id = w.ToInt32();
            if (id == HOTKEY_ID) { Capture(); handled = true; }
            else if (id == CONFIRM1_ID || id == CONFIRM2_ID)
            {
                // works even when a game or other app has stolen the keyboard focus
                _overlay?.CopyAndClose();
                handled = true;
            }
            return IntPtr.Zero;
        }

        void Capture()
        {
            if (_overlay != null)
            {
                // an overlay is already open (maybe hidden behind a game): bring it back instead of doing nothing
                ForceForeground(new WindowInteropHelper(_overlay).Handle);
                return;
            }
            Bitmap bmp = null;
            try
            {
                var sw = Stopwatch.StartNew();
                var previous = GetForegroundWindow();
                ClipCursor(IntPtr.Zero); // games often lock the mouse to their window
                var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
                var b = screen.Bounds; // physical pixels (per-monitor DPI aware)
                bmp = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(b.X, b.Y, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
                long tCapture = sw.ElapsedMilliseconds;

                var h = ShowOverlay(bmp, b, previous, null);
                Log.Write($"Capture {b.Width}x{b.Height} at {b.X},{b.Y}: screenshot {tCapture} ms, overlay {sw.ElapsedMilliseconds} ms, foreground ok={GetForegroundWindow() == h}");
            }
            catch (Exception ex) { Failed("Capture", ex, bmp); }
        }

        // open an older screenshot again, with its drawing still editable
        void Edit(HistoryEntry entry, IntPtr returnTo = default)
        {
            if (_overlay != null) { ForceForeground(new WindowInteropHelper(_overlay).Handle); return; }
            Bitmap bmp = null;
            try
            {
                var previous = returnTo != IntPtr.Zero ? returnTo : GetForegroundWindow();
                ClipCursor(IntPtr.Zero);
                // same monitor as before; if it is gone, the one under the mouse
                var b = Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds;
                foreach (var s in Forms.Screen.AllScreens)
                    if (s.Bounds == entry.Bounds) b = entry.Bounds;

                var src = new FormatConvertedBitmap(entry.Shot, System.Windows.Media.PixelFormats.Pbgra32, null, 0);
                bmp = new Bitmap(src.PixelWidth, src.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
                try { src.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * data.Height, data.Stride); }
                finally { bmp.UnlockBits(data); }

                ShowOverlay(bmp, b, previous, entry);
            }
            catch (Exception ex) { Failed("Edit", ex, bmp); }
        }

        IntPtr ShowOverlay(Bitmap shot, Rectangle bounds, IntPtr previous, HistoryEntry editing)
        {
            _previous = previous;
            _overlay = new OverlayWindow(shot, bounds);
            if (editing != null) _overlay.Restore(editing.Strokes, editing.CanvasSize);
            _overlay.Confirmed = (result, original, strokes, size) =>
            {
                try
                {
                    History.Add(new HistoryEntry(result, original) { Bounds = bounds, Strokes = strokes, CanvasSize = size }, editing);
                }
                catch (Exception ex) { Log.Write("History failed: " + ex.Message); }
            };
            var overlay = _overlay;
            _overlay.OpenEarlier = picked => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_overlay != overlay) return;
                overlay.KeepDrawing();
                var back = _previous;
                _previous = IntPtr.Zero; // no focus jump between the two overlays
                overlay.ForceClose();
                Edit(picked, back);
            }));
            _overlay.Closed += (s, a) =>
            {
                UnregisterConfirmKeys();
                _overlay = null;
                shot.Dispose();
                if (_previous != IntPtr.Zero) SetForegroundWindow(_previous);
            };
            _overlay.Show();
            var h = new WindowInteropHelper(_overlay).Handle;
            ForceForeground(h);
            _overlay.Activate();
            _overlay.Focus();
            RegisterConfirmKeys();
            return h;
        }

        void Failed(string what, Exception ex, Bitmap bmp)
        {
            Log.Write(what + " failed: " + ex);
            if (_overlay == null) bmp?.Dispose();
            ResetOverlay();
            Notify(what + " failed: " + ex.GetType().Name + ": " + ex.Message);
        }

        // tray submenu with the last screenshots, rebuilt every time it opens
        Forms.ToolStripMenuItem BuildRecentMenu(Forms.ContextMenuStrip menu)
        {
            var recent = new Forms.ToolStripMenuItem("Recent screenshots");
            ((Forms.ToolStripDropDownMenu)recent.DropDown).ImageScalingSize = new System.Drawing.Size(96, 64);
            recent.DropDownItems.Add("(none yet)").Enabled = false;
            recent.DropDownOpening += (s, a) =>
            {
                recent.DropDownItems.Clear();
                // smaller pictures for a long list, so it fits on the screen
                ((Forms.ToolStripDropDownMenu)recent.DropDown).ImageScalingSize =
                    History.Items.Count > 10 ? new System.Drawing.Size(60, 40) : new System.Drawing.Size(96, 64);
                if (History.Items.Count == 0) { recent.DropDownItems.Add("(none yet)").Enabled = false; return; }
                foreach (var entry in History.Items)
                {
                    var e = entry;
                    var item = new Forms.ToolStripMenuItem($"{e.Time:HH:mm:ss}    {e.Width} x {e.Height}", e.Thumbnail);
                    item.ImageScaling = Forms.ToolStripItemImageScaling.SizeToFit;
                    // click on the picture = copy; the submenu offers copy or edit
                    item.Click += (x, y) => { menu.Close(); CopyFromHistory(e); };
                    item.DropDownItems.Add("Copy to clipboard", null, (x, y) => CopyFromHistory(e));
                    item.DropDownItems.Add("Edit", null, (x, y) => Dispatcher.BeginInvoke(new Action(() => Edit(e)),
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle));
                    recent.DropDownItems.Add(item);
                }
                recent.DropDownItems.Add(new Forms.ToolStripSeparator());
                recent.DropDownItems.Add("Clear list", null, (x, y) => History.Items.Clear());
            };
            return recent;
        }

        void CopyFromHistory(HistoryEntry entry)
        {
            try { SetClipboardImage(entry.Result); }
            catch (Exception ex) { Log.Write("Copy from history failed: " + ex); Notify("Could not copy this screenshot."); }
        }

        void RegisterConfirmKeys()
        {
            var s = _settings;
            if (!RegisterHotKey(_source.Handle, CONFIRM1_ID, s.Confirm1Mod | MOD_NOREPEAT, s.Confirm1Vk))
                Log.Write("Confirm key 1 not registered globally (" + HotkeySettings.Describe(s.Confirm1Mod, s.Confirm1Vk) + ")");
            if (!RegisterHotKey(_source.Handle, CONFIRM2_ID, s.Confirm2Mod | MOD_NOREPEAT, s.Confirm2Vk))
                Log.Write("Confirm key 2 not registered globally (" + HotkeySettings.Describe(s.Confirm2Mod, s.Confirm2Vk) + ")");
        }

        void UnregisterConfirmKeys()
        {
            UnregisterHotKey(_source.Handle, CONFIRM1_ID);
            UnregisterHotKey(_source.Handle, CONFIRM2_ID);
        }

        void ResetOverlay()
        {
            try
            {
                UnregisterConfirmKeys();
                var o = _overlay;
                _overlay = null;
                o?.ForceClose();
            }
            catch (Exception ex) { Log.Write("Reset failed: " + ex.Message); }
        }

        // Reliable way to take the keyboard focus, also from fullscreen games.
        public static void ForceForeground(IntPtr h)
        {
            if (h == IntPtr.Zero) return;
            IntPtr fg = GetForegroundWindow();
            if (fg == h) return;
            uint fgThread = GetWindowThreadProcessId(fg, IntPtr.Zero);
            uint me = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            try
            {
                BringWindowToTop(h);
                SetForegroundWindow(h);
            }
            finally { if (attached) AttachThreadInput(me, fgThread, false); }
            if (GetForegroundWindow() != h)
            {
                // fallback: a synthetic Alt tap lets Windows accept the focus change
                keybd_event(0x12, 0, 0, UIntPtr.Zero);
                keybd_event(0x12, 0, 2, UIntPtr.Zero);
                SetForegroundWindow(h);
            }
        }

        // Clipboard with retries; never shows a dialog (a dialog behind the overlay looked like a freeze).
        public static void SetClipboardImage(BitmapSource img)
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    Clipboard.SetImage(img);
                    return;
                }
                catch (Exception ex)
                {
                    if (i == 7)
                    {
                        Log.Write("Clipboard failed: " + ex.Message);
                        Notify("Could not copy: the clipboard is busy in another program. Try again.");
                        return;
                    }
                    Thread.Sleep(60);
                }
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_source != null)
            {
                UnregisterHotKey(_source.Handle, HOTKEY_ID);
                UnregisterConfirmKeys();
                _source.Dispose();
            }
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            base.OnExit(e);
        }
    }
}
