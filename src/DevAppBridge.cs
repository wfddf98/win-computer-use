using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace WinPilot
{
    /// <summary>
    /// Specialized super-accelerators for Developer IDEs (VSCode/Cursor/Antigravity/JetBrains/VS),
    /// Terminals (Windows Terminal/PowerShell/CMD/GitBash), Browsers (Chrome/Edge/Brave/Firefox UIA3 + native CDP WebSocket),
    /// and Windows Open/Save File Dialogs.
    /// </summary>
    public sealed class DevAppBridge
    {
        private readonly UiaEngine _uia;
        private readonly OcrEngineService _ocr;
        private int _cdpMsgId = 1;

        private static readonly HashSet<string> BrowserProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "chrome", "msedge", "brave", "firefox", "arc", "vivaldi", "opera", "chromium", "thorium", "zen" };

        private static readonly HashSet<string> VsCodeProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Code", "Code - Insiders", "Cursor", "Antigravity", "Windsurf", "Trae", "VSCodium" };

        private static readonly HashSet<string> JetBrainsProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "idea64", "pycharm64", "webstorm64", "goland64", "clion64", "rider64", "phpstorm64", "datagrip64", "studio64" };

        private static readonly HashSet<string> TerminalProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "WindowsTerminal", "OpenConsole", "cmd", "powershell", "pwsh", "mintty", "wezterm-gui", "alacritty", "Tabby", "ConEmu64" };

        public DevAppBridge(UiaEngine uia, OcrEngineService ocr)
        {
            _uia = uia;
            _ocr = ocr;
        }

        public static string ClassifyApp(string processName, string className = null)
        {
            if (string.Equals(className, "#32770", StringComparison.OrdinalIgnoreCase)) return "file_dialog";
            if (string.IsNullOrEmpty(processName)) return "native";
            if (BrowserProcs.Contains(processName)) return "browser";
            if (VsCodeProcs.Contains(processName)) return "vscode_ide";
            if (JetBrainsProcs.Contains(processName)) return "jetbrains_ide";
            if (processName.Equals("devenv", StringComparison.OrdinalIgnoreCase)) return "visual_studio";
            if (TerminalProcs.Contains(processName)) return "terminal";
            if (processName.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                processName.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                processName.Equals("DingTalk", StringComparison.OrdinalIgnoreCase) ||
                processName.Equals("Feishu", StringComparison.OrdinalIgnoreCase) ||
                processName.Equals("Lark", StringComparison.OrdinalIgnoreCase) ||
                processName.Equals("QQ", StringComparison.OrdinalIgnoreCase))
                return "chat";
            return "native";
        }

        public static bool IsTerminal(string processName)
        {
            return !string.IsNullOrEmpty(processName) && TerminalProcs.Contains(processName);
        }

        public static bool IsBrowser(string processName)
        {
            return !string.IsNullOrEmpty(processName) && BrowserProcs.Contains(processName);
        }

        // ==================== CDP Native WebSocket Bridge (Zero Focus Steal!) ====================

        public List<Dictionary<string, object>> DiscoverCdpTargets(int? explicitPort = null)
        {
            var found = new List<Dictionary<string, object>>();
            int[] ports = explicitPort.HasValue
                ? new[] { explicitPort.Value }
                : new[] { 9222, 9223, 9333, 9229 };

            // Instant (~1ms) kernel TCP listener table check — skips closed ports without TCP timeout!
            var listeningPorts = new HashSet<int>();
            try
            {
                foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                    listeningPorts.Add(ep.Port);
            }
            catch { }

            foreach (int port in ports)
            {
                if (listeningPorts.Count > 0 && !listeningPorts.Contains(port)) continue;
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/json/list");
                    req.Timeout = 400;
                    req.ReadWriteTimeout = 400;
                    req.Proxy = null;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), new UTF8Encoding(false)))
                    {
                        string body = sr.ReadToEnd();
                        var arr = Json.Parse(body) as List<object>;
                        if (arr == null) continue;
                        foreach (var item in arr)
                        {
                            var d = item as Dictionary<string, object>;
                            if (d == null) continue;
                            string ws = Json.GetString(d, "webSocketDebuggerUrl");
                            if (string.IsNullOrWhiteSpace(ws)) continue;
                            found.Add(new Dictionary<string, object>
                            {
                                { "port", port },
                                { "id", Json.GetString(d, "id", "") },
                                { "type", Json.GetString(d, "type", "") },
                                { "title", Json.GetString(d, "title", "") },
                                { "url", Json.GetString(d, "url", "") },
                                { "ws_url", ws }
                            });
                        }
                    }
                }
                catch { }
            }
            return found;
        }

        private string ResolveCdpWsUrl(Dictionary<string, object> args, out Dictionary<string, object> targetMeta)
        {
            targetMeta = null;
            string ws = Json.GetString(args, "ws_url");
            if (!string.IsNullOrWhiteSpace(ws))
            {
                Uri uri;
                if (!Uri.TryCreate(ws, UriKind.Absolute, out uri) ||
                    (uri.Host != "127.0.0.1" && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("CDP ws_url must point to localhost / 127.0.0.1.");
                return ws;
            }

            int? port = Json.GetNullableInt(args, "port");
            string tabQuery = Json.GetString(args, "tab") ?? Json.GetString(args, "url_match") ?? Json.GetString(args, "window");
            var targets = DiscoverCdpTargets(port);
            if (targets.Count == 0)
                throw new InvalidOperationException("No active Chrome/Edge/Electron CDP port found (checked 9222/9223/9333/9229). Launch browser with --remote-debugging-port=9222, or use browser_tabs / browser_goto / observe which work without CDP!");

            Dictionary<string, object> best = null;
            foreach (var t in targets)
            {
                string tp = Json.GetString(t, "type", "");
                if (tp != "page" && tp != "webview") continue;
                if (!string.IsNullOrWhiteSpace(tabQuery))
                {
                    string title = Json.GetString(t, "title", "");
                    string url = Json.GetString(t, "url", "");
                    if (title.IndexOf(tabQuery, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        url.IndexOf(tabQuery, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        best = t;
                        break;
                    }
                }
                else if (best == null)
                {
                    best = t;
                }
            }
            if (best == null) best = targets[0];
            targetMeta = best;
            return Json.GetString(best, "ws_url");
        }

        public Dictionary<string, object> SendCdpCommand(string wsUrl, string method, Dictionary<string, object> parameters, int timeoutMs = 6000)
        {
            int id = Interlocked.Increment(ref _cdpMsgId);
            var reqObj = new Dictionary<string, object>
            {
                { "id", id },
                { "method", method },
                { "params", parameters ?? new Dictionary<string, object>() }
            };
            string payload = Json.Serialize(reqObj);

            using (var ws = new ClientWebSocket())
            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                byte[] sendBuf = new UTF8Encoding(false).GetBytes(payload);
                ws.SendAsync(new ArraySegment<byte>(sendBuf), WebSocketMessageType.Text, true, cts.Token).GetAwaiter().GetResult();

                var ms = new MemoryStream();
                byte[] recvBuf = new byte[16384];
                while (ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = ws.ReceiveAsync(new ArraySegment<byte>(recvBuf), cts.Token).GetAwaiter().GetResult();
                        if (r.MessageType == WebSocketMessageType.Close)
                            throw new IOException("CDP WebSocket closed unexpectedly.");
                        ms.Write(recvBuf, 0, r.Count);
                    } while (!r.EndOfMessage);

                    string msgText = new UTF8Encoding(false).GetString(ms.ToArray());
                    var msg = Json.ParseObject(msgText);
                    if (msg != null && msg.ContainsKey("id"))
                    {
                        int respId = Json.GetInt(msg, "id", -1);
                        if (respId == id)
                        {
                            try { ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(150); } catch { }
                            var errObj = Json.GetObject(msg, "error");
                            if (errObj != null)
                                throw new InvalidOperationException("CDP error: " + Json.GetString(errObj, "message", "unknown"));
                            return Json.GetObject(msg, "result") ?? new Dictionary<string, object>();
                        }
                    }
                }
            }
            throw new TimeoutException("CDP command timed out: " + method);
        }

        private object EvalCdpJs(string wsUrl, string jsExpr)
        {
            var res = SendCdpCommand(wsUrl, "Runtime.evaluate", new Dictionary<string, object>
            {
                { "expression", jsExpr },
                { "returnByValue", true },
                { "awaitPromise", true }
            });
            var exc = Json.GetObject(res, "exceptionDetails");
            if (exc != null)
            {
                var exObj = Json.GetObject(exc, "exception");
                string desc = exObj != null ? Json.GetString(exObj, "description") : Json.GetString(exc, "text", "JS exception");
                throw new InvalidOperationException("JS eval failed: " + desc);
            }
            var inner = Json.GetObject(res, "result");
            if (inner == null) return null;
            object val;
            return inner.TryGetValue("value", out val) ? val : null;
        }

        // ==================== Unified app_action Dispatcher ====================

        public ToolResponse Execute(Dictionary<string, object> args, ActionEngine actions)
        {
            var sw = Stopwatch.StartNew();
            string action = (Json.GetString(args, "action") ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
                return ToolResponse.Fail("app_action requires 'action' (browser_get_url, browser_tabs, browser_switch_tab, browser_goto, cdp_list, cdp_dom, cdp_click, cdp_type, cdp_navigate, cdp_eval, ide_command, ide_open_file, read_terminal, file_dialog, read_window_text).");

            long? hwndArg = Json.GetNullableLong(args, "hwnd");
            string windowQuery = Json.GetString(args, "window");

            switch (action)
            {
                case "cdp_list":
                {
                    var targets = DiscoverCdpTargets(Json.GetNullableInt(args, "port"));
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "cdp_list" },
                        { "count", targets.Count },
                        { "targets", targets },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "cdp_eval":
                {
                    string expr = Json.GetString(args, "expression") ?? Json.GetString(args, "js");
                    if (string.IsNullOrWhiteSpace(expr)) return ToolResponse.Fail("cdp_eval requires 'expression'.");
                    Dictionary<string, object> meta;
                    string ws = ResolveCdpWsUrl(args, out meta);
                    object val = EvalCdpJs(ws, expr);
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "cdp_eval" },
                        { "target", meta },
                        { "value", val },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "cdp_navigate":
                {
                    string url = Json.GetString(args, "url");
                    if (string.IsNullOrWhiteSpace(url)) return ToolResponse.Fail("cdp_navigate requires 'url'.");
                    Dictionary<string, object> meta;
                    string ws = ResolveCdpWsUrl(args, out meta);
                    var res = SendCdpCommand(ws, "Page.navigate", new Dictionary<string, object> { { "url", url } });
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "cdp_navigate" },
                        { "url", url },
                        { "result", res },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "cdp_dom":
                {
                    string query = Json.GetString(args, "query", "");
                    int limit = Json.GetInt(args, "limit", 80);
                    Dictionary<string, object> meta;
                    string ws = ResolveCdpWsUrl(args, out meta);
                    string js = @"(() => {
                        const q = " + Json.Serialize(query ?? "") + @".toLowerCase();
                        const lim = " + limit + @";
                        const els = document.querySelectorAll('a,button,input,textarea,select,[role=button],[role=link],[role=tab],[role=menuitem],[contenteditable=true]');
                        const out = [];
                        for (let i = 0; i < els.length && out.length < lim; i++) {
                            const el = els[i];
                            const r = el.getBoundingClientRect();
                            if (r.width < 2 || r.height < 2) continue;
                            const st = getComputedStyle(el);
                            if (st.visibility === 'hidden' || st.display === 'none' || parseFloat(st.opacity) === 0) continue;
                            const txt = (el.innerText || el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.title || el.value || '').trim().slice(0, 80);
                            if (q && !txt.toLowerCase().includes(q) && !(el.id||'').toLowerCase().includes(q) && !(el.name||'').toLowerCase().includes(q)) continue;
                            let sel = el.id ? ('#' + CSS.escape(el.id)) : '';
                            if (!sel) {
                                const tag = el.tagName.toLowerCase();
                                const aria = el.getAttribute('aria-label');
                                const name = el.getAttribute('name');
                                if (name) sel = tag + '[name=""' + name.replace(/""/g, '\\""') + '""]';
                                else if (aria) sel = tag + '[aria-label=""' + aria.replace(/""/g, '\\""') + '""]';
                                else {
                                    const siblings = Array.from(el.parentElement ? el.parentElement.children : []).filter(c => c.tagName === el.tagName);
                                    const idx = siblings.indexOf(el) + 1;
                                    sel = tag + ':nth-of-type(' + idx + ')';
                                }
                            }
                            out.push({
                                tag: el.tagName.toLowerCase(),
                                selector: sel,
                                text: txt,
                                value: el.type === 'password' ? '[REDACTED_PASSWORD]' : (typeof el.value === 'string' ? el.value.slice(0, 80) : ''),
                                href: el.href ? el.href.slice(0, 120) : '',
                                rect: [Math.round(r.left), Math.round(r.top), Math.round(r.right), Math.round(r.bottom)]
                            });
                        }
                        return { title: document.title, url: location.href, count: out.length, elements: out };
                    })()";
                    object dom = EvalCdpJs(ws, js);
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "cdp_dom" },
                        { "target", meta },
                        { "dom", dom },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "cdp_click":
                {
                    string selector = Json.GetString(args, "selector");
                    string text = Json.GetString(args, "text");
                    if (string.IsNullOrWhiteSpace(selector) && string.IsNullOrWhiteSpace(text))
                        return ToolResponse.Fail("cdp_click requires 'selector' or 'text'.");
                    Dictionary<string, object> meta;
                    string ws = ResolveCdpWsUrl(args, out meta);
                    string js = @"(() => {
                        const sel = " + Json.Serialize(selector ?? "") + @";
                        const txt = " + Json.Serialize(text ?? "") + @".toLowerCase();
                        let el = sel ? document.querySelector(sel) : null;
                        if (!el && txt) {
                            const cand = document.querySelectorAll('a,button,input[type=submit],input[type=button],[role=button],[role=link],[role=tab],[role=menuitem]');
                            for (const c of cand) {
                                const t = (c.innerText || c.getAttribute('aria-label') || c.value || '').trim().toLowerCase();
                                if (t.includes(txt)) { el = c; break; }
                            }
                        }
                        if (!el) return { ok: false, error: 'Element not found' };
                        el.scrollIntoView({ block: 'center', inline: 'center' });
                        ['pointerdown','mousedown','mouseup','click'].forEach(ev => el.dispatchEvent(new MouseEvent(ev, { bubbles: true, cancelable: true, view: window })));
                        return { ok: true, tag: el.tagName.toLowerCase(), text: (el.innerText || el.getAttribute('aria-label') || '').trim().slice(0, 60) };
                    })()";
                    object res = EvalCdpJs(ws, js);
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "cdp_click" },
                        { "result", res },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "cdp_type":
                {
                    string selector = Json.GetString(args, "selector");
                    string value = Json.GetString(args, "value", "");
                    bool submit = Json.GetBool(args, "submit", false);
                    if (string.IsNullOrWhiteSpace(selector))
                        return ToolResponse.Fail("cdp_type requires 'selector'.");
                    Dictionary<string, object> meta;
                    string ws = ResolveCdpWsUrl(args, out meta);
                    string js = @"(() => {
                        const el = document.querySelector(" + Json.Serialize(selector) + @");
                        if (!el) return { ok: false, error: 'Selector not found' };
                        if (el.type === 'password') return { ok: false, error: 'Blocked password field via CDP' };
                        el.focus();
                        const val = " + Json.Serialize(value ?? "") + @";
                        if (el.isContentEditable) {
                            el.innerText = val;
                        } else {
                            const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                            const desc = Object.getOwnPropertyDescriptor(proto, 'value');
                            if (desc && desc.set) desc.set.call(el, val);
                            else el.value = val;
                        }
                        el.dispatchEvent(new Event('input', { bubbles: true }));
                        el.dispatchEvent(new Event('change', { bubbles: true }));
                        if (" + (submit ? "true" : "false") + @") {
                            el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }));
                            el.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }));
                            if (el.form) el.form.requestSubmit ? el.form.requestSubmit() : el.form.submit();
                        }
                        return { ok: true, chars: val.length };
                    })()";
                    object res = EvalCdpJs(ws, js);
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "cdp_type" },
                        { "result", res },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "browser_get_url":
                {
                    IntPtr hWnd = ResolveBrowserOrTarget(hwndArg, windowQuery);
                    UiNode addr;
                    string url = _uia.ReadBrowserAddressBar(hWnd, out addr);
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", url != null },
                        { "action", "browser_get_url" },
                        { "url", url ?? "" },
                        { "address_ref", addr != null ? addr.RefId : null },
                        { "window", NativeWin32.GetWindowInfo(hWnd) != null ? NativeWin32.GetWindowInfo(hWnd).ToDict() : null },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "browser_tabs":
                {
                    IntPtr hWnd = ResolveBrowserOrTarget(hwndArg, windowQuery);
                    var tabs = _uia.GetBrowserTabs(hWnd);
                    var list = new List<object>(tabs.Count);
                    for (int i = 0; i < tabs.Count; i++)
                    {
                        var td = tabs[i].ToDict(true);
                        td["tab_index"] = i;
                        list.Add(td);
                    }
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "browser_tabs" },
                        { "count", list.Count },
                        { "tabs", list },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "browser_switch_tab":
                {
                    IntPtr hWnd = ResolveBrowserOrTarget(hwndArg, windowQuery);
                    string query = Json.GetString(args, "query") ?? Json.GetString(args, "tab");
                    int? idxArg = Json.GetNullableInt(args, "index");
                    var tabs = _uia.GetBrowserTabs(hWnd);
                    if (tabs.Count == 0) return ToolResponse.Fail("No browser tabs found.");

                    UiNode targetTab = null;
                    if (idxArg.HasValue && idxArg.Value >= 0 && idxArg.Value < tabs.Count)
                        targetTab = tabs[idxArg.Value];
                    else if (!string.IsNullOrWhiteSpace(query))
                    {
                        foreach (var t in tabs)
                        {
                            if (t.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) { targetTab = t; break; }
                        }
                    }
                    if (targetTab == null) return ToolResponse.Fail("No browser tab matching '" + (query ?? "") + "'.");

                    string pat;
                    bool silent = _uia.TryPatternClick(targetTab, out pat);
                    if (!silent)
                    {
                        return actions.Click(new Dictionary<string, object>
                        {
                            { "ref", targetTab.RefId }, { "mode", "auto" }
                        });
                    }
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "browser_switch_tab" },
                        { "tab", targetTab.Name },
                        { "method", pat },
                        { "background", true },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "browser_goto":
                {
                    string url = Json.GetString(args, "url");
                    if (string.IsNullOrWhiteSpace(url)) return ToolResponse.Fail("browser_goto requires 'url'.");
                    IntPtr hWnd = ResolveBrowserOrTarget(hwndArg, windowQuery);
                    bool restoreFocus = Json.GetBool(args, "restore_focus", false);
                    var steps = new List<object>
                    {
                        new Dictionary<string, object> { { "op", "window" }, { "action", "focus" } },
                        new Dictionary<string, object> { { "op", "press_keys" }, { "keys", "ctrl+l" } },
                        new Dictionary<string, object> { { "op", "wait_for" }, { "delay_ms", 60 } },
                        new Dictionary<string, object> { { "op", "type_text" }, { "value", url }, { "method", "paste" }, { "submit", true } }
                    };
                    if (Json.GetBool(args, "wait_stable", true))
                        steps.Add(new Dictionary<string, object> { { "op", "wait_for" }, { "stable", true }, { "stable_ms", 450 }, { "timeout_ms", 4000 } });

                    return actions.Batch(new Dictionary<string, object>
                    {
                        { "hwnd", hWnd.ToInt64() },
                        { "steps", steps },
                        { "restore_focus", restoreFocus },
                        { "final_observe", Json.GetString(args, "observe", "fast") }
                    });
                }

                case "ide_command":
                case "ide_open_file":
                {
                    string val = Json.GetString(args, "command") ?? Json.GetString(args, "file") ?? Json.GetString(args, "value");
                    if (string.IsNullOrWhiteSpace(val)) return ToolResponse.Fail(action + " requires 'command' or 'file'.");
                    IntPtr hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
                    var winfo = NativeWin32.GetWindowInfo(hWnd);
                    string appType = ClassifyApp(winfo != null ? winfo.ProcessName : "", winfo != null ? winfo.ClassName : "");

                    string shortcut;
                    if (action == "ide_command")
                        shortcut = appType == "jetbrains_ide" ? "ctrl+shift+a" : (appType == "visual_studio" ? "ctrl+q" : "ctrl+shift+p");
                    else
                        shortcut = appType == "jetbrains_ide" ? "ctrl+shift+n" : (appType == "visual_studio" ? "ctrl+t" : "ctrl+p");

                    bool submit = Json.GetBool(args, "submit", true);
                    var steps = new List<object>
                    {
                        new Dictionary<string, object> { { "op", "window" }, { "action", "focus" } },
                        new Dictionary<string, object> { { "op", "press_keys" }, { "keys", shortcut } },
                        new Dictionary<string, object> { { "op", "wait_for" }, { "delay_ms", 120 } },
                        new Dictionary<string, object> { { "op", "type_text" }, { "value", val }, { "method", "unicode" }, { "submit", submit } }
                    };
                    return actions.Batch(new Dictionary<string, object>
                    {
                        { "hwnd", hWnd.ToInt64() },
                        { "steps", steps },
                        { "restore_focus", Json.GetBool(args, "restore_focus", false) },
                        { "final_observe", Json.GetString(args, "observe", "diff") }
                    });
                }

                case "read_terminal":
                {
                    IntPtr hWnd = ResolveTerminalOrTarget(hwndArg, windowQuery);
                    int tailLines = Math.Max(1, Math.Min(500, Json.GetInt(args, "tail_lines", 60)));
                    int maxChars = Math.Max(500, Math.Min(60000, Json.GetInt(args, "max_chars", 20000)));
                    string raw = _uia.ReadTerminalOrDocumentText(hWnd, maxChars);
                    string source = "uia_text_pattern";

                    if (string.IsNullOrWhiteSpace(raw) && !NativeWin32.IsIconic(hWnd))
                    {
                        source = "winrt_ocr";
                        using (var cap = ScreenEngine.CaptureWindow(hWnd, true))
                        {
                            var ocrItems = _ocr.Recognize(cap.Bitmap, cap.ScreenRect, 1600);
                            var sb = new StringBuilder();
                            foreach (var o in ocrItems) sb.AppendLine(o.Text);
                            raw = sb.ToString();
                        }
                    }

                    string[] allLines = (raw ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
                    // Trim trailing blank lines
                    int end = allLines.Length;
                    while (end > 0 && string.IsNullOrWhiteSpace(allLines[end - 1])) end--;
                    int start = Math.Max(0, end - tailLines);
                    var tail = new List<string>(end - start);
                    for (int i = start; i < end; i++) tail.Add(allLines[i]);

                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "read_terminal" },
                        { "source", source },
                        { "background", true },
                        { "total_lines", end },
                        { "tail_lines", tail },
                        { "text", string.Join("\n", tail.ToArray()) },
                        { "window", NativeWin32.GetWindowInfo(hWnd) != null ? NativeWin32.GetWindowInfo(hWnd).ToDict() : null },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "file_dialog":
                {
                    string filePath = Json.GetString(args, "path") ?? Json.GetString(args, "value");
                    if (string.IsNullOrWhiteSpace(filePath)) return ToolResponse.Fail("file_dialog requires 'path'.");
                    IntPtr hWnd = ResolveFileDialogOrTarget(hwndArg, windowQuery);
                    UiNode editNode, confirmBtn;
                    if (!_uia.FindFileDialogControls(hWnd, out editNode, out confirmBtn))
                        return ToolResponse.Fail("Could not locate filename input inside dialog window.");

                    string pat;
                    bool setOk = _uia.TryPatternSetValue(editNode, filePath, out pat);
                    if (!setOk)
                    {
                        var r = actions.TypeText(new Dictionary<string, object>
                        {
                            { "ref", editNode.RefId }, { "value", filePath }, { "clear", true }, { "method", "paste" }
                        });
                        if (r.IsError) return r;
                        pat = "clipboard_paste";
                    }

                    Thread.Sleep(50);
                    string submitMethod = "enter";
                    if (confirmBtn != null)
                    {
                        string btnPat;
                        if (_uia.TryPatternClick(confirmBtn, out btnPat)) submitMethod = btnPat;
                        else
                        {
                            actions.Click(new Dictionary<string, object> { { "ref", confirmBtn.RefId }, { "mode", "input" } });
                            submitMethod = "sendinput_click";
                        }
                    }
                    else
                    {
                        actions.PressKeys(new Dictionary<string, object> { { "hwnd", hWnd.ToInt64() }, { "keys", "enter" } });
                    }

                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "file_dialog" },
                        { "path", filePath },
                        { "input_method", pat },
                        { "submit_method", submitMethod },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                case "read_window_text":
                {
                    IntPtr hWnd = NativeWin32.ResolveWindow(hwndArg, windowQuery);
                    int maxChars = Math.Max(500, Math.Min(30000, Json.GetInt(args, "max_chars", 8000)));
                    bool useOcrFallback = Json.GetBool(args, "use_ocr", true);

                    string docText = _uia.ReadTerminalOrDocumentText(hWnd, maxChars);
                    var sb = new StringBuilder();
                    string source = "uia_text_pattern";
                    if (!string.IsNullOrWhiteSpace(docText))
                    {
                        sb.Append(docText);
                    }
                    else
                    {
                        source = "uia_tree";
                        RectBox wr = NativeWin32.GetVisibleWindowRect(hWnd);
                        var nodes = _uia.ExtractWindowElements(hWnd, wr, true, null, null, 200, false);
                        foreach (var n in nodes)
                        {
                            if (n.IsPassword) continue;
                            if (!string.IsNullOrWhiteSpace(n.Name)) sb.AppendLine(n.Name);
                            if (!string.IsNullOrWhiteSpace(n.Value) && n.Value != n.Name) sb.AppendLine(n.Value);
                            if (sb.Length >= maxChars) break;
                        }
                    }

                    if (sb.Length < 40 && useOcrFallback && !NativeWin32.IsIconic(hWnd))
                    {
                        source = "winrt_ocr";
                        using (var cap = ScreenEngine.CaptureWindow(hWnd, true))
                        {
                            var ocrItems = _ocr.Recognize(cap.Bitmap, cap.ScreenRect, 1600);
                            foreach (var o in ocrItems) sb.AppendLine(o.Text);
                        }
                    }

                    string finalTxt = sb.ToString();
                    if (finalTxt.Length > maxChars) finalTxt = finalTxt.Substring(0, maxChars);
                    sw.Stop();
                    return ToolResponse.Ok(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "action", "read_window_text" },
                        { "source", source },
                        { "background", true },
                        { "chars", finalTxt.Length },
                        { "text", finalTxt },
                        { "window", NativeWin32.GetWindowInfo(hWnd) != null ? NativeWin32.GetWindowInfo(hWnd).ToDict() : null },
                        { "elapsed_ms", sw.ElapsedMilliseconds }
                    });
                }

                default:
                    return ToolResponse.Fail("Unknown app_action: " + action);
            }
        }

        private static IntPtr ResolveBrowserOrTarget(long? hwndArg, string windowQuery)
        {
            if (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                return NativeWin32.ResolveWindow(hwndArg, windowQuery);

            var wins = NativeWin32.EnumerateTopLevelWindows(null, false);
            foreach (var w in wins)
            {
                if (IsBrowser(w.ProcessName)) return new IntPtr(w.Hwnd);
            }
            return NativeWin32.GetForegroundWindow();
        }

        private static IntPtr ResolveTerminalOrTarget(long? hwndArg, string windowQuery)
        {
            if (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                return NativeWin32.ResolveWindow(hwndArg, windowQuery);

            var wins = NativeWin32.EnumerateTopLevelWindows(null, false);
            foreach (var w in wins)
            {
                if (IsTerminal(w.ProcessName)) return new IntPtr(w.Hwnd);
            }
            return NativeWin32.GetForegroundWindow();
        }

        private static IntPtr ResolveFileDialogOrTarget(long? hwndArg, string windowQuery)
        {
            if (hwndArg.HasValue || !string.IsNullOrWhiteSpace(windowQuery))
                return NativeWin32.ResolveWindow(hwndArg, windowQuery);

            var wins = NativeWin32.EnumerateTopLevelWindows(null, false);
            foreach (var w in wins)
            {
                if (string.Equals(w.ClassName, "#32770", StringComparison.OrdinalIgnoreCase))
                    return new IntPtr(w.Hwnd);
            }
            return NativeWin32.GetForegroundWindow();
        }
    }
}
