using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickDrawCapture
{
    // The last screenshots, kept in memory only (nothing is written to disk).
    public class HistoryEntry
    {
        public DateTime Time = DateTime.Now;
        public System.Drawing.Rectangle Bounds;   // monitor the shot was taken from
        public StrokeCollection Strokes;          // drawing, still editable
        public Size CanvasSize;                   // coordinate space of the strokes
        public int Width, Height;                 // size of the copied picture
        public System.Drawing.Bitmap Thumbnail;   // small, for the tray menu
        public BitmapSource Preview;              // larger, for the panel in the overlay

        // frozen bitmaps until the background PNG compression is done (keeps memory small)
        BitmapSource _result, _shot;
        byte[] _resultPng, _shotPng;

        public HistoryEntry(BitmapSource result, BitmapSource shot)
        {
            _result = result;
            _shot = shot;
            Width = result.PixelWidth;
            Height = result.PixelHeight;
            Preview = Scaled(result, 520, 340);
            Thumbnail = MakeThumbnail(Preview, 96, 64);
            Task.Run(() =>
            {
                try
                {
                    var r = ToPng(result);
                    var s = ToPng(shot);
                    lock (this) { _resultPng = r; _shotPng = s; _result = null; _shot = null; }
                }
                catch (Exception ex) { Log.Write("History compression failed: " + ex.Message); }
            });
        }

        public BitmapSource Result { get { lock (this) return _result ?? FromPng(_resultPng); } }
        public BitmapSource Shot { get { lock (this) return _shot ?? FromPng(_shotPng); } }

        static byte[] ToPng(BitmapSource src)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
        }

        static BitmapSource FromPng(byte[] png)
        {
            using (var ms = new MemoryStream(png))
            {
                var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                frame.Freeze();
                return frame;
            }
        }

        // an independent small copy (does not keep the full picture in memory)
        static BitmapSource Scaled(BitmapSource src, int w, int h)
        {
            double k = Math.Min(1, Math.Min((double)w / src.PixelWidth, (double)h / src.PixelHeight));
            var copy = new WriteableBitmap(new TransformedBitmap(src, new ScaleTransform(k, k)));
            copy.Freeze();
            return copy;
        }

        static System.Drawing.Bitmap MakeThumbnail(BitmapSource src, int w, int h)
        {
            double k = Math.Min((double)w / src.PixelWidth, (double)h / src.PixelHeight);
            var small = new TransformedBitmap(src, new ScaleTransform(k, k));
            using (var full = new System.Drawing.Bitmap(new MemoryStream(ToPng(small))))
            {
                var box = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(box))
                    g.DrawImage(full, (w - full.Width) / 2, (h - full.Height) / 2, full.Width, full.Height);
                return box;
            }
        }
    }

    public static class History
    {
        public static int Max => Math.Max(1, Math.Min(20, App.Settings.HistorySize));
        public static readonly List<HistoryEntry> Items = new List<HistoryEntry>(); // newest first

        public static void Add(HistoryEntry entry, HistoryEntry replaces)
        {
            if (replaces != null) Items.Remove(replaces);
            Items.Insert(0, entry);
            Trim();
        }

        // drop the oldest entries beyond the configured number
        public static void Trim()
        {
            while (Items.Count > Max) Items.RemoveAt(Items.Count - 1);
        }
    }
}
