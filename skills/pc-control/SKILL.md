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
   - Discover open windows with `window(action="list")` (reports `is_elevated` so you spot UIPI/admin windows immediately).

2. **Use Set-of-Mark (`annotate_ui=true`) + Element `ref` IDs for zero-ambiguity UI targeting:**
   - Call `take_screenshot(active_window=true, annotate_ui=true)` to get a screenshot overlaid with numbered bounding boxes AND a `ui_elements` list with short-lived `ref` leases (`"e1"`, `"e2"`, ...), or call `ui(action="inspect", process="..." | title_contains="...")` for rich control state (`ref`, `is_enabled`, `is_checked`, `is_selected`, `is_expanded`, `is_password`, `value`).
   - Act directly on those refs without guessing coordinates:
     - `ui(action="click", ref="e14")`
     - `ui(action="set_text", ref="e7", text="...", press_enter=true)`
     - `ui(action="toggle", ref="e9", desired_state=true)` (idempotent check/uncheck)
     - `ui(action="select", ref="e12")` (tabs, list items, radio buttons)
     - `ui(action="scroll_into_view", ref="e20")`
   - Element `ref` leases are short-lived and validated against live window/bounds; re-inspect or re-capture if the UI changes.

3. **Use Native Windows OCR (`ocr`) for games, canvas apps, PDFs, and non-UIA surfaces:**
   - `ocr(action="read", active_window=true)` — extract all visible text with bounding boxes.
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

6. **Use `background: true` when the user wants to keep using their mouse/keyboard:**
   - Pass `background: true` on `ui(click | set_text | select | toggle)` to invoke UIA patterns (with `PostMessage` fallback) without stealing focus or moving the cursor.
   - Pass `background: true` alongside a `window` selector on `mouse_click`, `type_text`, or `key_press` to deliver `PostMessage` input directly to the target window in the background.
   - If a custom-rendered app ignores background messages, inform the user before falling back to foreground focus.

7. **Batch multi-step workflows with `run_actions`:**
   - Combine steps (`launch`, `focus`, `window`, `wait_window`, `click`, `move`, `drag`, `scroll`, `ui_click`, `ui_set_text`, `ui_select`, `ui_toggle`, `ui_scroll`, `ui_wait`, `ocr_find`, `ocr_click`, `ocr_wait`, `wait_for_change`, `clipboard`, `type`, `key`, `hotkey`, `wait`) in one call with optional `screenshot_after: true` (and `screenshot_options: { annotate_ui: true }`).

8. **Scope screenshots to the target window:**
   - Pass `active_window: true` or `window: { process: "..." }` to `take_screenshot` / `ocr` / `wait_for_change`. This keeps text crisp and anchors `normalized: true` (`0..1000`) coordinates to live window bounds even if the window moves.

## Games & DirectInput Tips

- Fullscreen/DirectInput games often ignore Win32 absolute mouse moves: use keyboard navigation (`key_press` with default `hold_ms=30`), `scancode: true` for DirectInput-only games, or `mouse_move(relative=true, x=dx, y=dy)` for relative pointer/camera movement.
- Use `ocr(action="click_text" | "wait_text")` for game menus, launchers, and HUD labels that do not expose Windows UI Automation trees.

## Core Loop: Observe -> Act -> Verify

1. **Observe**: Start with `window(action="list")`, `take_screenshot(active_window=true, annotate_ui=true)`, `ui(action="inspect")`, or `ocr(action="read", active_window=true)`. Never click blind.
2. **Act**: Target elements via `ui(ref="e14")` when exposed in UIA, `ocr(action="click_text")` for non-UIA text, or `mouse_click(..., normalized=true)` for visual regions. Chain deterministic sequences in `run_actions`.
3. **Verify**: Use `ui(action="wait")`, `window(action="wait")`, `ocr(action="wait_text")`, `wait_for_change(mode="settle")`, or `screenshot_after: true` to confirm state before continuing.

## Safety & Failsafe Guidelines

- **User failsafe (enabled by default in `run_actions` and `mouse_drag`)**: Moving the mouse to the top-left corner of the virtual desktop (`<= +2 px`) or manually moving the cursor (>120 px from the last automated position) immediately aborts the action with `aborted_by_user: true`. If triggered, stop immediately and check with the user before taking further input actions.
- **Password redaction & sensitive prompts**: `ui(action="inspect")` flags password fields (`is_password: true`) and automatically redacts their `value` to `"[REDACTED]"`. Never type passwords or secrets unless explicitly provided and requested by the user, and pause for the user on login prompts, CAPTCHAs, or Windows UAC dialogs.
- **Confirm before high-impact actions**: Ask the user before deleting files, emptying the Recycle Bin, submitting forms/payments, sending emails or messages, modifying system/security settings, or shutting down/restarting.
- **Elevated windows (UIPI)**: Windows blocks synthetic input from a standard (non-admin) process into elevated windows (`is_elevated: true`). If `SendInput` fails or a target window is elevated, inform the user instead of retrying in a loop.
