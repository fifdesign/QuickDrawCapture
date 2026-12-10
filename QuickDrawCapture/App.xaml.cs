using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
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

        Mutex _mutex;
        static Forms.NotifyIcon _tray;
        HwndSource _source;
        OverlayWindow _overlay;
        IntPtr _previous;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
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
            Log.Write("Started, version 0.1.1");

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
                    else if (step == 3) { if (_overlay != null) _overlay.CopyAndClose(); else Log.Write("Self-test: no overlay open"); }
                    else if (step == 5) { timer.Stop(); Log.Write("Self-test end, clipboard has image: " + Clipboard.ContainsImage()); Shutdown(); }
                };
                timer.Start();
                return;
            }
            if (!ok)
                _tray.ShowBalloonTip(4000, "QuickDrawCapture", _settings + " is already used by another program. Change it in Settings.", Forms.ToolTipIcon.Warning);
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
                _previous = GetForegroundWindow();
                ClipCursor(IntPtr.Zero); // games often lock the mouse to their window
                var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
                var b = screen.Bounds; // physical pixels (per-monitor DPI aware)
                bmp = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(b.X, b.Y, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
                long tCapture = sw.ElapsedMilliseconds;

                var shot = bmp;
                _overlay = new OverlayWindow(shot, b);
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
                Log.Write($"Capture {b.Width}x{b.Height} at {b.X},{b.Y}: screenshot {tCapture} ms, overlay {sw.ElapsedMilliseconds} ms, foreground ok={GetForegroundWindow() == h}");
            }
            catch (Exception ex)
            {
                Log.Write("Capture failed: " + ex);
                if (_overlay == null) bmp?.Dispose();
                ResetOverlay();
                Notify("Capture failed: " + ex.GetType().Name + ": " + ex.Message);
            }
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
