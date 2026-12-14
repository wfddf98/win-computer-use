---
name: win-computer-use
description: >-
  High-speed, high-accuracy Windows Computer Use workflow powered by the native x64 WinPilot v2.0 MCP engine
  (UIA3 cached tree + per-window isolated refs + semantic UI diffs + local WinRT Chinese/English OCR +
  4K micro-zoom + template matching + Chrome/Edge/Electron native CDP background WebSocket bridge +
  developer IDE/Terminal accelerators + transparent HUD overlay with Ctrl+Alt+Esc kill-switch +
  engine-level safety policy & password guard + zero-token parameterized macros). Use when the user asks to
  control, inspect, click, type in, automate, or test Windows desktop applications, browsers, developer IDEs
  (VS Code, Cursor, JetBrains, Visual Studio), terminals, dialogs, or native software on Windows.
---

# WinPilot v2.0 — Native Windows Computer Use Playbook

WinPilot v2.0 delivers faster, safer, and more accurate desktop control than macOS Codex Computer Use, with dedicated accelerators for **browsers** and **developer tools** on Windows 10/11.

## Transport Selection
1. **Primary (Preferred)**: Call the `winpilot` MCP tools directly (15 tools: `desktop_windows`, `observe`, `find`, `find_image`, `click`, `type_text`, `press_keys`, `scroll`, `mouse_action`, `wait_for`, `batch`, `app_action`, `macro`, `safety_control`, `clipboard`).
2. **CLI Fallback (if MCP isn't reloaded yet)**:
   ```powershell
   & "$env:USERPROFILE\.gemini\config\bin\winpilot\winpilot.exe" call <tool_name> '<json_args>'
   ```

Full parameter specs: [references/tool-cheatsheet.md](./references/tool-cheatsheet.md).

---

## Core Speed & Accuracy Protocol

### 1. CLI/API-First Triage
If shell/file/git tools can finish a task directly without GUI, use them. Use WinPilot strictly for GUI workflows, visual verification, interactive apps, and desktop/browser automation.

### 2. Progressive Perception & Semantic Diffs (80–95% Fewer Tokens)
1. **Window & App Classification (`~10ms`)**: Call `desktop_windows(action="list")` to get `hwnd`, `app_type` (`browser`, `vscode_ide`, `jetbrains_ide`, `terminal`, `chat`, `file_dialog`, `native`), and `window_alias` (`w1`, `w2`...).
2. **Scoped UIA3 Fast Path (`~20–140ms`, 0 image tokens)**: Call `observe(mode="fast", hwnd=...)`. For huge IDEs/browsers, pass `scope="page"|"chrome"|"sidebar"|"editor"|"terminal"|"toolbar"` to cut scan time 3x–4x.
3. **Semantic Delta After Actions**: Pass `observe="diff"` on `click`/`type_text`/`press_keys`/`batch` (or call `observe(mode="diff", hwnd=...)`) to receive **ONLY added, removed, and changed UI controls** instead of dumping 120 unchanged nodes!
4. **Per-Window Isolated Refs**: Use `w1:e5`, `w2:e3` when orchestrating multiple windows concurrently — refs from `w1` never get overwritten when observing `w2`.
5. **Visual & Unlabeled Icon Escalation**:
   - Layout needed → `observe(mode="vision", hwnd=...)` (~75KB SoM JPEG).
   - Custom canvas/WeChat/Electron → `observe(mode="hybrid", hwnd=...)` (fuses UIA3 `w1:e*` + local WinRT Chinese/English OCR `w1:t*`).
   - Tiny unlabeled icon (<24px, no text/UIA) → `observe(mode="zoom", zoom_point=[x,y], zoom_radius=160)` (native 4K 1:1 crop + 32px pixel ruler) OR `find_image(template_path=...)` (native x64 template match -> `w1:v1`).

---

## Developer Tools & Browser Super-Accelerators (`app_action`)

### Browsers (Chrome / Edge / Brave / Firefox / Electron)
1. **True Background CDP Mode (Fastest, 0 Focus Steal)**:
   - Probe `app_action(action="cdp_list")`. If a debug port (`9222`/`9223`/`9333`/`9229`) is open, use `cdp_dom`, `cdp_click`, `cdp_type` (React/Vue-safe native setter!), `cdp_navigate`, `cdp_eval` — executes in **~8–15ms completely in the background**.
2. **Zero-Config UIA3 Browser Mode (Works on ANY Normal Browser Without Debug Flags)**:
   - `app_action(action="browser_get_url")` — reads current URL silently in <15ms.
   - `app_action(action="browser_tabs")` — lists all open tabs silently in <20ms.
   - `app_action(action="browser_switch_tab", query="GitHub")` — switches tabs via silent `SelectionItemPattern`.
   - `app_action(action="browser_goto", url="https://...")` — navigates & waits for visual stability in 1 call.
   - Use `observe(mode="fast", scope="page")` to inspect webpage content without browser toolbar noise.

### Developer IDEs (VS Code / Cursor / Antigravity / Windsurf / JetBrains / Visual Studio)
- **Command Palette in 1 call**: `app_action(action="ide_command", window="Code", command="Format Document")` — automatically adapts `Ctrl+Shift+P` (VSCode family) / `Ctrl+Shift+A` (JetBrains) / `Ctrl+Q` (Visual Studio).
- **Quick Open File in 1 call**: `app_action(action="ide_open_file", window="Code", file="ActionEngine.cs")`.
- **Region Scoping**: Pass `scope="sidebar"|"editor"|"terminal"|"toolbar"` in `observe` to scan only the active pane in ~25–50ms.

### Terminals (Windows Terminal / PowerShell / CMD / Git Bash / WezTerm)
- **Exact Live Buffer Reading (0 OCR Errors!)**: Call `app_action(action="read_terminal", tail_lines=80)` — reads Windows Terminal's live buffer directly via UIA3 `TextPattern` in <20ms in the background.
- **Terminal-Safe Typing**: `type_text` automatically detects terminal processes and uses `KEYEVENTF_UNICODE` / `Ctrl+Shift+V` / `Shift+Insert` so commands **never print `^V`** or get corrupted by Chinese IME.

### Windows Open / Save File Dialogs & Full Text Extraction
- **1-Shot File Dialog**: When a Windows Open/Save dialog (`#32770`) pops up, call `app_action(action="file_dialog", path="D:\\path\\to\\file.pdf")` instead of clicking folders manually.
- **Full Window Text**: Call `app_action(action="read_window_text", hwnd=...)` to extract readable text via UIA3 `TextPattern` + OCR fallback without focusing.

---

## Batching, Background Control & Reusable Macros
- **Batch Multi-Step Flows**: Collapse 2+ predictable steps into ONE `batch(steps=[...], final_observe="diff"|"fast")` call. Set `restore_focus=true` when foreground `SendInput` is unavoidable so the user's previous active window is immediately restored.
- **Save Recurring Workflows (`macro`)**: Save repeatable multi-step GUI operations with `{{variable}}` placeholders via `macro(action="save", ...)`, then replay them in <1 second with `macro(action="run", name="...", vars={...})`.

---

## Safety, HUD & Human Coexistence
- **Transparent HUD & Global Kill-Switch**: While acting, WinPilot displays a click-through border & click-ripple (`WDA_EXCLUDEFROMCAPTURE` — invisible to screenshots/OCR). The user can press **`Ctrl+Alt+Esc`** at any moment to emergency-pause; human mouse/keyboard input triggers automatic yield (`yield_on_user_input=true`).
- **Engine Hard Guards (`policy.json`)**: Password managers, UAC/security processes, `IsPassword` fields, and destructive/payment keywords (`立即支付`, `确认转账`, `永久删除`, `delete account`, etc.) are blocked at the native engine layer. **NEVER** set `confirm_sensitive=true` without explicit user approval in chat.
- Inspect status, policy, or audit history (`audit.jsonl`) anytime via `safety_control`.
