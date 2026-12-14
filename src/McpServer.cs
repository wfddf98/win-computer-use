using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WinPilot
{
    public sealed class McpServer
    {
        private readonly ActionEngine _engine;
        private readonly List<object> _toolsSchema;

        private const string ServerInstructions =
            "WinPilot v2.0 is a native compiled x64 Windows Computer Use MCP engine designed to outperform macOS Codex Computer Use " +
            "with UIA3 cached trees, per-window isolated refs (w1:e5), semantic UI tree diffs, local WinRT Chinese+English OCR, " +
            "4K 1:1 micro-zoom, template image matching, Chrome/Edge/Electron native CDP background WebSocket bridge, " +
            "developer IDE/Terminal accelerators, transparent WDA_EXCLUDEFROMCAPTURE HUD overlay with Ctrl+Alt+Esc kill-switch, " +
            "engine-level security policy & password guard, and zero-token parameterized macros.\n" +
            "Optimal workflow:\n" +
            "1. Inspect apps via desktop_windows(list) (includes app_type & window_alias) or observe(mode='fast', scope='all|page|chrome|sidebar|editor|terminal').\n" +
            "2. For browsers: try app_action(cdp_list/cdp_dom/cdp_click/cdp_type) for true 0-focus-steal background DOM control, OR browser_tabs/browser_get_url/browser_switch_tab/browser_goto.\n" +
            "3. For IDEs & terminals: use app_action(ide_command / ide_open_file / read_terminal / file_dialog / read_window_text).\n" +
            "4. Use observe='diff' after actions to receive ONLY added/removed/changed UI elements (80-95% fewer tokens!).\n" +
            "5. Collapse multi-step flows into batch(steps=[...], restore_focus=true/false, final_observe='diff'|'fast') or save recurring workflows via macro.\n" +
            "6. For tiny unlabeled icons, use observe(mode='zoom', zoom_point=[x,y]) or find_image(template_path=...).";

        public McpServer(ActionEngine engine)
        {
            _engine = engine;
            _toolsSchema = BuildToolsSchema();
        }

        public void RunStdio()
        {
            var utf8NoBom = new UTF8Encoding(false);
            using (var reader = new StreamReader(Console.OpenStandardInput(), utf8NoBom))
            using (var writer = new StreamWriter(Console.OpenStandardOutput(), utf8NoBom) { AutoFlush = true, NewLine = "\n" })
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;

                    Dictionary<string, object> req;
                    try { req = Json.ParseObject(line); }
                    catch (Exception ex) { WriteError(writer, null, -32700, "Parse error: " + ex.Message); continue; }
                    if (req == null) continue;

                    bool hasId = req.ContainsKey("id");
                    object id = hasId ? req["id"] : null;
                    string method = Json.GetString(req, "method", "");
                    var paramObj = Json.GetObject(req, "params");

                    if (!hasId || method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase)) continue;

                    try
                    {
                        switch (method)
                        {
                            case "initialize":
                            {
                                string clientVer = Json.GetString(paramObj, "protocolVersion", "2025-03-26");
                                if (clientVer != "2025-03-26" && clientVer != "2024-11-05" && clientVer != "2025-06-18")
                                    clientVer = "2025-03-26";
                                WriteResult(writer, id, new Dictionary<string, object>
                                {
                                    { "protocolVersion", clientVer },
                                    { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object> { { "listChanged", false } } } } },
                                    { "serverInfo", new Dictionary<string, object> { { "name", "winpilot" }, { "version", "2.0.0" } } },
                                    { "instructions", ServerInstructions }
                                });
                                break;
                            }
                            case "ping": WriteResult(writer, id, new Dictionary<string, object>()); break;
                            case "tools/list": WriteResult(writer, id, new Dictionary<string, object> { { "tools", _toolsSchema } }); break;
                            case "resources/list": WriteResult(writer, id, new Dictionary<string, object> { { "resources", new List<object>() } }); break;
                            case "prompts/list": WriteResult(writer, id, new Dictionary<string, object> { { "prompts", new List<object>() } }); break;
                            case "tools/call":
                            {
                                string name = Json.GetString(paramObj, "name", "");
                                var toolArgs = Json.GetObject(paramObj, "arguments") ?? new Dictionary<string, object>();
                                WriteResult(writer, id, FormatToolResponse(DispatchTool(name, toolArgs)));
                                break;
                            }
                            default: WriteError(writer, id, -32601, "Method not found: " + method); break;
                        }
                    }
                    catch (Exception ex) { WriteError(writer, id, -32603, "Internal error: " + ex.Message); }
                }
            }
        }

        public ToolResponse DispatchTool(string name, Dictionary<string, object> args)
        {
            try
            {
                switch ((name ?? "").Trim())
                {
                    case "desktop_windows": return _engine.DesktopWindows(args);
                    case "observe": return _engine.Observe(args);
                    case "find": return _engine.Find(args);
                    case "find_image": return _engine.FindImage(args);
                    case "click": return _engine.Click(args);
                    case "type_text": return _engine.TypeText(args);
                    case "press_keys": return _engine.PressKeys(args);
                    case "scroll": return _engine.Scroll(args);
                    case "mouse_action": return _engine.MouseAction(args);
                    case "wait_for": return _engine.WaitFor(args);
                    case "batch": return _engine.Batch(args);
                    case "app_action": return _engine.AppAction(args);
                    case "macro": return _engine.MacroOp(args);
                    case "safety_control": return _engine.SafetyControl(args);
                    case "clipboard": return _engine.ClipboardOp(args);
                    default: return ToolResponse.Fail("Unknown tool: " + name);
                }
            }
            catch (Exception ex) { return ToolResponse.Fail(ex.Message); }
        }

        private static Dictionary<string, object> FormatToolResponse(ToolResponse tr)
        {
            var content = new List<object>();
            if (tr.IsError)
            {
                content.Add(new Dictionary<string, object>
                {
                    { "type", "text" },
                    { "text", Json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", tr.ErrorText ?? "Unknown error" } }) }
                });
                return new Dictionary<string, object> { { "content", content }, { "isError", true } };
            }

            content.Add(new Dictionary<string, object> { { "type", "text" }, { "text", Json.Serialize(tr.Data) } });
            if (tr.ImageBytes != null && tr.ImageBytes.Length > 0)
            {
                content.Add(new Dictionary<string, object>
                {
                    { "type", "image" },
                    { "data", Convert.ToBase64String(tr.ImageBytes) },
                    { "mimeType", tr.ImageMime ?? "image/jpeg" }
                });
            }
            return new Dictionary<string, object> { { "content", content }, { "isError", false } };
        }

        private static void WriteResult(StreamWriter w, object id, object result)
        {
            w.WriteLine(Json.Serialize(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } }));
        }

        private static void WriteError(StreamWriter w, object id, int code, string message)
        {
            w.WriteLine(Json.Serialize(new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" }, { "id", id },
                { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } }
            }));
        }

        private static Dictionary<string, object> Prop(string type, string desc, object defVal = null, string[] enumVals = null)
        {
            var d = new Dictionary<string, object> { { "type", type }, { "description", desc } };
            if (defVal != null) d["default"] = defVal;
            if (enumVals != null) d["enum"] = enumVals;
            return d;
        }

        private static Dictionary<string, object> ArrayProp(string itemType, string desc)
        {
            return new Dictionary<string, object>
            {
                { "type", "array" },
                { "items", new Dictionary<string, object> { { "type", itemType } } },
                { "description", desc }
            };
        }

        private static Dictionary<string, object> Tool(string name, string desc, Dictionary<string, object> props, string[] required = null)
        {
            var schema = new Dictionary<string, object> { { "type", "object" }, { "properties", props } };
            if (required != null && required.Length > 0) schema["required"] = required;
            return new Dictionary<string, object> { { "name", name }, { "description", desc }, { "inputSchema", schema } };
        }

        private static List<object> BuildToolsSchema()
        {
            return new List<object>
            {
                Tool("desktop_windows",
                    "List displays (DPI-aware physical rects) and windows (with app_type: browser/vscode_ide/jetbrains_ide/terminal/chat/file_dialog and isolated window_alias w1..wN), or focus/minimize/maximize/restore/close/move_resize/launch an app.",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "Operation to perform.", "list", new[] { "list", "focus", "minimize", "maximize", "restore", "close", "move_resize", "launch" }) },
                        { "filter", Prop("string", "Substring filter on window title or process name.") },
                        { "hwnd", Prop("integer", "Exact window handle.") },
                        { "target", Prop("string", "For launch: exe/app name or URL.") },
                        { "args", Prop("string", "For launch: arguments.") },
                        { "wait_ms", Prop("integer", "For launch: ms to wait for new window.", 4000) },
                        { "wait_window", Prop("string", "For launch: optional window matcher.") },
                        { "rect", ArrayProp("integer", "For move_resize: [x, y, width, height].") },
                        { "include_minimized", Prop("boolean", "Include minimized windows.", true) }
                    }),

                Tool("observe",
                    "Inspect a window (even occluded in background), display, or crop with per-window isolated refs (w1:e1..eN, w1:t1..tN). Supports fast (UIA3 tree), diff (semantic added/removed/changed delta only!), vision (SoM JPEG), hybrid (UIA3+WinRT OCR+SoM), ocr, screenshot, and zoom (4K 1:1 micro-zoom with 32px pixel ruler for tiny icons). Supports IDE/browser scope clipping.",
                    new Dictionary<string, object>
                    {
                        { "mode", Prop("string", "Observation mode.", "fast", new[] { "fast", "diff", "vision", "hybrid", "ocr", "screenshot", "zoom" }) },
                        { "hwnd", Prop("integer", "Target window handle (works in background!).") },
                        { "window", Prop("string", "Target window title or process substring.") },
                        { "target", Prop("string", "window, screen, or region.", "window", new[] { "window", "screen", "region" }) },
                        { "scope", Prop("string", "Region/subtree accelerator for big IDEs & browsers.", "all", new[] { "all", "page", "chrome", "toolbar", "sidebar", "editor", "terminal", "panel", "right_panel" }) },
                        { "display", Prop("integer", "0-based display index.") },
                        { "region", ArrayProp("integer", "Physical crop [left, top, right, bottom].") },
                        { "zoom_point", ArrayProp("integer", "For mode='zoom': [x, y] center to micro-zoom at native 4K 1:1 resolution.") },
                        { "ref", Prop("string", "For mode='zoom': element ref to micro-zoom around.") },
                        { "zoom_radius", Prop("integer", "For mode='zoom': physical pixel radius (default 160).", 160) },
                        { "coord_space", Prop("string", "For zoom_point: screen or image.", "screen", new[] { "screen", "image" }) },
                        { "query", Prop("string", "Filter elements/OCR by substring or /regex/.") },
                        { "role", Prop("string", "Role filter.") },
                        { "include_text", Prop("boolean", "Include static UIA text nodes.", false) },
                        { "annotate", Prop("boolean", "Draw Set-of-Mark badges.") },
                        { "grid", Prop("boolean", "Overlay physical coordinate grid.", false) },
                        { "include_image", Prop("boolean", "Attach screenshot in hybrid mode.", true) },
                        { "max_width", Prop("integer", "Downscale screenshot width.", 1280) },
                        { "quality", Prop("integer", "JPEG quality 30-98.", 78) },
                        { "format", Prop("string", "jpeg or png.", "jpeg", new[] { "jpeg", "png" }) },
                        { "max_elements", Prop("integer", "Max UIA elements returned.", 120) },
                        { "background", Prop("boolean", "Prefer background PrintWindow capture for occluded windows.", true) },
                        { "save_path", Prop("string", "Optional file/dir path to save screenshot.") }
                    }),

                Tool("find",
                    "Fast semantic locator: search UIA3 first with automatic WinRT Chinese+English OCR fallback. Returns clickable f1..fN refs without overwriting observe refs.",
                    new Dictionary<string, object>
                    {
                        { "query", Prop("string", "Substring or /regex/.") },
                        { "role", Prop("string", "Optional role filter.") },
                        { "scope", Prop("string", "Optional IDE/browser scope.", "all", new[] { "all", "page", "chrome", "toolbar", "sidebar", "editor", "terminal", "panel", "right_panel" }) },
                        { "hwnd", Prop("integer", "Target window handle.") },
                        { "window", Prop("string", "Target window matcher.") },
                        { "use_ocr", Prop("boolean", "Auto fallback to local WinRT OCR.", true) },
                        { "include_text", Prop("boolean", "Include static UIA text.", true) },
                        { "limit", Prop("integer", "Max matches.", 12) }
                    }),

                Tool("find_image",
                    "Fast native x64 coarse-to-fine template matcher for unlabeled pure icons, custom canvases, and game HUD buttons. Returns clickable w1:v1..vN refs. Also supports action='capture_template' to save an icon crop.",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "match (default) or capture_template.", "match", new[] { "match", "capture_template" }) },
                        { "template_path", Prop("string", "Path to template PNG/JPG image.") },
                        { "threshold", Prop("number", "Minimum RGB similarity confidence 0.5-1.0.", 0.86) },
                        { "limit", Prop("integer", "Max matches.", 5) },
                        { "hwnd", Prop("integer", "Target window handle.") },
                        { "window", Prop("string", "Target window matcher.") },
                        { "display", Prop("integer", "Optional 0-based display index.") },
                        { "region", ArrayProp("integer", "For capture_template: [left, top, right, bottom].") },
                        { "save_path", Prop("string", "For capture_template: output PNG path.") }
                    }),

                Tool("click",
                    "3-tier precision click/invoke (silent UIA3 Invoke/Toggle/Select/Expand/LegacyIAccessible -> visual-diff auto-verify -> SendInput with cursor/focus restore + HUD ripple + sensitive keyword safety guard).",
                    new Dictionary<string, object>
                    {
                        { "ref", Prop("string", "Element ref (e.g. 'w1:e5', 'e5', 'f1', 'w1:t2', 'w1:v1').") },
                        { "text", Prop("string", "One-shot UIA+OCR find-and-click text.") },
                        { "role", Prop("string", "Optional role filter when using 'text'.") },
                        { "index", Prop("integer", "0-based match index.", 0) },
                        { "x", Prop("integer", "X coordinate.") },
                        { "y", Prop("integer", "Y coordinate.") },
                        { "coord_space", Prop("string", "screen or image.", "screen", new[] { "screen", "image" }) },
                        { "button", Prop("string", "Mouse button / click count.", "left", new[] { "left", "right", "middle", "double", "triple" }) },
                        { "modifiers", ArrayProp("string", "Modifier keys held during click.") },
                        { "mode", Prop("string", "auto, background (silent UIA/PostMessage only), or input.", "auto", new[] { "auto", "background", "input" }) },
                        { "restore_cursor", Prop("boolean", "Restore physical cursor after click.", true) },
                        { "restore_focus", Prop("boolean", "Restore previous foreground window after foreground click.", false) },
                        { "verify", Prop("boolean", "Compute before/after visual diff.", true) },
                        { "auto_fallback", Prop("boolean", "Fallback to SendInput if silent pattern caused 0 diff.", true) },
                        { "confirm_sensitive", Prop("boolean", "Required true only after explicit user confirmation on high-risk targets.", false) },
                        { "ignore_user_yield", Prop("boolean", "Bypass recent-user-activity auto-yield.", false) },
                        { "hwnd", Prop("integer", "Optional target window handle.") },
                        { "window", Prop("string", "Optional target window matcher.") },
                        { "observe", Prop("string", "Inline post-action observe.", "none", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }),

                Tool("type_text",
                    "IME-immune Unicode text entry (Chinese/English/multiline) with automatic terminal-safe mode (never prints ^V in PowerShell/CMD/GitBash/WindowsTerminal), clipboard preservation, and password-field safety guard.",
                    new Dictionary<string, object>
                    {
                        { "value", Prop("string", "Text to enter.") },
                        { "ref", Prop("string", "Optional input ref.") },
                        { "target_text", Prop("string", "Optional label of input box to click first.") },
                        { "x", Prop("integer", "Optional X coordinate.") },
                        { "y", Prop("integer", "Optional Y coordinate.") },
                        { "coord_space", Prop("string", "screen or image.", "screen", new[] { "screen", "image" }) },
                        { "clear", Prop("boolean", "Clear existing content first.", false) },
                        { "submit", Prop("boolean", "Press Enter after typing.", false) },
                        { "method", Prop("string", "auto, unicode, paste, or value.", "auto", new[] { "auto", "unicode", "paste", "value" }) },
                        { "mode", Prop("string", "auto, background, or input.", "auto", new[] { "auto", "background", "input" }) },
                        { "restore_cursor", Prop("boolean", "Restore cursor.", true) },
                        { "restore_focus", Prop("boolean", "Restore previous foreground window.", false) },
                        { "confirm_sensitive", Prop("boolean", "Allow typing into IsPassword fields only with explicit user confirmation.", false) },
                        { "ignore_user_yield", Prop("boolean", "Bypass recent-user-activity auto-yield.", false) },
                        { "hwnd", Prop("integer", "Optional target window handle.") },
                        { "window", Prop("string", "Optional target window matcher.") },
                        { "observe", Prop("string", "Inline post-action observe.", "none", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }, new[] { "value" }),

                Tool("press_keys",
                    "Send keyboard shortcuts or key sequences (e.g. 'ctrl+s', ['ctrl+a','ctrl+c'], 'enter', 'win+r').",
                    new Dictionary<string, object>
                    {
                        { "keys", new Dictionary<string, object> { { "description", "Key combo string or array of combos." } } },
                        { "repeat", Prop("integer", "Repeat count.", 1) },
                        { "delay_ms", Prop("integer", "Delay between keystrokes.", 25) },
                        { "mode", Prop("string", "input or background.", "input", new[] { "input", "background" }) },
                        { "restore_focus", Prop("boolean", "Restore previous foreground window.", false) },
                        { "ignore_user_yield", Prop("boolean", "Bypass auto-yield.", false) },
                        { "hwnd", Prop("integer", "Optional target window handle.") },
                        { "window", Prop("string", "Optional target window matcher.") },
                        { "observe", Prop("string", "Inline post-action observe.", "none", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }, new[] { "keys" }),

                Tool("scroll",
                    "Scroll via silent UIA ScrollPattern or mouse wheel.",
                    new Dictionary<string, object>
                    {
                        { "direction", Prop("string", "Scroll direction.", "down", new[] { "down", "up", "left", "right" }) },
                        { "amount", Prop("integer", "Wheel notches.", 5) },
                        { "ref", Prop("string", "Optional scrollable element ref.") },
                        { "x", Prop("integer", "Optional X.") },
                        { "y", Prop("integer", "Optional Y.") },
                        { "coord_space", Prop("string", "screen or image.", "screen", new[] { "screen", "image" }) },
                        { "mode", Prop("string", "auto, background, or input.", "auto", new[] { "auto", "background", "input" }) },
                        { "restore_cursor", Prop("boolean", "Restore cursor.", true) },
                        { "hwnd", Prop("integer", "Optional target window handle.") },
                        { "window", Prop("string", "Optional target window matcher.") },
                        { "observe", Prop("string", "Inline post-action observe.", "none", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }),

                Tool("mouse_action",
                    "Mouse move, hover, smooth interpolated drag-and-drop, or explicit button down/up.",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "Mouse operation.", "move", new[] { "move", "hover", "drag", "down", "up" }) },
                        { "ref", Prop("string", "Start element ref.") },
                        { "x", Prop("integer", "Start X.") },
                        { "y", Prop("integer", "Start Y.") },
                        { "to_ref", Prop("string", "Drag destination ref.") },
                        { "to_text", Prop("string", "Drag destination UIA/OCR text.") },
                        { "to_x", Prop("integer", "Drag destination X.") },
                        { "to_y", Prop("integer", "Drag destination Y.") },
                        { "coord_space", Prop("string", "screen or image.", "screen", new[] { "screen", "image" }) },
                        { "button", Prop("string", "Mouse button.", "left", new[] { "left", "right", "middle" }) },
                        { "duration_ms", Prop("integer", "Drag duration ms.", 180) },
                        { "hover_ms", Prop("integer", "Hover pause ms.", 250) },
                        { "restore_cursor", Prop("boolean", "Restore cursor after drag.", true) },
                        { "hwnd", Prop("integer", "Optional target window handle.") },
                        { "window", Prop("string", "Optional target window matcher.") },
                        { "observe", Prop("string", "Inline post-action observe.", "none", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }),

                Tool("wait_for",
                    "Event-driven native poll loop: wait for window_appear, element, text, change, stable, or delay_ms.",
                    new Dictionary<string, object>
                    {
                        { "window_appear", Prop("string", "Wait for window title/process.") },
                        { "element", Prop("string", "Wait for UIA element.") },
                        { "text", Prop("string", "Wait for UIA/OCR text.") },
                        { "change", Prop("boolean", "Wait for visual pixel diff >= threshold_pct.", false) },
                        { "stable", Prop("boolean", "Wait for UI to stop changing for stable_ms.", false) },
                        { "delay_ms", Prop("integer", "Fixed delay ms.") },
                        { "gone", Prop("boolean", "Wait until target disappears.", false) },
                        { "threshold_pct", Prop("number", "Visual diff % threshold.", 0.8) },
                        { "stable_ms", Prop("integer", "Consecutive quiet ms.", 400) },
                        { "timeout_ms", Prop("integer", "Max wait ms.", 5000) },
                        { "poll_ms", Prop("integer", "Poll interval ms.", 100) },
                        { "hwnd", Prop("integer", "Target window handle.") },
                        { "window", Prop("string", "Target window matcher.") },
                        { "observe", Prop("string", "Inline observe once satisfied.", "none", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }),

                Tool("batch",
                    "Atomic multi-step execution in ONE call with optional flash-restore foreground focus (restore_focus=true), cursor restore, emergency-pause check, and inline final_observe ('diff'|'fast'|'vision').",
                    new Dictionary<string, object>
                    {
                        { "steps", ArrayProp("object", "Ordered step objects with 'op' ('click'|'type_text'|'press_keys'|'scroll'|'drag'|'hover'|'wait_for'|'window'|'clipboard'|'find'|'find_image'|'app_action') + tool params.") },
                        { "hwnd", Prop("integer", "Default window handle.") },
                        { "window", Prop("string", "Default window matcher.") },
                        { "stop_on_error", Prop("boolean", "Stop immediately on error.", true) },
                        { "restore_cursor", Prop("boolean", "Save cursor once and restore at end.", true) },
                        { "restore_focus", Prop("boolean", "Restore user's previous foreground window immediately after batch finishes.", false) },
                        { "ignore_user_yield", Prop("boolean", "Bypass recent-user-activity auto-yield.", false) },
                        { "step_delay_ms", Prop("integer", "Inter-step delay ms.", 25) },
                        { "final_observe", Prop("string", "Final inline observation.", "fast", new[] { "none", "diff", "fast", "vision", "hybrid", "screenshot" }) }
                    }, new[] { "steps" }),

                Tool("app_action",
                    "Specialized high-speed accelerators for Browsers (Chrome/Edge/Electron native CDP background WebSocket + zero-config UIA3 URL/tab control), Developer IDEs (VSCode/Cursor/Antigravity/JetBrains/VS command palette & quick open), Terminals (exact Windows Terminal buffer reader), Windows Open/Save file dialogs, and full window text extraction.",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "Specialized app operation.", null, new[] {
                            "cdp_list", "cdp_dom", "cdp_click", "cdp_type", "cdp_navigate", "cdp_eval",
                            "browser_get_url", "browser_tabs", "browser_switch_tab", "browser_goto",
                            "ide_command", "ide_open_file",
                            "read_terminal", "file_dialog", "read_window_text"
                        }) },
                        { "hwnd", Prop("integer", "Target window handle.") },
                        { "window", Prop("string", "Target window title/process substring.") },
                        { "url", Prop("string", "URL for browser_goto / cdp_navigate.") },
                        { "port", Prop("integer", "Explicit CDP localhost port (default auto-scans 9222/9223/9333/9229).") },
                        { "ws_url", Prop("string", "Explicit localhost CDP WebSocket URL from cdp_list.") },
                        { "tab", Prop("string", "Tab title/URL substring for CDP or browser_switch_tab.") },
                        { "selector", Prop("string", "CSS selector for cdp_click / cdp_type.") },
                        { "text", Prop("string", "Visible text matcher for cdp_click.") },
                        { "value", Prop("string", "Input value for cdp_type / ide_command / ide_open_file.") },
                        { "expression", Prop("string", "JS expression for cdp_eval.") },
                        { "command", Prop("string", "IDE command palette name for ide_command.") },
                        { "file", Prop("string", "File name/path for ide_open_file.") },
                        { "path", Prop("string", "Full file path for file_dialog.") },
                        { "query", Prop("string", "Filter query for cdp_dom / browser_switch_tab.") },
                        { "index", Prop("integer", "0-based tab index for browser_switch_tab.") },
                        { "submit", Prop("boolean", "Submit/press Enter.", true) },
                        { "wait_stable", Prop("boolean", "For browser_goto: wait for page load stability.", true) },
                        { "tail_lines", Prop("integer", "For read_terminal: last N lines.", 60) },
                        { "max_chars", Prop("integer", "Max chars for read_terminal / read_window_text.", 12000) },
                        { "use_ocr", Prop("boolean", "OCR fallback for read_window_text.", true) },
                        { "restore_focus", Prop("boolean", "Restore previous foreground window.", false) },
                        { "observe", Prop("string", "Optional post-action observe.", "fast", new[] { "none", "diff", "fast", "vision", "screenshot" }) }
                    }, new[] { "action" }),

                Tool("macro",
                    "Save, list, inspect, delete, or replay parameterized GUI workflow macros ({{variable}} substitution) at native speed with zero extra LLM turns.",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "Macro operation.", "list", new[] { "list", "get", "save", "run", "delete" }) },
                        { "name", Prop("string", "Macro identifier.") },
                        { "description", Prop("string", "Human description when saving.") },
                        { "window", Prop("string", "Default target window.") },
                        { "hwnd", Prop("integer", "Optional override target window when running.") },
                        { "steps", ArrayProp("object", "For save: batch steps array (supports {{var}} placeholders).") },
                        { "vars", new Dictionary<string, object> { { "type", "object" }, { "description", "For run: key/value map replacing {{key}} tokens." } } },
                        { "final_observe", Prop("string", "Observation mode after run.", "fast", new[] { "none", "diff", "fast", "vision", "screenshot" }) },
                        { "restore_focus", Prop("boolean", "Restore focus after run.", false) }
                    }),

                Tool("safety_control",
                    "Inspect or manage WinPilot safety engine: pause/resume (also bound to global hotkey Ctrl+Alt+Esc), toggle transparent HUD overlay, view/edit app allow/block lists & sensitive-keyword guard (policy.json), and inspect recent action audit logs.",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "Safety operation.", "status", new[] { "status", "pause", "resume", "toggle_hud", "get_policy", "set_policy", "recent_audit" }) },
                        { "enabled", Prop("boolean", "For toggle_hud.") },
                        { "reason", Prop("string", "For pause.") },
                        { "policy", new Dictionary<string, object> { { "type", "object" }, { "description", "For set_policy: patch fields (mode, hud_enabled, yield_on_user_input, user_yield_window_ms, block_sensitive_actions, block_password_fields, add_blocked, remove_blocked, add_allowed, remove_allowed)." } } },
                        { "limit", Prop("integer", "For recent_audit: number of entries.", 20) }
                    }),

                Tool("clipboard",
                    "Instant native Unicode clipboard get/set/clear (<2ms).",
                    new Dictionary<string, object>
                    {
                        { "action", Prop("string", "Clipboard operation.", "get", new[] { "get", "set", "clear" }) },
                        { "text", Prop("string", "Text for set.") }
                    })
            };
        }
    }
}
