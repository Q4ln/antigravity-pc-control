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

Use the `pc-control-desktop` MCP server tools to inspect and control the user's
Windows desktop fast, reliably, and with minimal round-trips.

## Fast-Path Rules (Prefer Deterministic Controls Over Blind Clicking)

1. **Never click the Start menu or taskbar to launch or focus apps:**
   - Launch directly with `window(action="launch", path="...", wait_for_window_ms=5000)` (working directory auto-defaults to the executable's folder).
   - Switch windows with `window(action="focus", process="..." | title_contains="...")`.
   - Discover open windows with `window(action="list")` (reports `is_elevated`, `is_protected`, and `is_remote_canvas` so you spot admin, protected, and RDP/VM windows immediately).

2. **Use Set-of-Mark (`annotate_ui=true`) + Element `ref` IDs for zero-ambiguity UI targeting:**
   - Call `take_screenshot(active_window=true, annotate_ui=true)` to get a screenshot overlaid with numbered bounding boxes AND a `ui_elements` list with short-lived `ref` leases (`"e1"`, `"e2"`, ...), or call `ui(action="inspect", process="..." | title_contains="...")` for rich control state (`ref`, `is_enabled`, `is_checked`, `is_selected`, `is_expanded`, `is_password`, `value`).
   - For large/dense windows (browsers, IDEs, complex dialogs), pass `compact: true` to `ui(action="inspect", compact=true, ...)` to get concise single-line summaries (`[e1] Button "Save" @(820,40) enabled`) and save ~75% tokens.
   - Act directly on those refs without guessing coordinates:
     - `ui(action="click", ref="e14")`
     - `ui(action="set_text", ref="e7", text="...", press_enter=true)`
     - `ui(action="toggle", ref="e9", desired_state=true)` (idempotent check/uncheck)
     - `ui(action="select", ref="e12")` (tabs, list items, radio buttons)
     - `ui(action="scroll_into_view", ref="e20")`
   - Element `ref` leases are short-lived and validated against live window/bounds; re-inspect or re-capture if the UI changes.

3. **Use Native Windows OCR (`ocr`) for games, canvas apps, PDFs, and non-UIA surfaces:**
   - `ocr(action="read", active_window=true)` — defaults to compact output (`compact=true, include_words=false`) returning line text, `center`, and `window_norm` (~70–90% fewer tokens). Pass `include_words=true` (or `compact=false`) only when per-word bounding boxes are specifically needed.
   - `ocr(action="find_text", text="Settings", active_window=true)` — locate exact/substring text coordinates (`center` and `window_norm`).
   - `ocr(action="click_text", text="Play", active_window=true)` — find and click rendered text or multi-word phrases directly.
   - `ocr(action="wait_text", text="Ready", timeout_ms=15000, active_window=true)` — wait for text to appear without blind polling.
   - `ocr(action="languages")` — check installed Windows OCR language packs (pass `language="en-US"` if needed).

4. **Replace blind `wait(...)` sleeps with smart waits:**
   - Window lifecycle: `window(action="wait", title_contains="..." | process="...", state="exists" | "active" | "closed", timeout_ms=20000, focus=true)`.
   - Control state: `ui(action="wait", name="..." | automation_id="...", state="exists" | "gone" | "enabled", timeout_ms=15000)`.
   - Rendered text: `ocr(action="wait_text", text="...", timeout_ms=15000)`.
   - Visual transitions & animations: `wait_for_change(mode="change", active_window=true)` to detect a UI update, or `wait_for_change(mode="settle", stable_ms=500, active_window=true)` to wait until loading/animations finish (supports `screenshot_after=true`).

5. **Use `clipboard` to extract or stage text cleanly:**
   - `clipboard(action="get")` reads clipboard text (default limit `max_chars=50000`) after copying with `hotkey(["ctrl", "c"])`.
   - `clipboard(action="set", text="...")` / `clipboard(action="clear")` stages or clears clipboard content safely.
   - For fast typing of long strings/paths without losing the user's clipboard, use `type_text(text="...", paste=true)`.

6. **Keep the user's workflow undisrupted (`background: true` & `restore_cursor: true`):**
   - Pass `background: true` on `ui(click | set_text | select | toggle)` to invoke UIA patterns (with `PostMessage` fallback) without stealing focus or moving the cursor, or on `mouse_click` / `type_text` / `key_press` / `ocr(click_text)` with a `window` selector.
   - When foreground clicking while the user is actively working on their PC, pass `restore_cursor: true` on `mouse_click`, `ui(action="click")`, `ocr(action="click_text")`, or `run_actions` so the pointer returns to its original position right after clicking.
   - Foreground clicks flash a brief click-through highlight ring by default (`highlight: true`; disable per call with `highlight: false` or globally via `PC_CONTROL_HIGHLIGHT=0`).
   - If a custom-rendered app ignores background messages, inform the user before falling back to foreground focus.

7. **Batch multi-step workflows with `run_actions`:**
   - Combine steps (`launch`, `focus`, `window`, `wait_window`, `click`, `move`, `drag`, `scroll`, `ui_click`, `ui_set_text`, `ui_select`, `ui_toggle`, `ui_scroll`, `ui_wait`, `ocr_find`, `ocr_click`, `ocr_wait`, `wait_for_change`, `clipboard`, `type`, `key`, `hotkey`, `wait`) in one call with optional `restore_cursor: true`, `screenshot_after: true` (and `screenshot_options: { annotate_ui: true }`).

8. **Scope screenshots to the target window:**
   - Pass `active_window: true` or `window: { process: "..." }` to `take_screenshot` / `ocr` / `wait_for_change`. This keeps text crisp and anchors `normalized: true` (`0..1000`) coordinates to live window bounds even if the window moves.

## Remote Desktop (RDP) & VM Viewer Tips

- Remote display apps (`mstsc`, `msrdc`, `vmconnect`, `vmware`, `VirtualBoxVM`, `vncviewer`, `rustdesk`, `parsec`, `anydesk`, `teamviewer`) are flagged `is_remote_canvas: true` in `window(list)` and emit a hint in `ui(inspect)`. UI Automation only sees the local viewer frame, not controls inside the remote desktop.
- **Skip `ui` for remote contents:** Focus the viewer with `window(action="focus", process="mstsc")`, then use `ocr(..., client_area=true)` for remote text/buttons and `take_screenshot(window={process:"mstsc"}, client_area=true, grid=true)` (overlays a `0..1000` normalized grid) + `mouse_click(..., normalized=true, client_area=true)` for unlabeled icons.
- **Typing into RDP/VMs:** Use normal `type_text` on Windows-to-Windows RDP, `type_text(mode="scancode")` (or `scancode=true`) for `xrdp`/Linux/VM consoles and remote login screens that drop Unicode `SendInput`, or `type_text(paste=true)` (auto-waits 300 ms before restoring your clipboard on remote-canvas apps; override with `paste_restore_delay_ms`).
- **Keep viewer in foreground & use default `BitBlt`:** Avoid `background: true` and `use_print_window: true` on `mstsc`.

## Games & DirectInput Tips

- Fullscreen/DirectInput games often ignore Win32 absolute mouse moves: use keyboard navigation (`key_press` with default `hold_ms=30`), `scancode: true` for DirectInput-only games, or `mouse_move(relative=true, x=dx, y=dy)` for relative pointer/camera movement.
- Use `ocr(action="click_text" | "wait_text")` for game menus, launchers, and HUD labels that do not expose Windows UI Automation trees.

## Core Loop: Observe -> Act -> Verify

1. **Observe**: Start with `window(action="list")`, `take_screenshot(active_window=true, annotate_ui=true)`, `ui(action="inspect", compact=true)`, or `ocr(action="read", active_window=true)`. Never click blind.
2. **Act**: Target elements via `ui(ref="e14")` when exposed in UIA, `ocr(action="click_text")` for non-UIA text, or `mouse_click(..., normalized=true)` for visual regions. Chain deterministic sequences in `run_actions`.
3. **Verify**: Use `ui(action="wait")`, `window(action="wait")`, `ocr(action="wait_text")`, `wait_for_change(mode="settle")`, or `screenshot_after: true` to confirm state before continuing.

## Safety & Failsafe Guidelines

- **Global kill switch (`Ctrl+Shift+F12`) & user failsafe**: Pressing `Ctrl+Shift+F12` globally interrupts any in-flight wait, typing loop, drag, or `run_actions` macro and releases held modifier keys/mouse buttons (`aborted_by_user: true`). In `run_actions` and `mouse_drag`, moving the cursor to the top-left corner (`<= +2 px`) or manually overriding cursor position (>120 px) also aborts immediately. If either triggers, stop immediately and check with the user before taking further input actions.
- **Hard protected-app policy (`is_protected: true`)**: Password managers (`KeePassXC`, `1Password`, `Bitwarden`, etc.) and OS security/UAC prompts (`CredentialUIBroker`, `consent`, `LogonUI`) are flagged `is_protected: true` in `window(list)` / `get_screen_info` and blocked by default on input and capture tools. **Never** pass `allow_protected: true` unless the user explicitly asks and grants permission to interact with that specific protected app.
- **Password redaction & sensitive prompts**: `ui(action="inspect")` flags password fields (`is_password: true`) and automatically redacts their `value` to `"[REDACTED]"`. Never type passwords or secrets unless explicitly provided and requested by the user, and pause for the user on login prompts, CAPTCHAs, or Windows UAC dialogs.
- **Confirm before high-impact actions**: Ask the user before deleting files, emptying the Recycle Bin, submitting forms/payments, sending emails or messages, modifying system/security settings, or shutting down/restarting.
- **Elevated windows (UIPI)**: Windows blocks synthetic input from a standard (non-admin) process into elevated windows (`is_elevated: true`). If `SendInput` fails or a target window is elevated, inform the user instead of retrying in a loop.
