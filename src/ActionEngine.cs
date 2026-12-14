using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinPilot
{
    public sealed class ToolResponse
    {
        public Dictionary<string, object> Data;
        public byte[] ImageBytes;
        public string ImageMime;
        public bool IsError;
        public string ErrorText;

        public static ToolResponse Ok(Dictionary<string, object> data, byte[] img = null, string mime = null)
        {
            return new ToolResponse { Data = data, ImageBytes = img, ImageMime = mime };
        }

        public static ToolResponse Fail(string msg)
        {
            return new ToolResponse { IsError = true, ErrorText = msg };
        }
    }

    public sealed class ActionEngine
    {
        private readonly UiaEngine _uia;
        private readonly OcrEngineService _ocr;
        private readonly SafetyPolicy _policy;
        private readonly HudOverlay _hud;
        private readonly MacroEngine _macros;
        private readonly DevAppBridge _devBridge;

        public ActionEngine(UiaEngine uia, OcrEngineService ocr, SafetyPolicy policy, HudOverlay hud, MacroEngine macros, DevAppBridge devBridge)
        {
            _uia = uia;
            _ocr = ocr;
            _policy = policy;
            _hud = hud;
            _macros = macros;
            _devBridge = devBridge;
        }

        // ==================== 1. desktop_windows ====================
        public ToolResponse DesktopWindows(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            string action = (Json.GetString(args, "action", "list") ?? "list").ToLowerInvariant();
            string filter = Json.GetString(args, "filter") ?? Json.GetString(args, "window");
            long? hwndArg = Json.GetNullableLong(args, "hwnd");

            if (action == "list")
            {
                bool includeMin = Json.GetBool(args, "include_minimized", true);
                var displays = NativeWin32.GetDisplays();
                var windows = NativeWin32.EnumerateTopLevelWindows(filter, includeMin);
                var dispList = new List<object>(displays.Count);
                foreach (var d in displays) dispList.Add(d.ToDict());
                var winList = new List<object>(windows.Count);
                foreach (var w in windows)
                {
                    var wd = w.ToDict();
                    wd["app_type"] = DevAppBridge.ClassifyApp(w.ProcessName, w.ClassName);
                    wd["window_alias"] = _uia.GetWindowAlias(w.Hwnd);
                    winList.Add(wd);
                }

                sw.Stop();
                return ToolResponse.Ok(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "displays", dispList },
                    { "windows", winList },
                    { "window_count", windows.Count },
                    { "user_idle_ms", NativeWin32.GetIdleTimeMs() },
                    { "paused", _policy.IsPaused },
                    { "ocr_language", _ocr.LanguageTag },
                    { "elapsed_ms", sw.ElapsedMilliseconds }
                });
            }

            if (_policy.IsPaused)
                return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。请调用 safety_control(action='resume') 恢复。");

            if (action == "launch")
            {
                string target = Json.GetString(args, "target") ?? Json.GetString(args, "app") ?? Json.GetString(args, "command");
                string launchArgs = Json.GetString(args, "args", "");
                int waitMs = Json.GetInt(args, "wait_ms", 4000);
                string waitTitle = Json.GetString(args, "wait_window");
                if (string.IsNullOrWhiteSpace(target))
                    return ToolResponse.Fail("launch requires 'target'.");

                var beforeHwnds = new HashSet<long>();
                foreach (var w in NativeWin32.EnumerateTopLevelWindows(null, true)) beforeHwnds.Add(w.Hwnd);

                var psi = new ProcessStartInfo { FileName = target, Arguments = launchArgs ?? "", UseShellExecute = true };
                var proc = Process.Start(psi);

                WindowInfo appeared = null;
                if (waitMs > 0)
                {
                    long deadline = sw.ElapsedMilliseconds + waitMs;
                    while (sw.ElapsedMilliseconds < deadline)
                    {
                        var wins = NativeWin32.EnumerateTopLevelWindows(waitTitle, false);
                        foreach (var w in wins)
                        {
                            if (!beforeHwnds.Contains(w.Hwnd)) { appeared = w; break; }
                            if (proc != null && !proc.HasExited && w.Pid == proc.Id) { appeared = w; break; }
                        }
                        if (appeared != null) break;
                        Thread.Sleep(80);
                    }
                }
                sw.Stop();
                _policy.RecordAudit("desktop_windows:launch", appeared, target, "launch", true, sw.ElapsedMilliseconds);
                return ToolResponse.Ok(new Dictionary<string, object>
                {
                    { "ok", true },
                    { "action", "launch" },
                    { "target", target },
                    { "pid", proc != null ? (object)proc.Id : null },
                    { "window", appeared != null ? appeared.ToDict() : null },
                    { "elapsed_ms", sw.ElapsedMilliseconds }
                });
            }

            IntPtr hWnd = NativeWin32.ResolveWindow(hwndArg, filter);
            string appBlock;
            if (!_policy.CheckAppAllowed(hWnd, out appBlock)) return ToolResponse.Fail(appBlock);

            bool ok = false;
            switch (action)
            {
                case "focus":
                case "activate": ok = NativeWin32.ForceForegroundWindow(hWnd); break;
                case "minimize": ok = NativeWin32.ShowWindow(hWnd, NativeWin32.SW_SHOWMINIMIZED); break;
                case "maximize": ok = NativeWin32.ShowWindow(hWnd, NativeWin32.SW_SHOWMAXIMIZED); break;
                case "restore": ok = NativeWin32.ShowWindow(hWnd, NativeWin32.SW_RESTORE); break;
                case "close": ok = NativeWin32.PostMessageW(hWnd, NativeWin32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); break;
                case "move_resize":
                    int[] rect = Json.GetIntArray(args, "rect");
                    if (rect == null || rect.Length != 4) return ToolResponse.Fail("move_resize requires rect=[x, y, width, height].");
                    if (NativeWin32.IsIconic(hWnd) || NativeWin32.IsZoomed(hWnd)) NativeWin32.ShowWindow(hWnd, NativeWin32.SW_RESTORE);
                    ok = NativeWin32.MoveWindow(hWnd, rect[0], rect[1], rect[2], rect[3], true);
                    break;
                default: return ToolResponse.Fail("Unknown desktop_windows action: " + action);
            }

            Thread.Sleep(40);
            sw.Stop();
            var winfo = NativeWin32.GetWindowInfo(hWnd);
            _policy.RecordAudit("desktop_windows:" + action, winfo, filter, action, ok, sw.ElapsedMilliseconds);
            return ToolResponse.Ok(new Dictionary<string, object>
            {
                { "ok", ok },
                { "action", action },
                { "window", winfo != null ? winfo.ToDict() : null },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            });
        }

        // ==================== 2. observe (fast / diff / vision / hybrid / ocr / screenshot / zoom) ====================
        public ToolResponse Observe(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            string mode = (Json.GetString(args, "mode", "fast") ?? "fast").ToLowerInvariant();
            string target = (Json.GetString(args, "target", "window") ?? "window").ToLowerInvariant();
            string scope = (Json.GetString(args, "scope", "all") ?? "all").ToLowerInvariant();
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            int? displayIdx = Json.GetNullableInt(args, "display");
            int[] regionArr = Json.GetIntArray(args, "region");
            bool includeText = Json.GetBool(args, "include_text", mode == "diff");
            string query = Json.GetString(args, "query");
            string roleFilter = Json.GetString(args, "role");
            int maxElements = Json.GetInt(args, "max_elements", 120);
            bool annotate = Json.GetBool(args, "annotate", mode == "vision" || mode == "hybrid");
            bool grid = Json.GetBool(args, "grid", false);
            int maxWidth = Json.GetInt(args, "max_width", 1280);
            int quality = Json.GetInt(args, "quality", 78);
            string format = Json.GetString(args, "format", "jpeg");
            string savePath = Json.GetString(args, "save_path");
            bool preferBg = Json.GetBool(args, "background", true);

            // Micro-Zoom mode (4K 1:1 crop around a rough coordinate or ref for tiny unlabeled icons!)
            if (mode == "zoom")
            {
                int[] zpt = Json.GetIntArray(args, "zoom_point");
                string zref = Json.GetString(args, "ref");
                string coordSpace = (Json.GetString(args, "coord_space", "screen") ?? "screen").ToLowerInvariant();
                int radius = Json.GetInt(args, "zoom_radius", 160);
                int zx = 0, zy = 0;
                IntPtr zhWnd = IntPtr.Zero;

                if (!string.IsNullOrWhiteSpace(zref))
                {
                    var rn = _uia.GetRef(zref);
                    if (rn == null) return ToolResponse.Fail("Unknown ref for zoom: " + zref);
                    var rr = rn.GetLiveOrCachedRect();
                    zx = rr.CenterX; zy = rr.CenterY;
                    zhWnd = rn.Hwnd != 0 ? new IntPtr(rn.Hwnd) : NativeWin32.GetForegroundWindow();
                }
                else if (zpt != null && zpt.Length >= 2)
                {
                    ResolveCoords(zpt[0], zpt[1], coordSpace, out zx, out zy);
                    zhWnd = (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                        ? NativeWin32.ResolveWindow(hwndArg, windowQuery)
                        : NativeWin32.GetForegroundWindow();
                }
                else return ToolResponse.Fail("observe(mode='zoom') requires 'zoom_point':[x,y] or 'ref'.");

                CaptureResult zcap = (zhWnd != IntPtr.Zero && !NativeWin32.IsIconic(zhWnd))
                    ? ScreenEngine.CaptureWindow(zhWnd, preferBg)
                    : ScreenEngine.CaptureDisplay(displayIdx);
                using (zcap)
                {
                    RectBox cropRect;
                    CaptureTransform zTrans;
                    string zMime;
                    byte[] zBytes = ScreenEngine.RenderMicroZoom(zcap.Bitmap, zcap.ScreenRect, zx, zy, radius, out cropRect, out zTrans, out zMime);
                    if (!string.IsNullOrWhiteSpace(savePath)) SaveImageToPath(zBytes, zMime, ref savePath);
                    sw.Stop();
                    var zPayload = new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "mode", "zoom" },
                        { "center", new[] { zx, zy } },
                        { "crop_rect", cropRect.ToArray() },
                        { "transform", zTrans.ToDict() },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    };
                    if (!string.IsNullOrWhiteSpace(savePath)) zPayload["saved_path"] = savePath;
                    return ToolResponse.Ok(zPayload, zBytes, zMime);
                }
            }

            bool isDiffMode = mode == "diff";
            bool wantUia = mode == "fast" || mode == "diff" || mode == "vision" || mode == "hybrid" || mode == "tree";
            bool wantOcr = mode == "ocr" || mode == "hybrid";
            bool wantImage = mode == "vision" || mode == "screenshot" ||
                             (mode == "hybrid" && Json.GetBool(args, "include_image", true)) ||
                             !string.IsNullOrEmpty(savePath);

            IntPtr hWnd = IntPtr.Zero;
            WindowInfo winInfo = null;
            RectBox scopeRect;

            if (regionArr != null && regionArr.Length == 4)
            {
                target = "region";
                scopeRect = new RectBox(regionArr[0], regionArr[1], regionArr[2], regionArr[3]);
                hWnd = NativeWin32.GetForegroundWindow();
                winInfo = NativeWin32.GetWindowInfo(hWnd);
            }
            else if (displayIdx.HasValue || target == "screen" || target == "desktop")
            {
                target = "screen";
                var displays = NativeWin32.GetDisplays();
                scopeRect = displayIdx.HasValue && displayIdx.Value >= 0 && displayIdx.Value < displays.Count
                    ? displays[displayIdx.Value].Bounds
                    : NativeWin32.GetVirtualScreenRect();
                hWnd = NativeWin32.GetForegroundWindow();
                winInfo = NativeWin32.GetWindowInfo(hWnd);
            }
            else
            {
                hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
                winInfo = NativeWin32.GetWindowInfo(hWnd);
                scopeRect = winInfo != null ? winInfo.Rect : NativeWin32.GetVirtualScreenRect();
            }

            string procName = winInfo != null ? winInfo.ProcessName : "";
            string appType = DevAppBridge.ClassifyApp(procName, winInfo != null ? winInfo.ClassName : "");

            long uiaMs = 0, capMs = 0, ocrMs = 0;
            var uiNodes = new List<UiNode>();
            var ocrItems = new List<OcrItem>();
            byte[] imgBytes = null;
            string imgMime = null;
            CaptureTransform transform = null;
            string captureMethod = null;
            bool bgCap = false;

            Task<List<UiNode>> uiaTask = null;
            if (wantUia && hWnd != IntPtr.Zero && !NativeWin32.IsIconic(hWnd))
            {
                IntPtr capHwnd = hWnd;
                RectBox capScope = scopeRect;
                uiaTask = Task.Run(delegate
                {
                    var swUia = Stopwatch.StartNew();
                    var res = _uia.ExtractWindowElements(capHwnd, capScope, includeText, query, roleFilter, maxElements, !isDiffMode, scope, procName);
                    swUia.Stop();
                    uiaMs = swUia.ElapsedMilliseconds;
                    return res;
                });
            }

            if (wantImage || wantOcr)
            {
                var swCap = Stopwatch.StartNew();
                CaptureResult cap = (target == "window" && hWnd != IntPtr.Zero)
                    ? ScreenEngine.CaptureWindow(hWnd, preferBg)
                    : (target == "region" ? ScreenEngine.CaptureRegion(scopeRect) : ScreenEngine.CaptureDisplay(displayIdx));
                using (cap)
                {
                    swCap.Stop();
                    capMs = swCap.ElapsedMilliseconds;
                    captureMethod = cap.Method;
                    bgCap = cap.UsedBackgroundCapture;
                    scopeRect = cap.ScreenRect;

                    List<OcrItem> rawOcr = null;
                    if (wantOcr)
                    {
                        var swOcr = Stopwatch.StartNew();
                        rawOcr = _ocr.Recognize(cap.Bitmap, cap.ScreenRect, 1600);
                        if (!string.IsNullOrWhiteSpace(query)) rawOcr = _ocr.Search(rawOcr, query);
                        swOcr.Stop();
                        ocrMs = swOcr.ElapsedMilliseconds;
                    }

                    if (uiaTask != null) { uiNodes = uiaTask.GetAwaiter().GetResult(); uiaTask = null; }

                    if (wantOcr && rawOcr != null)
                    {
                        ocrItems = (mode == "hybrid" && uiNodes.Count > 0) ? FilterNovelOcrItems(rawOcr, uiNodes) : rawOcr;
                        _uia.RegisterOcrNodes(ocrItems, hWnd != IntPtr.Zero ? hWnd.ToInt64() : 0);
                    }

                    if (wantImage)
                    {
                        List<AnnotationBox> annots = null;
                        if (annotate)
                        {
                            annots = new List<AnnotationBox>(uiNodes.Count + ocrItems.Count);
                            foreach (var n in uiNodes)
                            {
                                string shortLbl = !string.IsNullOrEmpty(n.ShortRef) ? n.ShortRef : n.RefId;
                                annots.Add(new AnnotationBox
                                {
                                    Label = shortLbl.StartsWith("e") ? shortLbl.Substring(1) : shortLbl,
                                    ScreenRect = n.Rect,
                                    IsOcr = false
                                });
                            }
                            foreach (var o in ocrItems)
                            {
                                string lbl = o.RefId;
                                int colon = lbl.IndexOf(':');
                                if (colon >= 0) lbl = lbl.Substring(colon + 1);
                                annots.Add(new AnnotationBox { Label = lbl.ToUpperInvariant(), ScreenRect = o.Rect, IsOcr = true });
                            }
                        }

                        imgBytes = ScreenEngine.RenderAndEncode(cap.Bitmap, cap.ScreenRect, maxWidth, format, quality, annots, grid, out transform, out imgMime);
                        if (!string.IsNullOrWhiteSpace(savePath)) SaveImageToPath(imgBytes, imgMime, ref savePath);
                    }
                }
            }

            if (uiaTask != null) uiNodes = uiaTask.GetAwaiter().GetResult();

            sw.Stop();
            long hwndLong = hWnd != IntPtr.Zero ? hWnd.ToInt64() : 0;
            var payload = new Dictionary<string, object>
            {
                { "ok", true },
                { "mode", mode },
                { "target", target },
                { "scope", scope },
                { "app_type", appType },
                { "window_alias", _uia.GetWindowAlias(hwndLong) },
                { "window", winInfo != null ? winInfo.ToDict() : null },
                { "scope_rect", scopeRect.ToArray() },
                { "timing_ms", new Dictionary<string, object> { { "total", sw.ElapsedMilliseconds }, { "uia", uiaMs }, { "capture", capMs }, { "ocr", ocrMs } } }
            };

            if (isDiffMode)
            {
                payload["diff"] = _uia.ComputeSemanticDiff(hwndLong, uiNodes);
                payload["total_elements"] = uiNodes.Count;
            }
            else
            {
                if (wantUia && string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(roleFilter) && scope == "all")
                    _uia.UpdateBaselineSnapshot(hwndLong, uiNodes);

                var elList = new List<object>(uiNodes.Count);
                foreach (var n in uiNodes) elList.Add(n.ToDict(false));
                payload["element_count"] = uiNodes.Count;
                payload["elements"] = elList;
            }

            if (wantOcr)
            {
                var ocrList = new List<object>(ocrItems.Count);
                foreach (var o in ocrItems) ocrList.Add(o.ToDict());
                payload["ocr_count"] = ocrItems.Count;
                payload["ocr_items"] = ocrList;
            }
            if (transform != null)
            {
                payload["capture_method"] = captureMethod;
                payload["background_capture"] = bgCap;
                payload["transform"] = transform.ToDict();
            }
            if (!string.IsNullOrWhiteSpace(savePath)) payload["saved_path"] = savePath;

            return ToolResponse.Ok(payload, imgBytes, imgMime);
        }

        // ==================== 3. find ====================
        public ToolResponse Find(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            string query = Json.GetString(args, "query") ?? Json.GetString(args, "text");
            string role = Json.GetString(args, "role");
            string scope = (Json.GetString(args, "scope", "all") ?? "all").ToLowerInvariant();
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            bool useOcr = Json.GetBool(args, "use_ocr", true);
            bool includeText = Json.GetBool(args, "include_text", true);
            int limit = Json.GetInt(args, "limit", 12);

            if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(role))
                return ToolResponse.Fail("find requires 'query' and/or 'role'.");

            IntPtr hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
            WindowInfo winInfo = NativeWin32.GetWindowInfo(hWnd);
            RectBox scopeRect = winInfo != null ? winInfo.Rect : NativeWin32.GetVirtualScreenRect();

            var uiaMatches = _uia.ExtractWindowElements(hWnd, scopeRect, includeText, query, role, limit, false, scope, winInfo != null ? winInfo.ProcessName : null);
            var matchList = new List<object>();

            foreach (var n in uiaMatches)
            {
                _uia.RegisterFindNode(n);
                matchList.Add(n.ToDict(false));
            }

            string source = "uia";
            if (matchList.Count == 0 && useOcr && !string.IsNullOrWhiteSpace(query) && !NativeWin32.IsIconic(hWnd))
            {
                source = "ocr";
                using (var cap = ScreenEngine.CaptureWindow(hWnd, true))
                {
                    var allOcr = _ocr.Recognize(cap.Bitmap, cap.ScreenRect, 1600);
                    var found = _ocr.Search(allOcr, query);
                    foreach (var o in found)
                    {
                        if (matchList.Count >= limit) break;
                        var node = new UiNode
                        {
                            Hwnd = hWnd.ToInt64(),
                            Role = "ocr_text",
                            Name = o.Text,
                            IsEnabled = true,
                            Rect = o.Rect,
                            IsOcrOnly = true
                        };
                        _uia.RegisterFindNode(node);
                        matchList.Add(node.ToDict(false));
                    }
                }
            }

            sw.Stop();
            return ToolResponse.Ok(new Dictionary<string, object>
            {
                { "ok", true },
                { "query", query },
                { "role", role },
                { "source", source },
                { "count", matchList.Count },
                { "matches", matchList },
                { "window", winInfo != null ? winInfo.ToDict() : null },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            });
        }

        // ==================== 4. find_image (Unlabeled Icon / Canvas Template Matching) ====================
        public ToolResponse FindImage(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            string action = (Json.GetString(args, "action", "match") ?? "match").ToLowerInvariant();
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            int? displayIdx = Json.GetNullableInt(args, "display");

            if (action == "capture_template")
            {
                int[] crop = Json.GetIntArray(args, "region");
                string savePath = Json.GetString(args, "save_path");
                if (crop == null || crop.Length != 4 || string.IsNullOrWhiteSpace(savePath))
                    return ToolResponse.Fail("capture_template requires region=[l,t,r,b] and save_path.");
                using (var cap = ScreenEngine.CaptureRegion(new RectBox(crop[0], crop[1], crop[2], crop[3])))
                {
                    string dir = Path.GetDirectoryName(savePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    cap.Bitmap.Save(savePath, ImageFormat.Png);
                }
                sw.Stop();
                return ToolResponse.Ok(new Dictionary<string, object>
                {
                    { "ok", true }, { "action", "capture_template" }, { "saved_path", savePath }, { "elapsed_ms", sw.ElapsedMilliseconds }
                });
            }

            string tplPath = Json.GetString(args, "template_path") ?? Json.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(tplPath) || !File.Exists(tplPath))
                return ToolResponse.Fail("find_image requires an existing 'template_path'.");

            double threshold = Json.GetDouble(args, "threshold", 0.86);
            int maxMatches = Json.GetInt(args, "limit", 5);
            IntPtr hWnd = IntPtr.Zero;
            CaptureResult capRes;

            if (displayIdx.HasValue)
                capRes = ScreenEngine.CaptureDisplay(displayIdx);
            else
            {
                hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
                capRes = (hWnd != IntPtr.Zero && !NativeWin32.IsIconic(hWnd))
                    ? ScreenEngine.CaptureWindow(hWnd, true)
                    : ScreenEngine.CaptureDisplay(null);
            }

            var matchList = new List<object>();
            using (capRes)
            using (var needle = new Bitmap(tplPath))
            {
                var matches = TemplateMatcher.Match(capRes.Bitmap, capRes.ScreenRect, needle, threshold, maxMatches);
                string label = Path.GetFileNameWithoutExtension(tplPath);
                long hw = hWnd != IntPtr.Zero ? hWnd.ToInt64() : 0;
                foreach (var m in matches)
                {
                    var node = _uia.RegisterVisualNode(hw, label, m.ScreenRect);
                    m.RefId = node.RefId;
                    matchList.Add(m.ToDict());
                }
            }

            sw.Stop();
            return ToolResponse.Ok(new Dictionary<string, object>
            {
                { "ok", true },
                { "template", tplPath },
                { "count", matchList.Count },
                { "matches", matchList },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            });
        }

        // ==================== 5. click ====================
        public ToolResponse Click(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            string refId = Json.GetString(args, "ref");
            string text = Json.GetString(args, "text");
            string role = Json.GetString(args, "role");
            int index = Json.GetInt(args, "index", 0);
            int? xArg = Json.GetNullableInt(args, "x");
            int? yArg = Json.GetNullableInt(args, "y");
            string coordSpace = (Json.GetString(args, "coord_space", "screen") ?? "screen").ToLowerInvariant();
            string button = (Json.GetString(args, "button", "left") ?? "left").ToLowerInvariant();
            var modifiers = Json.GetStringList(args, "modifiers");
            string mode = (Json.GetString(args, "mode", "auto") ?? "auto").ToLowerInvariant();
            bool restoreCursor = Json.GetBool(args, "restore_cursor", true);
            bool restoreFocus = Json.GetBool(args, "restore_focus", false);
            bool verify = Json.GetBool(args, "verify", true);
            bool autoFallback = Json.GetBool(args, "auto_fallback", true);
            bool confirmSensitive = Json.GetBool(args, "confirm_sensitive", false);
            bool ignoreYield = Json.GetBool(args, "ignore_user_yield", false);
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            string observeAfter = (Json.GetString(args, "observe", "none") ?? "none").ToLowerInvariant();

            if (_policy.IsPaused)
                return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            UiNode targetNode; IntPtr hWnd; int tx, ty; string err;
            if (!ResolveTarget(refId, text, role, index, xArg, yArg, coordSpace, hwndArg, windowQuery,
                               out targetNode, out hWnd, out tx, out ty, out err))
                return ToolResponse.Fail(err);

            string appBlock, sensBlock;
            if (!_policy.CheckAppAllowed(hWnd, out appBlock)) return ToolResponse.Fail(appBlock);
            if (!_policy.CheckSensitiveTarget(targetNode, text, confirmSensitive, false, out sensBlock))
                return ToolResponse.Fail(sensBlock);

            var winInfo = NativeWin32.GetWindowInfo(hWnd);
            _hud.ShowAction(hWnd, "点击 " + (targetNode != null && !string.IsNullOrEmpty(targetNode.Name) ? targetNode.Name : (tx + "," + ty)), tx, ty, 1200);

            byte[] beforeSig = verify ? ScreenEngine.CaptureQuickSignature(hWnd) : null;
            string methodUsed = null;
            bool simpleLeft = button == "left" && (modifiers == null || modifiers.Count == 0);
            IntPtr origFg = restoreFocus ? NativeWin32.GetForegroundWindow() : IntPtr.Zero;

            if (targetNode != null && !targetNode.IsOcrOnly && !targetNode.IsVisualTemplate && simpleLeft &&
                (mode == "background" || (mode == "auto" && CanPreferBackgroundPattern(targetNode))))
            {
                string pat;
                if (_uia.TryPatternClick(targetNode, out pat))
                {
                    methodUsed = pat;
                    Thread.Sleep(55);
                }
            }

            if (methodUsed == null && mode == "background")
            {
                if (hWnd == IntPtr.Zero) return ToolResponse.Fail("background click requires a valid target window.");
                SendPostMessageClick(hWnd, tx, ty, button);
                methodUsed = "post_message";
                Thread.Sleep(55);
            }

            double diffPct = 0.0;
            bool changed = false;

            if (methodUsed != null && verify && beforeSig != null)
            {
                byte[] midSig = ScreenEngine.CaptureQuickSignature(hWnd);
                diffPct = ScreenEngine.CompareSignatures(beforeSig, midSig);
                changed = diffPct >= 0.08;
                if (!changed && mode == "auto" && autoFallback)
                {
                    string yieldMsg;
                    if (!ignoreYield && _policy.CheckHumanYield(out yieldMsg)) return ToolResponse.Fail(yieldMsg);
                    ExecuteSendInputClick(hWnd, tx, ty, button, modifiers, restoreCursor);
                    methodUsed = methodUsed + "+fallback_sendinput";
                    Thread.Sleep(65);
                    byte[] afterSig = ScreenEngine.CaptureQuickSignature(hWnd);
                    diffPct = ScreenEngine.CompareSignatures(beforeSig, afterSig);
                    changed = diffPct >= 0.08;
                }
            }
            else if (methodUsed == null)
            {
                string yieldMsg;
                if (!ignoreYield && _policy.CheckHumanYield(out yieldMsg)) return ToolResponse.Fail(yieldMsg);
                ExecuteSendInputClick(hWnd, tx, ty, button, modifiers, restoreCursor);
                methodUsed = "sendinput";
                Thread.Sleep(55);
                if (verify && beforeSig != null)
                {
                    byte[] afterSig = ScreenEngine.CaptureQuickSignature(hWnd);
                    diffPct = ScreenEngine.CompareSignatures(beforeSig, afterSig);
                    changed = diffPct >= 0.08;
                }
            }

            if (restoreFocus && origFg != IntPtr.Zero && origFg != hWnd && NativeWin32.IsWindow(origFg))
                NativeWin32.ForceForegroundWindow(origFg);

            sw.Stop();
            _policy.RecordAudit("click", winInfo, targetNode != null ? targetNode.Name : (tx + "," + ty), methodUsed, true, sw.ElapsedMilliseconds, diffPct);
            var fgInfo = NativeWin32.GetWindowInfo(NativeWin32.GetForegroundWindow());
            var data = new Dictionary<string, object>
            {
                { "ok", true },
                { "action", "click" },
                { "button", button },
                { "point", new[] { tx, ty } },
                { "method", methodUsed },
                { "changed", changed },
                { "diff_pct", diffPct },
                { "target_name", targetNode != null ? targetNode.Name : null },
                { "target_ref", targetNode != null ? targetNode.RefId : null },
                { "active_window", fgInfo != null ? fgInfo.ToDict() : null },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(data, observeAfter, hWnd);
        }

        // ==================== 6. type_text (IME-Immune + Terminal-Safe + Password Guard) ====================
        public ToolResponse TypeText(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            string value = Json.GetString(args, "value") ?? Json.GetString(args, "text_to_type") ?? "";
            string refId = Json.GetString(args, "ref");
            string targetLabel = Json.GetString(args, "target_text") ?? Json.GetString(args, "label");
            int? xArg = Json.GetNullableInt(args, "x");
            int? yArg = Json.GetNullableInt(args, "y");
            string coordSpace = (Json.GetString(args, "coord_space", "screen") ?? "screen").ToLowerInvariant();
            bool clear = Json.GetBool(args, "clear", false);
            bool submit = Json.GetBool(args, "submit", false);
            string method = (Json.GetString(args, "method", "auto") ?? "auto").ToLowerInvariant();
            string mode = (Json.GetString(args, "mode", "auto") ?? "auto").ToLowerInvariant();
            bool restoreCursor = Json.GetBool(args, "restore_cursor", true);
            bool restoreFocus = Json.GetBool(args, "restore_focus", false);
            bool confirmSensitive = Json.GetBool(args, "confirm_sensitive", false);
            bool ignoreYield = Json.GetBool(args, "ignore_user_yield", false);
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            string observeAfter = (Json.GetString(args, "observe", "none") ?? "none").ToLowerInvariant();

            if (_policy.IsPaused)
                return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            UiNode targetNode = null; IntPtr hWnd = IntPtr.Zero; int tx = 0, ty = 0;
            bool hasTarget = !string.IsNullOrWhiteSpace(refId) || !string.IsNullOrWhiteSpace(targetLabel) ||
                             (xArg.HasValue && yArg.HasValue);

            if (hasTarget)
            {
                string err;
                if (!ResolveTarget(refId, targetLabel, null, 0, xArg, yArg, coordSpace, hwndArg, windowQuery,
                                   out targetNode, out hWnd, out tx, out ty, out err))
                    return ToolResponse.Fail(err);
            }
            else hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);

            string appBlock, sensBlock;
            if (!_policy.CheckAppAllowed(hWnd, out appBlock)) return ToolResponse.Fail(appBlock);
            if (!_policy.CheckSensitiveTarget(targetNode, targetLabel, confirmSensitive, true, out sensBlock))
                return ToolResponse.Fail(sensBlock);

            var winInfo = NativeWin32.GetWindowInfo(hWnd);
            bool isTerm = winInfo != null && DevAppBridge.IsTerminal(winInfo.ProcessName);
            _hud.ShowAction(hWnd, "输入 " + value.Length + " 字符" + (isTerm ? " (终端安全模式)" : ""), hasTarget ? (int?)tx : null, hasTarget ? (int?)ty : null, 1200);

            IntPtr origFg = restoreFocus ? NativeWin32.GetForegroundWindow() : IntPtr.Zero;
            string methodUsed = null;

            if ((mode == "background" || method == "value") && targetNode != null && !targetNode.IsOcrOnly && !targetNode.IsVisualTemplate)
            {
                string nextVal = clear ? value : ((targetNode.Value ?? "") + value);
                string pat;
                if (_uia.TryPatternSetValue(targetNode, nextVal, out pat))
                {
                    methodUsed = pat;
                    if (submit && hWnd != IntPtr.Zero)
                    {
                        NativeWin32.PostMessageW(hWnd, NativeWin32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero);
                        NativeWin32.PostMessageW(hWnd, NativeWin32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero);
                    }
                }
            }

            if (methodUsed == null && mode == "background")
            {
                if (hWnd == IntPtr.Zero) return ToolResponse.Fail("background type_text requires a target window.");
                IntPtr child = hWnd;
                if (hasTarget) { SendPostMessageClick(hWnd, tx, ty, "left"); child = FindDeepestChildAtScreenPoint(hWnd, tx, ty); }
                foreach (char c in value) NativeWin32.PostMessageW(child, NativeWin32.WM_CHAR, new IntPtr(c), IntPtr.Zero);
                if (submit)
                {
                    NativeWin32.PostMessageW(child, NativeWin32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero);
                    NativeWin32.PostMessageW(child, NativeWin32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero);
                }
                methodUsed = "post_message_char";
            }

            if (methodUsed == null)
            {
                string yieldMsg;
                if (!ignoreYield && _policy.CheckHumanYield(out yieldMsg)) return ToolResponse.Fail(yieldMsg);

                if (hasTarget) { ExecuteSendInputClick(hWnd, tx, ty, "left", null, restoreCursor); Thread.Sleep(35); }
                else if (hWnd != IntPtr.Zero && (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery)))
                {
                    NativeWin32.ForceForegroundWindow(hWnd);
                    Thread.Sleep(30);
                }

                if (clear && !isTerm)
                {
                    _policy.MarkSyntheticInput();
                    SendHotkeyCombo("ctrl+a");
                    Thread.Sleep(20);
                    NativeWin32.SendKeyTap(0x08);
                    Thread.Sleep(20);
                }

                bool hasMultilineOrLong = value.Length > 36 || value.IndexOf('\n') >= 0 || value.IndexOf('\r') >= 0;
                bool usePaste = method == "paste" || (method == "auto" && hasMultilineOrLong);

                // Terminal safety: never send raw Ctrl+V in mintty/cmd/bash (prints ^V)!
                if (isTerm && method == "auto" && value.Length <= 240 && value.IndexOf('\n') < 0)
                    usePaste = false;

                if (usePaste)
                {
                    string prevClip = NativeWin32.GetClipboardText();
                    try
                    {
                        if (NativeWin32.SetClipboardText(value))
                        {
                            Thread.Sleep(15);
                            _policy.MarkSyntheticInput();
                            if (isTerm)
                            {
                                string pasteCombo = (winInfo != null && winInfo.ProcessName.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                                    ? "ctrl+shift+v" : "shift+ins";
                                SendHotkeyCombo(pasteCombo);
                                methodUsed = "terminal_paste_restored(" + pasteCombo + ")";
                            }
                            else
                            {
                                SendHotkeyCombo("ctrl+v");
                                methodUsed = "clipboard_paste_restored";
                            }
                            Thread.Sleep(55);
                        }
                        else
                        {
                            _policy.MarkSyntheticInput();
                            NativeWin32.SendUnicodeText(value);
                            methodUsed = "sendinput_unicode";
                        }
                    }
                    finally { if (prevClip != null) NativeWin32.SetClipboardText(prevClip); }
                }
                else
                {
                    _policy.MarkSyntheticInput();
                    NativeWin32.SendUnicodeText(value);
                    methodUsed = isTerm ? "terminal_unicode" : "sendinput_unicode";
                }

                if (submit)
                {
                    Thread.Sleep(25);
                    _policy.MarkSyntheticInput();
                    NativeWin32.SendKeyTap(0x0D);
                }
                Thread.Sleep(35);
            }

            if (restoreFocus && origFg != IntPtr.Zero && origFg != hWnd && NativeWin32.IsWindow(origFg))
                NativeWin32.ForceForegroundWindow(origFg);

            sw.Stop();
            _policy.RecordAudit("type_text", winInfo, value.Length + " chars", methodUsed, true, sw.ElapsedMilliseconds);
            var data = new Dictionary<string, object>
            {
                { "ok", true },
                { "action", "type_text" },
                { "chars", value.Length },
                { "cleared", clear },
                { "submitted", submit },
                { "terminal_safe", isTerm },
                { "method", methodUsed },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(data, observeAfter, hWnd);
        }

        // ==================== 7. press_keys ====================
        public ToolResponse PressKeys(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            if (_policy.IsPaused)
                return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            var keys = Json.GetStringList(args, "keys");
            if (keys == null || keys.Count == 0)
            {
                string single = Json.GetString(args, "key");
                if (!string.IsNullOrWhiteSpace(single)) keys = new List<string> { single };
            }
            if (keys == null || keys.Count == 0)
                return ToolResponse.Fail("press_keys requires 'keys'.");

            int repeat = Math.Max(1, Math.Min(50, Json.GetInt(args, "repeat", 1)));
            int delayMs = Math.Max(0, Math.Min(1000, Json.GetInt(args, "delay_ms", 25)));
            string mode = (Json.GetString(args, "mode", "input") ?? "input").ToLowerInvariant();
            bool restoreFocus = Json.GetBool(args, "restore_focus", false);
            bool ignoreYield = Json.GetBool(args, "ignore_user_yield", false);
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            string observeAfter = (Json.GetString(args, "observe", "none") ?? "none").ToLowerInvariant();

            IntPtr origFg = restoreFocus ? NativeWin32.GetForegroundWindow() : IntPtr.Zero;
            IntPtr hWnd = (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                ? NativeWin32.ResolveWindow(hwndArg, windowQuery)
                : NativeWin32.GetForegroundWindow();

            string appBlock;
            if (!_policy.CheckAppAllowed(hWnd, out appBlock)) return ToolResponse.Fail(appBlock);

            if (mode != "background")
            {
                string yieldMsg;
                if (!ignoreYield && _policy.CheckHumanYield(out yieldMsg)) return ToolResponse.Fail(yieldMsg);
                if (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                {
                    NativeWin32.ForceForegroundWindow(hWnd);
                    Thread.Sleep(30);
                }
            }

            var winInfo = NativeWin32.GetWindowInfo(hWnd);
            _hud.ShowAction(hWnd, "快捷键 " + string.Join(", ", keys.ToArray()), null, null, 900);

            for (int r = 0; r < repeat; r++)
            {
                foreach (string combo in keys)
                {
                    if (mode == "background" && hWnd != IntPtr.Zero)
                    {
                        ushort vk = NativeWin32.ResolveVirtualKey(combo);
                        NativeWin32.PostMessageW(hWnd, NativeWin32.WM_KEYDOWN, new IntPtr(vk), IntPtr.Zero);
                        NativeWin32.PostMessageW(hWnd, NativeWin32.WM_KEYUP, new IntPtr(vk), IntPtr.Zero);
                    }
                    else
                    {
                        _policy.MarkSyntheticInput();
                        SendHotkeyCombo(combo);
                    }
                    if (delayMs > 0) Thread.Sleep(delayMs);
                }
            }

            if (restoreFocus && origFg != IntPtr.Zero && origFg != hWnd && NativeWin32.IsWindow(origFg))
                NativeWin32.ForceForegroundWindow(origFg);

            sw.Stop();
            _policy.RecordAudit("press_keys", winInfo, string.Join(",", keys.ToArray()), mode, true, sw.ElapsedMilliseconds);
            var data = new Dictionary<string, object>
            {
                { "ok", true },
                { "action", "press_keys" },
                { "keys", keys },
                { "repeat", repeat },
                { "mode", mode },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(data, observeAfter, hWnd);
        }

        // ==================== 8. scroll ====================
        public ToolResponse Scroll(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            if (_policy.IsPaused) return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            string direction = (Json.GetString(args, "direction", "down") ?? "down").ToLowerInvariant();
            int amount = Math.Max(1, Math.Min(100, Json.GetInt(args, "amount", 5)));
            string refId = Json.GetString(args, "ref");
            int? xArg = Json.GetNullableInt(args, "x");
            int? yArg = Json.GetNullableInt(args, "y");
            string coordSpace = (Json.GetString(args, "coord_space", "screen") ?? "screen").ToLowerInvariant();
            string mode = (Json.GetString(args, "mode", "auto") ?? "auto").ToLowerInvariant();
            bool restoreCursor = Json.GetBool(args, "restore_cursor", true);
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            string observeAfter = (Json.GetString(args, "observe", "none") ?? "none").ToLowerInvariant();

            IntPtr hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
            string appBlock;
            if (!_policy.CheckAppAllowed(hWnd, out appBlock)) return ToolResponse.Fail(appBlock);

            UiNode node = !string.IsNullOrWhiteSpace(refId) ? _uia.GetRef(refId) : null;
            string methodUsed;

            if (node != null && (mode == "background" || mode == "auto") && _uia.TryPatternScroll(node, direction, amount))
            {
                methodUsed = "uia_scroll";
            }
            else
            {
                int tx, ty;
                if (node != null) { var r = node.GetLiveOrCachedRect(); tx = r.CenterX; ty = r.CenterY; }
                else if (xArg.HasValue && yArg.HasValue) ResolveCoords(xArg.Value, yArg.Value, coordSpace, out tx, out ty);
                else
                {
                    var wr = hWnd != IntPtr.Zero ? NativeWin32.GetVisibleWindowRect(hWnd) : NativeWin32.GetVirtualScreenRect();
                    tx = wr.CenterX; ty = wr.CenterY;
                }

                int delta = (direction == "up" || direction == "left") ? (120 * amount) : (-120 * amount);
                bool horizontal = direction == "left" || direction == "right";

                if (mode == "background" && hWnd != IntPtr.Zero)
                {
                    IntPtr child = FindDeepestChildAtScreenPoint(hWnd, tx, ty);
                    uint msg = horizontal ? NativeWin32.WM_MOUSEHWHEEL : NativeWin32.WM_MOUSEWHEEL;
                    NativeWin32.PostMessageW(child, msg, NativeWin32.MakeWParam(0, delta), NativeWin32.MakeLParam(tx, ty));
                    methodUsed = "post_message_wheel";
                }
                else
                {
                    NativeWin32.POINT saved = new NativeWin32.POINT();
                    bool hasSaved = restoreCursor && NativeWin32.GetCursorPos(out saved);
                    try
                    {
                        if (hWnd != IntPtr.Zero) NativeWin32.ForceForegroundWindow(hWnd);
                        _policy.MarkSyntheticInput();
                        NativeWin32.MoveMouseAbsolute(tx, ty);
                        Thread.Sleep(15);
                        uint flag = horizontal ? NativeWin32.MOUSEEVENTF_HWHEEL : NativeWin32.MOUSEEVENTF_WHEEL;
                        NativeWin32.SendMouseButton(flag, unchecked((uint)delta));
                        methodUsed = "sendinput_wheel";
                    }
                    finally { if (hasSaved) NativeWin32.SetCursorPos(saved.X, saved.Y); }
                }
            }

            Thread.Sleep(45);
            sw.Stop();
            var data = new Dictionary<string, object>
            {
                { "ok", true }, { "action", "scroll" }, { "direction", direction },
                { "amount", amount }, { "method", methodUsed }, { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(data, observeAfter, hWnd);
        }

        // ==================== 9. mouse_action ====================
        public ToolResponse MouseAction(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            if (_policy.IsPaused) return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            string action = (Json.GetString(args, "action", "move") ?? "move").ToLowerInvariant();
            string button = (Json.GetString(args, "button", "left") ?? "left").ToLowerInvariant();
            string coordSpace = (Json.GetString(args, "coord_space", "screen") ?? "screen").ToLowerInvariant();
            int durationMs = Math.Max(40, Math.Min(3000, Json.GetInt(args, "duration_ms", 180)));
            bool restoreCursor = Json.GetBool(args, "restore_cursor", action == "drag");
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            string observeAfter = (Json.GetString(args, "observe", "none") ?? "none").ToLowerInvariant();

            string fromRef = Json.GetString(args, "from_ref") ?? Json.GetString(args, "ref");
            int? xArg = Json.GetNullableInt(args, "x") ?? Json.GetNullableInt(args, "from_x");
            int? yArg = Json.GetNullableInt(args, "y") ?? Json.GetNullableInt(args, "from_y");

            UiNode fromNode; IntPtr hWnd; int x1, y1; string err;
            if (!ResolveTarget(fromRef, Json.GetString(args, "text"), null, 0, xArg, yArg, coordSpace, hwndArg, windowQuery,
                               out fromNode, out hWnd, out x1, out y1, out err))
                return ToolResponse.Fail(err);

            string appBlock;
            if (!_policy.CheckAppAllowed(hWnd, out appBlock)) return ToolResponse.Fail(appBlock);

            NativeWin32.POINT saved = new NativeWin32.POINT();
            bool hasSaved = restoreCursor && NativeWin32.GetCursorPos(out saved);
            try
            {
                if (hWnd != IntPtr.Zero) NativeWin32.ForceForegroundWindow(hWnd);
                _policy.MarkSyntheticInput();

                if (action == "move" || action == "hover")
                {
                    NativeWin32.MoveMouseAbsolute(x1, y1);
                    if (action == "hover") Thread.Sleep(Json.GetInt(args, "hover_ms", 250));
                }
                else if (action == "down")
                {
                    NativeWin32.MoveMouseAbsolute(x1, y1);
                    NativeWin32.SendMouseButton(GetDownFlag(button));
                }
                else if (action == "up")
                {
                    NativeWin32.MoveMouseAbsolute(x1, y1);
                    NativeWin32.SendMouseButton(GetUpFlag(button));
                }
                else if (action == "drag")
                {
                    string toRef = Json.GetString(args, "to_ref");
                    int? toXArg = Json.GetNullableInt(args, "to_x");
                    int? toYArg = Json.GetNullableInt(args, "to_y");
                    UiNode toNode; IntPtr hWnd2; int x2, y2; string err2;
                    if (!ResolveTarget(toRef, Json.GetString(args, "to_text"), null, 0, toXArg, toYArg, coordSpace, hwndArg, windowQuery,
                                       out toNode, out hWnd2, out x2, out y2, out err2))
                        return ToolResponse.Fail("drag destination: " + err2);

                    _hud.ShowAction(hWnd, "拖拽至 " + x2 + "," + y2, x2, y2, 1200);
                    NativeWin32.MoveMouseAbsolute(x1, y1);
                    Thread.Sleep(25);
                    NativeWin32.SendMouseButton(GetDownFlag(button));
                    Thread.Sleep(30);

                    int steps = Math.Max(6, durationMs / 15);
                    int stepDelay = Math.Max(5, durationMs / steps);
                    for (int i = 1; i <= steps; i++)
                    {
                        if (_policy.IsPaused) break;
                        double t = (double)i / steps;
                        NativeWin32.MoveMouseAbsolute(x1 + (int)Math.Round((x2 - x1) * t), y1 + (int)Math.Round((y2 - y1) * t));
                        Thread.Sleep(stepDelay);
                    }
                    Thread.Sleep(25);
                    NativeWin32.SendMouseButton(GetUpFlag(button));
                }
                else return ToolResponse.Fail("Unknown mouse_action: " + action);
            }
            finally
            {
                if (hasSaved && action != "move" && action != "hover") NativeWin32.SetCursorPos(saved.X, saved.Y);
            }

            sw.Stop();
            var data = new Dictionary<string, object>
            {
                { "ok", true }, { "action", action }, { "point", new[] { x1, y1 } }, { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(data, observeAfter, hWnd);
        }

        // ==================== 10. wait_for ====================
        public ToolResponse WaitFor(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            int timeoutMs = Math.Max(100, Math.Min(60000, Json.GetInt(args, "timeout_ms", 5000)));
            int pollMs = Math.Max(40, Math.Min(1000, Json.GetInt(args, "poll_ms", 100)));
            bool gone = Json.GetBool(args, "gone", false);
            int? delayMs = Json.GetNullableInt(args, "delay_ms");
            string waitWin = Json.GetString(args, "window_appear") ?? Json.GetString(args, "wait_window");
            string waitEl = Json.GetString(args, "element");
            string waitText = Json.GetString(args, "text");
            bool waitChange = Json.GetBool(args, "change", false);
            bool waitStable = Json.GetBool(args, "stable", false);
            double threshold = Json.GetDouble(args, "threshold_pct", 0.8);
            int stableMs = Json.GetInt(args, "stable_ms", 400);
            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");
            string observeAfter = (Json.GetString(args, "observe", "none") ?? "none").ToLowerInvariant();

            if (delayMs.HasValue)
            {
                Thread.Sleep(Math.Max(0, Math.Min(30000, delayMs.Value)));
                sw.Stop();
                return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "condition", "delay" }, { "elapsed_ms", sw.ElapsedMilliseconds } });
            }

            IntPtr hWnd = IntPtr.Zero;
            if (string.IsNullOrWhiteSpace(waitWin))
            {
                try { hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery); }
                catch { hWnd = NativeWin32.GetForegroundWindow(); }
            }

            bool satisfied = false;
            object matchedDetail = null;
            string condition;

            if (!string.IsNullOrWhiteSpace(waitWin))
            {
                condition = gone ? "window_gone" : "window_appear";
                while (sw.ElapsedMilliseconds < timeoutMs && !_policy.IsPaused)
                {
                    var wins = NativeWin32.EnumerateTopLevelWindows(waitWin, false);
                    if (!gone && wins.Count > 0) { satisfied = true; matchedDetail = wins[0].ToDict(); hWnd = new IntPtr(wins[0].Hwnd); break; }
                    if (gone && wins.Count == 0) { satisfied = true; break; }
                    Thread.Sleep(pollMs);
                }
            }
            else if (!string.IsNullOrWhiteSpace(waitEl))
            {
                condition = gone ? "element_gone" : "element_appear";
                while (sw.ElapsedMilliseconds < timeoutMs && !_policy.IsPaused)
                {
                    var wr = hWnd != IntPtr.Zero ? NativeWin32.GetVisibleWindowRect(hWnd) : NativeWin32.GetVirtualScreenRect();
                    var found = _uia.ExtractWindowElements(hWnd, wr, true, waitEl, null, 5, false);
                    if (!gone && found.Count > 0) { _uia.RegisterFindNode(found[0]); satisfied = true; matchedDetail = found[0].ToDict(); break; }
                    if (gone && found.Count == 0) { satisfied = true; break; }
                    Thread.Sleep(pollMs);
                }
            }
            else if (!string.IsNullOrWhiteSpace(waitText))
            {
                condition = gone ? "text_gone" : "text_appear";
                while (sw.ElapsedMilliseconds < timeoutMs && !_policy.IsPaused)
                {
                    var wr = hWnd != IntPtr.Zero ? NativeWin32.GetVisibleWindowRect(hWnd) : NativeWin32.GetVirtualScreenRect();
                    var foundUia = _uia.ExtractWindowElements(hWnd, wr, true, waitText, null, 3, false);
                    bool present = foundUia.Count > 0;
                    if (!present && hWnd != IntPtr.Zero && !NativeWin32.IsIconic(hWnd))
                    {
                        using (var cap = ScreenEngine.CaptureWindow(hWnd, true))
                        {
                            var ocrFound = _ocr.Search(_ocr.Recognize(cap.Bitmap, cap.ScreenRect, 1400), waitText);
                            present = ocrFound.Count > 0;
                            if (present) matchedDetail = ocrFound[0].ToDict();
                        }
                    }
                    else if (present) { _uia.RegisterFindNode(foundUia[0]); matchedDetail = foundUia[0].ToDict(); }

                    if ((!gone && present) || (gone && !present)) { satisfied = true; break; }
                    Thread.Sleep(Math.Max(pollMs, 150));
                }
            }
            else if (waitChange)
            {
                condition = "visual_change";
                byte[] baseline = ScreenEngine.CaptureQuickSignature(hWnd);
                while (sw.ElapsedMilliseconds < timeoutMs && !_policy.IsPaused)
                {
                    Thread.Sleep(pollMs);
                    byte[] cur = ScreenEngine.CaptureQuickSignature(hWnd);
                    double diff = ScreenEngine.CompareSignatures(baseline, cur);
                    if (diff >= threshold) { satisfied = true; matchedDetail = new Dictionary<string, object> { { "diff_pct", diff } }; break; }
                }
            }
            else if (waitStable)
            {
                condition = "visual_stable";
                byte[] prev = ScreenEngine.CaptureQuickSignature(hWnd);
                long stableSince = sw.ElapsedMilliseconds;
                while (sw.ElapsedMilliseconds < timeoutMs && !_policy.IsPaused)
                {
                    Thread.Sleep(pollMs);
                    byte[] cur = ScreenEngine.CaptureQuickSignature(hWnd);
                    double diff = ScreenEngine.CompareSignatures(prev, cur);
                    if (diff < 0.25) { if (sw.ElapsedMilliseconds - stableSince >= stableMs) { satisfied = true; break; } }
                    else { prev = cur; stableSince = sw.ElapsedMilliseconds; }
                }
            }
            else return ToolResponse.Fail("wait_for requires one of: window_appear, element, text, change, stable, or delay_ms.");

            sw.Stop();
            var data = new Dictionary<string, object>
            {
                { "ok", satisfied }, { "condition", condition }, { "timed_out", !satisfied },
                { "matched", matchedDetail }, { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(data, observeAfter, hWnd);
        }

        // ==================== 11. batch (With Flash-Restore Focus + Emergency Pause Abort!) ====================
        public ToolResponse Batch(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();
            if (_policy.IsPaused) return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            var steps = Json.GetList(args, "steps");
            if (steps == null || steps.Count == 0) return ToolResponse.Fail("batch requires a non-empty 'steps' array.");

            bool stopOnError = Json.GetBool(args, "stop_on_error", true);
            bool restoreCursor = Json.GetBool(args, "restore_cursor", true);
            bool restoreFocus = Json.GetBool(args, "restore_focus", false);
            bool ignoreYield = Json.GetBool(args, "ignore_user_yield", false);
            long? defaultHwnd = Json.GetNullableLong(args, "hwnd");
            string defaultWindow = Json.GetString(args, "window");
            string finalObserve = (Json.GetString(args, "final_observe", "fast") ?? "fast").ToLowerInvariant();
            int stepDelayMs = Math.Max(0, Math.Min(2000, Json.GetInt(args, "step_delay_ms", 25)));

            NativeWin32.POINT savedCursor = new NativeWin32.POINT();
            bool hasSavedCursor = restoreCursor && NativeWin32.GetCursorPos(out savedCursor);
            IntPtr origFg = restoreFocus ? NativeWin32.GetForegroundWindow() : IntPtr.Zero;

            var stepResults = new List<object>(steps.Count);
            bool allOk = true;

            try
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    if (_policy.IsPaused)
                    {
                        allOk = false;
                        stepResults.Add(new Dictionary<string, object> { { "step", i }, { "ok", false }, { "error", "Aborted by emergency pause (" + _policy.PauseReason + ")" } });
                        break;
                    }

                    var stepObj = steps[i] as Dictionary<string, object>;
                    if (stepObj == null)
                    {
                        allOk = false;
                        stepResults.Add(new Dictionary<string, object> { { "step", i }, { "ok", false }, { "error", "Step must be an object." } });
                        if (stopOnError) break;
                        continue;
                    }

                    string op = (Json.GetString(stepObj, "op") ?? Json.GetString(stepObj, "action") ?? "").ToLowerInvariant();
                    var sArgs = new Dictionary<string, object>(stepObj, StringComparer.Ordinal);
                    if (!sArgs.ContainsKey("hwnd") && defaultHwnd.HasValue) sArgs["hwnd"] = defaultHwnd.Value;
                    if (!sArgs.ContainsKey("window") && !string.IsNullOrWhiteSpace(defaultWindow)) sArgs["window"] = defaultWindow;
                    if (!sArgs.ContainsKey("restore_cursor")) sArgs["restore_cursor"] = false;
                    if (!sArgs.ContainsKey("restore_focus")) sArgs["restore_focus"] = false;
                    if (!sArgs.ContainsKey("verify")) sArgs["verify"] = false;
                    if (ignoreYield && !sArgs.ContainsKey("ignore_user_yield")) sArgs["ignore_user_yield"] = true;

                    ToolResponse res;
                    try
                    {
                        switch (op)
                        {
                            case "click": res = Click(sArgs); break;
                            case "type":
                            case "type_text": res = TypeText(sArgs); break;
                            case "key":
                            case "keys":
                            case "press_keys":
                            case "hotkey": res = PressKeys(sArgs); break;
                            case "scroll": res = Scroll(sArgs); break;
                            case "mouse":
                            case "mouse_action":
                            case "drag":
                            case "hover":
                                if (op == "drag" || op == "hover") sArgs["action"] = op;
                                res = MouseAction(sArgs);
                                break;
                            case "wait":
                            case "wait_for": res = WaitFor(sArgs); break;
                            case "window":
                            case "desktop_windows":
                                if (sArgs.ContainsKey("window_action")) sArgs["action"] = sArgs["window_action"];
                                else if (op == "window" && !sArgs.ContainsKey("action")) sArgs["action"] = "focus";
                                res = DesktopWindows(sArgs);
                                break;
                            case "clipboard": res = ClipboardOp(sArgs); break;
                            case "find": res = Find(sArgs); break;
                            case "find_image": res = FindImage(sArgs); break;
                            case "app":
                            case "app_action": res = AppAction(sArgs); break;
                            default: res = ToolResponse.Fail("Unknown batch op: " + op); break;
                        }
                    }
                    catch (Exception ex) { res = ToolResponse.Fail(ex.Message); }

                    object okv;
                    bool stepFailed = res.IsError || (res.Data != null && res.Data.TryGetValue("ok", out okv) && okv is bool && !(bool)okv);
                    if (stepFailed)
                    {
                        allOk = false;
                        stepResults.Add(new Dictionary<string, object>
                        {
                            { "step", i }, { "op", op }, { "ok", false },
                            { "error", res.IsError ? res.ErrorText : "Step returned ok=false" },
                            { "detail", res.Data }
                        });
                        if (stopOnError) break;
                    }
                    else
                    {
                        stepResults.Add(new Dictionary<string, object>
                        {
                            { "step", i }, { "op", op }, { "ok", true },
                            { "elapsed_ms", (res.Data != null && res.Data.ContainsKey("elapsed_ms")) ? res.Data["elapsed_ms"] : 0 }
                        });
                    }

                    if (stepDelayMs > 0 && i + 1 < steps.Count) Thread.Sleep(stepDelayMs);
                }
            }
            finally
            {
                if (hasSavedCursor) NativeWin32.SetCursorPos(savedCursor.X, savedCursor.Y);
                if (restoreFocus && origFg != IntPtr.Zero && NativeWin32.IsWindow(origFg))
                    NativeWin32.ForceForegroundWindow(origFg);
            }

            IntPtr lastHwnd;
            try { lastHwnd = NativeWin32.ResolveWindow(defaultHwnd, defaultWindow); }
            catch { lastHwnd = NativeWin32.GetForegroundWindow(); }

            sw.Stop();
            var payload = new Dictionary<string, object>
            {
                { "ok", allOk },
                { "action", "batch" },
                { "completed_steps", stepResults.Count },
                { "total_steps", steps.Count },
                { "results", stepResults },
                { "elapsed_ms", sw.ElapsedMilliseconds }
            };
            return AttachOptionalObserve(payload, finalObserve, lastHwnd);
        }

        // ==================== 12. app_action (Dev IDEs, Terminals, Browsers + CDP, File Dialogs) ====================
        public ToolResponse AppAction(Dictionary<string, object> args)
        {
            string act = (Json.GetString(args, "action") ?? "").ToLowerInvariant();
            bool isReadOnly = act == "cdp_list" || act == "cdp_dom" || act == "browser_get_url" ||
                              act == "browser_tabs" || act == "read_terminal" || act == "read_window_text";
            if (!isReadOnly && _policy.IsPaused)
                return ToolResponse.Fail("WinPilot 处于急停暂停状态 (" + _policy.PauseReason + ")。");

            return _devBridge.Execute(args, this);
        }

        // ==================== 13. macro (Zero-Token Parameterized Workflow Replay) ====================
        public ToolResponse MacroOp(Dictionary<string, object> args)
        {
            string action = (Json.GetString(args, "action", "list") ?? "list").ToLowerInvariant();
            string name = Json.GetString(args, "name");

            switch (action)
            {
                case "list":
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true }, { "action", "list" }, { "macros", _macros.ListMacros() }, { "path", _macros.MacroPath }
                    });
                case "get":
                    var gm = _macros.GetMacro(name);
                    if (gm == null) return ToolResponse.Fail("Macro not found: " + name);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "macro", gm } });
                case "save":
                    var steps = Json.GetList(args, "steps");
                    _macros.SaveMacro(name, Json.GetString(args, "description", ""), Json.GetString(args, "window"), steps, Json.GetString(args, "final_observe", "fast"));
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true }, { "action", "save" }, { "name", name }, { "step_count", steps != null ? steps.Count : 0 }
                    });
                case "delete":
                    bool del = _macros.DeleteMacro(name);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", del }, { "action", "delete" }, { "name", name } });
                case "run":
                {
                    var m = _macros.GetMacro(name);
                    if (m == null) return ToolResponse.Fail("Macro not found: " + name);
                    var vars = Json.GetObject(args, "vars");
                    var matSteps = _macros.MaterializeSteps(m, vars);
                    var bArgs = new Dictionary<string, object>
                    {
                        { "steps", matSteps },
                        { "final_observe", Json.GetString(args, "final_observe") ?? Json.GetString(m, "final_observe", "fast") },
                        { "restore_focus", Json.GetBool(args, "restore_focus", false) },
                        { "ignore_user_yield", Json.GetBool(args, "ignore_user_yield", false) }
                    };
                    string win = Json.GetString(args, "window") ?? Json.GetString(m, "window");
                    if (!string.IsNullOrWhiteSpace(win)) bArgs["window"] = win;
                    long? hw = Json.GetNullableLong(args, "hwnd");
                    if (hw.HasValue) bArgs["hwnd"] = hw.Value;
                    var res = Batch(bArgs);
                    if (!res.IsError && res.Data != null) res.Data["macro_name"] = name;
                    return res;
                }
                default:
                    return ToolResponse.Fail("Unknown macro action: " + action);
            }
        }

        // ==================== 14. safety_control (Pause/Resume, HUD, Policy, Audit) ====================
        public ToolResponse SafetyControl(Dictionary<string, object> args)
        {
            string action = (Json.GetString(args, "action", "status") ?? "status").ToLowerInvariant();
            switch (action)
            {
                case "status":
                    _policy.ReloadIfChanged();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "paused", _policy.IsPaused },
                        { "pause_reason", _policy.PauseReason },
                        { "kill_switch_hotkey", "Ctrl+Alt+Esc" },
                        { "kill_switch_active", _hud.HotkeyActive },
                        { "hud_enabled", _policy.HudEnabled },
                        { "user_idle_ms", NativeWin32.GetIdleTimeMs() },
                        { "policy_path", _policy.PolicyPath },
                        { "audit_path", _policy.AuditPath },
                        { "policy", _policy.ToPolicyDict() }
                    });
                case "pause":
                    _policy.SetPaused(true, Json.GetString(args, "reason", "manual_pause"));
                    _hud.ShowBanner("WinPilot 已暂停 · Ctrl+Alt+Esc 恢复", true, 6000);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "paused", true } });
                case "resume":
                    _policy.SetPaused(false, "");
                    _hud.ShowBanner("WinPilot 已恢复运行", false, 1500);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "paused", false } });
                case "toggle_hud":
                    bool next = args.ContainsKey("enabled") ? Json.GetBool(args, "enabled", true) : !_policy.HudEnabled;
                    _policy.UpdatePolicy(new Dictionary<string, object> { { "hud_enabled", next } });
                    if (!next) _hud.Hide();
                    else _hud.ShowBanner("WinPilot HUD 已开启", false, 1500);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "hud_enabled", next } });
                case "get_policy":
                    _policy.ReloadIfChanged();
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "policy_path", _policy.PolicyPath }, { "policy", _policy.ToPolicyDict() } });
                case "set_policy":
                    var patch = Json.GetObject(args, "policy") ?? args;
                    _policy.UpdatePolicy(patch);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "policy", _policy.ToPolicyDict() } });
                case "recent_audit":
                    int limit = Json.GetInt(args, "limit", 20);
                    var items = _policy.ReadRecentAudit(limit);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", true }, { "count", items.Count }, { "entries", items } });
                default:
                    return ToolResponse.Fail("Unknown safety_control action: " + action);
            }
        }

        // ==================== 15. clipboard ====================
        public ToolResponse ClipboardOp(Dictionary<string, object> args)
        {
            string action = (Json.GetString(args, "action", "get") ?? "get").ToLowerInvariant();
            switch (action)
            {
                case "get":
                    string text = NativeWin32.GetClipboardText();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true }, { "action", "get" }, { "text", text ?? "" }, { "has_text", text != null }
                    });
                case "set":
                    string val = Json.GetString(args, "text") ?? Json.GetString(args, "value") ?? "";
                    bool setOk = NativeWin32.SetClipboardText(val);
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", setOk }, { "action", "set" }, { "chars", val.Length } });
                case "clear":
                    bool clrOk = NativeWin32.ClearClipboard();
                    return ToolResponse.Ok(new Dictionary<string, object> { { "ok", clrOk }, { "action", "clear" } });
                default:
                    return ToolResponse.Fail("Unknown clipboard action: " + action);
            }
        }

        // ==================== Helpers ====================
        private static void SaveImageToPath(byte[] bytes, string mime, ref string savePath)
        {
            string finalPath = savePath;
            if (Directory.Exists(savePath))
            {
                string ext = mime == "image/png" ? ".png" : ".jpg";
                finalPath = Path.Combine(savePath, "winpilot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ext);
            }
            else
            {
                string dir = Path.GetDirectoryName(savePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            File.WriteAllBytes(finalPath, bytes);
            savePath = finalPath;
        }

        private ToolResponse AttachOptionalObserve(Dictionary<string, object> data, string observeMode, IntPtr hWnd)
        {
            if (string.IsNullOrWhiteSpace(observeMode) || observeMode == "none" || observeMode == "false")
                return ToolResponse.Ok(data);

            var obsArgs = new Dictionary<string, object> { { "mode", observeMode } };
            if (hWnd != IntPtr.Zero && NativeWin32.IsWindow(hWnd) && !NativeWin32.IsIconic(hWnd))
                obsArgs["hwnd"] = hWnd.ToInt64();

            var obs = Observe(obsArgs);
            if (!obs.IsError)
            {
                data["observation"] = obs.Data;
                return ToolResponse.Ok(data, obs.ImageBytes, obs.ImageMime);
            }
            return ToolResponse.Ok(data);
        }

        private bool ResolveTarget(
            string refId, string text, string role, int index,
            int? xArg, int? yArg, string coordSpace,
            long? hwndArg, string windowQuery,
            out UiNode node, out IntPtr hWnd, out int tx, out int ty, out string error)
        {
            node = null; hWnd = IntPtr.Zero; tx = 0; ty = 0; error = null;

            if (!string.IsNullOrWhiteSpace(refId))
            {
                node = _uia.GetRef(refId);
                if (node == null)
                {
                    error = "Unknown or expired ref '" + refId + "'. Call observe, find, or find_image first.";
                    return false;
                }
                var r = node.GetLiveOrCachedRect();
                tx = r.CenterX; ty = r.CenterY;
                hWnd = node.Hwnd != 0 ? new IntPtr(node.Hwnd) : NativeWin32.GetForegroundWindow();
                return true;
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
                var wr = hWnd != IntPtr.Zero ? NativeWin32.GetVisibleWindowRect(hWnd) : NativeWin32.GetVirtualScreenRect();
                var matches = _uia.ExtractWindowElements(hWnd, wr, true, text, role, 20, false);
                if (matches.Count > 0)
                {
                    int idx = Math.Max(0, Math.Min(matches.Count - 1, index));
                    node = _uia.RegisterFindNode(matches[idx]);
                    var r = node.GetLiveOrCachedRect();
                    tx = r.CenterX; ty = r.CenterY;
                    return true;
                }
                if (hWnd != IntPtr.Zero && !NativeWin32.IsIconic(hWnd))
                {
                    using (var cap = ScreenEngine.CaptureWindow(hWnd, true))
                    {
                        var ocrMatches = _ocr.Search(_ocr.Recognize(cap.Bitmap, cap.ScreenRect, 1600), text);
                        if (ocrMatches.Count > 0)
                        {
                            int idx = Math.Max(0, Math.Min(ocrMatches.Count - 1, index));
                            var o = ocrMatches[idx];
                            node = _uia.RegisterFindNode(new UiNode
                            {
                                Hwnd = hWnd.ToInt64(),
                                Role = "ocr_text",
                                Name = o.Text,
                                IsEnabled = true,
                                Rect = o.Rect,
                                IsOcrOnly = true
                            });
                            tx = o.Rect.CenterX; ty = o.Rect.CenterY;
                            return true;
                        }
                    }
                }
                error = "No UI element or OCR text matching '" + text + "' found in target window.";
                return false;
            }

            if (xArg.HasValue && yArg.HasValue)
            {
                ResolveCoords(xArg.Value, yArg.Value, coordSpace, out tx, out ty);
                if (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                    hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
                else
                {
                    IntPtr ptWin = NativeWin32.WindowFromPoint(new NativeWin32.POINT { X = tx, Y = ty });
                    hWnd = ptWin != IntPtr.Zero ? NativeWin32.GetAncestor(ptWin, 2) : NativeWin32.GetForegroundWindow();
                }
                return true;
            }

            error = "Specify a target via 'ref', 'text', or 'x'+'y'.";
            return false;
        }

        private static void ResolveCoords(int x, int y, string coordSpace, out int sx, out int sy)
        {
            if (coordSpace == "image")
            {
                var t = ScreenEngine.LastTransform;
                if (t != null) { t.ImageToScreen(x, y, out sx, out sy); return; }
            }
            sx = x; sy = y;
        }

        private static bool CanPreferBackgroundPattern(UiNode node)
        {
            if (node == null || node.Patterns == null || node.Patterns.Count == 0) return false;
            return node.Patterns.Contains("invoke") || node.Patterns.Contains("toggle") ||
                   node.Patterns.Contains("select") || node.Patterns.Contains("expand") ||
                   node.Patterns.Contains("legacy");
        }

        private void ExecuteSendInputClick(IntPtr hWnd, int sx, int sy, string button, List<string> modifiers, bool restoreCursor)
        {
            NativeWin32.POINT saved = new NativeWin32.POINT();
            bool hasSaved = restoreCursor && NativeWin32.GetCursorPos(out saved);
            var modVks = new List<ushort>();
            if (modifiers != null) foreach (var m in modifiers) modVks.Add(NativeWin32.ResolveVirtualKey(m));

            try
            {
                if (hWnd != IntPtr.Zero && NativeWin32.IsWindow(hWnd) && NativeWin32.GetForegroundWindow() != hWnd)
                {
                    NativeWin32.ForceForegroundWindow(hWnd);
                    Thread.Sleep(30);
                }

                _policy.MarkSyntheticInput();
                NativeWin32.MoveMouseAbsolute(sx, sy);
                Thread.Sleep(12);

                foreach (var vk in modVks) NativeWin32.SendKeyDown(vk);
                if (modVks.Count > 0) Thread.Sleep(10);

                int clicks = button == "double" ? 2 : (button == "triple" ? 3 : 1);
                uint downFlag = GetDownFlag(button);
                uint upFlag = GetUpFlag(button);

                for (int i = 0; i < clicks; i++)
                {
                    NativeWin32.SendMouseButton(downFlag);
                    Thread.Sleep(12);
                    NativeWin32.SendMouseButton(upFlag);
                    if (i + 1 < clicks) Thread.Sleep(45);
                }

                for (int i = modVks.Count - 1; i >= 0; i--) NativeWin32.SendKeyUp(modVks[i]);
            }
            finally
            {
                if (hasSaved) { Thread.Sleep(10); NativeWin32.SetCursorPos(saved.X, saved.Y); }
            }
        }

        private static void SendPostMessageClick(IntPtr topHwnd, int sx, int sy, string button)
        {
            IntPtr target = FindDeepestChildAtScreenPoint(topHwnd, sx, sy);
            var pt = new NativeWin32.POINT { X = sx, Y = sy };
            NativeWin32.ScreenToClient(target, ref pt);
            IntPtr lParam = NativeWin32.MakeLParam(pt.X, pt.Y);

            NativeWin32.PostMessageW(target, NativeWin32.WM_MOUSEMOVE, IntPtr.Zero, lParam);
            if (button == "right")
            {
                NativeWin32.PostMessageW(target, NativeWin32.WM_RBUTTONDOWN, new IntPtr(0x0002), lParam);
                Thread.Sleep(15);
                NativeWin32.PostMessageW(target, NativeWin32.WM_RBUTTONUP, IntPtr.Zero, lParam);
            }
            else if (button == "middle")
            {
                NativeWin32.PostMessageW(target, NativeWin32.WM_MBUTTONDOWN, new IntPtr(0x0010), lParam);
                Thread.Sleep(15);
                NativeWin32.PostMessageW(target, NativeWin32.WM_MBUTTONUP, IntPtr.Zero, lParam);
            }
            else
            {
                NativeWin32.PostMessageW(target, NativeWin32.WM_LBUTTONDOWN, new IntPtr(0x0001), lParam);
                Thread.Sleep(15);
                NativeWin32.PostMessageW(target, NativeWin32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                if (button == "double")
                {
                    Thread.Sleep(35);
                    NativeWin32.PostMessageW(target, NativeWin32.WM_LBUTTONDBLCLK, new IntPtr(0x0001), lParam);
                    Thread.Sleep(15);
                    NativeWin32.PostMessageW(target, NativeWin32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                }
            }
        }

        private static IntPtr FindDeepestChildAtScreenPoint(IntPtr root, int sx, int sy)
        {
            IntPtr cur = root;
            for (int depth = 0; depth < 10; depth++)
            {
                var pt = new NativeWin32.POINT { X = sx, Y = sy };
                if (!NativeWin32.ScreenToClient(cur, ref pt)) break;
                IntPtr child = NativeWin32.ChildWindowFromPointEx(cur, pt, 0x0001 | 0x0002);
                if (child == IntPtr.Zero || child == cur) break;
                cur = child;
            }
            return cur;
        }

        private static uint GetDownFlag(string button)
        {
            if (button == "right") return NativeWin32.MOUSEEVENTF_RIGHTDOWN;
            if (button == "middle") return NativeWin32.MOUSEEVENTF_MIDDLEDOWN;
            return NativeWin32.MOUSEEVENTF_LEFTDOWN;
        }

        private static uint GetUpFlag(string button)
        {
            if (button == "right") return NativeWin32.MOUSEEVENTF_RIGHTUP;
            if (button == "middle") return NativeWin32.MOUSEEVENTF_MIDDLEUP;
            return NativeWin32.MOUSEEVENTF_LEFTUP;
        }

        private static void SendHotkeyCombo(string combo)
        {
            string[] parts = combo.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            var vks = new List<ushort>(parts.Length);
            foreach (string p in parts) vks.Add(NativeWin32.ResolveVirtualKey(p));
            if (vks.Count == 1) { NativeWin32.SendKeyTap(vks[0]); return; }
            for (int i = 0; i < vks.Count - 1; i++) NativeWin32.SendKeyDown(vks[i]);
            Thread.Sleep(10);
            NativeWin32.SendKeyTap(vks[vks.Count - 1]);
            Thread.Sleep(10);
            for (int i = vks.Count - 2; i >= 0; i--) NativeWin32.SendKeyUp(vks[i]);
        }

        private static List<OcrItem> FilterNovelOcrItems(List<OcrItem> ocrItems, List<UiNode> uiNodes)
        {
            var novel = new List<OcrItem>();
            int idx = 1;
            foreach (var o in ocrItems)
            {
                bool covered = false;
                int ocx = o.Rect.CenterX, ocy = o.Rect.CenterY;
                foreach (var n in uiNodes)
                {
                    if (string.IsNullOrWhiteSpace(n.Name)) continue;
                    bool isGiantContainer = (n.Role == "document" || n.Role == "custom" || n.Role == "list") &&
                                            (n.Rect.Width > 700 || n.Rect.Height > 220);
                    if (isGiantContainer) continue;

                    if (ocx >= n.Rect.Left && ocx <= n.Rect.Right && ocy >= n.Rect.Top && ocy <= n.Rect.Bottom)
                    {
                        string nNorm = OcrEngineService.NormalizeForMatch(n.Name);
                        if ((n.Rect.Width <= 420 && n.Rect.Height <= 100) ||
                            nNorm.IndexOf(o.NormalizedText, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            o.NormalizedText.IndexOf(nNorm, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            covered = true;
                            break;
                        }
                    }
                }
                if (!covered) { o.RefId = "t" + (idx++); novel.Add(o); }
            }
            return novel;
        }
    }
}
