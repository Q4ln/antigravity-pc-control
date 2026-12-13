---
name: pc-control
description: >-
  Use this skill whenever the user asks to view their Windows desktop screen,
  launch or focus desktop apps, inspect/click/toggle UI controls, read or click
  screen text via OCR, wait for visual changes, access the clipboard, automate
  windows in the background, drag, scroll, type text, or press keyboard
  shortcuts/hotkeys via the pc-control-desktop MCP tools.
---

# Windows PC Control Workflow

Use the `pc-control-desktop` MCP server tools (and the bundled `pc-operator` subagent) to inspect and control the user's Windows desktop fast, reliably, and with minimal round-trips.

## Fast-Path Rules (v1.2.0 Sub-Second Workflows)

1. **Delegate multi-step GUI loops to the bundled `pc-operator` subagent:**
   - For multi-step desktop navigation, clicking sequences, OCR searches, or visual verification loops, delegate to the bundled **`pc-operator`** subagent (`agents/pc-operator.md`). It runs on **Flash** with isolated screenshot context and baked-in operating instructions, keeping your main conversation fast and uncluttered while returning a concise final summary.
   - Handle single quick checks (e.g. one screenshot, `window(list)`, or `clipboard(get)`) directly if delegation overhead isn't needed.

2. **Never click the Start menu or taskbar to launch or focus apps:**
   - Launch directly with `window(action="launch", path="...", wait_for_window_ms=5000)` (working directory auto-defaults to the executable's folder).
   - Switch windows with `window(action="focus", process="..." | title_contains="...")` (already-focused windows skip redundant settle sleeps).
   - Discover open windows with `window(action="list")` (reports `is_elevated`, `is_protected`, and `is_remote_canvas` using a fast 5s PID cache).

3. **Use one-shot perception (`auto_fallback: true`), scoped UIA (`root_ref`/`diff_only`), and Set-of-Mark refs:**
   - Call `ui(action="inspect", compact=true, auto_fallback=true, ...)` for single-call perception: UIA walks are batched with `CacheRequest` (5–15× faster) and capped at <=800 ms; if the target is a remote/game canvas or yields 0 elements, it automatically falls back in the same response to compact OCR + a `fast` screenshot (`fallback: "ocr+screenshot"`).
   - Use `root_ref: "e12"` on `ui(action="inspect")` to inspect only a specific subtree, and `diff_only: true` to return only `added`, `changed`, and `removed` controls since the prior inspect on that HWND.
   - Or call `take_screenshot(active_window=true, preset="fast", annotate_ui=true)` (runs screen capture + UIA walk in parallel) to get numbered bounding boxes + `ui_elements` with short-lived `ref` leases (`"e1"`, `"e2"`, ...).
   - Act directly on refs without guessing coordinates:
     - `ui(action="click", ref="e14")`
     - `ui(action="set_text", ref="e7", text="...", press_enter=true)`
     - `ui(action="toggle", ref="e9", desired_state=true)` (idempotent check/uncheck)
     - `ui(action="select", ref="e12")` (tabs, list items, radio buttons)
     - `ui(action="scroll_into_view", ref="e20")`
   - Element `ref` leases are short-lived and validated against live window/bounds; re-inspect or re-capture if the UI changes.

4. **Eliminate verification turns with `observe_after` and automatic `visual_changed` deltas:**
   - Foreground `mouse_click`, `ui` (`click`/`set_text`/`select`/`toggle`), `ocr(click_text)`, `type_text`, `key_press`, and `hotkey` automatically compute a ~2 ms `StretchBlt` thumbnail + foreground delta (`track_change: true` default), returning `visual_changed`, `diff_pct`, and `active_window_changed` (plus updated `active_window` when changed).
   - Pass `observe_after: "screenshot" | "annotated" | "ocr" | "ui"` (with optional `observe_settle_ms`, default 180 ms) on those tools and on `window` (`focus`/`launch`/`minimize`/`maximize`/`restore`/`move_resize`) to settle and return the updated observation in the exact same tool call.

5. **Batch multi-step workflows cleanly with `run_actions` (`optional`, `retry_ms`, `ui_after`/`ocr_after`):**
   - Combine steps (`launch`, `focus`, `window`, `wait_window`, `click`, `move`, `drag`, `scroll`, `ui_click`, `ui_set_text`, `ui_select`, `ui_toggle`, `ui_scroll`, `ui_wait`, `ocr_find`, `ocr_click`, `ocr_wait`, `wait_for_change`, `clipboard`, `type`, `key`, `hotkey`, `wait`) in one call.
   - Add `"optional": true` on steps that might not appear (cookie banners, optional dialogs): on error, the step records `skipped_optional: true, ok: true` and the batch continues.
   - Add `"retry_ms"` (0–15000) on `ui_click`, `ui_set_text`, `ui_select`, `ui_toggle`, `ocr_click`, and `ocr_find` steps for built-in adaptive retry.
   - End a batch with `settle_before_observe_ms` plus `ui_after: true`, `ocr_after: true`, or `screenshot_after: true` (with `screenshot_options: { preset: "fast", annotate_ui: true }`).

6. **Keep screenshots & OCR lean and fast:**
   - Scope captures to `active_window: true` or `window: { process: "..." }`.
   - Use `preset: "fast"` (`960px` JPEG q65) for interactive loops, `"balanced"` (default `1280px` JPEG q80) for detail, and `"hq"` (native PNG) only when pixel-exact fidelity is needed.
   - Pass `changed_only: true` on repeated captures of the same window/region to crop tightly to only the changed bounding box (keeps coordinates accurate via updated `region`), and `grayscale: true` for dense text.
   - `ocr(action="read", active_window=true)` uses cached WinRT `OcrEngine` + zero-copy `AsBuffer`, runs at native resolution by default (`max_width: 0`, opt-in downscale for 4K/large-font surfaces) with `compact: true, include_words: false`, and reuses a 300 ms dirty-hash cache on unchanged targets. Use `ocr(action="find_text" | "click_text" | "wait_text" | "languages")` for games, canvas apps, PDFs, and non-UIA surfaces.
   - Pass `fast: true` on `mouse_click` for low-latency clicks (5 ms settle + 8 ms hold).

7. **Replace blind `wait(...)` sleeps with adaptive smart waits:**
   - Window lifecycle: `window(action="wait", title_contains="..." | process="...", state="exists" | "active" | "closed", timeout_ms=20000, focus=true)`.
   - Control state: `ui(action="wait", name="..." | automation_id="...", state="exists" | "gone" | "enabled", timeout_ms=15000)`.
   - Rendered text: `ocr(action="wait_text", text="...", timeout_ms=15000)`.
   - Visual transitions & animations: `wait_for_change(mode="change" | "settle", stable_ms=500, active_window=true, screenshot_after=true)`.
   - **Responsiveness tip:** Turning off Windows **Settings -> Accessibility -> Visual effects -> Animation effects** removes fade/slide delays so `observe_settle_ms` and `wait_for_change(mode="settle")` complete nearly instantaneously.

8. **Use `clipboard` and non-disruptive modes (`background: true`, `restore_cursor: true`):**
   - `clipboard(action="get" | "set" | "clear")` safely reads/stages clipboard text; `type_text(text="...", paste=true)` pastes long strings without losing the user's clipboard (Unicode typing with `interval_ms=0` is also batched in 64-char `SendInput` bursts).
   - Pass `background: true` on `ui(click | set_text | select | toggle)` or on `mouse_click` / `type_text` / `key_press` / `ocr(click_text)` with a `window` selector to automate without stealing focus.
   - Pass `restore_cursor: true` on foreground clicks so the pointer returns right after clicking. Foreground clicks flash a click-through ripple by default (`highlight: true`; disable via `highlight: false` or `PC_CONTROL_HIGHLIGHT=0`).
   - If a custom-rendered app ignores background messages, inform the user before falling back to foreground focus.

## Remote Desktop (RDP) & VM Viewer Tips

- Remote display apps (`mstsc`, `msrdc`, `vmconnect`, `vmware`, `VirtualBoxVM`, `vncviewer`, `rustdesk`, `parsec`, `anydesk`, `teamviewer`) are flagged `is_remote_canvas: true` in `window(list)` and automatically trigger OCR+screenshot fallback when using `ui(action="inspect", auto_fallback=true)`.
- Focus the viewer with `window(action="focus", process="mstsc")`, then use `ocr(..., client_area=true)` for remote text/buttons and `take_screenshot(window={process:"mstsc"}, client_area=true, preset="fast", grid=true)` + `mouse_click(..., normalized=true, client_area=true)` for unlabeled icons.
- Use normal `type_text` on Windows-to-Windows RDP, `type_text(mode="scancode")` (or `scancode=true`) for `xrdp`/Linux/VM consoles and login screens that drop Unicode `SendInput`, or `type_text(paste=true)` (auto-waits 300 ms before restoring your clipboard on remote-canvas apps; override with `paste_restore_delay_ms`).
- Keep the viewer in the foreground and use default `BitBlt` (avoid `background: true` and `use_print_window: true` on `mstsc`).

## Games & DirectInput Tips

- Fullscreen/DirectInput games often ignore Win32 absolute mouse moves: use keyboard navigation (`key_press` with default `hold_ms=30`), `scancode: true` for DirectInput-only games, or `mouse_move(relative=true, x=dx, y=dy)` for relative pointer/camera movement.
- Use `ocr(action="click_text" | "wait_text")` for game menus, launchers, and HUD labels that do not expose Windows UI Automation trees.

## Core Loop: Observe -> Batch Act+Observe -> Verify

1. **Observe**: Start with `window(action="list")` or `ui(action="inspect", compact=true, auto_fallback=true)` (or `take_screenshot(active_window=true, preset="fast", annotate_ui=true)`). Never click blind.
2. **Act + Observe**: Chain multi-step work in `run_actions` (`optional: true`, `retry_ms`, `ui_after`/`ocr_after`/`screenshot_after`) or delegate multi-step GUI loops to `pc-operator`. For single actions, use `observe_after` or check the automatic `visual_changed`/`active_window_changed` delta.
3. **Verify**: Confirm final state via `observe_after`, `ui(action="inspect", diff_only=true)`, `ui(action="wait")`, `ocr(action="wait_text")`, or `wait_for_change(mode="settle")`.

## Safety & Failsafe Guidelines

- **Global kill switch (`Ctrl+Shift+F12`) & user failsafe**: Pressing `Ctrl+Shift+F12` globally interrupts any in-flight wait, typing loop, drag, or `run_actions` macro and releases held modifier keys/mouse buttons (`aborted_by_user: true`). In `run_actions` and `mouse_drag`, moving the cursor to the top-left corner (`<= +2 px`) or manually overriding cursor position (>120 px) also aborts immediately. If either triggers, stop immediately and check with the user before taking further input actions.
- **Hard protected-app policy (`is_protected: true`)**: Password managers (`KeePassXC`, `1Password`, `Bitwarden`, etc.) and OS security/UAC prompts (`CredentialUIBroker`, `consent`, `LogonUI`) are flagged `is_protected: true` in `window(list)` / `get_screen_info` and blocked by default on input and capture tools. **Never** pass `allow_protected: true` unless the user explicitly asks and grants permission to interact with that specific protected app.
- **Password redaction & sensitive prompts**: `ui(action="inspect")` flags password fields (`is_password: true`) and automatically redacts their `value` to `"[REDACTED]"`. Never type passwords or secrets unless explicitly provided and requested by the user, and pause for the user on login prompts, CAPTCHAs, or Windows UAC dialogs.
- **Confirm before high-impact actions**: Ask the user before deleting files, emptying the Recycle Bin, submitting forms/payments, sending emails or messages, modifying system/security settings, or shutting down/restarting.
- **Elevated windows (UIPI)**: Windows blocks synthetic input from a standard (non-admin) process into elevated windows (`is_elevated: true`). If `SendInput` fails or a target window is elevated, inform the user instead of retrying in a loop.
