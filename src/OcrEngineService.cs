using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace WinPilot
{
    public sealed class OcrItem
    {
        public string RefId;
        public string Text;
        public string NormalizedText;
        public RectBox Rect;
        public List<OcrWordBox> Words;

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object>
            {
                { "ref", RefId },
                { "text", Text },
                { "rect", Rect.ToArray() },
                { "center", new[] { Rect.CenterX, Rect.CenterY } }
            };
        }
    }

    public sealed class OcrWordBox
    {
        public string Text;
        public RectBox Rect;
    }

    public sealed class OcrEngineService
    {
        private readonly object _lock = new object();
        private OcrEngine _engine;
        private string _languageTag;
        private bool _initialized;

        private void EnsureInitialized()
        {
            if (_initialized) return;
            lock (_lock)
            {
                if (_initialized) return;
                try
                {
                    _engine = OcrEngine.TryCreateFromUserProfileLanguages();
                    if (_engine == null)
                    {
                        var langs = OcrEngine.AvailableRecognizerLanguages;
                        if (langs != null && langs.Count > 0)
                            _engine = OcrEngine.TryCreateFromLanguage(langs[0]);
                    }
                    if (_engine != null) _languageTag = _engine.RecognizerLanguage.LanguageTag;
                }
                catch { _engine = null; }
                _initialized = true;
            }
        }

        public bool IsAvailable { get { EnsureInitialized(); return _engine != null; } }
        public string LanguageTag { get { EnsureInitialized(); return _languageTag ?? "unavailable"; } }

        public List<OcrItem> Recognize(Bitmap sourceBmp, RectBox screenRect, int maxOcrWidth = 1600)
        {
            EnsureInitialized();
            var items = new List<OcrItem>();
            if (_engine == null || sourceBmp == null) return items;

            Bitmap workBmp = sourceBmp;
            bool ownsWork = false;
            double scale = 1.0;

            if (maxOcrWidth > 0 && sourceBmp.Width > maxOcrWidth)
            {
                scale = (double)maxOcrWidth / sourceBmp.Width;
                int w = Math.Max(1, (int)Math.Round(sourceBmp.Width * scale));
                int h = Math.Max(1, (int)Math.Round(sourceBmp.Height * scale));
                workBmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(workBmp))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.DrawImage(sourceBmp, 0, 0, w, h);
                }
                ownsWork = true;
            }

            try
            {
                OcrResult res;
                lock (_lock) { res = RunDirectWinRtOcr(_engine, workBmp); }
                if (res == null || res.Lines == null) return items;

                double invScale = 1.0 / scale;
                int idx = 1;
                foreach (var line in res.Lines)
                {
                    if (line.Words == null || line.Words.Count == 0) continue;

                    double minX = double.MaxValue, minY = double.MaxValue;
                    double maxX = double.MinValue, maxY = double.MinValue;
                    var words = new List<OcrWordBox>(line.Words.Count);

                    foreach (var w in line.Words)
                    {
                        var r = w.BoundingRect;
                        int wl = screenRect.Left + (int)Math.Round(r.X * invScale);
                        int wt = screenRect.Top + (int)Math.Round(r.Y * invScale);
                        int wr = screenRect.Left + (int)Math.Round((r.X + r.Width) * invScale);
                        int wb = screenRect.Top + (int)Math.Round((r.Y + r.Height) * invScale);

                        if (r.X < minX) minX = r.X;
                        if (r.Y < minY) minY = r.Y;
                        if (r.X + r.Width > maxX) maxX = r.X + r.Width;
                        if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;

                        words.Add(new OcrWordBox
                        {
                            Text = w.Text ?? "",
                            Rect = new RectBox(wl, wt, wr, wb)
                        });
                    }

                    string cleanText = CleanCjkSpaces(line.Text ?? "");
                    if (string.IsNullOrWhiteSpace(cleanText)) continue;

                    var lineRect = new RectBox(
                        screenRect.Left + (int)Math.Round(minX * invScale),
                        screenRect.Top + (int)Math.Round(minY * invScale),
                        screenRect.Left + (int)Math.Round(maxX * invScale),
                        screenRect.Top + (int)Math.Round(maxY * invScale)
                    );

                    items.Add(new OcrItem
                    {
                        RefId = "t" + (idx++),
                        Text = cleanText,
                        NormalizedText = NormalizeForMatch(cleanText),
                        Rect = lineRect,
                        Words = words
                    });
                }
            }
            finally
            {
                if (ownsWork) workBmp.Dispose();
            }

            return items;
        }

        public List<OcrItem> Search(List<OcrItem> items, string query)
        {
            var matches = new List<OcrItem>();
            if (items == null || string.IsNullOrWhiteSpace(query)) return matches;
            string normQ = NormalizeForMatch(query);

            foreach (var item in items)
            {
                if (item.NormalizedText.IndexOf(normQ, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                RectBox? tight = FindTightWordSpanRect(item.Words, normQ);
                if (tight.HasValue && !tight.Value.IsEmpty)
                {
                    matches.Add(new OcrItem
                    {
                        RefId = item.RefId,
                        Text = query.Trim(),
                        NormalizedText = normQ,
                        Rect = tight.Value,
                        Words = item.Words
                    });
                }
                else matches.Add(item);
            }
            return matches;
        }

        private static RectBox? FindTightWordSpanRect(List<OcrWordBox> words, string normQuery)
        {
            if (words == null || words.Count == 0) return null;
            for (int start = 0; start < words.Count; start++)
            {
                var sb = new StringBuilder();
                int minL = int.MaxValue, minT = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;
                for (int end = start; end < words.Count; end++)
                {
                    sb.Append(NormalizeForMatch(words[end].Text));
                    var r = words[end].Rect;
                    if (r.Left < minL) minL = r.Left;
                    if (r.Top < minT) minT = r.Top;
                    if (r.Right > maxR) maxR = r.Right;
                    if (r.Bottom > maxB) maxB = r.Bottom;

                    string combined = sb.ToString();
                    if (combined.IndexOf(normQuery, StringComparison.OrdinalIgnoreCase) >= 0)
                        return new RectBox(minL, minT, maxR, maxB);
                    if (combined.Length > normQuery.Length + 16) break;
                }
            }
            return null;
        }

        public static string CleanCjkSpaces(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == ' ' && sb.Length > 0 && i + 1 < s.Length)
                {
                    char prev = sb[sb.Length - 1];
                    char next = s[i + 1];
                    if (IsCjk(prev) || IsCjk(next)) continue;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        public static string NormalizeForMatch(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static bool IsCjk(char c)
        {
            return (c >= 0x4E00 && c <= 0x9FFF) ||
                   (c >= 0x3400 && c <= 0x4DBF) ||
                   (c >= 0x3000 && c <= 0x303F) ||
                   (c >= 0xFF00 && c <= 0xFFEF);
        }

        private static T WaitWinRT<T>(IAsyncOperation<T> op)
        {
            using (var mre = new ManualResetEventSlim(false))
            {
                op.Completed = delegate { mre.Set(); };
                if (op.Status == AsyncStatus.Started) mre.Wait();
                if (op.Status == AsyncStatus.Error) throw op.ErrorCode;
                return op.GetResults();
            }
        }

        private static OcrResult RunDirectWinRtOcr(OcrEngine engine, Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            byte[] bytes = new byte[bmp.Width * bmp.Height * 4];
            try
            {
                int stride = data.Stride;
                int rowBytes = bmp.Width * 4;
                if (stride == rowBytes) Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                else
                {
                    for (int y = 0; y < bmp.Height; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), bytes, y * rowBytes, rowBytes);
                }
            }
            finally { bmp.UnlockBits(data); }

            using (var writer = new DataWriter())
            {
                writer.WriteBytes(bytes);
                var ibuf = writer.DetachBuffer();
                using (var sbmp = SoftwareBitmap.CreateCopyFromBuffer(
                    ibuf, BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied))
                {
                    return WaitWinRT(engine.RecognizeAsync(sbmp));
                }
            }
        }
    }
}
