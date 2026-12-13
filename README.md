# PC Control Plugin for Antigravity (v1.2.0)

A fast, zero-dependency native Windows Antigravity plugin with a bundled Flash
**`pc-operator`** subagent and a local 16-tool MCP server (`pc-control-desktop`)
for window management, `CacheRequest`-accelerated Windows UI Automation with
element refs and auto-fallback, Set-of-Mark annotated screenshots with fast and
delta-crop presets, cached native Windows OCR, single-turn act+observe feedback,
smart `StretchBlt` screen-diff waits, clipboard access, background
non-focus-stealing automation, resilient batch macros, global emergency kill
switch, visual click highlights, protected-app guardrails, and RDP/VM control.

## What's New in v1.2.0

- **Bundled `pc-operator` Subagent (Flash)**: Ships [`agents/pc-operator.md`](agents/pc-operator.md) running on Flash with crisp operating instructions baked in — delegate multi-step GUI clicking, app navigation, OCR, and visual verification loops for sub-second responsiveness without bloating your main conversation with intermediate screenshots.
- **Single-Turn Act + Observe & Automatic Visual Delta**: Foreground actions (`mouse_click`, `ui`, `ocr(click_text)`, `type_text`, `key_press`, `hotkey`) automatically compute a ~2 ms `StretchBlt` thumbnail + foreground delta (`visual_changed`, `diff_pct`, `active_window_changed`, `track_change: true` default), and `observe_after` (`"screenshot"` | `"annotated"` | `"ocr"` | `"ui"` + `observe_settle_ms`) settles and returns the updated observation in the exact same tool response.
- **5–15× Faster UI Automation (`CacheRequest`, `root_ref`, `diff_only`, `auto_fallback`)**: `ui(action="inspect")` batches cross-process property and pattern queries using UIA `CacheRequest`, supports subtree inspection (`root_ref: "e12"`), incremental UI diffs (`diff_only: true`), and one-shot `auto_fallback: true` (automatically falling back to compact OCR + a `fast` screenshot on RDP/VM/game/non-UIA windows).
- **Cached Native Windows OCR (`OcrEngine` Cache + `AsBuffer` + Pre-Warming)**: Caches WinRT `OcrEngine` instances per language and `AvailableRecognizerLanguages`, pre-warms asynchronously on server startup, feeds pixel buffers via zero-extra-copy `WindowsRuntimeBufferExtensions.AsBuffer`, supports optional `max_width` downscaling (default `0` native for crisp small UI text; opt-in downscale rescales coordinates back to exact original pixels), and adds a 300 ms dirty-hash cache on unchanged targets.
- **Fast Screenshot Pipeline & `StretchBlt` Thumbnails**: Adds `preset` (`"fast"` 960px JPEG q65, `"balanced"` default 1280px JPEG q80, `"hq"` native PNG), `grayscale: true`, `changed_only: true` dirty-bbox cropping, parallel capture + UIA for `annotate_ui: true`, zero-escape base64 JSON framing, cached JPEG encoder, and direct Win32 `StretchBlt` 64×36 thumbnails (eliminating ~11 MB full-frame allocations per diff poll).
- **Resilient `run_actions` Batching (`optional`, `retry_ms`, `ui_after`/`ocr_after`)**: Mark dismissible popups or optional steps with `"optional": true` (`skipped_optional: true` on miss instead of aborting), add `"retry_ms"` adaptive retries on UI/OCR steps, and end batches with `settle_before_observe_ms` + `ui_after: true`, `ocr_after: true`, or `screenshot_after: true`.
- **Low-Level Latency Speedups**: Fast clicks (`mouse_click(fast=true)`), batched Unicode `SendInput` (up to 64 chars per call), 5-second PID/elevation cache, skipped redundant focus sleeps when already foreground, and adaptive polling (`30 -> 60 -> 120 ms`) across wait loops.

## Key Features

- **Bundled `pc-operator` Subagent (`agents/pc-operator.md`)**: Dedicated Flash desktop operator keeping multi-step screenshots isolated from the main chat.
- **Global OS Kill-Switch Hotkey (`Ctrl+Shift+F12`)**: Immediately cancels any in-flight wait, typing loop, drag, or macro (`aborted_by_user: true`) and releases any held modifier keys or mouse buttons so nothing ever stays stuck.
- **Hard Protected-App Guardrail**: Blocks automated input and screen/OCR capture on sensitive apps by default — including password managers (`KeePassXC`, `KeePass`, `1Password`, `Bitwarden`, `Dashlane`, `LastPass`, `Enpass`, `NordPass`, `ProtonPass`, `RoboForm`, `Authy`, `WinAuth`) and OS security/UAC prompts (`CredentialUIBroker`, `consent`, `LogonUI`). Customize via `PC_CONTROL_PROTECTED_APPS` / `PC_CONTROL_ALLOW_APPS` or explicitly override per call with `allow_protected: true` when permitted by the user.
- **Compact Output Mode (Token Savings)**: `ocr(action="read")` defaults to `compact: true, include_words: false` (~70–90% fewer tokens), and `ui(action="inspect", compact=true)` condenses dense UI trees into single-line summaries (plus `diff_only: true` and `root_ref` for minimal deltas).
- **Visual Click Highlight & Cursor Restore**: Foreground clicks display a non-focus-stealing, click-through visual ripple (`highlight: true` default; blue = left, amber = right, purple = middle; disable globally with `PC_CONTROL_HIGHLIGHT=0`). Pass `restore_cursor: true` on click actions to return the cursor to its original position right after clicking.
- **Set-of-Mark Annotated Screenshots + Element `ref` Leases**: `take_screenshot(annotate_ui=true)` runs capture and UIA in parallel, overlays numbered bounding boxes on interactive controls, and returns short-lived `ref` IDs (`"e1"`, `"e2"`, ...) usable directly in `ui(ref="e14")`.
- **Rich Windows UI Automation**: `ui` supports `inspect` (`CacheRequest`, `compact`, `auto_fallback`, `root_ref`, `diff_only`), `click`, `set_text`, `select`, `toggle` (idempotent `desired_state`), `scroll_into_view`, and `wait` (`exists`/`gone`/`enabled`), reporting `is_enabled`, `is_checked`, `is_selected`, `is_expanded`, `is_password`, and automatic `"[REDACTED]"` masking of password values.
- **Native Windows OCR (`ocr`)**: Built-in WinRT `Windows.Media.Ocr` engine (`read`, `find_text`, `click_text`, `wait_text`, `languages`) with cached engines, zero-copy `AsBuffer`, `max_width` downscaling, and 300 ms dirty-hash caching — zero external installs.
- **Smart Screen-Diff Waits (`wait_for_change`)**: Fast `StretchBlt` 64×36 grayscale thumbnail diffing (`mode: "change"` or `mode: "settle"`) with adaptive polling to replace blind sleeps.
- **Dedicated `clipboard` Tool**: Safe retry-backed `get`, `set`, and `clear` actions.
- **Background Mode (`background: true`)**: Non-focus-stealing automation via UIA patterns and Win32 `PostMessage` on `ui`, `mouse_click`, `type_text`, `key_press`, and `ocr(click_text)`.
- **Remote Desktop (RDP) & VM Canvas Support**: Dedicated tooling for `mstsc`, `vmconnect`, VMware, VirtualBox, VNC, RustDesk, Parsec, and similar viewers — hardware scancode typing (`type_text(mode="scancode")` via `VkKeyScanEx` for `xrdp`/VM consoles/login screens), auto-extended RDP clipboard paste restore delay (`paste_restore_delay_ms`, auto `300 ms`), inner `client_area: true` cropping, a `0..1000` coordinate grid overlay (`take_screenshot(grid=true)`), `is_remote_canvas` hints, and automatic `ui(inspect, auto_fallback=true)` fallback.
- **User Failsafe (`failsafe: true` default)**: `run_actions` and `mouse_drag` immediately abort (`aborted_by_user: true`) and release held inputs if the user moves the cursor to the top-left corner or overrides cursor position (>120 px).

## Requirements

- Windows 10 / 11 (64-bit)
- Antigravity
- No Python, Node.js, or external packages required (uses built-in Windows .NET Framework 4.x and WinRT `Windows.Media.Ocr`)

## Installation

### Option 1: Single-File Installer (Easiest — Recommended)

Download [**`pc-control-v1.2.0-installer.exe`**](https://github.com/Q4ln/antigravity-pc-control/releases/tag/v1.2.0) from the [v1.2.0 GitHub Release](https://github.com/Q4ln/antigravity-pc-control/releases/tag/v1.2.0) (or [latest release](https://github.com/Q4ln/antigravity-pc-control/releases/latest)) and double-click it (or run from PowerShell/Terminal):

```powershell
.\pc-control-v1.2.0-installer.exe
```

Useful installer flags:
- Compile `bin\pc-control-mcp.exe` locally from the embedded C# sources (`src\PcControlMcp.cs` + `src\OcrEngine.cs` + `src\SafetyOverlay.cs`) instead of extracting the prebuilt binary:
  ```powershell
  .\pc-control-v1.2.0-installer.exe --rebuild
  ```
- Install to a custom directory or run silently without waiting for a keypress:
  ```powershell
  .\pc-control-v1.2.0-installer.exe --target "C:\path\to\pc-control" --quiet
  ```
- Uninstall later:
  ```powershell
  .\pc-control-v1.2.0-installer.exe --uninstall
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

### Option 3: ZIP Archive (`pc-control-v1.2.0.zip`)

1. Download [**`pc-control-v1.2.0.zip`**](https://github.com/Q4ln/antigravity-pc-control/releases/tag/v1.2.0) from the [v1.2.0 GitHub Release](https://github.com/Q4ln/antigravity-pc-control/releases/tag/v1.2.0) and extract it.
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

Copy the plugin directory contents (`plugin.json`, `mcp_config.json`, `README.md`, `build.ps1`, `agents\`, `assets\`, `bin\`, `skills\`, `src\`) into:

```text
%USERPROFILE%\.gemini\config\plugins\pc-control
```

Antigravity automatically discovers and enables plugins placed in that directory (no restart required; if upgrading a running version, toggle the plugin off/on in Customizations or restart the MCP server).

## Included Tools (`pc-control-desktop` — 16 Tools)

| Tool | Description |
| :--- | :--- |
| `window` | Manage apps and windows directly: `list` (5s PID/elevation cache), `launch` (auto working dir + interruptible wait), `focus` (skips sleep if already active), `wait` (`exists`/`active`/`closed` with adaptive polling), `close`, `minimize`, `maximize`, `restore`, `move_resize`. Supports `observe_after` (`screenshot`/`annotated`/`ocr`/`ui` + `observe_settle_ms`), reports `is_elevated`/`is_protected`/`is_remote_canvas`, and enforces `allow_protected`. |
| `ui` | `CacheRequest`-accelerated Windows UI Automation: `inspect` (BFS traversal with `ref` IDs, `compact: true`, `root_ref` subtree walk, `diff_only: true` incremental delta, `auto_fallback: true` to compact OCR + `fast` screenshot on non-UIA/RDP/game windows, rich control states with redacted passwords), `click` (`restore_cursor`/`highlight`), `set_text`, `select`, `toggle` (`desired_state`), `scroll_into_view`, and `wait` (`exists`/`gone`/`enabled`). Actions support `track_change` (default `true`), `observe_after`, `background: true`, and `allow_protected`. |
| `ocr` | Cached native Windows 10/11 WinRT OCR (`AsBuffer` zero-copy + background warm-up + 300 ms dirty-hash cache + opt-in `max_width` downscaling, default `0` native): `read` (defaults to `compact: true, include_words: false`), `find_text`, `click_text` (`background`, `restore_cursor`, `highlight`, `track_change`, `observe_after`), `wait_text` (adaptive polling), and `languages`. Scopes to `active_window`, `window` (`client_area: true`), `region`, or `monitor`. |
| `wait_for_change` | Direct Win32 `StretchBlt` 64×36 grayscale screen-diff polling with adaptive cadence (`30 -> 60 -> 120 ms`): wait for visual updates (`mode: "change"`) or wait for loading/animations to finish (`mode: "settle"` for `stable_ms`) with optional `client_area: true`, kill-switch support, protected-app checks, and `screenshot_after: true`. |
| `clipboard` | Read (`get` with configurable `max_chars`), write (`set`), or clear (`clear`) Windows clipboard text with transient-lock retry handling. |
| `run_actions` | Execute multi-step desktop sequences (`launch`, `focus`, `window`, `wait_window`, `click`, `move`, `drag`, `scroll`, `ui_click`, `ui_set_text`, `ui_select`, `ui_toggle`, `ui_scroll`, `ui_wait`, `ocr_find`, `ocr_click`, `ocr_wait`, `wait_for_change`, `clipboard`, `type`, `key`, `hotkey`, `wait`) in one call with per-step `optional: true` and `retry_ms`, `failsafe: true`, `Ctrl+Shift+F12` kill-switch support, inheritable `restore_cursor`/`highlight`/`allow_protected`, `settle_before_observe_ms`, and end-of-batch `screenshot_after: true`, `ui_after: true`, or `ocr_after: true`. |
| `get_screen_info` | Lists monitors (bounds, primary flag, DPI scale), virtual screen bounds, cursor position, active foreground window (`is_elevated`, `is_protected`, `is_remote_canvas`), `kill_switch_hotkey`, active `protected_apps` list, and optionally all visible windows. |
| `take_screenshot` | Captures primary monitor, a specific monitor, all monitors, a pixel region, or a specific/`active_window` (`client_area: true`) with `preset` (`"fast"`/`"balanced"`/`"hq"`), `grayscale: true`, `changed_only: true` dirty-bbox crop, parallel `annotate_ui: true` (Set-of-Mark numbered boxes + `ref` leases), `grid: true` (`0..1000` overlay), zero-escape base64 framing, `wait_ms`, cursor overlay, `PrintWindow` fallback, protected-app checks, and disk save. |
| `mouse_move` | Moves the mouse cursor using physical pixels, `0..1000` normalized coordinates (screen, live window, or `client_area: true`), or `relative: true` deltas for DirectInput games. |
| `mouse_click` | Left, right, or middle click (`single`, `double`, `triple`, `down`, `up`) with `fast: true` low-latency timing, automatic `track_change` delta, `observe_after`, optional `window` targeting/auto-focus, `client_area: true`, `background: true`, `restore_cursor: true`, `highlight: true` (default), `allow_protected`, and `wait_after_ms`. |
| `mouse_drag` | Smoothly drags from `(start_x, start_y)` to `(end_x, end_y)` with configurable duration, steps, `client_area: true`, `allow_protected`, `Ctrl+Shift+F12` kill switch, and `failsafe: true` emergency abort support. |
| `mouse_scroll` | Scrolls vertically (`delta_y`: positive = up, negative = down) and horizontally (`delta_x`) with optional `client_area: true` and protected-app (`allow_protected`) checks. |
| `type_text` | Types text via `mode="unicode"` (batched 64-char `SendInput` bursts when `interval_ms=0`), `mode="scancode"` (`VkKeyScanEx` hardware scan codes for `xrdp`/VM consoles/login screens), `mode="paste"` (instant Ctrl+V with auto-RDP `paste_restore_delay_ms`), or `background: true` `PostMessage` with `clear_first`, `press_enter`, `track_change`, `observe_after`, kill-switch interruption, and `allow_protected`. |
| `key_press` | Presses, holds, or releases a single named key with configurable `hold_ms` (default 30 ms for 60 FPS games), DirectInput `scancode: true` mode, `track_change`, `observe_after`, `allow_protected`, and optional `background: true` `PostMessage` targeting. |
| `hotkey` | Presses key combinations like `["ctrl", "c"]`, `["alt", "tab"]`, or `"alt+f4"` with optional `window` focus, `track_change`, `observe_after`, `allow_protected`, and `scancode` mode. |
| `wait` | Interruptible pause between actions (0–60,000 ms, cancels immediately on `Ctrl+Shift+F12`). Prefer `window(action="wait")`, `ui(action="wait")`, `ocr(action="wait_text")`, or `wait_for_change` over blind sleeps. |

## Architecture & Building from Source

- `agents/pc-operator.md` — Bundled Flash subagent with baked-in fast-path instructions for sub-second multi-step GUI operation without filling the main chat with intermediate screenshots.
- `src/PcControlMcp.cs` — Self-contained 64-bit .NET Framework C# MCP stdio server (`v1.2.0`) using Win32 `SendInput`, `PostMessage`, `BitBlt`/`StretchBlt`/`PrintWindow`, `DwmGetWindowAttribute`, `UIAutomationClient` (`CacheRequest`, subtree `root_ref`, `diff_only`, `auto_fallback`), parallel Set-of-Mark GDI+ rendering, fast/delta-crop screenshots, act+observe feedback, resilient `run_actions`, failsafe monitoring, and Per-Monitor V2 DPI awareness.
- `src/OcrEngine.cs` — Zero-dependency native Windows 10/11 OCR wrapper over built-in WinRT `Windows.Media.Ocr.OcrEngine` with thread-safe engine/language caching, background `WarmUpAsync()`, zero-copy `WindowsRuntimeBufferExtensions.AsBuffer`, and fast `maxWidth` downscaling with accurate coordinate rescaling.
- `src/SafetyOverlay.cs` — Global `Ctrl+Shift+F12` kill-switch listener (`RegisterHotKey` + stuck-key/button release), click-through alpha-blended visual click highlight overlay (`UpdateLayeredWindow`), and configurable protected-app denylist (`ProtectedApps`).
- `bin/pc-control-mcp.exe` — Compiled native 64-bit executable (zero Python/Node.js/NuGet dependencies).
- `build.ps1` — Recompiles `src\PcControlMcp.cs`, `src\OcrEngine.cs`, and `src\SafetyOverlay.cs`, self-tests, and safely swaps `bin/pc-control-mcp.exe` using Windows' built-in 64-bit `csc.exe`:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1"
```

- `installer/build-release.ps1` — Packages `dist/pc-control-v1.2.0.zip`, `dist/pc-control-v1.2.0-installer.exe`, and `.sha256` checksums from the repository root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\installer\build-release.ps1"
```

## Notes, Performance Tips & Safety

- **Performance tip — Disable Windows Animation Effects**: Turning off **Windows Settings -> Accessibility -> Visual effects -> Animation effects** removes window/menu fade delays so `observe_settle_ms` and `wait_for_change(mode="settle")` complete nearly instantaneously.
- **Local only**: Runs strictly as a local stdio MCP process on your PC; no network port is opened.
- **Toggle anytime**: Enable or disable this plugin live from the Antigravity Customizations page.
- **Global kill switch (`Ctrl+Shift+F12`)**: Immediately aborts any running wait, typing loop, drag, or `run_actions` macro and releases any held modifier keys or mouse buttons.
- **User failsafe**: Enabled by default (`failsafe: true`) in `run_actions` and `mouse_drag`. Slam the mouse cursor into the top-left corner of your desktop or pull the mouse away manually (>120 px) to abort immediately and release held inputs.
- **Protected-app guard**: Password managers (`KeePassXC`, `KeePass`, `1Password`, `Bitwarden`, `Dashlane`, `LastPass`, `Enpass`, `NordPass`, `ProtonPass`, `RoboForm`, `Authy`, `WinAuth`) and OS security prompts (`CredentialUIBroker`, `consent`, `LogonUI`) are blocked by default unless explicitly permitted (`allow_protected: true`). Configure extra blocked process names with `PC_CONTROL_PROTECTED_APPS` (comma-separated, or `none` to clear defaults) and exemptions with `PC_CONTROL_ALLOW_APPS`.
- **Visual click highlight**: Enabled by default on foreground clicks (`highlight: true`) via a click-through, non-activating overlay. Set `PC_CONTROL_HIGHLIGHT=0` (or `false`/`off`) to disable globally, or pass `highlight: false` per call.
- **Password redaction**: UI Automation inspection detects password inputs (`is_password: true`) and replaces their text value with `"[REDACTED]"`.
- **Windows OCR language packs**: Native OCR uses the OCR language packs already installed in Windows (inspectable with `ocr(action="languages")`). Additional languages can be added in Windows Settings -> Time & language -> Language & region.
- **Windows UIPI**: Standard (non-admin) processes cannot send input to elevated ("Run as Administrator") windows or UAC prompts by Windows security design.
