using System;
using System.Collections.Generic;
using Bitmap = System.Drawing.Bitmap;
using ColorConverter = System.Windows.Media.ColorConverter;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace QuickDrawCapture
{
    public partial class OverlayWindow : Window
    {
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        static readonly string[] ColorHex = { "#FF3030", "#168BFF", "#16B96B", "#FFCC00", "#FFFFFF", "#111111" };
        static readonly double[] Widths = { 3, 6, 12 };

        readonly Bitmap _bmp;
        readonly System.Drawing.Rectangle _bounds;
        readonly List<Border> _colorButtons = new List<Border>();
        readonly List<Border> _sizeButtons = new List<Border>();
        int _color = 0, _size = 1;
        bool _done;
        StrokeCollection _restore;
        Size _restoreSize;

        // raised after a confirmed copy: picture, untouched screenshot, drawing, drawing size
        public Action<BitmapSource, BitmapSource, StrokeCollection, Size> Confirmed;

        // re-open an older drawing for editing (call before Show)
        public void Restore(StrokeCollection strokes, Size canvasSize)
        {
            _restore = strokes.Clone();
            _restoreSize = canvasSize;
        }

        public void AddStroke(Stroke s) => Ink.Strokes.Add(s);

        // the user picked an earlier screenshot in the panel
        public Action<HistoryEntry> OpenEarlier;
        bool _changed; // drawing differs from what was opened

        public void ShowHistory(bool show)
        {
            HistoryBtn.IsChecked = show;
            if (!show) { HistoryPanel.Visibility = Visibility.Collapsed; return; }

            HistoryItems.Children.Clear();
            if (History.Items.Count == 0)
                HistoryItems.Children.Add(new TextBlock { Text = "No earlier screenshots yet", Foreground = System.Windows.Media.Brushes.White, Margin = new Thickness(8) });
            // at most two rows (five per row, ten for a long list), as large as the monitor allows
            int perRow = History.Items.Count > 10 ? 10 : 5;
            double cell = Math.Min(260, (ActualWidth - 80) / perRow - 16);
            foreach (var entry in History.Items)
            {
                var e = entry;
                var pic = new StackPanel();
                pic.Children.Add(new System.Windows.Controls.Image { Source = e.Preview, Width = cell, Height = cell * 0.65, Stretch = Stretch.Uniform });
                pic.Children.Add(new TextBlock
                {
                    Text = e.Time.ToString("HH:mm:ss") + "   " + e.Width + " x " + e.Height,
                    Foreground = System.Windows.Media.Brushes.White, FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0)
                });
                var b = new Button
                {
                    Content = pic, Margin = new Thickness(2), Padding = new Thickness(0), Cursor = Cursors.Hand,
                    Template = (ControlTemplate)Resources["ThumbBtn"], ToolTip = "Open and edit - Enter copies it"
                };
                b.Click += (s, a) => OpenEarlier?.Invoke(e);
                HistoryItems.Children.Add(b);
            }
            HistoryItems.MaxWidth = perRow * (cell + 16);
            HistoryPanel.Visibility = Visibility.Visible;
            PlaceHistory();
        }

        // centred, just above the toolbar (below it if there is no room)
        void PlaceHistory()
        {
            HistoryPanel.Margin = new Thickness(0);
            HistoryPanel.UpdateLayout();
            double w = HistoryPanel.ActualWidth, h = HistoryPanel.ActualHeight;
            double x = Toolbar.Margin.Left + Toolbar.ActualWidth / 2 - w / 2;
            x = Math.Max(10, Math.Min(ActualWidth - w - 10, x));
            double y = Toolbar.Margin.Top - h - 10;
            if (y < 10) y = Toolbar.Margin.Top + Toolbar.ActualHeight + 10;
            HistoryPanel.Margin = new Thickness(x, y, 0, 0);
        }

        // keep the current drawing in the history before another screenshot replaces it
        public void KeepDrawing()
        {
            if (!_changed || Ink.Strokes.Count == 0) return;
            var final = Render();
            if (final != null)
                Confirmed?.Invoke(final, (BitmapSource)Shot.Source, Ink.Strokes.Clone(), new Size(Canvas.ActualWidth, Canvas.ActualHeight));
        }

        void History_Click(object s, RoutedEventArgs e) => ShowHistory(HistoryBtn.IsChecked == true);

        public OverlayWindow(Bitmap bmp, System.Drawing.Rectangle bounds)
        {
            InitializeComponent();
            _bmp = bmp;
            _bounds = bounds;

            // 1 bitmap pixel = 1 physical pixel; no DPI rescaling of the picture
            var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                var wb = BitmapSource.Create(bmp.Width, bmp.Height, 96, 96, PixelFormats.Pbgra32, null,
                    data.Scan0, data.Stride * bmp.Height, data.Stride);
                wb.Freeze();
                Shot.Source = wb;
            }
            finally { bmp.UnlockBits(data); }

            BuildToolbar();
            Ink.Strokes.StrokesChanged += (s, e) => _changed = true;
            Ink.PreviewMouseDown += (s, e) => { if (HistoryPanel.Visibility == Visibility.Visible) ShowHistory(false); };
            ApplyPen();

            SourceInitialized += (s, e) =>
            {
                // position in physical pixels (works with negative coords and mixed DPI)
                var h = new WindowInteropHelper(this).Handle;
                SetWindowPos(h, new IntPtr(-1), _bounds.X, _bounds.Y, _bounds.Width, _bounds.Height, 0x0040);
            };
            PreviewKeyDown += OnKey;
            Ink.PreviewMouseLeftButtonDown += Ink_LineDown;
            Ink.PreviewMouseMove += Ink_LineMove;
            Ink.PreviewMouseLeftButtonUp += Ink_LineUp;

            // if a game or another always-on-top window steals the focus, stay on top and take it back (a few times only)
            int retake = 0;
            Deactivated += (s, e) =>
            {
                if (_done || retake >= 3) return;
                retake++;
                var h = new WindowInteropHelper(this).Handle;
                SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040); // HWND_TOPMOST, no move/size
                Dispatcher.BeginInvoke(new Action(() => { if (!_done) App.ForceForeground(h); }),
                    System.Windows.Threading.DispatcherPriority.Background);
            };

            // toolbar: horizontally centred, on the line between middle and lower third
            ContentRendered += (s, e) =>
            {
                Toolbar.UpdateLayout();
                double x = (ActualWidth - Toolbar.ActualWidth) / 2;
                double y = ActualHeight * 2 / 3 - Toolbar.ActualHeight / 2;
                Toolbar.Margin = new Thickness(x, y, 0, 0);
                ApplyRestore();
            };
        }

        void BuildToolbar()
        {
            for (int i = 0; i < ColorHex.Length; i++)
            {
                int idx = i;
                var b = new Border
                {
                    Width = 24, Height = 24, Margin = new Thickness(3), CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(ColorHex[i])),
                    BorderThickness = new Thickness(3), Cursor = Cursors.Hand
                };
                b.MouseLeftButtonDown += (s, e) => { _color = idx; EraserBtn.IsChecked = false; ApplyPen(); e.Handled = true; };
                _colorButtons.Add(b); Colors.Children.Add(b);
            }
            for (int i = 0; i < Widths.Length; i++)
            {
                int idx = i;
                var b = new Border
                {
                    Width = 30, Height = 30, Margin = new Thickness(2), CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(2), Cursor = Cursors.Hand, Background = System.Windows.Media.Brushes.Transparent
                };
                b.Child = new Ellipse
                {
                    Width = 4 + Widths[i], Height = 4 + Widths[i], Fill = System.Windows.Media.Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                b.MouseLeftButtonDown += (s, e) => { _size = idx; ApplyPen(); e.Handled = true; };
                _sizeButtons.Add(b); Sizes.Children.Add(b);
            }
        }

        void ApplyPen()
        {
            bool erase = EraserBtn.IsChecked == true;
            bool line = LineBtn.IsChecked == true && !erase;
            Ink.EditingMode = erase ? InkCanvasEditingMode.EraseByStroke
                            : line ? InkCanvasEditingMode.None
                            : InkCanvasEditingMode.Ink;
            Ink.Cursor = line ? Cursors.Cross : null;
            var col = (System.Windows.Media.Color)ColorConverter.ConvertFromString(ColorHex[_color]);
            Ink.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = col, Width = Widths[_size], Height = Widths[_size],
                FitToCurve = true, IgnorePressure = true, StylusTip = StylusTip.Ellipse
            };
            // active-tool indication: white ring on selected colour / size
            for (int i = 0; i < _colorButtons.Count; i++)
                _colorButtons[i].BorderBrush = (!erase && i == _color) ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent;
            for (int i = 0; i < _sizeButtons.Count; i++)
                _sizeButtons[i].BorderBrush = i == _size ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent;
        }

        void OnKey(object s, KeyEventArgs e)
        {
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (App.Settings.IsConfirm(k))
            { CopyAndClose(); e.Handled = true; }
            else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
            { Undo(); e.Handled = true; }
            else if (e.Key == Key.H && Keyboard.Modifiers == ModifierKeys.None)
            { ShowHistory(HistoryPanel.Visibility != Visibility.Visible); e.Handled = true; }
            else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.None)
            { LineBtn.IsChecked = LineBtn.IsChecked != true; EraserBtn.IsChecked = false; ApplyPen(); e.Handled = true; }
        }

        void Line_Click(object s, RoutedEventArgs e) { EraserBtn.IsChecked = false; ApplyPen(); }

        // ---------- straight line tool: press, drag, release; the line becomes a normal stroke (undo, eraser, crop work) ----------
        Stroke _lineStroke;
        Point _lineStart;

        void Ink_LineDown(object s, MouseButtonEventArgs e)
        {
            if (Ink.EditingMode != InkCanvasEditingMode.None || LineBtn.IsChecked != true) return;
            _lineStart = e.GetPosition(Ink);
            var pts = new StylusPointCollection { new StylusPoint(_lineStart.X, _lineStart.Y), new StylusPoint(_lineStart.X, _lineStart.Y) };
            var da = Ink.DefaultDrawingAttributes.Clone();
            da.FitToCurve = false;
            _lineStroke = new Stroke(pts, da);
            Ink.Strokes.Add(_lineStroke);
            Ink.CaptureMouse();
            e.Handled = true;
        }

        void Ink_LineMove(object s, MouseEventArgs e)
        {
            if (_lineStroke == null) return;
            var p = SnapLine(_lineStart, e.GetPosition(Ink));
            _lineStroke.StylusPoints[1] = new StylusPoint(p.X, p.Y);
        }

        void Ink_LineUp(object s, MouseButtonEventArgs e)
        {
            if (_lineStroke == null) return;
            Ink.ReleaseMouseCapture();
            var a = _lineStroke.StylusPoints[0]; var b = _lineStroke.StylusPoints[1];
            if (Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1) Ink.Strokes.Remove(_lineStroke); // just a click
            _lineStroke = null;
            e.Handled = true;
        }

        // Shift: snap to 0/45/90 degrees
        static Point SnapLine(Point a, Point b)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0) return b;
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            double ang = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
            return new Point(a.X + len * Math.Cos(ang), a.Y + len * Math.Sin(ang));
        }

        void Toolbar_Drag(object s, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is Border || e.OriginalSource is StackPanel || e.OriginalSource is Rectangle)
            {
                if (e.OriginalSource is Border b && (_colorButtons.Contains(b) || _sizeButtons.Contains(b))) return;
                var start = e.GetPosition(this);
                var m = Toolbar.Margin;
                Toolbar.CaptureMouse();
                MouseEventHandler move = null;
                MouseButtonEventHandler up = null;
                move = (a, ev) =>
                {
                    var p = ev.GetPosition(this);
                    Toolbar.Margin = new Thickness(m.Left + p.X - start.X, m.Top + p.Y - start.Y, 0, 0);
                    if (HistoryPanel.Visibility == Visibility.Visible) PlaceHistory();
                };
                up = (a, ev) => { Toolbar.ReleaseMouseCapture(); Toolbar.MouseMove -= move; Toolbar.MouseLeftButtonUp -= up; };
                Toolbar.MouseMove += move; Toolbar.MouseLeftButtonUp += up;
            }
        }

        void Eraser_Click(object s, RoutedEventArgs e) { LineBtn.IsChecked = false; ApplyPen(); }
        void Undo_Click(object s, RoutedEventArgs e) => Undo();
        void Copy_Click(object s, RoutedEventArgs e) => CopyAndClose();
        void Cancel_Click(object s, RoutedEventArgs e) => Finish();

        void Undo()
        {
            if (Ink.Strokes.Count > 0) Ink.Strokes.RemoveAt(Ink.Strokes.Count - 1);
        }

        void ApplyRestore()
        {
            if (_restore == null) return;
            if (_restoreSize.Width > 0 && Canvas.ActualWidth > 0)
            {
                var m = Matrix.Identity;
                m.Scale(Canvas.ActualWidth / _restoreSize.Width, Canvas.ActualHeight / _restoreSize.Height);
                if (!m.IsIdentity) _restore.Transform(m, false);
            }
            Ink.Strokes.Add(_restore);
            _restore = null;
            _changed = false;
        }

        public void CopyAndClose()
        {
            if (_done) return;
            HistoryPanel.Visibility = Visibility.Collapsed;
            Toolbar.Visibility = Visibility.Hidden;
            var final = Render();
            // close first, then fill the clipboard, so a busy clipboard can never keep the overlay on screen
            var strokes = Ink.Strokes.Clone();
            var size = new Size(Canvas.ActualWidth, Canvas.ActualHeight);
            Hide();
            Finish();
            if (final == null) return;
            App.SetClipboardImage(final);
            Confirmed?.Invoke(final, (BitmapSource)Shot.Source, strokes, size);
        }

        // the screenshot with the drawing, cropped as set in Settings
        BitmapSource Render()
        {
            try
            {
                Canvas.UpdateLayout();
                double w = Canvas.ActualWidth, h = Canvas.ActualHeight;
                // render at exact physical size of the captured monitor
                double dpiX = 96.0 * _bmp.Width / w, dpiY = 96.0 * _bmp.Height / h;
                var rtb = new RenderTargetBitmap(_bmp.Width, _bmp.Height, dpiX, dpiY, PixelFormats.Pbgra32);
                rtb.Render(Canvas);
                rtb.Freeze();
                var crop = ComputeCrop(_bmp.Width / w);
                if (!crop.HasValue) return rtb;
                var cb = new CroppedBitmap(rtb, crop.Value);
                cb.Freeze();
                return cb;
            }
            catch (Exception ex)
            {
                // no dialog here: it would open hidden behind this fullscreen overlay and block everything
                Log.Write("Render failed: " + ex);
                App.Notify("Copy failed. Details in " + Log.PathFile);
                return null;
            }
        }

        public void ForceClose()
        {
            _done = true;
            try { Close(); } catch { }
        }

        // Smallest circle around all drawn points, radius + margin, cropped as a square (in physical pixels).
        Int32Rect? ComputeCrop(double scale)
        {
            if (!App.Settings.CropEnabled || Ink.Strokes.Count == 0) return null;

            var pts = new List<System.Windows.Point>();
            double maxHalfWidth = 0;
            foreach (var st in Ink.Strokes)
            {
                maxHalfWidth = Math.Max(maxHalfWidth, st.DrawingAttributes.Width / 2);
                foreach (var sp in st.StylusPoints) pts.Add(new System.Windows.Point(sp.X, sp.Y));
            }
            if (pts.Count == 0) return null;

            MinEnclosingCircle(pts, out System.Windows.Point c, out double r);
            r += maxHalfWidth;
            double R = Math.Max(r * (1 + App.Settings.CropMarginPercent / 100.0), 60); // DIP, not too tiny

            int W = _bmp.Width, H = _bmp.Height;
            double side = 2 * R * scale;
            double x0 = c.X * scale - side / 2, y0 = c.Y * scale - side / 2;
            int ix, iy, iw, ih;
            if (side >= W) { ix = 0; iw = W; } else { ix = (int)Math.Round(Math.Max(0, Math.Min(W - side, x0))); iw = (int)Math.Round(side); }
            if (side >= H) { iy = 0; ih = H; } else { iy = (int)Math.Round(Math.Max(0, Math.Min(H - side, y0))); ih = (int)Math.Round(side); }
            iw = Math.Min(iw, W - ix); ih = Math.Min(ih, H - iy);
            if (iw < 2 || ih < 2) return null;
            return new Int32Rect(ix, iy, iw, ih);
        }

        static void MinEnclosingCircle(List<System.Windows.Point> src, out System.Windows.Point center, out double radius)
        {
            var p = new List<System.Windows.Point>(src);
            var rnd = new Random(1);
            for (int i = p.Count - 1; i > 0; i--) { int j = rnd.Next(i + 1); var t = p[i]; p[i] = p[j]; p[j] = t; }

            var cen = p[0]; double rad = 0;
            const double eps = 1e-7;
            Func<System.Windows.Point, bool> inside = q => Dist(q, cen) <= rad + eps;
            for (int i = 1; i < p.Count; i++)
            {
                if (inside(p[i])) continue;
                cen = p[i]; rad = 0;
                for (int j = 0; j < i; j++)
                {
                    if (inside(p[j])) continue;
                    cen = new System.Windows.Point((p[i].X + p[j].X) / 2, (p[i].Y + p[j].Y) / 2);
                    rad = Dist(p[i], p[j]) / 2;
                    for (int k = 0; k < j; k++)
                    {
                        if (inside(p[k])) continue;
                        Circumcircle(p[i], p[j], p[k], out cen, out rad);
                    }
                }
            }
            center = cen; radius = rad;
        }

        static double Dist(System.Windows.Point a, System.Windows.Point b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y; return Math.Sqrt(dx * dx + dy * dy);
        }

        static void Circumcircle(System.Windows.Point a, System.Windows.Point b, System.Windows.Point c, out System.Windows.Point center, out double radius)
        {
            double d = 2 * (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y));
            if (Math.Abs(d) < 1e-9)
            {
                // collinear: circle over the farthest pair
                var pairs = new[] { (a, b), (a, c), (b, c) };
                double best = -1; center = a; radius = 0;
                foreach (var (u, v) in pairs)
                {
                    double dd = Dist(u, v);
                    if (dd > best) { best = dd; center = new System.Windows.Point((u.X + v.X) / 2, (u.Y + v.Y) / 2); radius = dd / 2; }
                }
                return;
            }
            double a2 = a.X * a.X + a.Y * a.Y, b2 = b.X * b.X + b.Y * b.Y, c2 = c.X * c.X + c.Y * c.Y;
            double ux = (a2 * (b.Y - c.Y) + b2 * (c.Y - a.Y) + c2 * (a.Y - b.Y)) / d;
            double uy = (a2 * (c.X - b.X) + b2 * (a.X - c.X) + c2 * (b.X - a.X)) / d;
            center = new System.Windows.Point(ux, uy);
            radius = Dist(center, a);
        }

        void Finish()
        {
            if (_done) return;
            _done = true;
            Close();
        }
    }
}
