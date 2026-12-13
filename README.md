# PC Control Plugin for Antigravity (v1.0.0)

A native Windows Antigravity plugin that exposes local window management,
Windows UI Automation with short-lived element refs, Set-of-Mark annotated
screenshots, native Windows OCR, smart screen-diff waits, clipboard access,
background non-focus-stealing automation, batch action macros with a user
failsafe, screen capture, mouse, keyboard, and hotkey control through a
zero-dependency MCP server (`pc-control-desktop`).

## Key Features

- **Set-of-Mark Annotated Screenshots + Element `ref` Leases**: `take_screenshot(annotate_ui=true)` overlays crisp numbered bounding boxes on interactive controls and returns `ref` IDs (`"e1"`, `"e2"`, ...) usable directly in `ui(ref="e14")`.
- **Rich Windows UI Automation**: `ui` supports `inspect`, `click`, `set_text`, `select`, `toggle` (with idempotent `desired_state`), `scroll_into_view`, and `wait` (`exists`/`gone`/`enabled`), reporting `is_enabled`, `is_checked`, `is_selected`, `is_expanded`, `is_password`, and automatic `"[REDACTED]"` masking of password values.
- **Native Windows OCR (`ocr`)**: Built-in WinRT `Windows.Media.Ocr` engine (`read`, `find_text`, `click_text`, `wait_text`, `languages`) with zero external installs — ideal for games, canvas/custom-drawn apps, and PDFs.
- **Smart Screen-Diff Waits (`wait_for_change`)**: Fast grayscale thumbnail diffing (`mode: "change"` or `mode: "settle"`) to replace blind sleeps.
- **Dedicated `clipboard` Tool**: Safe retry-backed `get`, `set`, and `clear` actions.
- **Background Mode (`background: true`)**: Non-focus-stealing automation via UIA patterns and Win32 `PostMessage` on `ui`, `mouse_click`, `type_text`, `key_press`, and `ocr(click_text)`.
- **User Failsafe (`failsafe: true` default)**: `run_actions` and `mouse_drag` immediately abort (`aborted_by_user: true`) if the user moves the cursor to the top-left corner or overrides cursor position (>120 px).

## Requirements

- Windows 10 / 11 (64-bit)
- Antigravity
- No Python, Node.js, or external packages required (uses built-in Windows .NET Framework 4.x and WinRT `Windows.Media.Ocr`)

## Installation

### Option 1: Single-File Installer (Easiest — Recommended)

Download [**`pc-control-v1.0.0-installer.exe`**](https://github.com/Q4ln/antigravity-pc-control/releases/latest) from the [latest GitHub Release](https://github.com/Q4ln/antigravity-pc-control/releases/latest) and double-click it (or run from PowerShell/Terminal):

```powershell
.\pc-control-v1.0.0-installer.exe
```

Useful installer flags:
- Compile `bin\pc-control-mcp.exe` locally from the embedded C# sources (`src\PcControlMcp.cs` + `src\OcrEngine.cs`) instead of extracting the prebuilt binary:
  ```powershell
  .\pc-control-v1.0.0-installer.exe --rebuild
  ```
- Install to a custom directory or run silently without waiting for a keypress:
  ```powershell
  .\pc-control-v1.0.0-installer.exe --target "C:\path\to\pc-control" --quiet
  ```
- Uninstall later:
  ```powershell
  .\pc-control-v1.0.0-installer.exe --uninstall
  ```

### Option 2: Antigravity CLI (`agy`)

Install directly from GitHub:

```powershell
agy plugin install https://github.com/Q4ln/antigravity-pc-control
```

Or install from a local clone or extracted folder:

```powershell
agy plugin install .\pc-control
```

### Option 3: ZIP Archive (`pc-control-v1.0.0.zip`)

1. Download [**`pc-control-v1.0.0.zip`**](https://github.com/Q4ln/antigravity-pc-control/releases/latest) from the [latest GitHub Release](https://github.com/Q4ln/antigravity-pc-control/releases/latest) and extract it.
2. Double-click **`install.bat`** (or run in PowerShell):
   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
   ```
   - Compile fresh from source on your own machine:
     ```powershell
     powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Rebuild
     ```
   - Uninstall later:
     ```powershell
     powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
     ```

### Option 4: Manual Install

Copy the plugin directory contents (`plugin.json`, `mcp_config.json`, `README.md`, `build.ps1`, `assets\`, `bin\`, `skills\`, `src\`) into:

```text
%USERPROFILE%\.gemini\config\plugins\pc-control
```

Antigravity automatically discovers and enables plugins placed in that directory (no restart required; if upgrading a running version, toggle the plugin off/on in Customizations or restart the MCP server).

## Included Tools (`pc-control-desktop` — 16 Tools)

| Tool | Description |
| :--- | :--- |
| `window` | Manage apps and windows directly: `list`, `launch` (auto working dir + optional wait), `focus`, `wait` (`exists`/`active`/`closed`), `close`, `minimize`, `maximize`, `restore`, `move_resize`. Reports `is_elevated` for UIPI awareness. |
| `ui` | Native Windows UI Automation: `inspect` (BFS traversal with `ref` IDs, rich state `is_enabled`/`is_checked`/`is_selected`/`is_expanded`/`is_password` with redacted password values), `click`, `set_text`, `select`, `toggle` (optional idempotent `desired_state`), `scroll_into_view`, and `wait` (`exists`/`gone`/`enabled`). Accepts `ref` (`"e14"`) or selector + optional `background: true`. |
| `ocr` | Built-in Windows 10/11 WinRT OCR: `read`, `find_text`, `click_text` (supports `background: true`), `wait_text`, and `languages`. Scopes to `active_window`, `window`, `region`, or `monitor` and returns physical bounds, `center`, and `window_norm` for non-UIA surfaces (games, canvas apps, PDFs). |
| `wait_for_change` | Fast 64×36 grayscale screen-diff polling: wait for visual updates (`mode: "change"`) or wait for loading/animations to finish (`mode: "settle"` for `stable_ms`) with optional `screenshot_after: true`. |
| `clipboard` | Read (`get` with configurable `max_chars`), write (`set`), or clear (`clear`) Windows clipboard text with transient-lock retry handling. |
| `run_actions` | Execute multi-step desktop sequences (`launch`, `focus`, `window`, `wait_window`, `click`, `move`, `drag`, `scroll`, `ui_click`, `ui_set_text`, `ui_select`, `ui_toggle`, `ui_scroll`, `ui_wait`, `ocr_find`, `ocr_click`, `ocr_wait`, `wait_for_change`, `clipboard`, `type`, `key`, `hotkey`, `wait`) in one call with `failsafe: true` (default) and optional `screenshot_after: true` (including `annotate_ui: true`). |
| `get_screen_info` | Lists monitors (bounds, primary flag, DPI scale), virtual screen bounds, cursor position, active foreground window (with `is_elevated`), and optionally all visible windows. |
| `take_screenshot` | Captures primary monitor, a specific monitor, all monitors, a pixel region, or a specific/`active_window` as JPEG/PNG with optional `annotate_ui: true` (Set-of-Mark numbered boxes + `ui_elements` with `ref` leases), `wait_ms`, cursor overlay, `PrintWindow` fallback, and disk save. |
| `mouse_move` | Moves the mouse cursor using physical pixels, `0..1000` normalized coordinates (screen or live window bounds), or `relative: true` deltas for DirectInput games. |
| `mouse_click` | Left, right, or middle click (`single`, `double`, `triple`, `down`, `up`) with optional `window` targeting/auto-focus, `background: true` (`PostMessage`), and `wait_after_ms`. |
| `mouse_drag` | Smoothly drags from `(start_x, start_y)` to `(end_x, end_y)` with configurable duration, steps, and `failsafe: true` emergency abort support. |
| `mouse_scroll` | Scrolls vertically (`delta_y`: positive = up, negative = down) and horizontally (`delta_x`). |
| `type_text` | Types Unicode text (`KEYEVENTF_UNICODE`), pastes instantly (`paste: true`, preserving prior clipboard text), or sends `background: true` `PostMessage` characters with `clear_first`, `press_enter`, and optional `window` targeting. |
| `key_press` | Presses, holds, or releases a single named key with configurable `hold_ms` (default 30 ms for 60 FPS games), DirectInput `scancode: true` mode, and optional `background: true` `PostMessage` targeting. |
| `hotkey` | Presses key combinations like `["ctrl", "c"]`, `["alt", "tab"]`, or `"alt+f4"` with optional `window` focus and `scancode` mode. |
| `wait` | Pauses between actions (0–60,000 ms). Prefer `window(action="wait")`, `ui(action="wait")`, `ocr(action="wait_text")`, or `wait_for_change` over blind sleeps. |

## Architecture & Building from Source

- `src/PcControlMcp.cs` — Self-contained 64-bit .NET Framework C# MCP stdio server using Win32 `SendInput`, `PostMessage`, `BitBlt`/`PrintWindow`, `DwmGetWindowAttribute`, `UIAutomationClient`, Set-of-Mark GDI+ rendering, element ref cache, screen-diff polling, failsafe monitoring, and Per-Monitor V2 DPI awareness.
- `src/OcrEngine.cs` — Zero-dependency native Windows 10/11 OCR wrapper over built-in WinRT `Windows.Media.Ocr.OcrEngine` (compiled directly against Windows' built-in `WinMetadata`).
- `bin/pc-control-mcp.exe` — Compiled native 64-bit executable (zero Python/Node.js/NuGet dependencies).
- `build.ps1` — Recompiles `src\PcControlMcp.cs` and `src\OcrEngine.cs`, self-tests, and safely swaps `bin/pc-control-mcp.exe` using Windows' built-in 64-bit `csc.exe`:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1"
```

- `installer/build-release.ps1` — Packages `dist/pc-control-v1.0.0.zip`, `dist/pc-control-v1.0.0-installer.exe`, and `.sha256` checksums from the repository root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\installer\build-release.ps1"
```

## Notes & Safety

- **Local only**: Runs strictly as a local stdio MCP process on your PC; no network port is opened.
- **Toggle anytime**: Enable or disable this plugin live from the Antigravity Customizations page.
- **User failsafe**: Enabled by default (`failsafe: true`) in `run_actions` and `mouse_drag`. Slam the mouse cursor into the top-left corner of your desktop or pull the mouse away manually (>120 px) to abort immediately.
- **Password redaction**: UI Automation inspection detects password inputs (`is_password: true`) and replaces their text value with `"[REDACTED]"`.
- **Windows OCR language packs**: Native OCR uses the OCR language packs already installed in Windows (inspectable with `ocr(action="languages")`). Additional languages can be added in Windows Settings -> Time & language -> Language & region.
- **Windows UIPI**: Standard (non-admin) processes cannot send input to elevated ("Run as Administrator") windows or UAC prompts by Windows security design.
