using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using UIAutomationClient;

namespace WinPilot
{
    public sealed class UiNode
    {
        public string RefId;
        public string ShortRef;
        public long Hwnd;
        public string Role;
        public int ControlTypeId;
        public string Name;
        public string AutomationId;
        public string ClassName;
        public string Value;
        public string ToggleState;
        public bool? IsSelected;
        public string ExpandState;
        public bool IsEnabled;
        public bool IsFocused;
        public bool IsPassword;
        public RectBox Rect;
        public List<string> Patterns;
        public bool IsOcrOnly;
        public bool IsVisualTemplate;
        public IUIAutomationElement Element;

        public RectBox GetLiveOrCachedRect()
        {
            if (Element != null)
            {
                try
                {
                    var tr = Element.CurrentBoundingRectangle;
                    var live = new RectBox(tr.left, tr.top, tr.right, tr.bottom);
                    if (!live.IsEmpty)
                    {
                        Rect = live;
                        return live;
                    }
                }
                catch { }
            }
            return Rect;
        }

        public string SemanticKey()
        {
            return (Role ?? "") + "|" + (AutomationId ?? "") + "|" + (Name ?? "") + "|" + (Rect.Left / 16) + "," + (Rect.Top / 16);
        }

        public Dictionary<string, object> ToDict(bool compact = false)
        {
            var d = new Dictionary<string, object>
            {
                { "ref", RefId },
                { "role", Role },
                { "name", Name ?? "" },
                { "rect", Rect.ToArray() },
                { "center", new[] { Rect.CenterX, Rect.CenterY } }
            };
            if (IsPassword)
            {
                d["is_password"] = true;
                if (!string.IsNullOrEmpty(Value)) d["value"] = "[REDACTED_PASSWORD]";
            }
            else if (!string.IsNullOrEmpty(Value))
            {
                d["value"] = Truncate(Value, 120);
            }
            if (!string.IsNullOrEmpty(ToggleState)) d["toggle"] = ToggleState;
            if (IsSelected.HasValue && IsSelected.Value) d["selected"] = true;
            if (!string.IsNullOrEmpty(ExpandState)) d["expand"] = ExpandState;
            if (!IsEnabled) d["enabled"] = false;
            if (IsFocused) d["focused"] = true;
            if (!compact)
            {
                if (!string.IsNullOrEmpty(AutomationId)) d["automation_id"] = AutomationId;
                if (Patterns != null && Patterns.Count > 0) d["patterns"] = Patterns;
                if (IsOcrOnly) d["source"] = "ocr";
                else if (IsVisualTemplate) d["source"] = "template";
            }
            return d;
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
            return s.Substring(0, max) + "...";
        }
    }

    public sealed class SemanticSnapshotItem
    {
        public string Key;
        public string Role;
        public string Name;
        public string Value;
        public string ToggleState;
        public bool? IsSelected;
        public string ExpandState;
        public bool IsEnabled;
    }

    public sealed class UiaEngine
    {
        private const int UIA_BoundingRectanglePropertyId = 30001;
        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_NamePropertyId = 30005;
        private const int UIA_HasKeyboardFocusPropertyId = 30008;
        private const int UIA_IsKeyboardFocusablePropertyId = 30009;
        private const int UIA_IsEnabledPropertyId = 30010;
        private const int UIA_AutomationIdPropertyId = 30011;
        private const int UIA_ClassNamePropertyId = 30012;
        private const int UIA_IsPasswordPropertyId = 30019;
        private const int UIA_IsOffscreenPropertyId = 30022;
        private const int UIA_ValueValuePropertyId = 30045;
        private const int UIA_ExpandCollapseStatePropertyId = 30070;
        private const int UIA_SelectionItemIsSelectedPropertyId = 30079;
        private const int UIA_ToggleToggleStatePropertyId = 30086;

        public const int UIA_InvokePatternId = 10000;
        public const int UIA_ValuePatternId = 10002;
        public const int UIA_ScrollPatternId = 10004;
        public const int UIA_ExpandCollapsePatternId = 10005;
        public const int UIA_SelectionItemPatternId = 10010;
        public const int UIA_TextPatternId = 10014;
        public const int UIA_TogglePatternId = 10015;
        public const int UIA_LegacyIAccessiblePatternId = 10018;

        private const int CT_Button = 50000;
        private const int CT_Calendar = 50001;
        private const int CT_CheckBox = 50002;
        private const int CT_ComboBox = 50003;
        private const int CT_Edit = 50004;
        private const int CT_Hyperlink = 50005;
        private const int CT_Image = 50006;
        private const int CT_ListItem = 50007;
        private const int CT_List = 50008;
        private const int CT_Menu = 50009;
        private const int CT_MenuBar = 50010;
        private const int CT_MenuItem = 50011;
        private const int CT_ProgressBar = 50012;
        private const int CT_RadioButton = 50013;
        private const int CT_ScrollBar = 50014;
        private const int CT_Slider = 50015;
        private const int CT_Spinner = 50016;
        private const int CT_StatusBar = 50017;
        private const int CT_Tab = 50018;
        private const int CT_TabItem = 50019;
        private const int CT_Text = 50020;
        private const int CT_ToolBar = 50021;
        private const int CT_Tree = 50023;
        private const int CT_TreeItem = 50024;
        private const int CT_Custom = 50025;
        private const int CT_DataGrid = 50028;
        private const int CT_DataItem = 50029;
        private const int CT_Document = 50030;
        private const int CT_SplitButton = 50031;
        private const int CT_HeaderItem = 50035;

        private readonly object _lock = new object();
        private IUIAutomation6 _uia;
        private IUIAutomationCacheRequest _cacheRequest;
        private IUIAutomationCondition _interactiveCondition;
        private IUIAutomationCondition _interactiveWithTextCondition;
        private IUIAutomationCondition _documentCondition;
        private IUIAutomationCondition _tabItemCondition;
        private IUIAutomationCondition _editCondition;

        // Per-window isolated ref tables! Each HWND gets w1, w2, w3...
        private readonly Dictionary<long, string> _hwndAliases = new Dictionary<long, string>();
        private int _winAliasCounter = 1;
        private readonly Dictionary<string, UiNode> _refs = new Dictionary<string, UiNode>(StringComparer.OrdinalIgnoreCase);
        private int _findCounter = 1;
        private int _visualCounter = 1;

        // Per-window semantic snapshot history for observe(mode="diff")
        private readonly Dictionary<long, Dictionary<string, SemanticSnapshotItem>> _lastSnapshots =
            new Dictionary<long, Dictionary<string, SemanticSnapshotItem>>();

        public UiaEngine()
        {
            InitUia();
        }

        private void InitUia()
        {
            _uia = (IUIAutomation6)new CUIAutomation8();
            try
            {
                _uia.ConnectionTimeout = 1500;
                _uia.TransactionTimeout = 1500;
                _uia.AutoSetFocus = 0;
            }
            catch { }

            _cacheRequest = _uia.CreateCacheRequest();
            _cacheRequest.AddProperty(UIA_NamePropertyId);
            _cacheRequest.AddProperty(UIA_ControlTypePropertyId);
            _cacheRequest.AddProperty(UIA_BoundingRectanglePropertyId);
            _cacheRequest.AddProperty(UIA_AutomationIdPropertyId);
            _cacheRequest.AddProperty(UIA_ClassNamePropertyId);
            _cacheRequest.AddProperty(UIA_IsEnabledPropertyId);
            _cacheRequest.AddProperty(UIA_IsOffscreenPropertyId);
            _cacheRequest.AddProperty(UIA_IsPasswordPropertyId);
            _cacheRequest.AddProperty(UIA_HasKeyboardFocusPropertyId);
            _cacheRequest.AddProperty(UIA_IsKeyboardFocusablePropertyId);
            _cacheRequest.AddProperty(UIA_ValueValuePropertyId);
            _cacheRequest.AddProperty(UIA_ToggleToggleStatePropertyId);
            _cacheRequest.AddProperty(UIA_SelectionItemIsSelectedPropertyId);
            _cacheRequest.AddProperty(UIA_ExpandCollapseStatePropertyId);

            _cacheRequest.AddPattern(UIA_InvokePatternId);
            _cacheRequest.AddPattern(UIA_ValuePatternId);
            _cacheRequest.AddPattern(UIA_TogglePatternId);
            _cacheRequest.AddPattern(UIA_SelectionItemPatternId);
            _cacheRequest.AddPattern(UIA_TextPatternId);
            _cacheRequest.AddPattern(UIA_ExpandCollapsePatternId);
            _cacheRequest.AddPattern(UIA_ScrollPatternId);
            _cacheRequest.AddPattern(UIA_LegacyIAccessiblePatternId);
            _cacheRequest.TreeFilter = _uia.ControlViewCondition;

            int[] interactiveTypes =
            {
                CT_Button, CT_CheckBox, CT_ComboBox, CT_Edit, CT_Hyperlink,
                CT_ListItem, CT_MenuItem, CT_RadioButton, CT_Slider, CT_Spinner,
                CT_TabItem, CT_TreeItem, CT_DataItem, CT_Document, CT_SplitButton,
                CT_HeaderItem, CT_Calendar
            };

            var typeConds = new IUIAutomationCondition[interactiveTypes.Length + 1];
            for (int i = 0; i < interactiveTypes.Length; i++)
                typeConds[i] = _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, interactiveTypes[i]);

            typeConds[interactiveTypes.Length] = _uia.CreateAndCondition(
                _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_Custom),
                _uia.CreatePropertyCondition(UIA_IsKeyboardFocusablePropertyId, true)
            );

            var orInteractive = _uia.CreateOrConditionFromArray(typeConds);
            var visible = _uia.CreatePropertyCondition(UIA_IsOffscreenPropertyId, false);
            _interactiveCondition = _uia.CreateAndCondition(visible, orInteractive);

            var orWithText = _uia.CreateOrCondition(
                orInteractive,
                _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_Text)
            );
            _interactiveWithTextCondition = _uia.CreateAndCondition(visible, orWithText);

            _documentCondition = _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_Document);
            _tabItemCondition = _uia.CreateAndCondition(visible, _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_TabItem));
            _editCondition = _uia.CreateAndCondition(visible, _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_Edit));
        }

        public string GetWindowAlias(long hwnd)
        {
            if (hwnd == 0) return "w0";
            lock (_lock)
            {
                string alias;
                if (!_hwndAliases.TryGetValue(hwnd, out alias))
                {
                    alias = "w" + (_winAliasCounter++);
                    _hwndAliases[hwnd] = alias;
                }
                return alias;
            }
        }

        public UiNode GetRef(string refId)
        {
            if (string.IsNullOrWhiteSpace(refId)) return null;
            lock (_lock)
            {
                UiNode node;
                _refs.TryGetValue(refId.Trim(), out node);
                return node;
            }
        }

        public void RegisterOcrNodes(List<OcrItem> ocrItems, long hwnd)
        {
            string winAlias = GetWindowAlias(hwnd);
            lock (_lock)
            {
                var oldKeys = new List<string>();
                string scopedPrefix = winAlias + ":t";
                foreach (var k in _refs.Keys)
                {
                    if (k.StartsWith(scopedPrefix, StringComparison.OrdinalIgnoreCase) ||
                        (k.StartsWith("t", StringComparison.OrdinalIgnoreCase) && k.IndexOf(':') < 0))
                        oldKeys.Add(k);
                }
                foreach (var k in oldKeys) _refs.Remove(k);

                foreach (var item in ocrItems)
                {
                    string scopedId = winAlias + ":" + item.RefId;
                    var node = new UiNode
                    {
                        RefId = scopedId,
                        ShortRef = item.RefId,
                        Hwnd = hwnd,
                        Role = "ocr_text",
                        Name = item.Text,
                        IsEnabled = true,
                        Rect = item.Rect,
                        IsOcrOnly = true
                    };
                    _refs[scopedId] = node;
                    _refs[item.RefId] = node; // active-window alias
                    item.RefId = scopedId;
                }
            }
        }

        public UiNode RegisterFindNode(UiNode node)
        {
            lock (_lock)
            {
                if (_findCounter > 800) _findCounter = 1;
                string id = "f" + (_findCounter++);
                node.RefId = id;
                node.ShortRef = id;
                _refs[id] = node;
                return node;
            }
        }

        public UiNode RegisterVisualNode(long hwnd, string label, RectBox rect)
        {
            lock (_lock)
            {
                if (_visualCounter > 500) _visualCounter = 1;
                string shortId = "v" + (_visualCounter++);
                string scopedId = GetWindowAlias(hwnd) + ":" + shortId;
                var node = new UiNode
                {
                    RefId = scopedId,
                    ShortRef = shortId,
                    Hwnd = hwnd,
                    Role = "visual_match",
                    Name = label ?? "template",
                    IsEnabled = true,
                    Rect = rect,
                    IsVisualTemplate = true
                };
                _refs[scopedId] = node;
                _refs[shortId] = node;
                return node;
            }
        }

        /// <summary>
        /// Single-RPC batched extraction with per-window isolated refs (w1:e1 + e1 alias) and IDE/browser scope clipping!
        /// </summary>
        public List<UiNode> ExtractWindowElements(
            IntPtr hWnd,
            RectBox clipBounds,
            bool includeText = false,
            string query = null,
            string roleFilter = null,
            int maxElements = 120,
            bool updateObserveRefs = true,
            string scope = "all",
            string processName = null)
        {
            var results = new List<UiNode>();
            if (hWnd == IntPtr.Zero || !NativeWin32.IsWindow(hWnd)) return results;

            string normScope = string.IsNullOrWhiteSpace(scope) ? "all" : scope.Trim().ToLowerInvariant();
            RectBox effectiveClip = ApplyScopeClip(clipBounds, normScope, processName);

            lock (_lock)
            {
                IUIAutomationElement root;
                try { root = _uia.ElementFromHandleBuildCache(hWnd, _cacheRequest); }
                catch { return results; }
                if (root == null) return results;

                // Browser page scope super-accelerator: jump directly to Document/RootWebArea node!
                IUIAutomationElement searchRoot = root;
                if (normScope == "page")
                {
                    try
                    {
                        var doc = root.FindFirst(TreeScope.TreeScope_Subtree, _documentCondition);
                        if (doc != null) searchRoot = doc;
                    }
                    catch { }
                }

                IUIAutomationElementArray arr = null;
                try
                {
                    var cond = includeText ? _interactiveWithTextCondition : _interactiveCondition;
                    arr = searchRoot.FindAllBuildCache(TreeScope.TreeScope_Subtree, cond, _cacheRequest);
                }
                catch { return results; }

                if (arr == null || arr.Length == 0) return results;

                string qNorm = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
                string rNorm = string.IsNullOrWhiteSpace(roleFilter) ? null : roleFilter.Trim().ToLowerInvariant();
                long hwndLong = hWnd.ToInt64();
                var seenRects = new HashSet<string>();

                int count = arr.Length;
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement el = null;
                    try { el = arr.GetElement(i); } catch { continue; }
                    if (el == null) continue;

                    UiNode node = ReadCachedNode(el, hwndLong, effectiveClip, true);
                    if (node == null) continue;

                    if (string.IsNullOrWhiteSpace(node.Name) &&
                        string.IsNullOrWhiteSpace(node.Value) &&
                        string.IsNullOrWhiteSpace(node.AutomationId) &&
                        node.ControlTypeId != CT_Edit &&
                        node.ControlTypeId != CT_Document &&
                        node.ControlTypeId != CT_Slider &&
                        node.ControlTypeId != CT_CheckBox &&
                        node.ControlTypeId != CT_ComboBox)
                    {
                        continue;
                    }

                    if (rNorm != null && !RoleMatches(node.Role, rNorm)) continue;
                    if (qNorm != null && !NodeMatchesQuery(node, qNorm)) continue;

                    string rKey = (node.Rect.Left / 4) + ":" + (node.Rect.Top / 4) + ":" +
                                  (node.Rect.Width / 4) + ":" + (node.Rect.Height / 4) + ":" + node.Name;
                    if (!seenRects.Add(rKey)) continue;

                    results.Add(node);
                }

                results.Sort(delegate (UiNode a, UiNode b)
                {
                    int bandA = a.Rect.Top / 12;
                    int bandB = b.Rect.Top / 12;
                    if (bandA != bandB) return bandA.CompareTo(bandB);
                    return a.Rect.Left.CompareTo(b.Rect.Left);
                });

                if (maxElements > 0 && results.Count > maxElements)
                    results = results.GetRange(0, maxElements);

                if (updateObserveRefs)
                {
                    string winAlias = GetWindowAlias(hwndLong);
                    string scopedPrefix = winAlias + ":e";
                    var oldKeys = new List<string>();
                    foreach (var k in _refs.Keys)
                    {
                        if (k.StartsWith(scopedPrefix, StringComparison.OrdinalIgnoreCase) ||
                            (k.StartsWith("e", StringComparison.OrdinalIgnoreCase) && k.IndexOf(':') < 0))
                            oldKeys.Add(k);
                    }
                    foreach (var k in oldKeys) _refs.Remove(k);

                    for (int i = 0; i < results.Count; i++)
                    {
                        string shortId = "e" + (i + 1);
                        string scopedId = winAlias + ":" + shortId;
                        results[i].RefId = scopedId;
                        results[i].ShortRef = shortId;
                        _refs[scopedId] = results[i];
                        _refs[shortId] = results[i]; // active-window convenient alias
                    }
                }
            }
            return results;
        }

        /// <summary>
        /// Computes exact semantic UIA3 delta against previous observe of the same window (added / removed / changed)!
        /// Preserves existing wN:e* refs while assigning fresh clickable wN:d* refs to newly added elements!
        /// </summary>
        public Dictionary<string, object> ComputeSemanticDiff(long hwnd, List<UiNode> currentNodes)
        {
            var curMap = new Dictionary<string, SemanticSnapshotItem>(StringComparer.Ordinal);
            var added = new List<object>();
            var changed = new List<object>();
            var removedNames = new List<string>();
            int unchanged = 0;
            bool hasBaseline;
            string winAlias = GetWindowAlias(hwnd);
            int diffIdx = 1;

            lock (_lock)
            {
                Dictionary<string, SemanticSnapshotItem> prevMap;
                hasBaseline = _lastSnapshots.TryGetValue(hwnd, out prevMap) && prevMap != null;

                foreach (var n in currentNodes)
                {
                    string k = n.SemanticKey();
                    if (curMap.ContainsKey(k)) k = k + "#" + curMap.Count;
                    var snap = new SemanticSnapshotItem
                    {
                        Key = k,
                        Role = n.Role,
                        Name = n.Name ?? "",
                        Value = n.IsPassword ? "[REDACTED_PASSWORD]" : (n.Value ?? ""),
                        ToggleState = n.ToggleState ?? "",
                        IsSelected = n.IsSelected,
                        ExpandState = n.ExpandState ?? "",
                        IsEnabled = n.IsEnabled
                    };
                    curMap[k] = snap;

                    if (!hasBaseline) continue;

                    SemanticSnapshotItem old;
                    if (!prevMap.TryGetValue(k, out old))
                    {
                        string shortId = "d" + (diffIdx++);
                        string scopedId = winAlias + ":" + shortId;
                        n.RefId = scopedId;
                        n.ShortRef = shortId;
                        _refs[scopedId] = n;
                        _refs[shortId] = n;
                        added.Add(n.ToDict(false));
                    }
                    else
                    {
                        var diffs = new Dictionary<string, object>();
                        if (old.Value != snap.Value) diffs["value"] = new Dictionary<string, object> { { "from", old.Value }, { "to", snap.Value } };
                        if (old.ToggleState != snap.ToggleState) diffs["toggle"] = new Dictionary<string, object> { { "from", old.ToggleState }, { "to", snap.ToggleState } };
                        if (old.IsSelected != snap.IsSelected) diffs["selected"] = new Dictionary<string, object> { { "from", old.IsSelected }, { "to", snap.IsSelected } };
                        if (old.ExpandState != snap.ExpandState) diffs["expand"] = new Dictionary<string, object> { { "from", old.ExpandState }, { "to", snap.ExpandState } };
                        if (old.IsEnabled != snap.IsEnabled) diffs["enabled"] = new Dictionary<string, object> { { "from", old.IsEnabled }, { "to", snap.IsEnabled } };

                        if (diffs.Count > 0)
                        {
                            string shortId = "d" + (diffIdx++);
                            string scopedId = winAlias + ":" + shortId;
                            n.RefId = scopedId;
                            n.ShortRef = shortId;
                            _refs[scopedId] = n;
                            _refs[shortId] = n;
                            changed.Add(new Dictionary<string, object>
                            {
                                { "ref", n.RefId },
                                { "role", n.Role },
                                { "name", n.Name },
                                { "changes", diffs }
                            });
                        }
                        else unchanged++;
                    }
                }

                if (hasBaseline)
                {
                    foreach (var kv in prevMap)
                    {
                        if (!curMap.ContainsKey(kv.Key))
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Value.Name) && removedNames.Count < 30)
                                removedNames.Add(kv.Value.Role + ":" + kv.Value.Name);
                        }
                    }
                }

                _lastSnapshots[hwnd] = curMap;
            }

            if (!hasBaseline)
            {
                var allList = new List<object>(currentNodes.Count);
                foreach (var n in currentNodes) allList.Add(n.ToDict(false));
                return new Dictionary<string, object>
                {
                    { "baseline_created", true },
                    { "added_count", allList.Count },
                    { "added", allList },
                    { "changed_count", 0 },
                    { "changed", new List<object>() },
                    { "removed_count", 0 },
                    { "unchanged_count", 0 }
                };
            }

            return new Dictionary<string, object>
            {
                { "baseline_created", false },
                { "added_count", added.Count },
                { "added", added },
                { "changed_count", changed.Count },
                { "changed", changed },
                { "removed_count", removedNames.Count },
                { "removed", removedNames },
                { "unchanged_count", unchanged }
            };
        }

        public void UpdateBaselineSnapshot(long hwnd, List<UiNode> nodes)
        {
            if (hwnd == 0 || nodes == null) return;
            var map = new Dictionary<string, SemanticSnapshotItem>(StringComparer.Ordinal);
            foreach (var n in nodes)
            {
                string k = n.SemanticKey();
                if (map.ContainsKey(k)) k = k + "#" + map.Count;
                map[k] = new SemanticSnapshotItem
                {
                    Key = k,
                    Role = n.Role,
                    Name = n.Name ?? "",
                    Value = n.IsPassword ? "[REDACTED_PASSWORD]" : (n.Value ?? ""),
                    ToggleState = n.ToggleState ?? "",
                    IsSelected = n.IsSelected,
                    ExpandState = n.ExpandState ?? "",
                    IsEnabled = n.IsEnabled
                };
            }
            lock (_lock) { _lastSnapshots[hwnd] = map; }
        }

        // ==================== Specialized Dev/Browser UIA3 Fast-Paths ====================

        public List<UiNode> GetBrowserTabs(IntPtr hWnd)
        {
            var tabs = new List<UiNode>();
            if (hWnd == IntPtr.Zero || !NativeWin32.IsWindow(hWnd)) return tabs;
            RectBox wr = NativeWin32.GetVisibleWindowRect(hWnd);
            // Browser tabs always sit in the top 140px strip!
            RectBox topStrip = new RectBox(wr.Left, wr.Top, wr.Right, wr.Top + Math.Min(160, wr.Height));
            lock (_lock)
            {
                try
                {
                    var root = _uia.ElementFromHandleBuildCache(hWnd, _cacheRequest);
                    var arr = root.FindAllBuildCache(TreeScope.TreeScope_Subtree, _tabItemCondition, _cacheRequest);
                    if (arr == null) return tabs;
                    long hw = hWnd.ToInt64();
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var node = ReadCachedNode(arr.GetElement(i), hw, topStrip, true);
                        if (node != null && !string.IsNullOrWhiteSpace(node.Name))
                        {
                            RegisterFindNode(node);
                            tabs.Add(node);
                        }
                    }
                }
                catch { }
            }
            return tabs;
        }

        public string ReadBrowserAddressBar(IntPtr hWnd, out UiNode addressNode)
        {
            addressNode = null;
            if (hWnd == IntPtr.Zero || !NativeWin32.IsWindow(hWnd)) return null;
            RectBox wr = NativeWin32.GetVisibleWindowRect(hWnd);
            RectBox chromeStrip = new RectBox(wr.Left, wr.Top, wr.Right, wr.Top + Math.Min(240, wr.Height));
            lock (_lock)
            {
                try
                {
                    var root = _uia.ElementFromHandleBuildCache(hWnd, _cacheRequest);
                    var arr = root.FindAllBuildCache(TreeScope.TreeScope_Subtree, _editCondition, _cacheRequest);
                    if (arr == null) return null;
                    long hw = hWnd.ToInt64();
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var node = ReadCachedNode(arr.GetElement(i), hw, chromeStrip, true);
                        if (node == null) continue;
                        bool looksLikeOmnibox =
                            node.Name.IndexOf("地址", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            node.Name.IndexOf("Address", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            node.Name.IndexOf("搜索", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            node.Name.IndexOf("URL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            node.AutomationId.IndexOf("address", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            node.Rect.Width >= wr.Width * 0.28;
                        if (looksLikeOmnibox)
                        {
                            RegisterFindNode(node);
                            addressNode = node;
                            return node.Value ?? "";
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        public string ReadTerminalOrDocumentText(IntPtr hWnd, int maxChars = 12000)
        {
            if (hWnd == IntPtr.Zero || !NativeWin32.IsWindow(hWnd)) return null;
            lock (_lock)
            {
                try
                {
                    var root = _uia.ElementFromHandleBuildCache(hWnd, _cacheRequest);
                    var orCond = _uia.CreateOrCondition(
                        _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_Document),
                        _uia.CreatePropertyCondition(UIA_ControlTypePropertyId, CT_Edit)
                    );
                    var arr = root.FindAllBuildCache(TreeScope.TreeScope_Subtree, orCond, _cacheRequest);
                    if (arr == null || arr.Length == 0) return null;

                    string best = "";
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var el = arr.GetElement(i);
                        try
                        {
                            var tp = TryGetPattern<IUIAutomationTextPattern>(el, UIA_TextPatternId);
                            if (tp != null && tp.DocumentRange != null)
                            {
                                string txt = tp.DocumentRange.GetText(maxChars);
                                if (!string.IsNullOrEmpty(txt) && txt.Length > best.Length) best = txt;
                            }
                        }
                        catch { }
                        if (best.Length == 0)
                        {
                            try
                            {
                                var vp = TryGetPattern<IUIAutomationValuePattern>(el, UIA_ValuePatternId);
                                if (vp != null)
                                {
                                    string txt = vp.CurrentValue;
                                    if (!string.IsNullOrEmpty(txt) && txt.Length > best.Length) best = txt;
                                }
                            }
                            catch { }
                        }
                    }
                    return best;
                }
                catch { return null; }
            }
        }

        public bool FindFileDialogControls(IntPtr hWnd, out UiNode editNode, out UiNode confirmBtn)
        {
            editNode = null;
            confirmBtn = null;
            if (hWnd == IntPtr.Zero || !NativeWin32.IsWindow(hWnd)) return false;
            RectBox wr = NativeWin32.GetVisibleWindowRect(hWnd);
            var nodes = ExtractWindowElements(hWnd, wr, false, null, null, 120, false);

            // Standard Windows Open/Save dialog: Filename Edit has AutomationId="1148" (or Name containing "文件名"/"File name")
            foreach (var n in nodes)
            {
                if (n.Role == "edit")
                {
                    if (n.AutomationId == "1148" ||
                        n.Name.IndexOf("文件名", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.Name.IndexOf("File name", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        editNode = RegisterFindNode(n);
                        break;
                    }
                }
            }
            if (editNode == null)
            {
                // Fallback: lowest edit box in dialog
                foreach (var n in nodes)
                {
                    if (n.Role == "edit" && (editNode == null || n.Rect.Top > editNode.Rect.Top))
                        editNode = RegisterFindNode(n);
                }
            }

            foreach (var n in nodes)
            {
                if (n.Role == "button" || n.Role == "splitbutton")
                {
                    if (n.AutomationId == "1" ||
                        n.Name.Equals("打开(O)", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("打开", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("保存(S)", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("保存", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("选择文件夹", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("Open", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("Save", StringComparison.OrdinalIgnoreCase) ||
                        n.Name.Equals("Select Folder", StringComparison.OrdinalIgnoreCase))
                    {
                        confirmBtn = RegisterFindNode(n);
                        break;
                    }
                }
            }
            return editNode != null;
        }

        // ==================== Silent UIA3 Pattern Execution ====================

        public bool TryPatternClick(UiNode node, out string patternUsed)
        {
            patternUsed = null;
            if (node == null || node.Element == null) return false;
            lock (_lock)
            {
                try
                {
                    var inv = TryGetPattern<IUIAutomationInvokePattern>(node.Element, UIA_InvokePatternId);
                    if (inv != null) { inv.Invoke(); patternUsed = "uia_invoke"; return true; }

                    var tog = TryGetPattern<IUIAutomationTogglePattern>(node.Element, UIA_TogglePatternId);
                    if (tog != null) { tog.Toggle(); patternUsed = "uia_toggle"; return true; }

                    var sel = TryGetPattern<IUIAutomationSelectionItemPattern>(node.Element, UIA_SelectionItemPatternId);
                    if (sel != null) { sel.Select(); patternUsed = "uia_select"; return true; }

                    var exp = TryGetPattern<IUIAutomationExpandCollapsePattern>(node.Element, UIA_ExpandCollapsePatternId);
                    if (exp != null)
                    {
                        if (exp.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed) exp.Expand();
                        else exp.Collapse();
                        patternUsed = "uia_expand_collapse";
                        return true;
                    }

                    // Expanded Win32 / Qt / DirectUI / Office silent background support!
                    var leg = TryGetPattern<IUIAutomationLegacyIAccessiblePattern>(node.Element, UIA_LegacyIAccessiblePatternId);
                    if (leg != null)
                    {
                        string defAct = null;
                        try { defAct = leg.CurrentDefaultAction; } catch { }
                        if (!string.IsNullOrWhiteSpace(defAct))
                        {
                            leg.DoDefaultAction();
                            patternUsed = "uia_legacy_action";
                            return true;
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        public bool TryPatternSetValue(UiNode node, string value, out string patternUsed)
        {
            patternUsed = null;
            if (node == null || node.Element == null) return false;
            lock (_lock)
            {
                try
                {
                    var vp = TryGetPattern<IUIAutomationValuePattern>(node.Element, UIA_ValuePatternId);
                    if (vp != null && vp.CurrentIsReadOnly == 0)
                    {
                        vp.SetValue(value ?? "");
                        patternUsed = "uia_value";
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        public bool TryPatternScroll(UiNode node, string direction, int amount)
        {
            if (node == null || node.Element == null) return false;
            lock (_lock)
            {
                try
                {
                    var sp = TryGetPattern<IUIAutomationScrollPattern>(node.Element, UIA_ScrollPatternId);
                    if (sp == null) return false;

                    ScrollAmount h = ScrollAmount.ScrollAmount_NoAmount;
                    ScrollAmount v = ScrollAmount.ScrollAmount_NoAmount;
                    switch ((direction ?? "down").ToLowerInvariant())
                    {
                        case "down": v = ScrollAmount.ScrollAmount_SmallIncrement; break;
                        case "up": v = ScrollAmount.ScrollAmount_SmallDecrement; break;
                        case "right": h = ScrollAmount.ScrollAmount_SmallIncrement; break;
                        case "left": h = ScrollAmount.ScrollAmount_SmallDecrement; break;
                    }
                    int times = Math.Max(1, Math.Min(30, amount));
                    for (int i = 0; i < times; i++) sp.Scroll(h, v);
                    return true;
                }
                catch { return false; }
            }
        }

        private static RectBox ApplyScopeClip(RectBox wr, string scope, string proc)
        {
            if (wr.IsEmpty || scope == "all" || scope == "page") return wr;
            int w = wr.Width, h = wr.Height;
            switch (scope)
            {
                case "chrome":
                case "toolbar":
                    return new RectBox(wr.Left, wr.Top, wr.Right, wr.Top + Math.Min(240, Math.Max(120, h / 5)));
                case "sidebar":
                    return new RectBox(wr.Left, wr.Top, wr.Left + (int)(w * 0.30), wr.Bottom);
                case "right_panel":
                    return new RectBox(wr.Left + (int)(w * 0.65), wr.Top, wr.Right, wr.Bottom);
                case "editor":
                    return new RectBox(wr.Left + (int)(w * 0.14), wr.Top + 40, wr.Right, wr.Top + (int)(h * 0.78));
                case "terminal":
                case "panel":
                    return new RectBox(wr.Left, wr.Top + (int)(h * 0.52), wr.Right, wr.Bottom);
                default:
                    return wr;
            }
        }

        private static T TryGetPattern<T>(IUIAutomationElement el, int patternId) where T : class
        {
            try
            {
                T cached = el.GetCachedPattern(patternId) as T;
                if (cached != null) return cached;
            }
            catch { }
            try { return el.GetCurrentPattern(patternId) as T; }
            catch { return null; }
        }

        private UiNode ReadCachedNode(IUIAutomationElement el, long hwnd, RectBox clipBounds, bool enforceBounds)
        {
            try
            {
                var tr = el.CachedBoundingRectangle;
                var rect = new RectBox(tr.left, tr.top, tr.right, tr.bottom);
                if (enforceBounds)
                {
                    if (rect.Width < 3 || rect.Height < 3) return null;
                    if (!clipBounds.IsEmpty)
                    {
                        var inter = rect.Intersect(clipBounds);
                        if (inter.Width < 3 || inter.Height < 3) return null;
                        rect = inter;
                    }
                }

                int ct = el.CachedControlType;
                string name = el.CachedName ?? "";
                string autoId = el.CachedAutomationId ?? "";
                string cls = "";
                try { cls = el.CachedClassName ?? ""; } catch { }
                bool enabled = el.CachedIsEnabled != 0;
                bool focused = el.CachedHasKeyboardFocus != 0;
                bool isPassword = false;
                try { isPassword = el.CachedIsPassword != 0; } catch { }

                var pats = new List<string>(5);
                try { if (el.GetCachedPattern(UIA_InvokePatternId) != null) pats.Add("invoke"); } catch { }
                try { if (el.GetCachedPattern(UIA_ValuePatternId) != null) pats.Add("value"); } catch { }
                try { if (el.GetCachedPattern(UIA_TogglePatternId) != null) pats.Add("toggle"); } catch { }
                try { if (el.GetCachedPattern(UIA_SelectionItemPatternId) != null) pats.Add("select"); } catch { }
                try { if (el.GetCachedPattern(UIA_ExpandCollapsePatternId) != null) pats.Add("expand"); } catch { }
                try { if (el.GetCachedPattern(UIA_ScrollPatternId) != null) pats.Add("scroll"); } catch { }
                try { if (el.GetCachedPattern(UIA_LegacyIAccessiblePatternId) != null) pats.Add("legacy"); } catch { }

                string val = null;
                if (!isPassword && pats.Contains("value"))
                {
                    try
                    {
                        string vs = el.GetCachedPropertyValue(UIA_ValueValuePropertyId) as string;
                        if (!string.IsNullOrEmpty(vs)) val = vs;
                    }
                    catch { }
                }

                if (!isPassword && string.IsNullOrEmpty(val) && (ct == CT_Document || ct == CT_Edit))
                {
                    try
                    {
                        var tp = el.GetCachedPattern(UIA_TextPatternId) as IUIAutomationTextPattern;
                        if (tp != null && tp.DocumentRange != null)
                        {
                            string docText = tp.DocumentRange.GetText(500);
                            if (!string.IsNullOrEmpty(docText)) val = docText;
                        }
                    }
                    catch { }
                }

                string toggle = null;
                if (pats.Contains("toggle"))
                {
                    try
                    {
                        object to = el.GetCachedPropertyValue(UIA_ToggleToggleStatePropertyId);
                        if (to is int)
                        {
                            int ti = (int)to;
                            toggle = ti == 1 ? "on" : (ti == 0 ? "off" : "indeterminate");
                        }
                    }
                    catch { }
                }

                bool? isSelected = null;
                if (pats.Contains("select"))
                {
                    try
                    {
                        object so = el.GetCachedPropertyValue(UIA_SelectionItemIsSelectedPropertyId);
                        if (so is bool) isSelected = (bool)so;
                    }
                    catch { }
                }

                string expand = null;
                if (pats.Contains("expand"))
                {
                    try
                    {
                        object eo = el.GetCachedPropertyValue(UIA_ExpandCollapseStatePropertyId);
                        if (eo is int)
                        {
                            int ei = (int)eo;
                            if (ei == 0) expand = "collapsed";
                            else if (ei == 1) expand = "expanded";
                            else if (ei == 2) expand = "partial";
                        }
                    }
                    catch { }
                }

                return new UiNode
                {
                    Hwnd = hwnd,
                    ControlTypeId = ct,
                    Role = MapRole(ct),
                    Name = name.Trim(),
                    AutomationId = autoId.Trim(),
                    ClassName = cls,
                    Value = val,
                    ToggleState = toggle,
                    IsSelected = isSelected,
                    ExpandState = expand,
                    IsEnabled = enabled,
                    IsFocused = focused,
                    IsPassword = isPassword,
                    Rect = rect,
                    Patterns = pats,
                    Element = el
                };
            }
            catch { return null; }
        }

        public static string MapRole(int ct)
        {
            switch (ct)
            {
                case CT_Button: return "button";
                case CT_CheckBox: return "checkbox";
                case CT_ComboBox: return "combobox";
                case CT_Edit: return "edit";
                case CT_Hyperlink: return "link";
                case CT_Image: return "image";
                case CT_ListItem: return "listitem";
                case CT_List: return "list";
                case CT_Menu: return "menu";
                case CT_MenuBar: return "menubar";
                case CT_MenuItem: return "menuitem";
                case CT_ProgressBar: return "progressbar";
                case CT_RadioButton: return "radio";
                case CT_ScrollBar: return "scrollbar";
                case CT_Slider: return "slider";
                case CT_Spinner: return "spinner";
                case CT_StatusBar: return "statusbar";
                case CT_Tab: return "tab";
                case CT_TabItem: return "tabitem";
                case CT_Text: return "text";
                case CT_ToolBar: return "toolbar";
                case CT_Tree: return "tree";
                case CT_TreeItem: return "treeitem";
                case CT_Custom: return "custom";
                case CT_DataGrid: return "datagrid";
                case CT_DataItem: return "dataitem";
                case CT_Document: return "document";
                case CT_SplitButton: return "splitbutton";
                case CT_HeaderItem: return "header";
                case CT_Calendar: return "calendar";
                default: return "control_" + ct;
            }
        }

        private static bool RoleMatches(string nodeRole, string filter)
        {
            if (nodeRole.Equals(filter, StringComparison.OrdinalIgnoreCase)) return true;
            if (filter == "input" || filter == "textbox")
                return nodeRole == "edit" || nodeRole == "document" || nodeRole == "combobox";
            if (filter == "tab") return nodeRole == "tabitem" || nodeRole == "tab";
            if (filter == "menu") return nodeRole == "menuitem" || nodeRole == "menu";
            if (filter == "btn") return nodeRole == "button" || nodeRole == "splitbutton";
            return nodeRole.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool NodeMatchesQuery(UiNode node, string query)
        {
            if (query.Length >= 2 && query[0] == '/' && query[query.Length - 1] == '/')
            {
                try
                {
                    var rx = new Regex(query.Substring(1, query.Length - 2), RegexOptions.IgnoreCase);
                    return (!string.IsNullOrEmpty(node.Name) && rx.IsMatch(node.Name)) ||
                           (!string.IsNullOrEmpty(node.AutomationId) && rx.IsMatch(node.AutomationId)) ||
                           (!node.IsPassword && !string.IsNullOrEmpty(node.Value) && rx.IsMatch(node.Value));
                }
                catch { }
            }
            string qNorm = OcrEngineService.NormalizeForMatch(query);
            if (!string.IsNullOrEmpty(node.Name) &&
                (node.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                 OcrEngineService.NormalizeForMatch(node.Name).IndexOf(qNorm, StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            if (!string.IsNullOrEmpty(node.AutomationId) &&
                node.AutomationId.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!node.IsPassword && !string.IsNullOrEmpty(node.Value) &&
                node.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }
    }
}
