# WinPilot v2.0 (`win-computer-use`)

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows)](https://github.com/wfddf98/win-computer-use)
[![Runtime](https://img.shields.io/badge/Dependencies-Zero%20(.NET%204.8%20Built--in)-2ea44f)](https://github.com/wfddf98/win-computer-use)
[![Protocol](https://img.shields.io/badge/Protocol-MCP%20(stdio)-8A2BE2)](https://modelcontextprotocol.io/)
[![License](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

> **原生 x64 Windows Computer Use MCP 引擎 + 伴随 Agent Skill**  
> 专为 Windows 10/11 打造的高速、高精度、低 Token 桌面与开发工具自动化引擎 —— 零 Python/Node 运行时依赖，直接使用系统自带 `.NET Framework 4.8` 编译为 ~190 KB 原生二进制，覆盖桌面应用、浏览器、IDE、终端与系统文件对话框。

---

## 核心特性（v2.0）

- **零外部依赖原生 x64 编译**：基于 Windows 内置 `csc.exe`（.NET 4.8）约 2 秒完成编译；无需安装 Python、Node.js、pip、npm、OpenCV 或额外 OCR 模型。
- **UIA3 缓存语义树 + 并行感知**：基于 `CUIAutomation8` / `IUIAutomation6`（`FindAllBuildCache`）与超时防卡死保护，并采用 `Task.Run` 并行采集 UIA / 截图 / OCR，常规窗口感知仅需 ~20–140 ms。
- **按窗口隔离的引用与语义 Diff（省 80%–95% Token）**：
  - 多窗口引用隔离（`w1:e5`、`w2:e3`），并发切换窗口不互相覆盖。
  - 操作后开启 `observe="diff"`，只返回新增、移除或状态变化的控件增量。
- **多层级视觉与中文/英文 OCR**：
  - 支持后台 `PrintWindow` 遮挡抓取（不打扰前台操作）。
  - 融合 Windows 原生 WinRT 中英文 OCR（`mode="hybrid"`）。
  - **4K 1:1 局部微距放大**（`mode="zoom"`，带 32px 像素标尺）与无 OpenCV 原生粗到精 RGB 模板匹配（`find_image`），精准定位无标签小图标。
- **浏览器 / 开发 IDE / 终端超级加速器（`app_action`）**：
  - **浏览器（Chrome / Edge / Brave / Firefox / Electron）**：支持原生 `ClientWebSocket` CDP 后台无焦点操控，以及免调试端口的 UIA3 URL/标签页静默读取与切换。
  - **开发 IDE（VS Code / Cursor / Antigravity / Windsurf / JetBrains / Visual Studio）**：单次调用触发命令面板（`ide_command`）、快速打开文件（`ide_open_file`），支持 `sidebar`/`editor`/`terminal`/`toolbar` 区域裁剪扫描。
  - **终端（Windows Terminal / PowerShell / CMD / Git Bash）**：UIA3 `TextPattern` 零误识别直读终端实时输出（`read_terminal`），输入文本自动适配终端防中文输入法乱码与 `^V` 错打。
  - **系统文件对话框 & 零 Token 宏**：一步完成 Windows 打开/保存对话框路径填入（`file_dialog`），支持参数化 `{{variable}}` 工作流录制与秒级回放（`macro`）。
- **引擎级安全护栏与人机共存**：
  - **透明穿透 HUD 叠层**（`WDA_EXCLUDEFROMCAPTURE`）：人类可见高亮边框与点击涟漪，截图和 OCR 完全不可见。
  - **全局急停热键 `Ctrl+Alt+Esc`** + 人类键鼠操作自动让权（`yield_on_user_input`）。
  - **安全熔断策略（`policy.json`）**：硬拦截密码管理器/UAC/系统安全进程、`IsPassword` 密码框与支付/转账/永久删除等高危关键词；默认不落盘临时截图，审计日志 `audit.jsonl` 超 5 MB 自动轮转（磁盘封顶约 10 MB）。

---

## AI 一键本地部署与调用提示词

如果你正在使用 **Antigravity、Claude Code、Cursor、Windsurf、Cline、Codex CLI** 等具备命令行与文件编辑能力的 AI 编程助手，直接复制下面的提示词发给它，即可自动完成本地部署、配置与自检。

### 1. AI 一键本地部署提示词（推荐直接复制）

```text
请帮我在当前 Windows 电脑上部署并接入开源项目 WinPilot v2.0（win-computer-use），仓库地址：
https://github.com/wfddf98/win-computer-use

请按以下步骤执行并在完成后向我汇报结果：
1. 获取源码：
   - 如果本机已安装 git，将仓库克隆到本地合适目录（例如 `%USERPROFILE%\tools\win-computer-use`）；
   - 如果未安装 git，使用 PowerShell 下载仓库 ZIP（https://github.com/wfddf98/win-computer-use/archive/refs/heads/main.zip）并解压到该目录。
2. 编译并全局安装：
   - 运行：`powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -InstallGlobal`
   - 确认生成了 `%USERPROFILE%\.gemini\config\bin\winpilot\winpilot.exe` 和 `Interop.UIAutomationClient.dll`，以及伴随 Skill `%USERPROFILE%\.gemini\config\skills\win-computer-use\SKILL.md`。
3. 配置本地 MCP Server（注意保留我原有的其他 MCP 配置，不要覆盖）：
   - 检测我当前使用的 AI 客户端对应的 MCP 配置文件（如 Antigravity 的 `%USERPROFILE%\.gemini\config\mcp_config.json`，或 Cursor / Claude Desktop / Windsurf 的 MCP 配置），在 `mcpServers` 中合并加入：
     "winpilot": {
       "command": "<展开为真实的绝对路径>\\winpilot.exe",
       "args": ["serve"]
     }
   - 如果我的客户端使用不同的 Skills 目录，也请顺便把仓库里的 `skill/` 目录同步复制一份过去。
4. 本地验证：
   - 执行 `winpilot.exe version` 和 `winpilot.exe call desktop_windows '{"action":"list"}'`（必要时跑一次 `winpilot.exe benchmark`），验证 DPI 感知、窗口枚举和本地 WinRT OCR 均正常工作。
5. 完成后告诉我：安装路径、修改的配置文件路径、自检结果，以及是否需要重启/重载 MCP 客户端使其生效。
```

### 2. AI 本地日常调用提示词示例

部署完成并重载 MCP 后，你可以直接这样指挥 AI 调用 WinPilot 操作本地电脑：

- **查看/操控桌面软件**：
  > 「使用 `winpilot`（参考 `win-computer-use` skill）帮我打开 Steam，切到下载管理页，查看哪些游戏有待更新的项目，不要替我点击卸载或删除。」
- **操作已登录的外部浏览器**：
  > 「用 `winpilot` 切换到我外部打开的 Edge 浏览器，优先用 `app_action` 和 `observe(mode="fast", scope="page")` 查看当前打开的标签页内容并帮我整理成清单。」
- **结合 IDE / 终端排障**：
  > 「用 `winpilot` 的 `read_terminal` 读取当前 Windows Terminal 里最后 80 行报错输出，帮我定位原因并给出修复方案。」
- **安全边界与随时接管**：
  > 「执行过程中涉及密码框、支付、提交订单、删除文件等操作时必须停下来向我确认；执行期间我随时可按 `Ctrl+Alt+Esc` 紧急暂停。」

---

## 手动快速部署

### 环境要求
- **操作系统**：Windows 10 / Windows 11（x64）
- **编译环境**：系统自带 `.NET Framework 4.8`（`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`），无需额外安装 SDK

### 1. 获取源码并编译安装

```powershell
# 方式 A：使用 Git 克隆
git clone https://github.com/wfddf98/win-computer-use.git
cd win-computer-use

# 一键生成 UIA3 Interop、编译 x64 原生程序并全局安装二进制与 Skill
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -InstallGlobal
```

> 若只需要在当前目录编译（不复制到用户全局目录），去掉 `-InstallGlobal` 即可；编译产物位于 `./bin/winpilot.exe`。

### 2. 配置 MCP 客户端

将以下配置合并到你的 MCP 客户端配置文件中（将 `<YOUR_USERNAME>` 替换为你的 Windows 用户名）：

- **Antigravity**：`%USERPROFILE%\.gemini\config\mcp_config.json`
- **Claude Desktop**：`%APPDATA%\Claude\claude_desktop_config.json`
- **Cursor**：`%USERPROFILE%\.cursor\mcp.json`
- **Windsurf**：`%USERPROFILE%\.codeium\windsurf\mcp_config.json`

```json
{
  "mcpServers": {
    "winpilot": {
      "command": "C:\\Users\\<YOUR_USERNAME>\\.gemini\\config\\bin\\winpilot\\winpilot.exe",
      "args": ["serve"]
    }
  }
}
```

### 3. 验证运行与 CLI 直接调试

除了作为 MCP `stdio` 服务运行，你也可以在 PowerShell 中直接调用测试：

```powershell
$bin = "$env:USERPROFILE\.gemini\config\bin\winpilot\winpilot.exe"

# 查看版本
& $bin version

# 枚举所有显示器与顶层窗口
& $bin call desktop_windows '{"action":"list"}'

# 运行实时性能与能力基准测试（UIA / Diff / Vision / Hybrid OCR / CDP）
& $bin benchmark
```

---

## 15 个原生 MCP 工具一览

完整参数速查请见 [skill/references/tool-cheatsheet.md](skill/references/tool-cheatsheet.md) 与 [skill/SKILL.md](skill/SKILL.md)。

| 工具名 | 主要职责 |
|---|---|
| `desktop_windows` | 显示器与顶层窗口清单（自动识别 `browser`/`vscode_ide`/`jetbrains_ide`/`terminal`/`chat`/`file_dialog`/`native`）、启动与窗口管理 |
| `observe` | 多层级窗口感知：`fast`（UIA3）/ `diff`（语义增量）/ `vision`（SoM 截图）/ `hybrid`（UIA3+OCR）/ `ocr` / `screenshot` / `zoom`（4K 微距） |
| `find` | 快速 UIA3 + WinRT OCR 混合定位控件（支持子串或 `/regex/`） |
| `find_image` | 原生 x64 粗到精模板匹配，定位无标签图标与自定义画布控件 |
| `click` | 3 级精准点击（静默 UIA 模式优先 → 视觉 Diff 验证 → SendInput 回退，支持恢复光标与焦点） |
| `type_text` | 抗中文输入法干扰、终端安全输入（不误打 `^V`），自带密码框硬拦截 |
| `press_keys` | 单次或连续组合快捷键（如 `ctrl+s`、`["ctrl+a","ctrl+c"]`） |
| `scroll` | 静默 UIA `ScrollPattern` 或鼠标滚轮滚动 |
| `mouse_action` | 移动、悬停、平滑插值拖拽、按下/释放 |
| `wait_for` | 原生事件轮询等待（窗口出现/消失、控件、文字、画面变化或画面稳定） |
| `batch` | 多步原子批处理 + 闪回焦点 + 单次最终 `diff`/`fast` 观察 |
| `app_action` | 浏览器 CDP / UIA 加速、IDE 命令面板与快速开文件、终端直读缓冲区、系统文件对话框一步填入、窗口全文提取 |
| `macro` | 零 Token 参数化工作流宏的保存、查询、回放与删除 |
| `safety_control` | 紧急暂停/恢复（`Ctrl+Alt+Esc`）、HUD 开关、读写安全策略 `policy.json` 与查看审计记录 |
| `clipboard` | 原生 Unicode 剪贴板读写（<2 ms） |

---

## 项目结构

```text
win-computer-use/
├── build.ps1                         # 一键生成 UIA3 Interop、编译 x64 二进制并全局安装
├── README.md                         # 项目文档与 AI 一键部署提示词
├── LICENSE                           # MIT 开源协议
├── .gitignore
├── skill/                            # 伴随 Agent Skill（供 AI 学习最佳实践协议）
│   ├── SKILL.md
│   └── references/
│       └── tool-cheatsheet.md
└── src/                              # 原生 C# (.NET 4.8) 引擎源码
    ├── Program.cs                    # 入口（serve / call / benchmark / version）
    ├── McpServer.cs                  # JSON-RPC 2.0 MCP stdio 服务端与 15 工具 Schema
    ├── ActionEngine.cs               # 核心调度、点击/输入/滚动/批处理/等待执行器
    ├── UiaEngine.cs                  # UIA3 缓存树、增量 Diff、窗口隔离引用管理
    ├── ScreenEngine.cs               # DPI 感知截屏、PrintWindow 后台捕获、SoM 标注与 4K 微距
    ├── OcrEngineService.cs           # Windows 本地 WinRT 中英文 OCR 封装
    ├── TemplateMatcher.cs            # 无依赖原生 x64 模板匹配器
    ├── DevAppBridge.cs               # 浏览器 CDP WebSocket / UIA、IDE、终端与文件框加速器
    ├── HudOverlay.cs                 # WDA_EXCLUDEFROMCAPTURE 透明 HUD 与 Ctrl+Alt+Esc 急停
    ├── SafetyPolicy.cs               # 安全黑/白名单、敏感词熔断、人机让权与轮转审计日志
    ├── MacroEngine.cs                # 参数化宏存储与执行引擎
    ├── NativeWin32.cs                # Win32 / DPI / SendInput / DWM P/Invoke 封装
    └── Json.cs                       # 零依赖轻量 JSON 序列化/反序列化器
```

---

## 运行时目录、安全机制与磁盘占用

- **全局二进制**：`%USERPROFILE%\.gemini\config\bin\winpilot\winpilot.exe`
- **伴随 Skill**：`%USERPROFILE%\.gemini\config\skills\win-computer-use\SKILL.md`
- **安全策略**：`%USERPROFILE%\.gemini\config\winpilot\policy.json`（默认拦截常见密码管理器、`regedit`、`mmc`、UAC 提权窗口及支付/删除类高危操作；除非明确授权，切勿开启 `confirm_sensitive=true`）
- **审计日志**：`%USERPROFILE%\.gemini\config\winpilot\audit.jsonl`
  - 仅在执行写操作（启动/切换窗口、点击、输入、快捷键）时追加约 200 字节纯文本记录，不含截图。
  - 文件超过 **5 MB** 时自动轮转为 `audit.jsonl.old` 并覆盖更早备份，长期运行磁盘占用封顶约 **10 MB**，且不产生临时截图垃圾文件。
- **已保存宏**：`%USERPROFILE%\.gemini\config\winpilot\macros.json`

---

## License

本项目采用 [MIT License](LICENSE) 开源。
