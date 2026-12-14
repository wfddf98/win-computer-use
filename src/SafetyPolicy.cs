using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace WinPilot
{
    /// <summary>
    /// Engine-level hard security policy, app allow/block lists, sensitive keyword & password guards,
    /// global emergency pause state, human-activity auto-yield, and JSONL action audit log.
    /// </summary>
    public sealed class SafetyPolicy
    {
        private readonly object _lock = new object();
        private readonly string _configDir;
        private readonly string _policyPath;
        private readonly string _auditPath;
        private DateTime _policyLastWrite = DateTime.MinValue;

        public string Mode = "blocklist"; // "blocklist" | "allowlist"
        public bool HudEnabled = true;
        public bool YieldOnUserInput = true;
        public int UserYieldWindowMs = 600;
        public bool BlockSensitiveActions = true;
        public bool BlockPasswordFields = true;

        public HashSet<string> AllowedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> BlockedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public List<string> SensitiveKeywords = new List<string>();

        private volatile bool _emergencyPaused;
        private string _pauseReason = "";
        private long _lastSyntheticTick;

        public bool IsPaused { get { return _emergencyPaused; } }
        public string PauseReason { get { return _pauseReason ?? ""; } }
        public string PolicyPath { get { return _policyPath; } }
        public string AuditPath { get { return _auditPath; } }

        public SafetyPolicy()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _configDir = Path.Combine(home, ".gemini", "config", "winpilot");
            _policyPath = Path.Combine(_configDir, "policy.json");
            _auditPath = Path.Combine(_configDir, "audit.jsonl");

            SetDefaults();
            try
            {
                Directory.CreateDirectory(_configDir);
                if (!File.Exists(_policyPath)) SavePolicyToDisk();
                else ReloadIfChanged();
            }
            catch { }
        }

        private void SetDefaults()
        {
            Mode = "blocklist";
            HudEnabled = true;
            YieldOnUserInput = true;
            UserYieldWindowMs = 600;
            BlockSensitiveActions = true;
            BlockPasswordFields = true;

            BlockedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "1Password", "Bitwarden", "KeePass", "KeePassXC", "LastPass",
                "Enpass", "Dashlane", "CredentialUIBroker", "Consent",
                "SecHealthUI", "regedit", "mmc"
            };

            AllowedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            SensitiveKeywords = new List<string>
            {
                "立即支付", "确认支付", "确认付款", "确认转账", "立即付款", "提交订单",
                "永久删除", "彻底删除", "删除账号", "注销账号", "格式化", "恢复出厂",
                "pay now", "confirm payment", "place order", "wire transfer",
                "delete account", "permanently delete", "format disk"
            };
        }

        public void ReloadIfChanged()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_policyPath)) return;
                    DateTime mtime = File.GetLastWriteTimeUtc(_policyPath);
                    if (mtime == _policyLastWrite) return;
                    _policyLastWrite = mtime;

                    string raw = File.ReadAllText(_policyPath, new UTF8Encoding(false));
                    var obj = Json.ParseObject(raw);
                    if (obj == null) return;

                    Mode = (Json.GetString(obj, "mode", Mode) ?? "blocklist").ToLowerInvariant();
                    HudEnabled = Json.GetBool(obj, "hud_enabled", HudEnabled);
                    YieldOnUserInput = Json.GetBool(obj, "yield_on_user_input", YieldOnUserInput);
                    UserYieldWindowMs = Math.Max(0, Math.Min(5000, Json.GetInt(obj, "user_yield_window_ms", UserYieldWindowMs)));
                    BlockSensitiveActions = Json.GetBool(obj, "block_sensitive_actions", BlockSensitiveActions);
                    BlockPasswordFields = Json.GetBool(obj, "block_password_fields", BlockPasswordFields);

                    var blocked = Json.GetStringList(obj, "blocked_processes");
                    if (blocked != null)
                        BlockedProcesses = new HashSet<string>(blocked, StringComparer.OrdinalIgnoreCase);

                    var allowed = Json.GetStringList(obj, "allowed_processes");
                    if (allowed != null)
                        AllowedProcesses = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);

                    var kws = Json.GetStringList(obj, "sensitive_keywords");
                    if (kws != null) SensitiveKeywords = kws;
                }
                catch { }
            }
        }

        public void SavePolicyToDisk()
        {
            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(_configDir);
                    File.WriteAllText(_policyPath, Json.Serialize(ToPolicyDict()), new UTF8Encoding(false));
                    _policyLastWrite = File.GetLastWriteTimeUtc(_policyPath);
                }
                catch { }
            }
        }

        public Dictionary<string, object> ToPolicyDict()
        {
            lock (_lock)
            {
                return new Dictionary<string, object>
                {
                    { "mode", Mode },
                    { "hud_enabled", HudEnabled },
                    { "yield_on_user_input", YieldOnUserInput },
                    { "user_yield_window_ms", UserYieldWindowMs },
                    { "block_sensitive_actions", BlockSensitiveActions },
                    { "block_password_fields", BlockPasswordFields },
                    { "blocked_processes", new List<string>(BlockedProcesses) },
                    { "allowed_processes", new List<string>(AllowedProcesses) },
                    { "sensitive_keywords", new List<string>(SensitiveKeywords) }
                };
            }
        }

        public void UpdatePolicy(Dictionary<string, object> patch)
        {
            if (patch == null) return;
            lock (_lock)
            {
                if (patch.ContainsKey("mode")) Mode = (Json.GetString(patch, "mode", Mode) ?? Mode).ToLowerInvariant();
                if (patch.ContainsKey("hud_enabled")) HudEnabled = Json.GetBool(patch, "hud_enabled", HudEnabled);
                if (patch.ContainsKey("yield_on_user_input")) YieldOnUserInput = Json.GetBool(patch, "yield_on_user_input", YieldOnUserInput);
                if (patch.ContainsKey("user_yield_window_ms")) UserYieldWindowMs = Math.Max(0, Math.Min(5000, Json.GetInt(patch, "user_yield_window_ms", UserYieldWindowMs)));
                if (patch.ContainsKey("block_sensitive_actions")) BlockSensitiveActions = Json.GetBool(patch, "block_sensitive_actions", BlockSensitiveActions);
                if (patch.ContainsKey("block_password_fields")) BlockPasswordFields = Json.GetBool(patch, "block_password_fields", BlockPasswordFields);

                var addBlocked = Json.GetStringList(patch, "add_blocked");
                if (addBlocked != null) foreach (var p in addBlocked) BlockedProcesses.Add(p);
                var removeBlocked = Json.GetStringList(patch, "remove_blocked");
                if (removeBlocked != null) foreach (var p in removeBlocked) BlockedProcesses.Remove(p);
                var setBlocked = Json.GetStringList(patch, "blocked_processes");
                if (setBlocked != null) BlockedProcesses = new HashSet<string>(setBlocked, StringComparer.OrdinalIgnoreCase);

                var addAllowed = Json.GetStringList(patch, "add_allowed");
                if (addAllowed != null) foreach (var p in addAllowed) AllowedProcesses.Add(p);
                var removeAllowed = Json.GetStringList(patch, "remove_allowed");
                if (removeAllowed != null) foreach (var p in removeAllowed) AllowedProcesses.Remove(p);
                var setAllowed = Json.GetStringList(patch, "allowed_processes");
                if (setAllowed != null) AllowedProcesses = new HashSet<string>(setAllowed, StringComparer.OrdinalIgnoreCase);

                var setKws = Json.GetStringList(patch, "sensitive_keywords");
                if (setKws != null) SensitiveKeywords = setKws;
            }
            SavePolicyToDisk();
        }

        public void SetPaused(bool paused, string reason)
        {
            _emergencyPaused = paused;
            _pauseReason = paused ? (reason ?? "user_paused") : "";
        }

        public void MarkSyntheticInput()
        {
            Interlocked.Exchange(ref _lastSyntheticTick, DateTime.UtcNow.Ticks);
        }

        public bool CheckHumanYield(out string reason)
        {
            reason = null;
            ReloadIfChanged();
            if (_emergencyPaused)
            {
                reason = "WinPilot 处于急停/暂停状态 (" + PauseReason + ")。请等待用户确认后调用 safety_control(action='resume') 恢复。";
                return true;
            }
            if (!YieldOnUserInput || UserYieldWindowMs <= 0) return false;

            long idleMs = NativeWin32.GetIdleTimeMs();
            long lastSynTicks = Interlocked.Read(ref _lastSyntheticTick);
            double msSinceSyn = lastSynTicks > 0 ? (DateTime.UtcNow.Ticks - lastSynTicks) / 10000.0 : 999999.0;

            // If user input happened very recently AND significantly after our last synthetic input, yield to human!
            if (idleMs < UserYieldWindowMs && msSinceSyn > 350 && idleMs + 120 < msSinceSyn)
            {
                reason = "检测到用户刚刚手动操作了键鼠 (idle=" + idleMs + "ms)，已自动让权避免抢占。请等待用户空闲后再试或传入 ignore_user_yield=true。";
                return true;
            }
            return false;
        }

        public bool CheckAppAllowed(IntPtr hWnd, out string blockReason)
        {
            blockReason = null;
            ReloadIfChanged();
            if (hWnd == IntPtr.Zero) return true;
            var info = NativeWin32.GetWindowInfo(hWnd);
            if (info == null || string.IsNullOrEmpty(info.ProcessName)) return true;

            lock (_lock)
            {
                if (BlockedProcesses.Contains(info.ProcessName))
                {
                    blockReason = "安全策略拦截：进程 '" + info.ProcessName + "' 在受保护黑名单中（密码管理器/安全组件）。如需放行请由用户调整 policy.json。";
                    return false;
                }
                if (Mode == "allowlist" && AllowedProcesses.Count > 0 && !AllowedProcesses.Contains(info.ProcessName))
                {
                    blockReason = "安全策略拦截：当前为白名单模式，进程 '" + info.ProcessName + "' 不在允许列表中。";
                    return false;
                }
            }
            return true;
        }

        public bool CheckSensitiveTarget(UiNode node, string explicitText, bool confirmSensitive, bool isTyping, out string blockReason)
        {
            blockReason = null;
            ReloadIfChanged();
            if (confirmSensitive) return true;

            if (isTyping && BlockPasswordFields && node != null && node.IsPassword)
            {
                blockReason = "安全策略拦截：检测到密码输入框 (IsPassword=true)，禁止自动输入密码。请交由用户亲自输入或获得明确授权后传入 confirm_sensitive=true。";
                return false;
            }

            if (BlockSensitiveActions)
            {
                string combined = ((node != null ? node.Name : "") + " " + (explicitText ?? "")).Trim();
                if (!string.IsNullOrEmpty(combined))
                {
                    lock (_lock)
                    {
                        foreach (var kw in SensitiveKeywords)
                        {
                            if (!string.IsNullOrEmpty(kw) && combined.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                blockReason = "高危操作熔断：目标包含敏感关键词 '" + kw + "'（目标='" + combined + "'）。请先向用户确认，确认后传入 confirm_sensitive=true 执行。";
                                return false;
                            }
                        }
                    }
                }
            }
            return true;
        }

        public void RecordAudit(string tool, WindowInfo win, string detail, string method, bool ok, long elapsedMs, double? diffPct = null)
        {
            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(_configDir);
                    if (File.Exists(_auditPath) && new FileInfo(_auditPath).Length > 5 * 1024 * 1024)
                    {
                        string bak = _auditPath + ".old";
                        if (File.Exists(bak)) File.Delete(bak);
                        File.Move(_auditPath, bak);
                    }
                    var rec = new Dictionary<string, object>
                    {
                        { "ts", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") },
                        { "tool", tool },
                        { "process", win != null ? win.ProcessName : "" },
                        { "window", win != null ? win.Title : "" },
                        { "detail", detail ?? "" },
                        { "method", method ?? "" },
                        { "ok", ok },
                        { "elapsed_ms", elapsedMs }
                    };
                    if (diffPct.HasValue) rec["diff_pct"] = diffPct.Value;
                    File.AppendAllText(_auditPath, Json.Serialize(rec) + "\n", new UTF8Encoding(false));
                }
                catch { }
            }
        }

        public List<object> ReadRecentAudit(int limit)
        {
            var list = new List<object>();
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_auditPath)) return list;
                    string[] lines = File.ReadAllLines(_auditPath, new UTF8Encoding(false));
                    int start = Math.Max(0, lines.Length - Math.Max(1, Math.Min(200, limit)));
                    for (int i = start; i < lines.Length; i++)
                    {
                        if (string.IsNullOrWhiteSpace(lines[i])) continue;
                        try
                        {
                            var obj = Json.ParseObject(lines[i]);
                            if (obj != null) list.Add(obj);
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return list;
        }
    }
}
