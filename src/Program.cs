using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace WinPilot
{
    internal static class Program
    {
        [MTAThread]
        private static int Main(string[] args)
        {
            NativeWin32.EnablePerMonitorDpiAwareness();

            string cmd = (args != null && args.Length > 0) ? args[0].ToLowerInvariant() : "serve";
            if (cmd == "version" || cmd == "--version" || cmd == "-v")
            {
                Console.WriteLine("winpilot 2.0.0 (x64 native UIA3 + WinRT OCR + CDP + HUD + SafetyPolicy MCP)");
                return 0;
            }

            bool isServerMode = args == null || args.Length == 0 || cmd == "serve" || cmd == "--mcp";
            var uia = new UiaEngine();
            var ocr = new OcrEngineService();
            var policy = new SafetyPolicy();
            using (var hud = new HudOverlay(policy, isServerMode))
            {
                var macros = new MacroEngine();
                var devBridge = new DevAppBridge(uia, ocr);
                var engine = new ActionEngine(uia, ocr, policy, hud, macros, devBridge);
                var server = new McpServer(engine);

                if (isServerMode)
                {
                    server.RunStdio();
                    return 0;
                }

                if (cmd == "benchmark")
                {
                    RunBenchmark(engine, ocr, devBridge);
                    return 0;
                }

                if (cmd == "call" && args.Length >= 2)
                {
                    Console.OutputEncoding = new UTF8Encoding(false);
                    string toolName = args[1];
                    string jsonArg = args.Length >= 3 ? args[2] : "{}";
                    if (jsonArg == "@-")
                    {
                        using (var sr = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                            jsonArg = sr.ReadToEnd();
                    }
                    else if (jsonArg.StartsWith("@") && File.Exists(jsonArg.Substring(1)))
                    {
                        jsonArg = File.ReadAllText(jsonArg.Substring(1), new UTF8Encoding(false));
                    }

                    var dict = Json.ParseObject(jsonArg) ?? new Dictionary<string, object>();
                    var res = server.DispatchTool(toolName, dict);
                    if (res.IsError)
                    {
                        Console.WriteLine(Json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", res.ErrorText } }));
                        return 1;
                    }
                    if (res.ImageBytes != null)
                    {
                        res.Data["image_bytes"] = res.ImageBytes.Length;
                        res.Data["image_mime"] = res.ImageMime;
                    }
                    Console.WriteLine(Json.Serialize(res.Data));
                    return 0;
                }
            }

            Console.Error.WriteLine("Usage:");
            Console.Error.WriteLine("  winpilot.exe [serve|--mcp]              Run WinPilot v2.0 MCP server over stdio");
            Console.Error.WriteLine("  winpilot.exe call <tool> '<json>'       Invoke a single tool via CLI");
            Console.Error.WriteLine("  winpilot.exe benchmark                  Run live v2.0 speed & feature benchmark");
            return 2;
        }

        private static void RunBenchmark(ActionEngine engine, OcrEngineService ocr, DevAppBridge devBridge)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            var report = new Dictionary<string, object>();

            var swDisp = Stopwatch.StartNew();
            var displays = NativeWin32.GetDisplays();
            var wins = NativeWin32.EnumerateTopLevelWindows(null, true);
            swDisp.Stop();

            IntPtr fg = NativeWin32.GetForegroundWindow();
            var fgInfo = NativeWin32.GetWindowInfo(fg);

            var warmFast = engine.Observe(new Dictionary<string, object> { { "mode", "fast" } });
            var warmDiff = engine.Observe(new Dictionary<string, object> { { "mode", "diff" } });
            var warmScoped = engine.Observe(new Dictionary<string, object> { { "mode", "fast" }, { "scope", "sidebar" } });
            var warmVision = engine.Observe(new Dictionary<string, object> { { "mode", "vision" } });
            var warmHybrid = engine.Observe(new Dictionary<string, object> { { "mode", "hybrid" }, { "include_image", true } });

            var swCdp = Stopwatch.StartNew();
            var cdpTargets = devBridge.DiscoverCdpTargets();
            swCdp.Stop();

            report["version"] = "2.0.0";
            report["virtual_screen"] = NativeWin32.GetVirtualScreenRect().ToArray();
            report["primary_scale"] = displays.Count > 0 ? displays[0].Scale : 1.0;
            report["window_count"] = wins.Count;
            report["enum_windows_ms"] = swDisp.ElapsedMilliseconds;
            report["foreground_window"] = fgInfo != null ? fgInfo.Title : null;
            report["foreground_app_type"] = fgInfo != null ? DevAppBridge.ClassifyApp(fgInfo.ProcessName, fgInfo.ClassName) : "unknown";
            report["ocr_language"] = ocr.LanguageTag;
            report["observe_fast_ms"] = warmFast.Data != null ? warmFast.Data["timing_ms"] : null;
            report["observe_fast_elements"] = warmFast.Data != null ? warmFast.Data["element_count"] : null;
            report["observe_diff_ms"] = warmDiff.Data != null ? warmDiff.Data["timing_ms"] : null;
            report["observe_scoped_sidebar_ms"] = warmScoped.Data != null ? warmScoped.Data["timing_ms"] : null;
            report["observe_scoped_sidebar_elements"] = warmScoped.Data != null ? warmScoped.Data["element_count"] : null;
            report["observe_vision_ms"] = warmVision.Data != null ? warmVision.Data["timing_ms"] : null;
            report["observe_vision_jpeg_kb"] = warmVision.ImageBytes != null ? Math.Round(warmVision.ImageBytes.Length / 1024.0, 1) : 0;
            report["observe_hybrid_ms"] = warmHybrid.Data != null ? warmHybrid.Data["timing_ms"] : null;
            report["observe_hybrid_ocr_items"] = warmHybrid.Data != null ? warmHybrid.Data["ocr_count"] : null;
            report["cdp_scan_ms"] = swCdp.ElapsedMilliseconds;
            report["cdp_targets_found"] = cdpTargets.Count;

            Console.WriteLine(Json.Serialize(report));
        }
    }
}
