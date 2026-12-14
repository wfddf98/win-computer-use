# WinPilot v2.0 Tool Cheatsheet (15 Native x64 Tools)

All coordinates are physical virtual-desktop pixels (`PER_MONITOR_AWARE_V2`, 0px DPI drift on 4K/175%/multi-monitor rigs) unless `coord_space="image"` is passed.

| Tool | Primary Role | Key Parameters |
|---|---|---|
| `desktop_windows` | Monitor/window inventory (`app_type`, `window_alias`) & window lifecycle | `action`: `list`\|`focus`\|`minimize`\|`maximize`\|`restore`\|`close`\|`move_resize`\|`launch`; `filter`, `hwnd`, `target`, `rect` |
| `observe` | Multi-layer perception (works on occluded background windows) | `mode`: `fast`\|`diff`\|`vision`\|`hybrid`\|`ocr`\|`screenshot`\|`zoom`; `scope`: `all`\|`page`\|`chrome`\|`toolbar`\|`sidebar`\|`editor`\|`terminal`\|`panel`; `zoom_point`, `zoom_radius`, `query`, `role`, `annotate`, `grid` |
| `find` | Fast UIA3 + WinRT OCR fallback locator (`f1..fN`) | `query` (substring or `/regex/`), `role`, `scope`, `hwnd`/`window`, `use_ocr` |
| `find_image` | Native x64 coarse-to-fine template matcher for unlabeled icons (`w1:v1`) | `action`: `match`\|`capture_template`; `template_path`, `threshold` (0.86), `region`, `save_path` |
| `click` | 3-tier click (silent UIA3 Invoke/Toggle/Select/Expand/LegacyIAccessible → diff verify → SendInput) | `ref` (`w1:e5`/`e5`/`f1`/`w1:t2`/`w1:v1`) \| `text` \| `x`,`y`; `mode` (`auto`\|`background`\|`input`), `button`, `restore_cursor`, `restore_focus`, `confirm_sensitive`, `observe` (`none`\|`diff`\|`fast`\|`vision`) |
| `type_text` | IME-immune + terminal-safe Unicode/paste/ValuePattern input + password guard | `value`, target (`ref`/`target_text`/`x`,`y`), `clear`, `submit`, `method` (`auto`\|`unicode`\|`paste`\|`value`), `mode`, `restore_focus`, `confirm_sensitive`, `observe` |
| `press_keys` | Hardware or background shortcuts & sequences | `keys` (string or array), `repeat`, `delay_ms`, `mode`, `restore_focus`, `observe` |
| `scroll` | Silent UIA ScrollPattern or wheel | `direction` (`down`\|`up`\|`left`\|`right`), `amount`, `ref`/`x`/`y`, `mode`, `observe` |
| `mouse_action` | Move, hover, smooth interpolated drag-and-drop, button down/up | `action` (`move`\|`hover`\|`drag`\|`down`\|`up`), `ref`/`x`/`y`, `to_ref`/`to_text`/`to_x`/`to_y`, `duration_ms` |
| `wait_for` | Native event polling loop | `window_appear` \| `element` \| `text` \| `change` \| `stable` \| `delay_ms`; `gone`, `timeout_ms`, `observe` |
| `batch` | Atomic multi-step sequence + flash-restore focus + single final observe | `steps` (`[{op, ...}]`), `hwnd`/`window`, `restore_cursor`, `restore_focus`, `stop_on_error`, `final_observe` (`diff`\|`fast`\|`vision`\|`none`) |
| `app_action` | **Dev IDE / Browser / Terminal / Dialog accelerators** | **CDP**: `cdp_list`, `cdp_dom`, `cdp_click`, `cdp_type`, `cdp_navigate`, `cdp_eval`; **Browser UIA**: `browser_get_url`, `browser_tabs`, `browser_switch_tab`, `browser_goto`; **IDE**: `ide_command`, `ide_open_file`; **Terminal/System**: `read_terminal`, `file_dialog`, `read_window_text` |
| `macro` | Zero-token parameterized workflow macros (`{{var}}`) | `action`: `list`\|`get`\|`save`\|`run`\|`delete`; `name`, `steps`, `vars`, `window` |
| `safety_control` | Emergency pause/resume (`Ctrl+Alt+Esc`), HUD toggle, policy.json & audit.jsonl | `action`: `status`\|`pause`\|`resume`\|`toggle_hud`\|`get_policy`\|`set_policy`\|`recent_audit`; `policy`, `enabled`, `limit` |
| `clipboard` | Native Unicode clipboard (<2ms) | `action`: `get`\|`set`\|`clear`; `text` |
