using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace WinPilot
{
    public sealed class CaptureTransform
    {
        public int OriginX;
        public int OriginY;
        public int SourceWidth;
        public int SourceHeight;
        public int ImageWidth;
        public int ImageHeight;
        public double ScaleX { get { return ImageWidth > 0 ? (double)SourceWidth / ImageWidth : 1.0; } }
        public double ScaleY { get { return ImageHeight > 0 ? (double)SourceHeight / ImageHeight : 1.0; } }

        public void ImageToScreen(int imgX, int imgY, out int screenX, out int screenY)
        {
            screenX = OriginX + (int)Math.Round(imgX * ScaleX);
            screenY = OriginY + (int)Math.Round(imgY * ScaleY);
        }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object>
            {
                { "origin_x", OriginX },
                { "origin_y", OriginY },
                { "source_width", SourceWidth },
                { "source_height", SourceHeight },
                { "image_width", ImageWidth },
                { "image_height", ImageHeight },
                { "scale_x", Math.Round(ScaleX, 4) },
                { "scale_y", Math.Round(ScaleY, 4) }
            };
        }
    }

    public sealed class AnnotationBox
    {
        public string Label;
        public RectBox ScreenRect;
        public bool IsOcr;
    }

    public sealed class CaptureResult : IDisposable
    {
        public Bitmap Bitmap;
        public RectBox ScreenRect;
        public string Method;
        public bool UsedBackgroundCapture;

        public void Dispose()
        {
            if (Bitmap != null)
            {
                Bitmap.Dispose();
                Bitmap = null;
            }
        }
    }

    public static class ScreenEngine
    {
        private static readonly ImageCodecInfo JpegCodec = FindCodec("image/jpeg");
        private static CaptureTransform _lastTransform;
        private static readonly object _transformLock = new object();

        public static CaptureTransform LastTransform
        {
            get { lock (_transformLock) return _lastTransform; }
            set { lock (_transformLock) _lastTransform = value; }
        }

        private static ImageCodecInfo FindCodec(string mime)
        {
            foreach (var c in ImageCodecInfo.GetImageEncoders())
            {
                if (string.Equals(c.MimeType, mime, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
            return null;
        }

        public static CaptureResult CaptureWindow(IntPtr hWnd, bool preferBackground = true)
        {
            if (hWnd == IntPtr.Zero || !NativeWin32.IsWindow(hWnd))
                throw new InvalidOperationException("Invalid window handle for capture.");

            if (NativeWin32.IsIconic(hWnd))
                throw new InvalidOperationException("Target window is minimized; restore it first via desktop_windows(action='restore').");

            RectBox visRect = NativeWin32.GetVisibleWindowRect(hWnd);
            RectBox rawRect = NativeWin32.GetRawWindowRect(hWnd);
            if (visRect.IsEmpty) visRect = rawRect;
            if (visRect.IsEmpty)
                throw new InvalidOperationException("Target window has empty bounds.");

            // Fast-path: if window is already foreground and completely inside virtual desktop,
            // CopyFromScreen grabs the DWM composited frame (including popups/menus) in ~15ms!
            // If window is occluded/background (not foreground), use PrintWindow(PW_RENDERFULLCONTENT)
            // so background windows are captured cleanly without stealing focus!
            bool isFg = NativeWin32.GetForegroundWindow() == hWnd;
            RectBox vs = NativeWin32.GetVirtualScreenRect();
            bool fullyOnScreen = visRect.Left >= vs.Left && visRect.Top >= vs.Top &&
                                 visRect.Right <= vs.Right && visRect.Bottom <= vs.Bottom;
            if (!preferBackground || (isFg && fullyOnScreen))
            {
                return CaptureRegion(visRect);
            }

            if (!rawRect.IsEmpty)
            {
                try
                {
                    using (var rawBmp = new Bitmap(rawRect.Width, rawRect.Height, PixelFormat.Format32bppPArgb))
                    {
                        bool ok;
                        using (var g = Graphics.FromImage(rawBmp))
                        {
                            IntPtr hdc = g.GetHdc();
                            try
                            {
                                ok = NativeWin32.PrintWindow(hWnd, hdc, 2);
                                if (!ok) ok = NativeWin32.PrintWindow(hWnd, hdc, 0);
                            }
                            finally { g.ReleaseHdc(hdc); }
                        }

                        if (ok && !IsFrameMostlyBlack(rawBmp))
                        {
                            int cropX = Math.Max(0, visRect.Left - rawRect.Left);
                            int cropY = Math.Max(0, visRect.Top - rawRect.Top);
                            int cropW = Math.Min(visRect.Width, rawRect.Width - cropX);
                            int cropH = Math.Min(visRect.Height, rawRect.Height - cropY);
                            if (cropW > 0 && cropH > 0)
                            {
                                var cropped = new Bitmap(cropW, cropH, PixelFormat.Format32bppPArgb);
                                using (var g2 = Graphics.FromImage(cropped))
                                {
                                    g2.CompositingMode = CompositingMode.SourceCopy;
                                    g2.DrawImage(rawBmp, new Rectangle(0, 0, cropW, cropH),
                                        new Rectangle(cropX, cropY, cropW, cropH), GraphicsUnit.Pixel);
                                }
                                return new CaptureResult
                                {
                                    Bitmap = cropped,
                                    ScreenRect = new RectBox(rawRect.Left + cropX, rawRect.Top + cropY,
                                                             rawRect.Left + cropX + cropW, rawRect.Top + cropY + cropH),
                                    Method = "PrintWindow",
                                    UsedBackgroundCapture = true
                                };
                            }
                        }
                    }
                }
                catch { }
            }

            return CaptureRegion(visRect);
        }

        public static CaptureResult CaptureRegion(RectBox region)
        {
            if (region.IsEmpty) throw new ArgumentException("Capture region is empty.");
            var bmp = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(region.Left, region.Top, 0, 0, new Size(region.Width, region.Height), CopyPixelOperation.SourceCopy);
            }
            return new CaptureResult
            {
                Bitmap = bmp,
                ScreenRect = region,
                Method = "CopyFromScreen",
                UsedBackgroundCapture = false
            };
        }

        public static CaptureResult CaptureDisplay(int? displayIndex)
        {
            var displays = NativeWin32.GetDisplays();
            if (displayIndex.HasValue)
            {
                if (displayIndex.Value < 0 || displayIndex.Value >= displays.Count)
                    throw new ArgumentOutOfRangeException("display", "Invalid display index " + displayIndex.Value);
                return CaptureRegion(displays[displayIndex.Value].Bounds);
            }
            return CaptureRegion(NativeWin32.GetVirtualScreenRect());
        }

        public static byte[] ComputeFrameSignature(Bitmap bmp)
        {
            const int S = 48;
            byte[] sig = new byte[S * S * 3];
            using (var tiny = new Bitmap(S, S, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(tiny))
                {
                    g.InterpolationMode = InterpolationMode.Low;
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.DrawImage(bmp, 0, 0, S, S);
                }
                var data = tiny.LockBits(new Rectangle(0, 0, S, S), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int rowBytes = S * 3;
                    for (int y = 0; y < S; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), sig, y * rowBytes, rowBytes);
                    }
                }
                finally { tiny.UnlockBits(data); }
            }
            return sig;
        }

        public static byte[] CaptureQuickSignature(IntPtr hWnd, RectBox? fallbackRegion = null)
        {
            try
            {
                if (hWnd != IntPtr.Zero && NativeWin32.IsWindow(hWnd) && !NativeWin32.IsIconic(hWnd))
                {
                    using (var cap = CaptureWindow(hWnd, true))
                        return ComputeFrameSignature(cap.Bitmap);
                }
                RectBox r = fallbackRegion.HasValue ? fallbackRegion.Value : NativeWin32.GetVirtualScreenRect();
                using (var cap = CaptureRegion(r))
                    return ComputeFrameSignature(cap.Bitmap);
            }
            catch { return null; }
        }

        public static double CompareSignatures(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 0.0;
            int pixels = a.Length / 3;
            int changed = 0;
            for (int i = 0; i < a.Length; i += 3)
            {
                int diff = Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
                if (diff >= 18) changed++;
            }
            return Math.Round((changed * 100.0) / pixels, 2);
        }

        private static bool IsFrameMostlyBlack(Bitmap bmp)
        {
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int nonBlack = 0;
                int stepX = Math.Max(1, bmp.Width / 8);
                int stepY = Math.Max(1, bmp.Height / 8);
                for (int y = stepY / 2; y < bmp.Height; y += stepY)
                {
                    IntPtr row = IntPtr.Add(data.Scan0, y * data.Stride);
                    for (int x = stepX / 2; x < bmp.Width; x += stepX)
                    {
                        int px = Marshal.ReadInt32(row, x * 4);
                        if ((px & 0x00FFFFFF) != 0)
                        {
                            nonBlack++;
                            if (nonBlack >= 3) return false;
                        }
                    }
                }
                return nonBlack < 3;
            }
            finally { bmp.UnlockBits(data); }
        }

        public static byte[] RenderAndEncode(
            Bitmap src,
            RectBox screenRect,
            int maxWidth,
            string format,
            int quality,
            List<AnnotationBox> annotations,
            bool drawGrid,
            out CaptureTransform transform,
            out string mimeType)
        {
            double ratio = (maxWidth > 0 && src.Width > maxWidth) ? (double)maxWidth / src.Width : 1.0;
            int outW = Math.Max(1, (int)Math.Round(src.Width * ratio));
            int outH = Math.Max(1, (int)Math.Round(src.Height * ratio));

            transform = new CaptureTransform
            {
                OriginX = screenRect.Left,
                OriginY = screenRect.Top,
                SourceWidth = screenRect.Width,
                SourceHeight = screenRect.Height,
                ImageWidth = outW,
                ImageHeight = outH
            };
            LastTransform = transform;

            using (var outBmp = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(outBmp))
                {
                    g.InterpolationMode = ratio < 1.0 ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawImage(src, 0, 0, outW, outH);

                    if (drawGrid) DrawCoordinateGrid(g, outW, outH, screenRect);
                    if (annotations != null && annotations.Count > 0) DrawSetOfMark(g, annotations, screenRect, ratio, outW, outH);
                }

                using (var ms = new MemoryStream())
                {
                    if (string.Equals(format, "png", StringComparison.OrdinalIgnoreCase) || JpegCodec == null)
                    {
                        outBmp.Save(ms, ImageFormat.Png);
                        mimeType = "image/png";
                    }
                    else
                    {
                        int q = Math.Max(30, Math.Min(98, quality));
                        using (var ep = new EncoderParameters(1))
                        {
                            ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)q);
                            outBmp.Save(ms, JpegCodec, ep);
                        }
                        mimeType = "image/jpeg";
                    }
                    return ms.ToArray();
                }
            }
        }

        /// <summary>
        /// 4K 1:1 native micro-zoom around (centerX, centerY) with crisp 32px pixel ruler crosshair grid
        /// for pinpoint accuracy on tiny unlabeled icons (12x12px!).
        /// </summary>
        public static byte[] RenderMicroZoom(
            Bitmap src,
            RectBox screenRect,
            int centerX,
            int centerY,
            int radius,
            out RectBox cropScreenRect,
            out CaptureTransform transform,
            out string mimeType)
        {
            int r = Math.Max(60, Math.Min(480, radius));
            int cl = Math.Max(screenRect.Left, centerX - r);
            int ct = Math.Max(screenRect.Top, centerY - r);
            int cr = Math.Min(screenRect.Right, centerX + r);
            int cb = Math.Min(screenRect.Bottom, centerY + r);
            cropScreenRect = new RectBox(cl, ct, cr, cb);

            int sx = cl - screenRect.Left;
            int sy = ct - screenRect.Top;
            int sw = Math.Max(1, cr - cl);
            int sh = Math.Max(1, cb - ct);

            // Upscale 2x for crystal-clear human/VLM inspection if crop is small, keeping exact transform!
            int scaleFactor = sw <= 360 ? 2 : 1;
            int outW = sw * scaleFactor;
            int outH = sh * scaleFactor;

            transform = new CaptureTransform
            {
                OriginX = cl,
                OriginY = ct,
                SourceWidth = sw,
                SourceHeight = sh,
                ImageWidth = outW,
                ImageHeight = outH
            };
            LastTransform = transform;

            using (var zoomBmp = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(zoomBmp))
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(src, new Rectangle(0, 0, outW, outH), new Rectangle(sx, sy, sw, sh), GraphicsUnit.Pixel);

                    // Fine physical pixel coordinate grid every 32 physical pixels
                    int step = 32;
                    using (var pen = new Pen(Color.FromArgb(135, 0, 230, 255), 1f))
                    using (var crossPen = new Pen(Color.FromArgb(200, 255, 60, 60), 1.5f))
                    using (var font = new Font("Consolas", 8f, FontStyle.Bold))
                    using (var bg = new SolidBrush(Color.FromArgb(185, 0, 0, 0)))
                    using (var fg = new SolidBrush(Color.FromArgb(255, 0, 255, 255)))
                    {
                        for (int gx = step; gx < sw; gx += step)
                        {
                            int ix = gx * scaleFactor;
                            g.DrawLine(pen, ix, 0, ix, outH);
                            string lbl = (cl + gx).ToString();
                            var sz = g.MeasureString(lbl, font);
                            g.FillRectangle(bg, ix + 1, 2, sz.Width, sz.Height);
                            g.DrawString(lbl, font, fg, ix + 1, 2);
                        }
                        for (int gy = step; gy < sh; gy += step)
                        {
                            int iy = gy * scaleFactor;
                            g.DrawLine(pen, 0, iy, outW, iy);
                            string lbl = (ct + gy).ToString();
                            var sz = g.MeasureString(lbl, font);
                            g.FillRectangle(bg, 2, iy + 1, sz.Width, sz.Height);
                            g.DrawString(lbl, font, fg, 2, iy + 1);
                        }
                        // Mark requested center point
                        int mx = (centerX - cl) * scaleFactor;
                        int my = (centerY - ct) * scaleFactor;
                        g.DrawLine(crossPen, mx - 12, my, mx + 12, my);
                        g.DrawLine(crossPen, mx, my - 12, mx, my + 12);
                    }
                }

                using (var ms = new MemoryStream())
                {
                    zoomBmp.Save(ms, ImageFormat.Png);
                    mimeType = "image/png";
                    return ms.ToArray();
                }
            }
        }

        private static void DrawCoordinateGrid(Graphics g, int outW, int outH, RectBox screenRect)
        {
            const int divs = 8;
            using (var pen = new Pen(Color.FromArgb(110, 0, 220, 255), 1f))
            using (var font = new Font("Consolas", 8f, FontStyle.Bold))
            using (var bgBrush = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
            using (var txtBrush = new SolidBrush(Color.FromArgb(245, 0, 255, 255)))
            {
                pen.DashStyle = DashStyle.Dot;
                for (int i = 1; i < divs; i++)
                {
                    int x = (outW * i) / divs;
                    int sx = screenRect.Left + (screenRect.Width * i) / divs;
                    g.DrawLine(pen, x, 0, x, outH);
                    string lbl = sx.ToString();
                    var sz = g.MeasureString(lbl, font);
                    g.FillRectangle(bgBrush, x + 2, 2, sz.Width, sz.Height);
                    g.DrawString(lbl, font, txtBrush, x + 2, 2);
                }
                for (int j = 1; j < divs; j++)
                {
                    int y = (outH * j) / divs;
                    int sy = screenRect.Top + (screenRect.Height * j) / divs;
                    g.DrawLine(pen, 0, y, outW, y);
                    string lbl = sy.ToString();
                    var sz = g.MeasureString(lbl, font);
                    g.FillRectangle(bgBrush, 2, y + 2, sz.Width, sz.Height);
                    g.DrawString(lbl, font, txtBrush, 2, y + 2);
                }
            }
        }

        private static void DrawSetOfMark(Graphics g, List<AnnotationBox> boxes, RectBox screenRect, double ratio, int outW, int outH)
        {
            Color[] palette =
            {
                Color.FromArgb(225, 230, 57, 70),
                Color.FromArgb(225, 29, 132, 214),
                Color.FromArgb(225, 22, 163, 74),
                Color.FromArgb(225, 217, 119, 6),
                Color.FromArgb(225, 147, 51, 234),
                Color.FromArgb(225, 13, 148, 136)
            };
            Color ocrColor = Color.FromArgb(230, 234, 88, 12);

            using (var font = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var white = new SolidBrush(Color.White))
            {
                for (int i = 0; i < boxes.Count; i++)
                {
                    var b = boxes[i];
                    float x = (float)((b.ScreenRect.Left - screenRect.Left) * ratio);
                    float y = (float)((b.ScreenRect.Top - screenRect.Top) * ratio);
                    float w = (float)(b.ScreenRect.Width * ratio);
                    float h = (float)(b.ScreenRect.Height * ratio);

                    if (x + w < 0 || y + h < 0 || x >= outW || y >= outH) continue;
                    if (w < 4 || h < 4) continue;

                    Color c = b.IsOcr ? ocrColor : palette[i % palette.Length];
                    using (var pen = new Pen(c, 1.5f))
                    using (var bg = new SolidBrush(c))
                    {
                        g.DrawRectangle(pen, x, y, Math.Min(w, outW - x - 1), Math.Min(h, outH - y - 1));
                        var sz = g.MeasureString(b.Label, font);
                        float bw = sz.Width + 2;
                        float bh = sz.Height;
                        float bx = Math.Max(0, Math.Min(outW - bw, x));
                        float by = y >= bh ? y - bh : Math.Min(outH - bh, y);
                        g.FillRectangle(bg, bx, by, bw, bh);
                        g.DrawString(b.Label, font, white, bx + 1, by);
                    }
                }
            }
        }
    }
}
