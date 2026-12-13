using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;

namespace PcControlMcp
{
    internal static class Program
    {
        private const string ServerName = "pc-control-desktop";
        private const string ServerVersion = "1.1.0";
        private const string DefaultProtocolVersion = "2024-11-05";

        private static Rectangle _lastCaptureRect = Rectangle.Empty;
        private static Point? _lastProgrammaticCursor = null;
        private static long _programmaticMoveSeq = 0;
        private static readonly object UiRefLock = new object();
        private static readonly Dictionary<string, UiRefEntry> UiRefCache = new Dictionary<string, UiRefEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan UiRefMaxAge = TimeSpan.FromMinutes(10);
        private static readonly JavaScriptSerializer Json = CreateSerializer();

        private static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 64;
            return s;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            EnableDpiAwareness();

            try
            {
                _lastCaptureRect = Screen.PrimaryScreen != null
                    ? Screen.PrimaryScreen.Bounds
                    : SystemInformation.VirtualScreen;
            }
            catch
            {
                _lastCaptureRect = new Rectangle(0, 0, 1920, 1080);
            }

            if (args != null && args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                return RunSelfTest();
            }

            KillSwitch.Start();

            UTF8Encoding utf8NoBom = new UTF8Encoding(false);
            using (StreamReader reader = new StreamReader(Console.OpenStandardInput(), utf8NoBom))
            using (StreamWriter writer = new StreamWriter(Console.OpenStandardOutput(), utf8NoBom))
            {
                writer.AutoFlush = true;
                writer.NewLine = "\n";

                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        string response = HandleJsonRpcMessage(line);
                        if (response != null)
                        {
                            writer.WriteLine(response);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogError("Unhandled error processing message: " + ex.Message);
                        Dictionary<string, object> errResp = BuildErrorResponse(null, -32603, "Internal error: " + ex.Message);
                        writer.WriteLine(Json.Serialize(errResp));
                    }
                }
            }

            return 0;
        }

        private static int RunSelfTest()
        {
            int inputSize = Marshal.SizeOf(typeof(Native.INPUT));
            Dictionary<string, object> info = GetScreenInfoData(false);
            List<WindowEntry> wins = EnumerateVisibleWindows();
            info["server_version"] = ServerVersion;
            info["input_struct_bytes"] = inputSize;
            info["is_64bit"] = Environment.Is64BitProcess;
            info["visible_window_count"] = wins.Count;
            info["tool_count"] = ((List<object>)HandleToolsList()["tools"]).Count;
            try
            {
                List<string> ocrLangs = NativeOcr.GetAvailableLanguages();
                info["ocr_languages_count"] = ocrLangs != null ? ocrLangs.Count : 0;
            }
            catch
            {
                info["ocr_languages_count"] = 0;
            }
            Console.WriteLine(Json.Serialize(info));
            return (Environment.Is64BitProcess && inputSize != 40) ? 1 : 0;
        }

        private static void LogError(string message)
        {
            try
            {
                Console.Error.WriteLine("[pc-control-mcp] " + message);
            }
            catch
            {
            }
        }

        private static string HandleJsonRpcMessage(string rawJson)
        {
            Dictionary<string, object> msg;
            try
            {
                msg = Json.Deserialize<Dictionary<string, object>>(rawJson);
            }
            catch (Exception ex)
            {
                return Json.Serialize(BuildErrorResponse(null, -32700, "Parse error: " + ex.Message));
            }

            if (msg == null)
            {
                return Json.Serialize(BuildErrorResponse(null, -32600, "Invalid Request"));
            }

            bool hasId = msg.ContainsKey("id") && msg["id"] != null;
            object id = hasId ? msg["id"] : null;
            string method = GetString(msg, "method", null);

            if (string.IsNullOrEmpty(method))
            {
                if (!hasId)
                {
                    return null;
                }
                return Json.Serialize(BuildErrorResponse(id, -32600, "Invalid Request: missing method"));
            }

            if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return null;
            }

            Dictionary<string, object> paramObj = GetDict(msg, "params");

            try
            {
                object result;
                switch (method)
                {
                    case "initialize":
                        result = HandleInitialize(paramObj);
                        break;
                    case "ping":
                        result = new Dictionary<string, object>();
                        break;
                    case "tools/list":
                        result = HandleToolsList();
                        break;
                    case "tools/call":
                        result = HandleToolsCall(paramObj);
                        break;
                    case "resources/list":
                        result = Dict("resources", new object[0]);
                        break;
                    case "prompts/list":
                        result = Dict("prompts", new object[0]);
                        break;
                    default:
                        return Json.Serialize(BuildErrorResponse(id, -32601, "Method not found: " + method));
                }

                Dictionary<string, object> ok = new Dictionary<string, object>();
                ok["jsonrpc"] = "2.0";
                ok["id"] = id;
                ok["result"] = result;
                return Json.Serialize(ok);
            }
            catch (ArgumentException ex)
            {
                return Json.Serialize(BuildErrorResponse(id, -32602, "Invalid params: " + ex.Message));
            }
            catch (Exception ex)
            {
                LogError("Error in " + method + ": " + ex.ToString());
                return Json.Serialize(BuildErrorResponse(id, -32603, ex.Message));
            }
        }

        private static Dictionary<string, object> BuildErrorResponse(object id, int code, string message)
        {
            Dictionary<string, object> err = new Dictionary<string, object>();
            err["code"] = code;
            err["message"] = message;

            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["jsonrpc"] = "2.0";
            resp["id"] = id;
            resp["error"] = err;
            return resp;
        }

        private static Dictionary<string, object> HandleInitialize(Dictionary<string, object> paramObj)
        {
            string clientVersion = GetString(paramObj, "protocolVersion", DefaultProtocolVersion);
            string negotiated = DefaultProtocolVersion;
            if (!string.IsNullOrEmpty(clientVersion) &&
                (clientVersion.StartsWith("2024-", StringComparison.Ordinal) ||
                 clientVersion.StartsWith("2025-", StringComparison.Ordinal) ||
                 clientVersion.StartsWith("2026-", StringComparison.Ordinal)))
            {
                negotiated = clientVersion;
            }

            Dictionary<string, object> capabilities = new Dictionary<string, object>();
            capabilities["tools"] = new Dictionary<string, object>();

            Dictionary<string, object> serverInfo = new Dictionary<string, object>();
            serverInfo["name"] = ServerName;
            serverInfo["version"] = ServerVersion;

            Dictionary<string, object> result = new Dictionary<string, object>();
            result["protocolVersion"] = negotiated;
            result["capabilities"] = capabilities;
            result["serverInfo"] = serverInfo;
            return result;
        }

        private static Dictionary<string, object> WindowSelectorSchema(string description)
        {
            return ObjProp(description, new Dictionary<string, object>
            {
                { "hwnd", Prop("integer", "Exact window handle from window(action='list').") },
                { "pid", Prop("integer", "Process ID.") },
                { "process", Prop("string", "Case-insensitive process name substring (e.g. 'ModOrganizer', 'AnomalyDX11').") },
                { "title_contains", Prop("string", "Case-insensitive window title substring.") },
                { "title_regex", Prop("string", "Optional regex matched against window title.") }
            }, null);
        }

        private static Dictionary<string, object> HandleToolsList()
        {
            List<object> tools = new List<object>();

            tools.Add(MakeTool(
                "window",
                "Manage desktop applications and windows without clicking Start menus or taskbars: 'list' visible windows, 'launch' an app/file/URL (optionally waiting for its window), 'focus' a window reliably, 'wait' until a window exists/becomes active/closes, 'close'/'minimize'/'maximize'/'restore', or 'move_resize'.",
                Schema(new Dictionary<string, object>
                {
                    { "action", EnumProp("Operation to perform.", new[] { "list", "focus", "launch", "wait", "close", "minimize", "maximize", "restore", "move_resize" }) },
                    { "hwnd", Prop("integer", "Exact window handle.") },
                    { "pid", Prop("integer", "Process ID.") },
                    { "process", Prop("string", "Case-insensitive process name substring.") },
                    { "title_contains", Prop("string", "Case-insensitive window title substring.") },
                    { "title_regex", Prop("string", "Regex matched against window title.") },
                    { "path", Prop("string", "For 'launch': executable path, file path, or URL.") },
                    { "args", Prop("string", "For 'launch': optional command-line arguments.") },
                    { "working_dir", Prop("string", "For 'launch': optional working directory (defaults to executable folder when path is an existing file).") },
                    { "wait_for_window_ms", Prop("integer", "For 'launch': wait up to this many ms (0..60000) for the launched app's window to appear and focus it.") },
                    { "state", EnumProp("For 'wait': 'exists' (default), 'active', or 'closed'.", new[] { "exists", "active", "closed" }) },
                    { "timeout_ms", Prop("integer", "For 'wait': timeout in milliseconds (default 15000, max 60000).") },
                    { "poll_ms", Prop("integer", "For 'wait': polling interval in milliseconds (default 200).") },
                    { "focus", Prop("boolean", "For 'wait' / 'launch': bring the matched window to the foreground once ready (default true for launch, false for wait).") },
                    { "force", Prop("boolean", "For 'close': if true, terminate process if graceful WM_CLOSE is ignored.") },
                    { "x", Prop("integer", "For 'move_resize': target left pixel coordinate.") },
                    { "y", Prop("integer", "For 'move_resize': target top pixel coordinate.") },
                    { "width", Prop("integer", "For 'move_resize': target width in pixels.") },
                    { "height", Prop("integer", "For 'move_resize': target height in pixels.") },
                    { "allow_protected", Prop("boolean", "Allow acting on protected apps (password managers, OS security prompts). Default false; pass true only with explicit user permission.") }
                }, new[] { "action" })
            ));

            tools.Add(MakeTool(
                "ui",
                "Inspect and interact with native Windows UI controls (buttons, inputs, menus, tabs, checkboxes) via Windows UI Automation — eliminates coordinate guessing for Win32, Qt, WPF, and Electron apps. Supports short-lived element refs ('e1', 'e2'...), rich state inspection, idempotent toggles, waiting, and background mode.",
                Schema(new Dictionary<string, object>
                {
                    { "action", EnumProp("Operation: 'inspect', 'click', 'set_text', 'select', 'toggle', 'scroll_into_view', or 'wait'.", new[] { "inspect", "click", "set_text", "select", "toggle", "scroll_into_view", "wait" }) },
                    { "ref", Prop("string", "Short-lived element ref from ui(action='inspect') or take_screenshot(annotate_ui=true), e.g. 'e14' (numeric IDs also accepted).") },
                    { "window", WindowSelectorSchema("Optional target window selector. Omit to target the active foreground window (or ref's window when ref is set).") },
                    { "hwnd", Prop("integer", "Shortcut window handle (alternative to window.hwnd).") },
                    { "process", Prop("string", "Shortcut process substring (alternative to window.process).") },
                    { "title_contains", Prop("string", "Shortcut window title substring (alternative to window.title_contains).") },
                    { "name", Prop("string", "Exact control Name (case-insensitive).") },
                    { "name_contains", Prop("string", "Substring matched against control Name (case-insensitive).") },
                    { "automation_id", Prop("string", "Exact UIA AutomationId (case-insensitive).") },
                    { "control_type", Prop("string", "Control type filter, e.g. 'Button', 'Edit', 'MenuItem', 'CheckBox', 'RadioButton', 'ComboBox', 'TabItem', 'ListItem', 'Hyperlink'.") },
                    { "index", Prop("integer", "Zero-based match index when multiple elements match (default 0).") },
                    { "interactive_only", Prop("boolean", "For 'inspect': return only interactive controls (default true).") },
                    { "compact", Prop("boolean", "For 'inspect': if true, return compact single-line text entries in 'lines' instead of verbose 'elements' objects (default false; cuts payload size ~75%).") },
                    { "max_depth", Prop("integer", "Maximum UIA tree depth for BFS traversal (default 8, max 20).") },
                    { "max_elements", Prop("integer", "Maximum elements returned by 'inspect' (default 80, max 300).") },
                    { "timeout_ms", Prop("integer", "Time budget in ms: default 2500 (max 10000) for inspect/click/etc., or wait timeout default 15000 (max 60000) for action='wait'.") },
                    { "poll_ms", Prop("integer", "For 'wait': polling interval in milliseconds (default 200).") },
                    { "state", EnumProp("For 'wait': target element state ('exists', 'gone', or 'enabled').", new[] { "exists", "gone", "enabled" }) },
                    { "desired_state", Prop("boolean", "For 'toggle': desired checked state (true=on, false=off) for idempotent check/uncheck.") },
                    { "focus_first", Prop("boolean", "Bring target window to foreground before acting (default true for foreground click/set_text/select/toggle; false for inspect/wait/background).") },
                    { "background", Prop("boolean", "If true, interact without stealing focus or moving the physical cursor (uses UIA patterns with Win32 PostMessage fallback).") },
                    { "use_invoke", Prop("boolean", "For 'click': try UIA InvokePattern/TogglePattern before physical mouse click (default false; physical click is more reliable across Qt/Electron).") },
                    { "button", EnumProp("For 'click': mouse button ('left', 'right', 'middle').", new[] { "left", "right", "middle" }) },
                    { "clicks", Prop("integer", "For 'click': click count 1..3 (default 1).") },
                    { "restore_cursor", Prop("boolean", "For foreground 'click': restore mouse cursor to its prior position after clicking (default false).") },
                    { "highlight", Prop("boolean", "For foreground 'click': flash a brief non-blocking visual click highlight ring at the click point (default true; disable via PC_CONTROL_HIGHLIGHT=0).") },
                    { "text", Prop("string", "For 'set_text': text to enter.") },
                    { "clear_first", Prop("boolean", "For 'set_text': clear existing text first (default true).") },
                    { "press_enter", Prop("boolean", "For 'set_text': press Enter after entering text (default false).") },
                    { "wait_after_ms", Prop("integer", "Optional pause in ms after acting (0..30000).") },
                    { "allow_protected", Prop("boolean", "Allow inspecting or interacting with protected apps (password managers, OS security prompts). Default false.") }
                }, new[] { "action" })
            ));

            tools.Add(MakeTool(
                "ocr",
                "Read, find, click, or wait for visible on-screen text using native Windows OCR (ideal for games, DirectX/canvas surfaces, PDFs, images, and non-UIA apps). Converts matched words and multi-word phrases back to exact screen coordinates.",
                Schema(new Dictionary<string, object>
                {
                    { "action", EnumProp("Operation: 'read' (default), 'find_text', 'click_text', 'wait_text', or 'languages'.", new[] { "read", "find_text", "click_text", "wait_text", "languages" }) },
                    { "window", WindowSelectorSchema("Capture and OCR a specific window.") },
                    { "active_window", Prop("boolean", "Capture and OCR only the active foreground window.") },
                    { "client_area", Prop("boolean", "When capturing a window/active_window, crop to its inner client area (excludes local titlebar/borders — ideal for RDP/VM windows). Default false.") },
                    { "region", ObjProp("Capture and OCR a specific rectangular region in physical virtual-screen pixels.", new Dictionary<string, object>
                        {
                            { "x", Prop("integer", "Left pixel coordinate.") },
                            { "y", Prop("integer", "Top pixel coordinate.") },
                            { "width", Prop("integer", "Width in pixels.") },
                            { "height", Prop("integer", "Height in pixels.") }
                        }, new[] { "x", "y", "width", "height" }) },
                    { "monitor", Prop("integer", "Zero-based monitor index from get_screen_info. Omit for primary monitor.") },
                    { "use_print_window", Prop("boolean", "When capturing a window, use Win32 PrintWindow instead of screen BitBlt.") },
                    { "focus_first", Prop("boolean", "Bring target window to foreground before capturing/clicking.") },
                    { "background", Prop("boolean", "For 'click_text' with 'window': send Win32 PostMessage click without stealing focus or moving the cursor.") },
                    { "text", Prop("string", "Substring or multi-word phrase to match (case-insensitive) for 'find_text', 'click_text', or 'wait_text'.") },
                    { "exact", Prop("boolean", "If true, match exact word, phrase, or line instead of substring (default false).") },
                    { "index", Prop("integer", "Zero-based match index when multiple matches are found (default 0).") },
                    { "language", Prop("string", "Optional BCP-47 language tag (e.g. 'en-US'). Omit to use Windows user profile languages.") },
                    { "timeout_ms", Prop("integer", "For 'wait_text': timeout in milliseconds (default 15000, max 60000).") },
                    { "poll_ms", Prop("integer", "For 'wait_text': polling interval in milliseconds (default 300).") },
                    { "button", EnumProp("For 'click_text': mouse button ('left', 'right', 'middle').", new[] { "left", "right", "middle" }) },
                    { "clicks", Prop("integer", "For 'click_text': click count 1..3 (default 1).") },
                    { "compact", Prop("boolean", "For 'read': if true (default) and include_words=false, omit bounding boxes and per-word arrays from 'lines' (saves ~70-90% tokens).") },
                    { "include_words", Prop("boolean", "For 'read': if true, include full bounding boxes and per-word 'words' arrays in 'lines' (default false).") },
                    { "restore_cursor", Prop("boolean", "For foreground 'click_text': restore mouse cursor to its prior position after clicking (default false).") },
                    { "highlight", Prop("boolean", "For foreground 'click_text': flash a brief non-blocking visual click highlight ring at the click point (default true; disable via PC_CONTROL_HIGHLIGHT=0).") },
                    { "wait_after_ms", Prop("integer", "For 'click_text': optional pause in ms after clicking (0..30000).") },
                    { "allow_protected", Prop("boolean", "Allow capturing or clicking protected apps (password managers, OS security prompts). Default false.") }
                }, null)
            ));

            tools.Add(MakeTool(
                "wait_for_change",
                "Smart visual wait using fast 64x36 grayscale screen diffing. Use mode='change' to wait until visual content updates, or mode='settle' to wait until animations or loading indicators stop changing.",
                Schema(new Dictionary<string, object>
                {
                    { "mode", EnumProp("'change' (default: wait until changed pixel percentage exceeds threshold_pct) or 'settle' (wait until frame-to-frame diff stays <= threshold_pct for stable_ms).", new[] { "change", "settle" }) },
                    { "threshold_pct", Prop("number", "Percentage of changed pixels (abs luma diff > 15) threshold (default 1.5).") },
                    { "stable_ms", Prop("integer", "For mode='settle': duration in ms the target must remain stable (default 500).") },
                    { "timeout_ms", Prop("integer", "Maximum wait time in milliseconds (default 15000, max 60000).") },
                    { "poll_ms", Prop("integer", "Polling interval in milliseconds (default 150).") },
                    { "window", WindowSelectorSchema("Monitor a specific window.") },
                    { "active_window", Prop("boolean", "Monitor only the active foreground window.") },
                    { "client_area", Prop("boolean", "When monitoring a window/active_window, crop to its inner client area (excludes titlebar/borders). Default false.") },
                    { "region", ObjProp("Monitor a specific rectangular region in physical virtual-screen pixels.", new Dictionary<string, object>
                        {
                            { "x", Prop("integer", "Left pixel coordinate.") },
                            { "y", Prop("integer", "Top pixel coordinate.") },
                            { "width", Prop("integer", "Width in pixels.") },
                            { "height", Prop("integer", "Height in pixels.") }
                        }, new[] { "x", "y", "width", "height" }) },
                    { "monitor", Prop("integer", "Zero-based monitor index. Omit for primary monitor.") },
                    { "use_print_window", Prop("boolean", "When monitoring a window, use Win32 PrintWindow instead of screen BitBlt.") },
                    { "screenshot_after", Prop("boolean", "If true, capture and return a screenshot after waiting completes (default false).") },
                    { "allow_protected", Prop("boolean", "Allow monitoring protected apps (password managers, OS security prompts). Default false.") }
                }, null)
            ));

            tools.Add(MakeTool(
                "clipboard",
                "Read, write, or clear Windows clipboard text safely with automatic transient-lock retry.",
                Schema(new Dictionary<string, object>
                {
                    { "action", EnumProp("Operation: 'get', 'set', or 'clear'.", new[] { "get", "set", "clear" }) },
                    { "text", Prop("string", "For 'set': text to place on the clipboard.") },
                    { "max_chars", Prop("integer", "For 'get': maximum characters to return (default 50000).") }
                }, new[] { "action" })
            ));

            tools.Add(MakeTool(
                "run_actions",
                "Execute a multi-step sequence of desktop actions in a single tool call (launch, focus, window, wait_window, click, move, drag, scroll, ui_click, ui_set_text, ui_select, ui_toggle, ui_scroll, ui_wait, ui_inspect, ocr, ocr_find, ocr_click, ocr_wait, wait_for_change, clipboard, type, key, hotkey, wait), with user failsafe abort and optional verification screenshot.",
                Schema(new Dictionary<string, object>
                {
                    { "actions", Dict(
                        "type", "array",
                        "description", "Ordered list of action objects. Each object requires 'type': 'launch' | 'focus' | 'window' | 'wait_window' | 'click' | 'move' | 'drag' | 'scroll' | 'ui_click' | 'ui_set_text' | 'ui_select' | 'ui_toggle' | 'ui_scroll' | 'ui_wait' | 'ui_inspect' | 'ocr' | 'ocr_find' | 'ocr_click' | 'ocr_wait' | 'wait_for_change' | 'clipboard' | 'type' | 'key' | 'hotkey' | 'wait', plus that action's parameters.",
                        "items", Dict("type", "object")
                    ) },
                    { "stop_on_error", Prop("boolean", "Stop executing remaining actions if any step fails (default true).") },
                    { "failsafe", Prop("boolean", "Abort immediately if cursor enters top-left corner or user moves cursor > 120px away since the previous automated mouse step (default true). Global kill-switch Ctrl+Shift+F12 always aborts.") },
                    { "restore_cursor", Prop("boolean", "Default restore_cursor for foreground click steps in this batch unless overridden on a step (default false).") },
                    { "highlight", Prop("boolean", "Default visual click highlight for foreground click steps in this batch unless overridden on a step (default true).") },
                    { "allow_protected", Prop("boolean", "Default allow_protected inherited by child steps and trailing screenshot unless overridden (default false).") },
                    { "default_delay_ms", Prop("integer", "Optional pause in ms inserted between actions (default 0, max 5000).") },
                    { "screenshot_after", Prop("boolean", "If true, capture and return a screenshot after all actions complete (default false).") },
                    { "screenshot_options", ObjProp("Optional parameters for the trailing screenshot (same as take_screenshot: active_window, window, client_area, max_width, format, quality, draw_cursor, grid, grid_step, annotate_ui, annotate_max_elements, save_path, wait_ms).", new Dictionary<string, object>
                        {
                            { "active_window", Prop("boolean", "Capture only the active foreground window.") },
                            { "window", WindowSelectorSchema("Capture a specific window.") },
                            { "client_area", Prop("boolean", "Crop captured window to its inner client area (excludes titlebar/borders).") },
                            { "max_width", Prop("integer", "Max output width (default 1280, 0 for native).") },
                            { "format", EnumProp("Image format.", new[] { "jpeg", "png" }) },
                            { "quality", Prop("integer", "JPEG quality 1-100.") },
                            { "draw_cursor", Prop("boolean", "Draw cursor marker.") },
                            { "grid", Prop("boolean", "Overlay a translucent 0..1000 normalized coordinate grid (ideal for RDP/VM/game canvases).") },
                            { "grid_step", Prop("integer", "Grid line spacing in 0..1000 normalized units (default 100, range 50..500).") },
                            { "annotate_ui", Prop("boolean", "Draw Set-of-Mark UI boxes/numbers and return ui_elements with refs.") },
                            { "annotate_max_elements", Prop("integer", "Max UI elements to annotate (default 60, max 150).") },
                            { "save_path", Prop("string", "Optional save path.") },
                            { "wait_ms", Prop("integer", "Wait ms before capturing screenshot.") }
                        }, null) }
                }, new[] { "actions" })
            ));

            tools.Add(MakeTool(
                "get_screen_info",
                "Get monitor layout (bounds, primary monitor, DPI scale), virtual desktop bounds, current mouse cursor position, active foreground window details (including elevation status), and optionally all visible windows.",
                Schema(new Dictionary<string, object>
                {
                    { "include_windows", Prop("boolean", "If true, include the list of all visible top-level windows (default false).") }
                }, null)
            ));

            tools.Add(MakeTool(
                "take_screenshot",
                "Capture a screenshot of the screen, a specific window, or the active window, returning the image plus exact screen bounds, scale factor, cursor position, and active window metadata. Sets the normalized 0..1000 coordinate reference to the captured rectangle.",
                Schema(new Dictionary<string, object>
                {
                    { "active_window", Prop("boolean", "If true, capture only the currently active foreground window's bounds (avoids black margins around smaller/game windows and tracks window moves).") },
                    { "window", WindowSelectorSchema("Capture a specific window's bounds by hwnd/pid/process/title_contains.") },
                    { "client_area", Prop("boolean", "When capturing a window/active_window, crop strictly to its inner client area (excludes local titlebar/borders — ideal for mstsc RDP/VM windows). Default false.") },
                    { "focus_first", Prop("boolean", "When 'window' is specified, bring it to foreground before capturing (default false).") },
                    { "use_print_window", Prop("boolean", "When capturing a window, try Win32 PrintWindow instead of screen BitBlt (useful for partially obscured standard windows; keep false for DirectX games).") },
                    { "monitor", Prop("integer", "Zero-based monitor index from get_screen_info. Omit for primary monitor.") },
                    { "all_monitors", Prop("boolean", "If true, capture the entire virtual desktop spanning all monitors.") },
                    { "region", ObjProp("Capture a specific rectangular region in physical virtual-screen pixels.", new Dictionary<string, object>
                        {
                            { "x", Prop("integer", "Left pixel coordinate.") },
                            { "y", Prop("integer", "Top pixel coordinate.") },
                            { "width", Prop("integer", "Width in pixels.") },
                            { "height", Prop("integer", "Height in pixels.") }
                        }, new[] { "x", "y", "width", "height" }) },
                    { "wait_ms", Prop("integer", "Optional pause in ms before taking the screenshot (0..30000).") },
                    { "max_width", Prop("integer", "Maximum output image width in pixels (default 1280). Set 0 for native full resolution.") },
                    { "format", EnumProp("Image format: 'jpeg' (default, smaller) or 'png' (lossless).", new[] { "jpeg", "png" }) },
                    { "quality", Prop("integer", "JPEG quality 1-100 (default 80). Ignored for PNG.") },
                    { "draw_cursor", Prop("boolean", "If true (default), draw a visible high-contrast marker at the current mouse cursor position.") },
                    { "grid", Prop("boolean", "If true, overlay a translucent 0..1000 normalized coordinate grid with labeled ticks along the edges for pinpoint clicking on RDP, VM, or game canvases (default false).") },
                    { "grid_step", Prop("integer", "Grid line spacing in 0..1000 normalized units when grid=true (default 100, range 50..500).") },
                    { "annotate_ui", Prop("boolean", "If true, overlay Set-of-Mark color-coded UI bounding boxes and numbered tags (1, 2, 3...), populate short-lived element refs ('e1', 'e2'...), and include ui_elements in metadata (default false).") },
                    { "annotate_max_elements", Prop("integer", "Maximum interactive UI elements to annotate when annotate_ui=true (default 60, max 150).") },
                    { "save_path", Prop("string", "Optional absolute file path to also save the screenshot image on disk.") },
                    { "allow_protected", Prop("boolean", "Allow capturing protected apps (password managers, OS security prompts). Default false.") }
                }, null)
            ));

            tools.Add(MakeTool(
                "mouse_move",
                "Move the mouse cursor to (x, y) in physical pixels, 0..1000 normalized coordinates (relative to last screenshot or target window), or raw relative deltas (relative=true for DirectInput games).",
                Schema(new Dictionary<string, object>
                {
                    { "x", Prop("number", "Target X coordinate, or relative delta X when relative=true.") },
                    { "y", Prop("number", "Target Y coordinate, or relative delta Y when relative=true.") },
                    { "normalized", Prop("boolean", "If true, interpret x and y as 0..1000 relative to the last captured screenshot region (or target window/monitor).") },
                    { "relative", Prop("boolean", "If true, send raw relative MOUSEEVENTF_MOVE deltas (dx=x, dy=y) for DirectInput/3D games.") },
                    { "active_window", Prop("boolean", "When normalized=true, resolve 0..1000 relative to the current active window's live bounds.") },
                    { "window", WindowSelectorSchema("Optional target window for normalized coordinates or focus_first.") },
                    { "client_area", Prop("boolean", "When resolving normalized coords against window/active_window, use its inner client area instead of outer frame (default false).") },
                    { "focus_first", Prop("boolean", "Focus target window before moving (default false).") },
                    { "monitor", Prop("integer", "Optional monitor index when normalized=true.") },
                    { "duration_ms", Prop("integer", "Optional smooth movement duration in milliseconds (default 0 for immediate).") }
                }, new[] { "x", "y" })
            ));

            tools.Add(MakeTool(
                "mouse_click",
                "Click (or press/release) a mouse button, optionally moving to (x, y) first. Supports physical pixels, 0..1000 normalized coordinates (screen or live window bounds), left/right/middle buttons, single/double/triple clicks, and post-click wait.",
                Schema(new Dictionary<string, object>
                {
                    { "x", Prop("number", "Optional target X coordinate. Omit to click at current cursor position.") },
                    { "y", Prop("number", "Optional target Y coordinate. Omit to click at current cursor position.") },
                    { "normalized", Prop("boolean", "If true, interpret x and y as 0..1000 relative to last screenshot or target window.") },
                    { "active_window", Prop("boolean", "When normalized=true, resolve 0..1000 relative to the active window's live bounds.") },
                    { "window", WindowSelectorSchema("Optional target window: resolves normalized coords against its live bounds and optionally focuses it.") },
                    { "client_area", Prop("boolean", "When resolving normalized coords against window/active_window, use its inner client area instead of outer frame (default false).") },
                    { "focus_first", Prop("boolean", "When 'window' is provided, bring it to foreground before clicking (default true when window is set and background=false).") },
                    { "background", Prop("boolean", "If true (requires 'window' selector), send Win32 PostMessage click to window client coordinates without moving the cursor or stealing focus.") },
                    { "monitor", Prop("integer", "Optional monitor index when normalized=true.") },
                    { "button", EnumProp("Mouse button: 'left' (default), 'right', or 'middle'.", new[] { "left", "right", "middle" }) },
                    { "clicks", Prop("integer", "Number of clicks: 1 (default), 2 (double-click), or 3 (triple-click).") },
                    { "action", EnumProp("Button action: 'click' (default), 'down' (press and hold), or 'up' (release).", new[] { "click", "down", "up" }) },
                    { "restore_cursor", Prop("boolean", "For foreground clicks: restore mouse cursor to its prior position after clicking (default false).") },
                    { "highlight", Prop("boolean", "For foreground clicks: flash a brief non-blocking visual click highlight ring at the click point (default true; disable via PC_CONTROL_HIGHLIGHT=0).") },
                    { "wait_after_ms", Prop("integer", "Optional pause in ms after clicking (0..30000).") },
                    { "allow_protected", Prop("boolean", "Allow clicking protected apps (password managers, OS security prompts). Default false.") }
                }, null)
            ));

            tools.Add(MakeTool(
                "mouse_drag",
                "Press a mouse button at (start_x, start_y), smoothly drag to (end_x, end_y), and release.",
                Schema(new Dictionary<string, object>
                {
                    { "start_x", Prop("number", "Drag start X coordinate.") },
                    { "start_y", Prop("number", "Drag start Y coordinate.") },
                    { "end_x", Prop("number", "Drag end X coordinate.") },
                    { "end_y", Prop("number", "Drag end Y coordinate.") },
                    { "normalized", Prop("boolean", "If true, interpret coordinates as 0..1000 relative to the last screenshot region or target window.") },
                    { "active_window", Prop("boolean", "When normalized=true, resolve against active window bounds.") },
                    { "window", WindowSelectorSchema("Optional target window.") },
                    { "client_area", Prop("boolean", "When resolving normalized coords against window/active_window, use its inner client area instead of outer frame (default false).") },
                    { "monitor", Prop("integer", "Optional monitor index when normalized=true.") },
                    { "button", EnumProp("Mouse button to hold during drag: 'left' (default), 'right', or 'middle'.", new[] { "left", "right", "middle" }) },
                    { "duration_ms", Prop("integer", "Total drag duration in milliseconds (default 250).") },
                    { "steps", Prop("integer", "Number of intermediate interpolation steps (default 12).") },
                    { "failsafe", Prop("boolean", "Abort drag and release button if cursor enters top-left corner or user moves cursor > 120px away during interpolation (default true). Global kill-switch Ctrl+Shift+F12 always aborts.") },
                    { "allow_protected", Prop("boolean", "Allow dragging on protected apps (password managers, OS security prompts). Default false.") }
                }, new[] { "start_x", "start_y", "end_x", "end_y" })
            ));

            tools.Add(MakeTool(
                "mouse_scroll",
                "Scroll the mouse wheel vertically and/or horizontally, optionally moving to (x, y) first. Positive delta_y scrolls UP; negative delta_y scrolls DOWN.",
                Schema(new Dictionary<string, object>
                {
                    { "delta_y", Prop("integer", "Vertical scroll notches (positive = up, negative = down).") },
                    { "delta_x", Prop("integer", "Horizontal scroll notches (positive = right, negative = left).") },
                    { "x", Prop("number", "Optional X coordinate to move cursor to before scrolling.") },
                    { "y", Prop("number", "Optional Y coordinate to move cursor to before scrolling.") },
                    { "normalized", Prop("boolean", "If true, interpret x and y as 0..1000.") },
                    { "active_window", Prop("boolean", "When normalized=true, resolve against active window bounds.") },
                    { "window", WindowSelectorSchema("Optional target window.") },
                    { "client_area", Prop("boolean", "When resolving normalized coords against window/active_window, use its inner client area instead of outer frame (default false).") },
                    { "monitor", Prop("integer", "Optional monitor index when normalized=true.") },
                    { "allow_protected", Prop("boolean", "Allow scrolling protected apps (password managers, OS security prompts). Default false.") }
                }, null)
            ));

            tools.Add(MakeTool(
                "type_text",
                "Type text into the focused (or specified) window via Win32 Unicode SendInput (default), hardware scan codes (mode='scancode' or scancode=true — works in xrdp, VM consoles, and remote login screens), or instant clipboard paste (mode='paste' or paste=true, with RDP-safe restore delay). Supports clear_first and press_enter.",
                Schema(new Dictionary<string, object>
                {
                    { "text", Prop("string", "The exact text to type.") },
                    { "mode", EnumProp("Typing mode: 'unicode' (default, layout-independent KEYEVENTF_UNICODE), 'scancode' (hardware scan codes via VkKeyScanEx — reliable in xrdp/VM consoles/login screens where Unicode input is dropped), or 'paste' (instant Ctrl+V preserving prior clipboard). Overrides paste/scancode flags when set.", new[] { "unicode", "scancode", "paste" }) },
                    { "scancode", Prop("boolean", "Shortcut for mode='scancode' (send hardware scan codes via VkKeyScanEx; falls back to Unicode for unmappable characters).") },
                    { "interval_ms", Prop("integer", "Delay between characters in ms when not pasting (default 5).") },
                    { "paste", Prop("boolean", "Shortcut for mode='paste': paste instantly via Ctrl+V while preserving previous clipboard text.") },
                    { "paste_restore_delay_ms", Prop("integer", "When pasting, ms to wait after Ctrl+V before restoring prior clipboard (-1 or omit = auto: 300ms for remote/RDP apps like mstsc, 60ms otherwise; 0 = do not restore previous clipboard; max 5000).") },
                    { "clear_first", Prop("boolean", "If true, send Ctrl+A then Backspace before typing.") },
                    { "press_enter", Prop("boolean", "If true, press Enter after typing.") },
                    { "window", WindowSelectorSchema("Optional window to focus (or target in background mode) before typing.") },
                    { "background", Prop("boolean", "If true (requires 'window' selector), send Win32 PostMessage WM_CHAR directly to the window or its focused child edit handle without stealing focus.") },
                    { "wait_after_ms", Prop("integer", "Optional pause in ms after typing (0..30000).") },
                    { "allow_protected", Prop("boolean", "Allow typing into protected apps (password managers, OS security prompts). Default false.") }
                }, new[] { "text" })
            ));

            tools.Add(MakeTool(
                "key_press",
                "Press, hold, or release a single named key (arrows, enter, escape, f1-f24, win, space, a-z, 0-9, media keys). Supports hold_ms (default 30ms for reliable 60fps game input) and DirectInput scancode mode.",
                Schema(new Dictionary<string, object>
                {
                    { "key", Prop("string", "Key name (case-insensitive).") },
                    { "action", EnumProp("Key action: 'press' (default), 'down', or 'up'.", new[] { "press", "down", "up" }) },
                    { "repeat", Prop("integer", "Number of times to repeat 'press' (default 1, max 100).") },
                    { "interval_ms", Prop("integer", "Delay between repeats in ms (default 35).") },
                    { "hold_ms", Prop("integer", "How long to hold the key down per press in ms (default 30; increase for DirectInput games if needed).") },
                    { "scancode", Prop("boolean", "If true, send hardware scan code (KEYEVENTF_SCANCODE, wVk=0) for DirectInput-only games.") },
                    { "window", WindowSelectorSchema("Optional window to focus (or target in background mode) before sending the key.") },
                    { "background", Prop("boolean", "If true (requires 'window' selector), send Win32 PostMessage WM_KEYDOWN/WM_KEYUP directly to the window without stealing focus.") },
                    { "wait_after_ms", Prop("integer", "Optional pause in ms after pressing (0..30000).") },
                    { "allow_protected", Prop("boolean", "Allow sending keys to protected apps (password managers, OS security prompts). Default false.") }
                }, new[] { "key" })
            ));

            tools.Add(MakeTool(
                "hotkey",
                "Press a keyboard shortcut combination simultaneously (presses all keys down in order, then releases in reverse order). Examples: keys=['ctrl','c'], ['alt','tab'], ['alt','f4'].",
                Schema(new Dictionary<string, object>
                {
                    { "keys", ArrayProp("string", "Ordered list of key names to press together.") },
                    { "combo", Prop("string", "Alternative '+'-separated shortcut string, e.g. 'ctrl+shift+t'.") },
                    { "hold_ms", Prop("integer", "Hold duration in ms (default 30).") },
                    { "scancode", Prop("boolean", "If true, send hardware scan codes for DirectInput games.") },
                    { "window", WindowSelectorSchema("Optional window to focus before sending the hotkey.") },
                    { "wait_after_ms", Prop("integer", "Optional pause in ms after hotkey (0..30000).") },
                    { "allow_protected", Prop("boolean", "Allow sending hotkeys to protected apps (password managers, OS security prompts). Default false.") }
                }, null)
            ));

            tools.Add(MakeTool(
                "wait",
                "Pause execution for a specified number of milliseconds (0 to 60000). Prefer window(action='wait') over blind waits whenever waiting for an app or dialog.",
                Schema(new Dictionary<string, object>
                {
                    { "ms", Prop("integer", "Duration to wait in milliseconds (0 to 60000).") }
                }, new[] { "ms" })
            ));

            return Dict("tools", tools);
        }

        private static Dictionary<string, object> HandleToolsCall(Dictionary<string, object> paramObj)
        {
            string name = GetString(paramObj, "name", null);
            Dictionary<string, object> args = GetDict(paramObj, "arguments") ?? new Dictionary<string, object>();

            if (string.IsNullOrEmpty(name))
            {
                return ToolError("Missing required 'name' parameter.");
            }

            KillSwitch.ResetForCall();
            if (KillSwitch.IsAborted())
            {
                return BuildKillSwitchAbortResult(null);
            }

            try
            {
                switch (name)
                {
                    case "window":
                        return ExecuteWindow(args);
                    case "ui":
                        return ExecuteUi(args);
                    case "ocr":
                        return ExecuteOcr(args);
                    case "wait_for_change":
                        return ExecuteWaitForChange(args);
                    case "clipboard":
                        return ExecuteClipboard(args);
                    case "run_actions":
                        return ExecuteRunActions(args);
                    case "get_screen_info":
                        return ToolJson(GetScreenInfoData(GetBool(args, "include_windows", false)));
                    case "take_screenshot":
                        return ExecuteTakeScreenshot(args);
                    case "mouse_move":
                        return ExecuteMouseMove(args);
                    case "mouse_click":
                        return ExecuteMouseClick(args);
                    case "mouse_drag":
                        return ExecuteMouseDrag(args);
                    case "mouse_scroll":
                        return ExecuteMouseScroll(args);
                    case "type_text":
                        return ExecuteTypeText(args);
                    case "key_press":
                        return ExecuteKeyPress(args);
                    case "hotkey":
                        return ExecuteHotkey(args);
                    case "wait":
                        return ExecuteWait(args);
                    default:
                        return ToolError("Unknown tool: " + name);
                }
            }
            catch (Exception ex)
            {
                return ToolError(ex.Message);
            }
        }

        // ==================== Window Management Tool ====================

        private sealed class WindowEntry
        {
            public IntPtr Hwnd;
            public string Title;
            public string ProcessName;
            public int Pid;
            public Rectangle Bounds;
            public Rectangle ClientBounds;
            public bool IsActive;
            public bool IsMinimized;
            public bool IsMaximized;
            public bool? IsElevated;
        }

        private static readonly HashSet<string> RemoteCanvasProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mstsc",
            "msrdc",
            "vmconnect",
            "vmware",
            "vmware-vmx",
            "virtualboxvm",
            "vncviewer",
            "tvnviewer",
            "rustdesk",
            "parsec",
            "anydesk",
            "teamviewer",
            "wfica32",
            "cdviewer"
        };

        private static bool IsRemoteCanvasProcess(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return false;
            }
            string clean = processName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean.Substring(0, clean.Length - 4);
            }
            return RemoteCanvasProcesses.Contains(clean);
        }

        private static string GetRemoteCanvasHint(string processName)
        {
            return "Target process '" + (processName ?? "") + "' is a remote display/VM canvas; UI Automation only sees the local viewer frame, not controls inside the remote desktop. Use ocr(client_area=true) or take_screenshot(client_area=true, grid=true) with normalized mouse_click, and type_text(mode='scancode') or paste=true for typing.";
        }

        private static Rectangle GetWindowTargetRect(WindowEntry w, bool clientArea)
        {
            if (w == null)
            {
                return Rectangle.Empty;
            }
            if (clientArea && w.ClientBounds.Width > 0 && w.ClientBounds.Height > 0)
            {
                return ClampRectToVirtualScreen(w.ClientBounds);
            }
            return ClampRectToVirtualScreen(w.Bounds);
        }

        private static Dictionary<string, object> WindowEntryToDict(WindowEntry w)
        {
            if (w == null)
            {
                return null;
            }
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["hwnd"] = w.Hwnd.ToInt64();
            d["title"] = w.Title ?? "";
            d["process"] = w.ProcessName ?? "";
            d["pid"] = w.Pid;
            d["bounds"] = RectToDict(w.Bounds);
            d["client_bounds"] = RectToDict(w.ClientBounds);
            d["is_active"] = w.IsActive;
            d["is_minimized"] = w.IsMinimized;
            d["is_maximized"] = w.IsMaximized;
            d["is_protected"] = ProtectedApps.IsProtectedProcess(w.ProcessName);
            if (IsRemoteCanvasProcess(w.ProcessName))
            {
                d["is_remote_canvas"] = true;
            }
            if (w.IsElevated.HasValue)
            {
                d["is_elevated"] = w.IsElevated.Value;
            }
            return d;
        }

        private static Dictionary<string, object> ExecuteWindow(Dictionary<string, object> args)
        {
            string action = (GetString(args, "action", "") ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                return ToolError("Missing required parameter 'action'.");
            }

            if (action == "list")
            {
                List<WindowEntry> matches = FindMatchingWindows(args);
                List<object> list = new List<object>();
                for (int i = 0; i < matches.Count; i++)
                {
                    list.Add(WindowEntryToDict(matches[i]));
                }
                return ToolJson(Dict("ok", true, "count", list.Count, "windows", list));
            }

            if (action == "launch")
            {
                return ExecuteWindowLaunch(args);
            }

            if (action == "wait")
            {
                return ExecuteWindowWait(args);
            }

            WindowEntry target = FindFirstMatchingWindow(args);
            if (target == null)
            {
                return ToolError("No visible window matched the selector.");
            }

            bool allowProtected = GetBool(args, "allow_protected", false);
            string protErr = CheckProtectedWindow(target, allowProtected);
            if (protErr != null)
            {
                return ToolError(protErr);
            }

            if (action == "focus")
            {
                bool focused = FocusWindowHandle(target.Hwnd);
                WindowEntry refreshed = GetWindowEntry(target.Hwnd) ?? target;
                return ToolJson(Dict("ok", true, "focused", focused, "window", WindowEntryToDict(refreshed)));
            }

            if (action == "minimize")
            {
                Native.ShowWindow(target.Hwnd, Native.SW_MINIMIZE);
                Thread.Sleep(50);
                return ToolJson(Dict("ok", true, "action", action, "window", WindowEntryToDict(GetWindowEntry(target.Hwnd) ?? target)));
            }

            if (action == "maximize")
            {
                Native.ShowWindow(target.Hwnd, Native.SW_MAXIMIZE);
                Thread.Sleep(50);
                return ToolJson(Dict("ok", true, "action", action, "window", WindowEntryToDict(GetWindowEntry(target.Hwnd) ?? target)));
            }

            if (action == "restore")
            {
                Native.ShowWindow(target.Hwnd, Native.SW_RESTORE);
                Thread.Sleep(50);
                return ToolJson(Dict("ok", true, "action", action, "window", WindowEntryToDict(GetWindowEntry(target.Hwnd) ?? target)));
            }

            if (action == "move_resize")
            {
                int x = GetInt(args, "x", target.Bounds.X);
                int y = GetInt(args, "y", target.Bounds.Y);
                int w = GetInt(args, "width", target.Bounds.Width);
                int h = GetInt(args, "height", target.Bounds.Height);
                if (w <= 0 || h <= 0)
                {
                    return ToolError("Width and height must be positive integers.");
                }
                if (Native.IsIconic(target.Hwnd))
                {
                    Native.ShowWindow(target.Hwnd, Native.SW_RESTORE);
                }
                bool moved = Native.SetWindowPos(target.Hwnd, IntPtr.Zero, x, y, w, h, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                Thread.Sleep(40);
                return ToolJson(Dict("ok", moved, "action", action, "window", WindowEntryToDict(GetWindowEntry(target.Hwnd) ?? target)));
            }

            if (action == "close")
            {
                bool force = GetBool(args, "force", false);
                Native.PostMessage(target.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 1500 && Native.IsWindow(target.Hwnd))
                {
                    if (!KillSwitch.SleepInterruptible(50))
                    {
                        return BuildKillSwitchAbortResult(Dict("action", "close", "hwnd", target.Hwnd.ToInt64(), "pid", target.Pid));
                    }
                }
                bool closed = !Native.IsWindow(target.Hwnd);
                if (!closed && force && target.Pid > 0)
                {
                    try
                    {
                        using (Process proc = Process.GetProcessById(target.Pid))
                        {
                            proc.Kill();
                            proc.WaitForExit(2000);
                        }
                        closed = true;
                    }
                    catch (Exception ex)
                    {
                        return ToolError("Failed to force-close PID " + target.Pid + ": " + ex.Message);
                    }
                }
                return ToolJson(Dict("ok", true, "closed", closed, "hwnd", target.Hwnd.ToInt64(), "pid", target.Pid, "title", target.Title));
            }

            return ToolError("Unknown window action '" + action + "'.");
        }

        private static Dictionary<string, object> ExecuteWindowLaunch(Dictionary<string, object> args)
        {
            string path = GetString(args, "path", null);
            if (string.IsNullOrWhiteSpace(path))
            {
                return ToolError("Missing required parameter 'path' for window launch.");
            }
            string launchArgs = GetString(args, "args", "");
            string workingDir = GetString(args, "working_dir", null);
            int waitMs = ClampInt(GetInt(args, "wait_for_window_ms", 0), 0, 60000);
            bool focus = GetBool(args, "focus", true);

            string resolvedPath = path.Trim();
            bool isUrl = resolvedPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         resolvedPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(workingDir) && !isUrl && File.Exists(resolvedPath))
            {
                workingDir = Path.GetDirectoryName(Path.GetFullPath(resolvedPath));
            }

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = resolvedPath;
            psi.Arguments = launchArgs ?? "";
            psi.UseShellExecute = true;
            if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
            {
                psi.WorkingDirectory = workingDir;
            }

            int launchedPid = 0;
            Process proc = Process.Start(psi);
            if (proc != null)
            {
                try
                {
                    launchedPid = proc.Id;
                }
                catch
                {
                }
            }

            WindowEntry foundWindow = null;
            if (waitMs > 0)
            {
                Dictionary<string, object> waitSel = new Dictionary<string, object>();
                bool hasCustomFilter = HasWindowSelector(args);
                if (hasCustomFilter)
                {
                    CopyWindowSelector(args, waitSel);
                }
                else if (launchedPid > 0)
                {
                    waitSel["pid"] = launchedPid;
                }
                else if (!isUrl)
                {
                    waitSel["process"] = Path.GetFileNameWithoutExtension(resolvedPath);
                }

                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds <= waitMs)
                {
                    if (KillSwitch.IsAborted())
                    {
                        return BuildKillSwitchAbortResult(Dict("path", resolvedPath, "pid", launchedPid, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                    }
                    foundWindow = FindFirstMatchingWindow(waitSel);
                    if (foundWindow == null && !hasCustomFilter && !isUrl)
                    {
                        // Handle single-instance launchers that hand off to an existing process
                        string procHint = Path.GetFileNameWithoutExtension(resolvedPath);
                        if (!string.IsNullOrEmpty(procHint))
                        {
                            foundWindow = FindFirstMatchingWindow(Dict("process", procHint));
                        }
                    }
                    if (foundWindow != null && foundWindow.Bounds.Width > 20 && foundWindow.Bounds.Height > 20)
                    {
                        break;
                    }
                    if (!KillSwitch.SleepInterruptible(150))
                    {
                        return BuildKillSwitchAbortResult(Dict("path", resolvedPath, "pid", launchedPid, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                    }
                }

                if (foundWindow != null && focus)
                {
                    FocusWindowHandle(foundWindow.Hwnd);
                    foundWindow = GetWindowEntry(foundWindow.Hwnd) ?? foundWindow;
                }
            }

            Dictionary<string, object> res = Dict(
                "ok", true,
                "path", resolvedPath,
                "pid", launchedPid
            );
            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                res["working_dir"] = workingDir;
            }
            if (foundWindow != null)
            {
                res["window"] = WindowEntryToDict(foundWindow);
            }
            else if (waitMs > 0)
            {
                res["window_found"] = false;
            }
            return ToolJson(res);
        }

        private static Dictionary<string, object> ExecuteWindowWait(Dictionary<string, object> args)
        {
            if (!HasWindowSelector(args))
            {
                return ToolError("window(action='wait') requires at least one selector: hwnd, pid, process, title_contains, or title_regex.");
            }
            string state = (GetString(args, "state", "exists") ?? "exists").Trim().ToLowerInvariant();
            if (state != "exists" && state != "active" && state != "closed")
            {
                return ToolError("Invalid state '" + state + "'. Use 'exists', 'active', or 'closed'.");
            }
            int timeoutMs = ClampInt(GetInt(args, "timeout_ms", 15000), 0, 60000);
            int pollMs = ClampInt(GetInt(args, "poll_ms", 200), 50, 2000);
            bool focus = GetBool(args, "focus", false);
            bool allowProtected = GetBool(args, "allow_protected", false);

            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                if (KillSwitch.IsAborted())
                {
                    return BuildKillSwitchAbortResult(Dict("matched", false, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }

                WindowEntry w = FindFirstMatchingWindow(args);
                if (state == "exists" && w != null)
                {
                    if (focus)
                    {
                        string protErr = CheckProtectedWindow(w, allowProtected);
                        if (protErr != null)
                        {
                            return ToolError(protErr);
                        }
                        FocusWindowHandle(w.Hwnd);
                        w = GetWindowEntry(w.Hwnd) ?? w;
                    }
                    return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds, "window", WindowEntryToDict(w)));
                }
                if (state == "active" && w != null && w.IsActive)
                {
                    return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds, "window", WindowEntryToDict(w)));
                }
                if (state == "closed" && w == null)
                {
                    return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }

                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    return ToolJson(Dict("ok", false, "matched", false, "timed_out", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }
                int sleepMs = Math.Min(pollMs, Math.Max(20, timeoutMs - (int)sw.ElapsedMilliseconds));
                if (!KillSwitch.SleepInterruptible(sleepMs))
                {
                    return BuildKillSwitchAbortResult(Dict("matched", false, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }
            }
        }

        // ==================== UI Automation Tool ====================

        private static readonly HashSet<ControlType> InteractiveControlTypes = new HashSet<ControlType>
        {
            ControlType.Button,
            ControlType.CheckBox,
            ControlType.ComboBox,
            ControlType.Edit,
            ControlType.Hyperlink,
            ControlType.ListItem,
            ControlType.MenuItem,
            ControlType.RadioButton,
            ControlType.Slider,
            ControlType.Spinner,
            ControlType.SplitButton,
            ControlType.TabItem,
            ControlType.TreeItem
        };

        private sealed class UiRefEntry
        {
            public string RefId;
            public AutomationElement Element;
            public IntPtr Hwnd;
            public Rectangle Bounds;
            public Rectangle WindowBounds;
            public string Name;
            public string ControlTypeName;
            public string AutomationId;
            public DateTime CreatedUtc;
        }

        private sealed class UiMatch
        {
            public string RefId;
            public AutomationElement Element;
            public string Name;
            public string ControlTypeName;
            public string AutomationId;
            public string Value;
            public bool IsEnabled;
            public bool IsPassword;
            public string IsChecked;
            public bool? IsSelected;
            public object IsExpanded;
            public Rectangle Bounds;
        }

        private static void PopulateUiRefCache(IntPtr hwnd, Rectangle windowBounds, List<UiMatch> matches)
        {
            DateTime now = DateTime.UtcNow;
            lock (UiRefLock)
            {
                UiRefCache.Clear();
                for (int i = 0; i < matches.Count; i++)
                {
                    UiMatch m = matches[i];
                    string refId = "e" + (i + 1).ToString(CultureInfo.InvariantCulture);
                    m.RefId = refId;
                    UiRefCache[refId] = new UiRefEntry
                    {
                        RefId = refId,
                        Element = m.Element,
                        Hwnd = hwnd,
                        Bounds = m.Bounds,
                        WindowBounds = windowBounds,
                        Name = m.Name ?? "",
                        ControlTypeName = m.ControlTypeName ?? "",
                        AutomationId = m.AutomationId ?? "",
                        CreatedUtc = now
                    };
                }
            }
        }

        private static bool TryParseRefId(Dictionary<string, object> args, out string normalizedRef, out string errorMsg)
        {
            normalizedRef = null;
            errorMsg = null;
            if (args == null || !args.ContainsKey("ref") || args["ref"] == null)
            {
                return false;
            }
            string raw = Convert.ToString(args["ref"], CultureInfo.InvariantCulture);
            if (raw == null)
            {
                return false;
            }
            raw = raw.Trim();
            if (raw.Length == 0)
            {
                return false;
            }

            string digits = raw;
            if ((raw[0] == 'e' || raw[0] == 'E') && raw.Length >= 2)
            {
                digits = raw.Substring(1);
            }

            int num;
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out num) && num > 0)
            {
                normalizedRef = "e" + num.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            errorMsg = "Invalid element ref '" + raw + "'. Expected format like 'e1' or a positive integer.";
            return false;
        }

        private static bool ResolveUiRef(
            string refId,
            bool allowOffscreen,
            out UiMatch match,
            out WindowEntry targetWin,
            out string errorMsg)
        {
            match = null;
            targetWin = null;
            errorMsg = null;

            UiRefEntry entry;
            lock (UiRefLock)
            {
                if (!UiRefCache.TryGetValue(refId, out entry))
                {
                    errorMsg = "Element ref '" + refId + "' not found in cache. Call ui(action='inspect') or take_screenshot(annotate_ui=true) to refresh refs.";
                    return false;
                }
            }

            if ((DateTime.UtcNow - entry.CreatedUtc) > UiRefMaxAge)
            {
                errorMsg = "Element ref '" + refId + "' has expired. Re-run ui(action='inspect') or take_screenshot(annotate_ui=true) to refresh refs.";
                return false;
            }

            if (entry.Hwnd == IntPtr.Zero || !Native.IsWindow(entry.Hwnd))
            {
                errorMsg = "Target window for element ref '" + refId + "' no longer exists.";
                return false;
            }

            targetWin = GetWindowEntry(entry.Hwnd);
            if (targetWin == null)
            {
                errorMsg = "Target window for element ref '" + refId + "' is no longer accessible.";
                return false;
            }

            if (entry.Element == null)
            {
                errorMsg = "Element ref '" + refId + "' has no backing UIA element.";
                return false;
            }

            try
            {
                AutomationElement.AutomationElementInformation cur = entry.Element.Current;
                ControlType ct = cur.ControlType;
                string liveCtName = ct != null ? ct.ProgrammaticName.Replace("ControlType.", "") : "";
                if (!string.IsNullOrEmpty(entry.ControlTypeName) && !string.IsNullOrEmpty(liveCtName) &&
                    !string.Equals(entry.ControlTypeName, liveCtName, StringComparison.OrdinalIgnoreCase))
                {
                    errorMsg = "Element ref '" + refId + "' is stale (control type changed from '" + entry.ControlTypeName + "' to '" + liveCtName + "'). Re-inspect to refresh refs.";
                    return false;
                }

                if (!allowOffscreen && cur.IsOffscreen)
                {
                    errorMsg = "Element ref '" + refId + "' is currently offscreen or hidden. Use scroll_into_view or re-inspect to refresh refs.";
                    return false;
                }

                Rectangle liveBounds = ReadBoundingRect(cur);
                if (!allowOffscreen && !entry.Bounds.IsEmpty && liveBounds.IsEmpty)
                {
                    errorMsg = "Element ref '" + refId + "' is stale (bounding rectangle is now empty). Re-inspect to refresh refs.";
                    return false;
                }

                if (!allowOffscreen && !entry.Bounds.IsEmpty && !liveBounds.IsEmpty)
                {
                    int oldRelCx = (entry.Bounds.X + entry.Bounds.Width / 2) - entry.WindowBounds.X;
                    int oldRelCy = (entry.Bounds.Y + entry.Bounds.Height / 2) - entry.WindowBounds.Y;
                    int newRelCx = (liveBounds.X + liveBounds.Width / 2) - targetWin.Bounds.X;
                    int newRelCy = (liveBounds.Y + liveBounds.Height / 2) - targetWin.Bounds.Y;
                    if ((Math.Abs(newRelCx - oldRelCx) > 120 || Math.Abs(newRelCy - oldRelCy) > 120) &&
                        !liveBounds.IntersectsWith(entry.Bounds))
                    {
                        errorMsg = "Element ref '" + refId + "' is stale (bounds shifted significantly since capture). Re-inspect to refresh refs.";
                        return false;
                    }
                }

                UiMatch built = BuildUiMatchFromElement(entry.Element, cur, liveBounds);
                built.RefId = entry.RefId;
                match = built;
                return true;
            }
            catch (Exception ex)
            {
                errorMsg = "Element ref '" + refId + "' is stale (element no longer available: " + ex.Message + "). Re-inspect to refresh refs.";
                return false;
            }
        }

        private static void UpdateCachedRefBounds(string refId, Rectangle liveBounds, Rectangle windowBounds)
        {
            if (string.IsNullOrEmpty(refId) || liveBounds.IsEmpty) return;
            lock (UiRefLock)
            {
                UiRefEntry entry;
                if (UiRefCache.TryGetValue(refId, out entry))
                {
                    entry.Bounds = liveBounds;
                    entry.WindowBounds = windowBounds;
                }
            }
        }

        private static Rectangle ReadBoundingRect(AutomationElement.AutomationElementInformation cur)
        {
            System.Windows.Rect rect = cur.BoundingRectangle;
            if (!rect.IsEmpty && !double.IsInfinity(rect.X) && !double.IsInfinity(rect.Y) &&
                !double.IsNaN(rect.Width) && !double.IsNaN(rect.Height) && rect.Width > 0 && rect.Height > 0)
            {
                return new Rectangle(
                    (int)Math.Round(rect.X),
                    (int)Math.Round(rect.Y),
                    (int)Math.Round(rect.Width),
                    (int)Math.Round(rect.Height)
                );
            }
            return Rectangle.Empty;
        }

        private static UiMatch BuildUiMatchFromElement(AutomationElement el, AutomationElement.AutomationElementInformation cur, Rectangle bounds)
        {
            ControlType ct = cur.ControlType;
            string ctName = ct != null ? ct.ProgrammaticName.Replace("ControlType.", "") : "";
            UiMatch m = new UiMatch
            {
                Element = el,
                Name = cur.Name ?? "",
                ControlTypeName = ctName,
                AutomationId = cur.AutomationId ?? "",
                Bounds = bounds
            };
            PopulateUiMatchRichState(el, cur, m);
            return m;
        }

        private static void PopulateUiMatchRichState(AutomationElement el, AutomationElement.AutomationElementInformation cur, UiMatch m)
        {
            try { m.IsEnabled = cur.IsEnabled; } catch { }

            bool isPassword = false;
            try { isPassword = cur.IsPassword; } catch { }
            m.IsPassword = isPassword;

            if (isPassword)
            {
                m.Value = "[REDACTED]";
            }
            else
            {
                string valStr = null;
                try
                {
                    object pat;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
                    {
                        string rawVal = ((ValuePattern)pat).Current.Value;
                        if (!string.IsNullOrEmpty(rawVal))
                        {
                            valStr = rawVal.Length > 120 ? rawVal.Substring(0, 120) + "..." : rawVal;
                        }
                    }
                }
                catch { }
                m.Value = valStr;
            }

            m.IsChecked = null;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                {
                    m.IsChecked = ToggleStateToString(((TogglePattern)pat).Current.ToggleState);
                }
            }
            catch { }

            m.IsSelected = null;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pat))
                {
                    m.IsSelected = ((SelectionItemPattern)pat).Current.IsSelected;
                }
            }
            catch { }

            m.IsExpanded = null;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out pat))
                {
                    ExpandCollapseState ecs = ((ExpandCollapsePattern)pat).Current.ExpandCollapseState;
                    if (ecs == ExpandCollapseState.Expanded) m.IsExpanded = true;
                    else if (ecs == ExpandCollapseState.Collapsed) m.IsExpanded = false;
                    else if (ecs == ExpandCollapseState.PartiallyExpanded) m.IsExpanded = "partially_expanded";
                }
            }
            catch { }
        }

        private static string ToggleStateToString(ToggleState ts)
        {
            if (ts == ToggleState.On) return "on";
            if (ts == ToggleState.Off) return "off";
            return "indeterminate";
        }

        private static void RefreshUiMatch(UiMatch m)
        {
            if (m == null || m.Element == null) return;
            try
            {
                AutomationElement.AutomationElementInformation cur = m.Element.Current;
                Rectangle b = ReadBoundingRect(cur);
                if (!b.IsEmpty)
                {
                    m.Bounds = b;
                }
                m.Name = cur.Name ?? m.Name;
                PopulateUiMatchRichState(m.Element, cur, m);
            }
            catch { }
        }

        private static Dictionary<string, object> ExecuteUi(Dictionary<string, object> args)
        {
            string action = (GetString(args, "action", "") ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                return ToolError("Missing required parameter 'action' ('inspect', 'click', 'set_text', 'select', 'toggle', 'scroll_into_view', or 'wait').");
            }

            if (action == "wait")
            {
                return ExecuteUiWait(args);
            }

            if (action != "inspect" && action != "click" && action != "set_text" &&
                action != "select" && action != "toggle" && action != "scroll_into_view")
            {
                return ToolError("Unknown ui action '" + action + "'. Use 'inspect', 'click', 'set_text', 'select', 'toggle', 'scroll_into_view', or 'wait'.");
            }

            bool background = GetBool(args, "background", false);
            bool allowProtected = GetBool(args, "allow_protected", false);
            string refId;
            string refErr;
            bool hasRef = TryParseRefId(args, out refId, out refErr);
            if (refErr != null)
            {
                return ToolError(refErr);
            }

            WindowEntry targetWin = null;
            UiMatch chosen = null;

            if (hasRef && action != "inspect")
            {
                string resolveErr;
                if (!ResolveUiRef(refId, action == "scroll_into_view", out chosen, out targetWin, out resolveErr))
                {
                    return ToolError(resolveErr);
                }

                string protErr = CheckProtectedWindow(targetWin, allowProtected);
                if (protErr != null)
                {
                    return ToolError(protErr);
                }

                bool defaultFocusRef = !background && (action != "scroll_into_view");
                bool focusFirstRef = GetBool(args, "focus_first", defaultFocusRef);
                if (focusFirstRef)
                {
                    FocusWindowHandle(targetWin.Hwnd);
                    Thread.Sleep(40);
                    targetWin = GetWindowEntry(targetWin.Hwnd) ?? targetWin;
                    RefreshUiMatch(chosen);
                }
            }
            else
            {
                Dictionary<string, object> winSel = ExtractWindowSelector(args);
                if (winSel != null)
                {
                    targetWin = FindFirstMatchingWindow(winSel);
                    if (targetWin == null)
                    {
                        return ToolError("No visible window matched the selector.");
                    }
                }
                else
                {
                    IntPtr fg = Native.GetForegroundWindow();
                    targetWin = fg != IntPtr.Zero ? GetWindowEntry(fg) : null;
                    if (targetWin == null)
                    {
                        return ToolError("No active foreground window found.");
                    }
                }

                string protErr = CheckProtectedWindow(targetWin, allowProtected);
                if (protErr != null)
                {
                    return ToolError(protErr);
                }

                bool defaultFocus = !background && (action != "inspect") && (action != "scroll_into_view");
                bool focusFirst = GetBool(args, "focus_first", defaultFocus);
                if (focusFirst)
                {
                    FocusWindowHandle(targetWin.Hwnd);
                    Thread.Sleep(40);
                    targetWin = GetWindowEntry(targetWin.Hwnd) ?? targetWin;
                }

                string exactName = GetString(args, "name", null);
                string nameContains = GetString(args, "name_contains", null);
                string automationId = GetString(args, "automation_id", null);
                string controlTypeFilter = GetString(args, "control_type", null);
                bool interactiveOnly = GetBool(args, "interactive_only", action == "inspect");
                int maxDepth = ClampInt(GetInt(args, "max_depth", 8), 1, 20);
                int maxElements = ClampInt(GetInt(args, "max_elements", action == "inspect" ? 80 : 20), 1, 300);
                int timeoutMs = ClampInt(GetInt(args, "timeout_ms", 2500), 200, 10000);
                int index = Math.Max(0, GetInt(args, "index", 0));

                if (action != "inspect" && string.IsNullOrWhiteSpace(exactName) && string.IsNullOrWhiteSpace(nameContains) &&
                    string.IsNullOrWhiteSpace(automationId) && string.IsNullOrWhiteSpace(controlTypeFilter))
                {
                    return ToolError("ui(action='" + action + "') requires 'ref' or at least one filter: name, name_contains, automation_id, or control_type.");
                }

                bool timedOut;
                List<UiMatch> matches = FindUiElementsWithTimeout(
                    targetWin.Hwnd,
                    exactName,
                    nameContains,
                    automationId,
                    controlTypeFilter,
                    interactiveOnly,
                    action == "scroll_into_view",
                    maxDepth,
                    action == "inspect" ? maxElements : Math.Max(maxElements, index + 5),
                    timeoutMs,
                    out timedOut
                );

                Rectangle inspectWinRect = targetWin.Bounds;

                if (action == "inspect")
                {
                    bool compact = GetBool(args, "compact", false);
                    bool isRemoteCanvas = IsRemoteCanvasProcess(targetWin.ProcessName);
                    PopulateUiRefCache(targetWin.Hwnd, inspectWinRect, matches);
                    if (compact)
                    {
                        List<string> lines = new List<string>(matches.Count);
                        for (int i = 0; i < matches.Count; i++)
                        {
                            lines.Add(FormatUiMatchCompact(matches[i]));
                        }
                        Dictionary<string, object> compactRes = Dict(
                            "ok", true,
                            "compact", true,
                            "window", WindowEntryToDict(targetWin),
                            "count", lines.Count,
                            "truncated", timedOut || lines.Count >= maxElements,
                            "lines", lines
                        );
                        if (isRemoteCanvas)
                        {
                            compactRes["hint"] = GetRemoteCanvasHint(targetWin.ProcessName);
                        }
                        return ToolJson(compactRes);
                    }

                    List<object> items = new List<object>();
                    for (int i = 0; i < matches.Count; i++)
                    {
                        items.Add(UiMatchToDict(matches[i], inspectWinRect));
                    }
                    Dictionary<string, object> inspectRes = Dict(
                        "ok", true,
                        "window", WindowEntryToDict(targetWin),
                        "count", items.Count,
                        "truncated", timedOut || items.Count >= maxElements,
                        "elements", items
                    );
                    if (isRemoteCanvas)
                    {
                        inspectRes["hint"] = GetRemoteCanvasHint(targetWin.ProcessName);
                    }
                    return ToolJson(inspectRes);
                }

                if (matches.Count == 0)
                {
                    return ToolError("No matching UI element found in window '" + targetWin.Title + "' (" + targetWin.ProcessName + ").");
                }
                if (index >= matches.Count)
                {
                    return ToolError(string.Format(CultureInfo.InvariantCulture, "Requested index {0}, but only {1} matching UI elements were found.", index, matches.Count));
                }

                chosen = matches[index];
            }

            Rectangle winRect = targetWin.Bounds;
            int waitAfterMs = ClampInt(GetInt(args, "wait_after_ms", 0), 0, 30000);

            if (action == "click")
            {
                bool useInvoke = GetBool(args, "use_invoke", background);
                string button = (GetString(args, "button", "left") ?? "left").Trim().ToLowerInvariant();
                int clicks = ClampInt(GetInt(args, "clicks", 1), 1, 5);
                bool restoreCursor = GetBool(args, "restore_cursor", false);
                bool highlight = GetBool(args, "highlight", true);
                string methodUsed = "mouse_click";

                bool hasValidBounds = chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0;
                if (background)
                {
                    if (button == "left" && clicks == 1 && TryInvokeUiElement(chosen.Element, out methodUsed))
                    {
                        if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                        {
                            return BuildKillSwitchAbortResult(Dict("background", true, "method", methodUsed));
                        }
                        RefreshUiMatch(chosen);
                        return ToolJson(Dict("ok", true, "background", true, "method", methodUsed, "element", UiMatchToDict(chosen, winRect)));
                    }

                    IntPtr bgHwnd;
                    Point bgClient;
                    if (TryBackgroundClickUiElement(chosen, targetWin.Hwnd, button, clicks, out methodUsed, out bgHwnd, out bgClient))
                    {
                        if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                        {
                            return BuildKillSwitchAbortResult(Dict("background", true, "method", methodUsed));
                        }
                        RefreshUiMatch(chosen);
                        return ToolJson(Dict(
                            "ok", true,
                            "background", true,
                            "method", methodUsed,
                            "hwnd", bgHwnd.ToInt64(),
                            "client", PointToDict(bgClient.X, bgClient.Y),
                            "element", UiMatchToDict(chosen, winRect)
                        ));
                    }
                    return ToolError("Background click failed: element does not support UIA invoke patterns and has no valid clickable bounds or handle.");
                }

                if (useInvoke || !hasValidBounds)
                {
                    if (TryInvokeUiElement(chosen.Element, out methodUsed))
                    {
                        if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                        {
                            return BuildKillSwitchAbortResult(Dict("method", methodUsed));
                        }
                        RefreshUiMatch(chosen);
                        return ToolJson(Dict("ok", true, "method", methodUsed, "element", UiMatchToDict(chosen, winRect)));
                    }
                    if (!hasValidBounds)
                    {
                        return ToolError("Matched UI element has empty bounds and does not support UIA Invoke/Toggle/Selection patterns.");
                    }
                    methodUsed = "mouse_click";
                }

                int cx = chosen.Bounds.X + chosen.Bounds.Width / 2;
                int cy = chosen.Bounds.Y + chosen.Bounds.Height / 2;
                string ptProtErr = CheckProtectedAtPoint(cx, cy, allowProtected);
                if (ptProtErr != null)
                {
                    return ToolError(ptProtErr);
                }

                Native.POINT origCursor = GetCursorPosition();
                bool cursorRestored = false;
                try
                {
                    ClickAtPoint(cx, cy, button, clicks, "click", highlight);
                }
                catch
                {
                    if (!useInvoke && TryInvokeUiElement(chosen.Element, out methodUsed))
                    {
                        if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                        {
                            return BuildKillSwitchAbortResult(Dict("method", methodUsed));
                        }
                        RefreshUiMatch(chosen);
                        return ToolJson(Dict("ok", true, "method", methodUsed, "element", UiMatchToDict(chosen, winRect)));
                    }
                    throw;
                }

                if (restoreCursor)
                {
                    bool sleptRestore = KillSwitch.SleepInterruptible(25);
                    MoveMouseTo(origCursor.X, origCursor.Y);
                    cursorRestored = true;
                    if (!sleptRestore)
                    {
                        return BuildKillSwitchAbortResult(Dict("method", methodUsed, "clicked", PointToDict(cx, cy), "cursor_restored", true));
                    }
                }

                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("method", methodUsed, "clicked", PointToDict(cx, cy)));
                }
                RefreshUiMatch(chosen);

                Dictionary<string, object> clickRes = Dict(
                    "ok", true,
                    "method", methodUsed,
                    "clicked", PointToDict(cx, cy),
                    "element", UiMatchToDict(chosen, winRect)
                );
                if (cursorRestored)
                {
                    clickRes["cursor_restored"] = true;
                }
                return ToolJson(clickRes);
            }

            if (action == "set_text")
            {
                string text = GetString(args, "text", null);
                if (text == null)
                {
                    return ToolError("Missing required parameter 'text' for ui(action='set_text').");
                }
                bool clearFirst = GetBool(args, "clear_first", true);
                bool pressEnter = GetBool(args, "press_enter", false);
                string methodUsed = "click_and_type";

                bool setViaPattern = false;
                if (background || !pressEnter)
                {
                    try
                    {
                        object patObj;
                        if (chosen.Element.TryGetCurrentPattern(ValuePattern.Pattern, out patObj))
                        {
                            ValuePattern vp = (ValuePattern)patObj;
                            if (!vp.Current.IsReadOnly)
                            {
                                string toWrite = text;
                                if (!clearFirst)
                                {
                                    string existing = null;
                                    try { existing = vp.Current.Value; } catch { }
                                    toWrite = (existing ?? "") + text;
                                }
                                vp.SetValue(toWrite);
                                setViaPattern = true;
                                methodUsed = "value_pattern";
                            }
                        }
                    }
                    catch
                    {
                        setViaPattern = false;
                    }
                }

                if (setViaPattern && pressEnter && background)
                {
                    IntPtr enterHwnd = GetUiElementTargetHandle(chosen.Element, targetWin.Hwnd);
                    PostBackgroundKeyTap(enterHwnd, 0x0D, 20);
                }

                if (!setViaPattern && background)
                {
                    IntPtr editHwnd = GetUiElementTargetHandle(chosen.Element, targetWin.Hwnd);
                    if (!BackgroundTypeTextToHandle(editHwnd, text, clearFirst, pressEnter, 2))
                    {
                        return BuildKillSwitchAbortResult(Dict("background", true, "method", "win32_postmessage_char"));
                    }
                    methodUsed = "win32_postmessage_char";
                    setViaPattern = true;
                }

                if (!setViaPattern)
                {
                    if (chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0)
                    {
                        int cx = chosen.Bounds.X + chosen.Bounds.Width / 2;
                        int cy = chosen.Bounds.Y + chosen.Bounds.Height / 2;
                        ClickAtPoint(cx, cy, "left", 1, "click");
                        Thread.Sleep(35);
                    }
                    else
                    {
                        try { chosen.Element.SetFocus(); } catch { }
                        Thread.Sleep(35);
                    }

                    if (clearFirst)
                    {
                        SendKeyCombo(new ushort[] { 0xA2, 0x41 }, 20, false);
                        Thread.Sleep(25);
                        SendVirtualKeyTap(0x08, 20, false);
                        Thread.Sleep(25);
                    }
                    if (!TypeTextInternal(text, 3, false, pressEnter))
                    {
                        return BuildKillSwitchAbortResult(Dict("background", false, "method", methodUsed));
                    }
                }

                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("background", background, "method", methodUsed));
                }
                RefreshUiMatch(chosen);
                return ToolJson(Dict("ok", true, "background", background, "method", methodUsed, "length", text.Length, "pressed_enter", pressEnter, "element", UiMatchToDict(chosen, winRect)));
            }

            if (action == "select")
            {
                string methodUsed = null;
                bool selected = false;
                try
                {
                    object patObj;
                    if (chosen.Element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out patObj))
                    {
                        ((SelectionItemPattern)patObj).Select();
                        selected = true;
                        methodUsed = "uia_select";
                    }
                }
                catch { }

                if (!selected)
                {
                    if (background)
                    {
                        if (TryInvokeUiElement(chosen.Element, out methodUsed))
                        {
                            selected = true;
                        }
                        else
                        {
                            IntPtr bgHwnd;
                            Point bgClient;
                            if (TryBackgroundClickUiElement(chosen, targetWin.Hwnd, "left", 1, out methodUsed, out bgHwnd, out bgClient))
                            {
                                selected = true;
                            }
                        }
                        if (!selected)
                        {
                            return ToolError("Element does not support SelectionItemPattern and could not be selected in background mode.");
                        }
                    }
                    else if (chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0)
                    {
                        int cx = chosen.Bounds.X + chosen.Bounds.Width / 2;
                        int cy = chosen.Bounds.Y + chosen.Bounds.Height / 2;
                        ClickAtPoint(cx, cy, "left", 1, "click");
                        selected = true;
                        methodUsed = "mouse_click_fallback";
                    }
                    else
                    {
                        return ToolError("Element does not support SelectionItemPattern and has no clickable bounds.");
                    }
                }

                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("action", "select", "background", background, "method", methodUsed));
                }
                RefreshUiMatch(chosen);
                return ToolJson(Dict("ok", true, "action", "select", "background", background, "method", methodUsed, "element", UiMatchToDict(chosen, winRect)));
            }

            if (action == "toggle")
            {
                bool? desiredState = ParseDesiredToggleState(args);
                string methodUsed = null;
                bool toggled = false;
                bool handled = false;

                try
                {
                    object patObj;
                    if (chosen.Element.TryGetCurrentPattern(TogglePattern.Pattern, out patObj))
                    {
                        TogglePattern tp = (TogglePattern)patObj;
                        ToggleState currentState = tp.Current.ToggleState;
                        if (desiredState.HasValue)
                        {
                            ToggleState wanted = desiredState.Value ? ToggleState.On : ToggleState.Off;
                            if (currentState == wanted)
                            {
                                methodUsed = "uia_toggle_noop";
                                toggled = false;
                                handled = true;
                            }
                            else
                            {
                                tp.Toggle();
                                toggled = true;
                                methodUsed = "uia_toggle";
                                handled = true;
                                try
                                {
                                    if (tp.Current.ToggleState != wanted)
                                    {
                                        Thread.Sleep(30);
                                        tp.Toggle();
                                    }
                                }
                                catch { }
                            }
                        }
                        else
                        {
                            tp.Toggle();
                            toggled = true;
                            methodUsed = "uia_toggle";
                            handled = true;
                        }
                    }
                }
                catch
                {
                    handled = false;
                }

                if (!handled)
                {
                    if (background)
                    {
                        IntPtr bgHwnd;
                        Point bgClient;
                        if (TryInvokeUiElement(chosen.Element, out methodUsed))
                        {
                            toggled = true;
                            handled = true;
                        }
                        else if (TryBackgroundClickUiElement(chosen, targetWin.Hwnd, "left", 1, out methodUsed, out bgHwnd, out bgClient))
                        {
                            toggled = true;
                            handled = true;
                        }
                        if (!handled)
                        {
                            return ToolError("Element does not support TogglePattern and could not be toggled in background mode.");
                        }
                    }
                    else if (chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0)
                    {
                        int cx = chosen.Bounds.X + chosen.Bounds.Width / 2;
                        int cy = chosen.Bounds.Y + chosen.Bounds.Height / 2;
                        ClickAtPoint(cx, cy, "left", 1, "click");
                        toggled = true;
                        methodUsed = "mouse_click_fallback";
                    }
                    else
                    {
                        return ToolError("Element does not support TogglePattern and has no clickable bounds.");
                    }
                }

                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("action", "toggle", "background", background, "method", methodUsed));
                }
                RefreshUiMatch(chosen);
                Dictionary<string, object> toggleRes = Dict(
                    "ok", true,
                    "action", "toggle",
                    "background", background,
                    "method", methodUsed,
                    "toggled", toggled,
                    "element", UiMatchToDict(chosen, winRect)
                );
                if (chosen.IsChecked != null)
                {
                    toggleRes["is_checked"] = chosen.IsChecked;
                }
                return ToolJson(toggleRes);
            }

            if (action == "scroll_into_view")
            {
                bool scrolled = false;
                string methodUsed = null;
                try
                {
                    object patObj;
                    if (chosen.Element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out patObj))
                    {
                        ((ScrollItemPattern)patObj).ScrollIntoView();
                        scrolled = true;
                        methodUsed = "uia_scroll_into_view";
                    }
                }
                catch { }

                if (!scrolled)
                {
                    bool isCurrentlyOffscreen = true;
                    try { isCurrentlyOffscreen = chosen.Element.Current.IsOffscreen; } catch { }
                    if (!isCurrentlyOffscreen && chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0)
                    {
                        methodUsed = "already_visible";
                    }
                    else
                    {
                        return ToolError("Matched UI element does not support UIA ScrollItemPattern.");
                    }
                }

                if (!KillSwitch.SleepInterruptible(Math.Max(50, waitAfterMs)))
                {
                    return BuildKillSwitchAbortResult(Dict("action", "scroll_into_view", "method", methodUsed));
                }
                RefreshUiMatch(chosen);
                if (!string.IsNullOrEmpty(chosen.RefId))
                {
                    UpdateCachedRefBounds(chosen.RefId, chosen.Bounds, winRect);
                }
                return ToolJson(Dict("ok", true, "action", "scroll_into_view", "scrolled", scrolled, "method", methodUsed, "element", UiMatchToDict(chosen, winRect)));
            }

            return ToolError("Unknown ui action '" + action + "'.");
        }

        private static bool? ParseDesiredToggleState(Dictionary<string, object> args)
        {
            if (args == null || !args.ContainsKey("desired_state") || args["desired_state"] == null)
            {
                return null;
            }
            object val = args["desired_state"];
            if (val is bool) return (bool)val;
            string s = Convert.ToString(val, CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
            if (s == "true" || s == "on" || s == "1" || s == "checked") return true;
            if (s == "false" || s == "off" || s == "0" || s == "unchecked") return false;
            return null;
        }

        private static Dictionary<string, object> ExecuteUiWait(Dictionary<string, object> args)
        {
            string state = (GetString(args, "state", "exists") ?? "exists").Trim().ToLowerInvariant();
            if (state != "exists" && state != "gone" && state != "enabled")
            {
                return ToolError("Invalid ui wait state '" + state + "'. Use 'exists', 'gone', or 'enabled'.");
            }

            int timeoutMs = ClampInt(GetInt(args, "timeout_ms", 15000), 0, 60000);
            int pollMs = ClampInt(GetInt(args, "poll_ms", 200), 50, 5000);
            int maxDepth = ClampInt(GetInt(args, "max_depth", 8), 1, 20);
            int index = Math.Max(0, GetInt(args, "index", 0));
            bool interactiveOnly = GetBool(args, "interactive_only", false);
            bool focusFirst = GetBool(args, "focus_first", false);
            bool allowProtected = GetBool(args, "allow_protected", false);

            string refId;
            string refErr;
            bool hasRef = TryParseRefId(args, out refId, out refErr);
            if (refErr != null)
            {
                return ToolError(refErr);
            }

            string exactName = GetString(args, "name", null);
            string nameContains = GetString(args, "name_contains", null);
            string automationId = GetString(args, "automation_id", null);
            string controlTypeFilter = GetString(args, "control_type", null);

            if (!hasRef && string.IsNullOrWhiteSpace(exactName) && string.IsNullOrWhiteSpace(nameContains) &&
                string.IsNullOrWhiteSpace(automationId) && string.IsNullOrWhiteSpace(controlTypeFilter))
            {
                return ToolError("ui(action='wait') requires 'ref' or at least one filter: name, name_contains, automation_id, or control_type.");
            }

            Dictionary<string, object> winSel = ExtractWindowSelector(args);
            Stopwatch sw = Stopwatch.StartNew();

            while (true)
            {
                if (KillSwitch.IsAborted())
                {
                    return BuildKillSwitchAbortResult(Dict("matched", false, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }

                if (hasRef)
                {
                    UiMatch m;
                    WindowEntry refWin;
                    string resolveErr;
                    bool alive = ResolveUiRef(refId, false, out m, out refWin, out resolveErr);
                    if (refWin != null)
                    {
                        string protErr = CheckProtectedWindow(refWin, allowProtected);
                        if (protErr != null)
                        {
                            return ToolError(protErr);
                        }
                    }
                    if (state == "gone" && !alive)
                    {
                        return ToolJson(Dict("ok", true, "matched", true, "state", state, "ref", refId, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                    }
                    if (state == "exists" && alive)
                    {
                        if (focusFirst && refWin != null) FocusWindowHandle(refWin.Hwnd);
                        return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds, "element", UiMatchToDict(m, refWin.Bounds)));
                    }
                    if (state == "enabled" && alive && m.IsEnabled)
                    {
                        if (focusFirst && refWin != null) FocusWindowHandle(refWin.Hwnd);
                        return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds, "element", UiMatchToDict(m, refWin.Bounds)));
                    }
                }
                else
                {
                    WindowEntry targetWin;
                    if (winSel != null)
                    {
                        targetWin = FindFirstMatchingWindow(winSel);
                    }
                    else
                    {
                        IntPtr fg = Native.GetForegroundWindow();
                        targetWin = fg != IntPtr.Zero ? GetWindowEntry(fg) : null;
                    }

                    if (targetWin == null)
                    {
                        if (state == "gone")
                        {
                            return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                        }
                    }
                    else
                    {
                        string protErr = CheckProtectedWindow(targetWin, allowProtected);
                        if (protErr != null)
                        {
                            return ToolError(protErr);
                        }

                        int remaining = Math.Max(300, timeoutMs - (int)sw.ElapsedMilliseconds);
                        int bfsBudget = Math.Min(2000, remaining);
                        bool timedOut;
                        List<UiMatch> matches = FindUiElementsWithTimeout(
                            targetWin.Hwnd,
                            exactName,
                            nameContains,
                            automationId,
                            controlTypeFilter,
                            interactiveOnly,
                            false,
                            maxDepth,
                            index + 1,
                            bfsBudget,
                            out timedOut
                        );

                        bool found = matches.Count > index;
                        if (state == "exists" && found)
                        {
                            if (focusFirst) FocusWindowHandle(targetWin.Hwnd);
                            return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds, "element", UiMatchToDict(matches[index], targetWin.Bounds)));
                        }
                        if (state == "gone" && !found)
                        {
                            return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                        }
                        if (state == "enabled" && found && matches[index].IsEnabled)
                        {
                            if (focusFirst) FocusWindowHandle(targetWin.Hwnd);
                            return ToolJson(Dict("ok", true, "matched", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds, "element", UiMatchToDict(matches[index], targetWin.Bounds)));
                        }
                    }
                }

                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    return ToolJson(Dict("ok", false, "matched", false, "timed_out", true, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }

                int sleepTime = Math.Min(pollMs, Math.Max(20, timeoutMs - (int)sw.ElapsedMilliseconds));
                if (!KillSwitch.SleepInterruptible(sleepTime))
                {
                    return BuildKillSwitchAbortResult(Dict("matched", false, "state", state, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                }
            }
        }

        private static bool TryInvokeUiElement(AutomationElement el, out string methodUsed)
        {
            methodUsed = null;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                {
                    ((InvokePattern)pat).Invoke();
                    methodUsed = "uia_invoke";
                    return true;
                }
            }
            catch { }

            try
            {
                object pat;
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                {
                    ((TogglePattern)pat).Toggle();
                    methodUsed = "uia_toggle";
                    return true;
                }
            }
            catch { }

            try
            {
                object pat;
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pat))
                {
                    ((SelectionItemPattern)pat).Select();
                    methodUsed = "uia_select";
                    return true;
                }
            }
            catch { }

            try
            {
                object pat;
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out pat))
                {
                    ExpandCollapsePattern ecp = (ExpandCollapsePattern)pat;
                    if (ecp.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) ecp.Expand();
                    else ecp.Collapse();
                    methodUsed = "uia_expand_collapse";
                    return true;
                }
            }
            catch { }

            try
            {
                int childHwnd = el.Current.NativeWindowHandle;
                if (childHwnd != 0 && el.Current.ControlType == ControlType.Button)
                {
                    Native.PostMessage(new IntPtr(childHwnd), Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                    methodUsed = "win32_bm_click";
                    return true;
                }
            }
            catch { }

            return false;
        }

        private static Dictionary<string, object> UiMatchToDict(UiMatch m, Rectangle winRect)
        {
            int cx = m.Bounds.X + m.Bounds.Width / 2;
            int cy = m.Bounds.Y + m.Bounds.Height / 2;
            Dictionary<string, object> d = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(m.RefId))
            {
                d["ref"] = m.RefId;
            }
            d["name"] = m.Name ?? "";
            d["control_type"] = m.ControlTypeName ?? "";
            if (!string.IsNullOrEmpty(m.AutomationId))
            {
                d["automation_id"] = m.AutomationId;
            }
            if (!string.IsNullOrEmpty(m.Value))
            {
                d["value"] = m.Value;
            }
            d["is_enabled"] = m.IsEnabled;
            d["is_password"] = m.IsPassword;
            if (m.IsChecked != null)
            {
                d["is_checked"] = m.IsChecked;
            }
            if (m.IsSelected.HasValue)
            {
                d["is_selected"] = m.IsSelected.Value;
            }
            if (m.IsExpanded != null)
            {
                d["is_expanded"] = m.IsExpanded;
            }
            d["bounds"] = RectToDict(m.Bounds);
            d["center"] = PointToDict(cx, cy);
            if (winRect.Width > 1 && winRect.Height > 1 && m.Bounds.Width > 0 && m.Bounds.Height > 0)
            {
                int nx = ClampInt((int)Math.Round(((cx - winRect.X) * 1000.0) / (winRect.Width - 1)), 0, 1000);
                int ny = ClampInt((int)Math.Round(((cy - winRect.Y) * 1000.0) / (winRect.Height - 1)), 0, 1000);
                d["window_norm"] = PointToDict(nx, ny);
            }
            return d;
        }

        private static string EscapeCompactText(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(Math.Min(text.Length, maxLen + 4));
            for (int i = 0; i < text.Length; i++)
            {
                if (sb.Length >= maxLen)
                {
                    sb.Append("...");
                    break;
                }
                char c = text[i];
                if (c == '"') sb.Append("\\\"");
                else if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string FormatUiMatchCompact(UiMatch m)
        {
            StringBuilder sb = new StringBuilder(96);
            if (!string.IsNullOrEmpty(m.RefId))
            {
                sb.Append('[').Append(m.RefId).Append("] ");
            }
            string ct = !string.IsNullOrEmpty(m.ControlTypeName) ? m.ControlTypeName : "Element";
            sb.Append(ct);

            if (!string.IsNullOrEmpty(m.Name))
            {
                sb.Append(" \"").Append(EscapeCompactText(m.Name, 80)).Append('"');
            }
            if (!string.IsNullOrEmpty(m.AutomationId))
            {
                sb.Append(" id=").Append(EscapeCompactText(m.AutomationId, 48));
            }
            if (m.Bounds.Width > 0 && m.Bounds.Height > 0)
            {
                int cx = m.Bounds.X + m.Bounds.Width / 2;
                int cy = m.Bounds.Y + m.Bounds.Height / 2;
                sb.Append(" @(").Append(cx.ToString(CultureInfo.InvariantCulture)).Append(',').Append(cy.ToString(CultureInfo.InvariantCulture)).Append(')');
            }
            sb.Append(m.IsEnabled ? " enabled" : " disabled");
            if (m.IsPassword)
            {
                sb.Append(" password");
            }
            if (m.IsChecked != null)
            {
                if (m.IsChecked == "on") sb.Append(" checked");
                else if (m.IsChecked == "off") sb.Append(" unchecked");
                else sb.Append(" checked=").Append(m.IsChecked);
            }
            if (m.IsSelected.HasValue && m.IsSelected.Value)
            {
                sb.Append(" selected");
            }
            if (m.IsExpanded != null)
            {
                if (m.IsExpanded is bool)
                {
                    sb.Append(((bool)m.IsExpanded) ? " expanded" : " collapsed");
                }
                else
                {
                    sb.Append(" expanded=").Append(Convert.ToString(m.IsExpanded, CultureInfo.InvariantCulture));
                }
            }
            if (m.IsPassword)
            {
                sb.Append(" val=\"[REDACTED]\"");
            }
            else if (!string.IsNullOrEmpty(m.Value))
            {
                sb.Append(" val=\"").Append(EscapeCompactText(m.Value, 60)).Append('"');
            }
            return sb.ToString();
        }

        private sealed class UiBfsNode
        {
            public AutomationElement Element;
            public int Depth;
        }

        private static List<UiMatch> FindUiElementsWithTimeout(
            IntPtr hwnd,
            string exactName,
            string nameContains,
            string automationId,
            string controlTypeFilter,
            bool interactiveOnly,
            bool includeOffscreen,
            int maxDepth,
            int maxElements,
            int timeoutMs,
            out bool timedOut)
        {
            List<UiMatch> results = new List<UiMatch>();
            bool didTimeout = false;
            Exception workerEx = null;

            bool hasSpecificFilter = !string.IsNullOrWhiteSpace(exactName) ||
                                     !string.IsNullOrWhiteSpace(nameContains) ||
                                     !string.IsNullOrWhiteSpace(automationId) ||
                                     !string.IsNullOrWhiteSpace(controlTypeFilter);

            Thread worker = new Thread(delegate()
            {
                try
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    AutomationElement root = AutomationElement.FromHandle(hwnd);
                    if (root == null) return;

                    TreeWalker walker = TreeWalker.ControlViewWalker;
                    Queue<UiBfsNode> queue = new Queue<UiBfsNode>();
                    queue.Enqueue(new UiBfsNode { Element = root, Depth = 0 });

                    string normCtFilter = string.IsNullOrWhiteSpace(controlTypeFilter)
                        ? null
                        : controlTypeFilter.Trim().ToLowerInvariant().Replace("controltype.", "");

                    while (queue.Count > 0 && results.Count < maxElements)
                    {
                        if (sw.ElapsedMilliseconds >= timeoutMs)
                        {
                            didTimeout = true;
                            break;
                        }

                        UiBfsNode cur = queue.Dequeue();
                        if (cur.Depth > 0)
                        {
                            UiMatch match = TryBuildUiMatch(cur.Element, exactName, nameContains, automationId, normCtFilter, interactiveOnly, includeOffscreen);
                            if (match != null)
                            {
                                results.Add(match);
                                if (results.Count >= maxElements)
                                {
                                    break;
                                }
                            }
                        }

                        if (cur.Depth >= maxDepth)
                        {
                            continue;
                        }

                        AutomationElement child = null;
                        try
                        {
                            child = walker.GetFirstChild(cur.Element);
                        }
                        catch
                        {
                            child = null;
                        }

                        int listItemCount = 0;
                        int totalChildren = 0;
                        while (child != null && totalChildren < 250)
                        {
                            if (sw.ElapsedMilliseconds >= timeoutMs)
                            {
                                didTimeout = true;
                                break;
                            }
                            totalChildren++;

                            bool enqueueChild = true;
                            if (!hasSpecificFilter)
                            {
                                try
                                {
                                    ControlType ct = child.Current.ControlType;
                                    if (ct == ControlType.ListItem || ct == ControlType.TreeItem || ct == ControlType.DataItem)
                                    {
                                        listItemCount++;
                                        if (listItemCount > 12)
                                        {
                                            enqueueChild = false;
                                        }
                                    }
                                }
                                catch
                                {
                                }
                            }

                            if (enqueueChild)
                            {
                                queue.Enqueue(new UiBfsNode { Element = child, Depth = cur.Depth + 1 });
                            }

                            try
                            {
                                child = walker.GetNextSibling(child);
                            }
                            catch
                            {
                                child = null;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    workerEx = ex;
                }
            });

            worker.IsBackground = true;
            worker.Start();
            if (!worker.Join(timeoutMs + 300))
            {
                didTimeout = true;
            }
            if (workerEx != null && results.Count == 0)
            {
                LogError("UIA inspection error: " + workerEx.Message);
            }

            timedOut = didTimeout;
            return results;
        }

        private static UiMatch TryBuildUiMatch(
            AutomationElement el,
            string exactName,
            string nameContains,
            string automationId,
            string normCtFilter,
            bool interactiveOnly,
            bool includeOffscreen)
        {
            try
            {
                AutomationElement.AutomationElementInformation cur = el.Current;
                if (!includeOffscreen && cur.IsOffscreen)
                {
                    return null;
                }

                ControlType ct = cur.ControlType;
                if (interactiveOnly && (ct == null || !InteractiveControlTypes.Contains(ct)))
                {
                    return null;
                }

                string ctName = ct != null ? ct.ProgrammaticName.Replace("ControlType.", "") : "";
                if (normCtFilter != null && !string.Equals(ctName, normCtFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string elName = cur.Name ?? "";
                string elAutoId = cur.AutomationId ?? "";

                if (!string.IsNullOrWhiteSpace(exactName) &&
                    !string.Equals(elName.Trim(), exactName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(nameContains) &&
                    elName.IndexOf(nameContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(automationId) &&
                    !string.Equals(elAutoId.Trim(), automationId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                Rectangle bounds = ReadBoundingRect(cur);

                if (interactiveOnly && bounds.IsEmpty && string.IsNullOrWhiteSpace(elName) && string.IsNullOrWhiteSpace(elAutoId))
                {
                    return null;
                }

                return BuildUiMatchFromElement(el, cur, bounds);
            }
            catch
            {
                return null;
            }
        }

        // ==================== Native Windows OCR Tool ====================

        private sealed class OcrTextMatch
        {
            public string Text;
            public string LineText;
            public Rectangle ScreenBounds;
        }

        private static Dictionary<string, object> ExecuteOcr(Dictionary<string, object> args)
        {
            string action = (GetString(args, "action", "read") ?? "read").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                action = "read";
            }

            if (action == "languages")
            {
                List<string> langs = NativeOcr.GetAvailableLanguages() ?? new List<string>();
                return ToolJson(Dict("ok", true, "action", "languages", "count", langs.Count, "languages", langs));
            }

            if (action != "read" && action != "find_text" && action != "click_text" && action != "wait_text")
            {
                return ToolError("Unknown ocr action '" + action + "'. Use 'read', 'find_text', 'click_text', 'wait_text', or 'languages'.");
            }

            string language = GetString(args, "language", null);
            string query = GetString(args, "text", null);
            bool exact = GetBool(args, "exact", false);
            int index = Math.Max(0, GetInt(args, "index", 0));
            bool allowProtected = GetBool(args, "allow_protected", false);

            if ((action == "find_text" || action == "click_text" || action == "wait_text") && string.IsNullOrWhiteSpace(query))
            {
                return ToolError("ocr(action='" + action + "') requires a non-empty 'text' parameter.");
            }

            if (action == "wait_text")
            {
                int timeoutMs = ClampInt(GetInt(args, "timeout_ms", 15000), 0, 60000);
                int pollMs = ClampInt(GetInt(args, "poll_ms", 300), 50, 5000);
                Stopwatch sw = Stopwatch.StartNew();

                while (true)
                {
                    if (KillSwitch.IsAborted())
                    {
                        return BuildKillSwitchAbortResult(Dict("action", "wait_text", "matched", false, "query", query, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                    }

                    Rectangle wRect;
                    string wTarget;
                    IntPtr wPrintHwnd;
                    WindowEntry wWin;
                    string wErr;
                    bool wBlocked;
                    if (!ResolveCaptureTarget(args, false, false, allowProtected, out wRect, out wTarget, out wPrintHwnd, out wWin, out wErr, out wBlocked))
                    {
                        if (wBlocked)
                        {
                            return ToolError(wErr);
                        }
                        if (sw.ElapsedMilliseconds >= timeoutMs)
                        {
                            return ToolJson(Dict("ok", false, "action", "wait_text", "matched", false, "timed_out", true, "query", query, "elapsed_ms", (int)sw.ElapsedMilliseconds, "error", wErr));
                        }
                        if (!KillSwitch.SleepInterruptible(Math.Min(pollMs, Math.Max(30, timeoutMs - (int)sw.ElapsedMilliseconds))))
                        {
                            return BuildKillSwitchAbortResult(Dict("action", "wait_text", "matched", false, "query", query, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                        }
                        continue;
                    }

                    OcrPageResult page;
                    Size bmpSize;
                    using (Bitmap bmp = CaptureTargetBitmap(wRect, wPrintHwnd))
                    {
                        bmpSize = bmp.Size;
                        page = NativeOcr.RecognizeBitmap(bmp, language);
                    }

                    if (KillSwitch.IsAborted())
                    {
                        return BuildKillSwitchAbortResult(Dict("action", "wait_text", "matched", false, "query", query, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                    }

                    if (page == null || !page.Ok)
                    {
                        return ToolError(page != null && !string.IsNullOrEmpty(page.Error) ? page.Error : "Native Windows OCR failed.");
                    }

                    List<OcrTextMatch> matches = FindOcrTextMatches(page, wRect, bmpSize, query, exact);
                    if (matches.Count > index)
                    {
                        List<object> matchDicts = OcrMatchesToList(matches, wRect);
                        return ToolJson(Dict(
                            "ok", true,
                            "action", "wait_text",
                            "matched", true,
                            "query", query,
                            "exact", exact,
                            "language", page.Language ?? "",
                            "target", wTarget,
                            "region", RectToDict(wRect),
                            "elapsed_ms", (int)sw.ElapsedMilliseconds,
                            "count", matches.Count,
                            "match", matchDicts[index],
                            "matches", matchDicts
                        ));
                    }

                    if (sw.ElapsedMilliseconds >= timeoutMs)
                    {
                        return ToolJson(Dict(
                            "ok", false,
                            "action", "wait_text",
                            "matched", false,
                            "timed_out", true,
                            "query", query,
                            "exact", exact,
                            "language", page.Language ?? "",
                            "target", wTarget,
                            "region", RectToDict(wRect),
                            "elapsed_ms", (int)sw.ElapsedMilliseconds
                        ));
                    }

                    if (!KillSwitch.SleepInterruptible(Math.Min(pollMs, Math.Max(30, timeoutMs - (int)sw.ElapsedMilliseconds))))
                    {
                        return BuildKillSwitchAbortResult(Dict("action", "wait_text", "matched", false, "query", query, "elapsed_ms", (int)sw.ElapsedMilliseconds));
                    }
                }
            }

            bool background = GetBool(args, "background", false);
            bool defaultFocus = (action == "click_text") && !background && (GetDict(args, "window") != null);

            Rectangle captureRect;
            string captureTarget;
            IntPtr printWindowHwnd;
            WindowEntry capturedWin;
            string targetErr;
            bool targetBlocked;
            if (!ResolveCaptureTarget(args, false, defaultFocus, allowProtected, out captureRect, out captureTarget, out printWindowHwnd, out capturedWin, out targetErr, out targetBlocked))
            {
                return ToolError(targetErr);
            }

            OcrPageResult ocrRes;
            Size capturedBmpSize;
            using (Bitmap bmp = CaptureTargetBitmap(captureRect, printWindowHwnd))
            {
                capturedBmpSize = bmp.Size;
                ocrRes = NativeOcr.RecognizeBitmap(bmp, language);
            }

            if (ocrRes == null || !ocrRes.Ok)
            {
                return ToolError(ocrRes != null && !string.IsNullOrEmpty(ocrRes.Error) ? ocrRes.Error : "Native Windows OCR failed.");
            }

            if (action == "read")
            {
                bool includeWords = GetBool(args, "include_words", false);
                bool compact = GetBool(args, "compact", true);
                bool useCompact = compact && !includeWords;

                List<object> lineDicts = new List<object>();
                if (ocrRes.Lines != null)
                {
                    for (int i = 0; i < ocrRes.Lines.Count; i++)
                    {
                        OcrLineResult line = ocrRes.Lines[i];
                        Rectangle lineScreen = BitmapRectToScreen(line.Bounds, captureRect, capturedBmpSize);
                        if (useCompact)
                        {
                            lineDicts.Add(OcrLineToCompactDict(line.Text ?? "", lineScreen, captureRect));
                        }
                        else
                        {
                            List<object> wordDicts = new List<object>();
                            if (line.Words != null)
                            {
                                for (int w = 0; w < line.Words.Count; w++)
                                {
                                    OcrWordResult word = line.Words[w];
                                    Rectangle wordScreen = BitmapRectToScreen(word.Bounds, captureRect, capturedBmpSize);
                                    Dictionary<string, object> wd = OcrRectToDict(word.Text ?? "", wordScreen, captureRect);
                                    wordDicts.Add(wd);
                                }
                            }
                            Dictionary<string, object> ld = OcrRectToDict(line.Text ?? "", lineScreen, captureRect);
                            ld["words"] = wordDicts;
                            lineDicts.Add(ld);
                        }
                    }
                }

                Dictionary<string, object> res = Dict(
                    "ok", true,
                    "action", "read",
                    "compact", useCompact,
                    "language", ocrRes.Language ?? "",
                    "target", captureTarget,
                    "region", RectToDict(captureRect),
                    "text", ocrRes.FullText ?? "",
                    "line_count", lineDicts.Count,
                    "lines", lineDicts
                );
                if (capturedWin != null)
                {
                    res["captured_window"] = WindowEntryToDict(capturedWin);
                    if (GetBool(args, "client_area", false))
                    {
                        res["client_area"] = true;
                    }
                }
                return ToolJson(res);
            }

            List<OcrTextMatch> foundMatches = FindOcrTextMatches(ocrRes, captureRect, capturedBmpSize, query, exact);
            List<object> foundDicts = OcrMatchesToList(foundMatches, captureRect);

            if (action == "find_text")
            {
                return ToolJson(Dict(
                    "ok", true,
                    "action", "find_text",
                    "query", query,
                    "exact", exact,
                    "language", ocrRes.Language ?? "",
                    "target", captureTarget,
                    "region", RectToDict(captureRect),
                    "found", foundMatches.Count > 0,
                    "count", foundMatches.Count,
                    "matches", foundDicts
                ));
            }

            // action == "click_text"
            if (foundMatches.Count == 0)
            {
                return ToolError("OCR text '" + query + "' was not found in " + captureTarget + ".");
            }
            if (index >= foundMatches.Count)
            {
                return ToolError(string.Format(CultureInfo.InvariantCulture, "Requested match index {0}, but only {1} OCR matches were found for '{2}'.", index, foundMatches.Count, query));
            }

            OcrTextMatch chosenMatch = foundMatches[index];
            int cx = chosenMatch.ScreenBounds.X + chosenMatch.ScreenBounds.Width / 2;
            int cy = chosenMatch.ScreenBounds.Y + chosenMatch.ScreenBounds.Height / 2;
            string button = (GetString(args, "button", "left") ?? "left").Trim().ToLowerInvariant();
            int clicks = ClampInt(GetInt(args, "clicks", 1), 1, 5);
            int waitAfterMs = ClampInt(GetInt(args, "wait_after_ms", 0), 0, 30000);
            bool restoreCursor = GetBool(args, "restore_cursor", false);
            bool highlight = GetBool(args, "highlight", true);

            bool usedBackground = false;
            bool cursorRestored = false;
            if (background)
            {
                if (capturedWin == null)
                {
                    return ToolError("ocr(action='click_text', background=true) requires a 'window' selector (or active_window=true).");
                }
                IntPtr bgHwnd;
                Point bgClient;
                BackgroundClickAtScreenPoint(capturedWin.Hwnd, IntPtr.Zero, cx, cy, button, clicks, "click", out bgHwnd, out bgClient);
                usedBackground = true;
            }
            else
            {
                string ptProtErr = CheckProtectedAtPoint(cx, cy, allowProtected);
                if (ptProtErr != null)
                {
                    return ToolError(ptProtErr);
                }
                Native.POINT origCursor = GetCursorPosition();
                ClickAtPoint(cx, cy, button, clicks, "click", highlight);
                if (restoreCursor)
                {
                    bool sleptRestore = KillSwitch.SleepInterruptible(25);
                    MoveMouseTo(origCursor.X, origCursor.Y);
                    cursorRestored = true;
                    if (!sleptRestore)
                    {
                        return BuildKillSwitchAbortResult(Dict("action", "click_text", "query", query, "clicked", PointToDict(cx, cy), "cursor_restored", true));
                    }
                }
            }

            if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
            {
                return BuildKillSwitchAbortResult(Dict("action", "click_text", "query", query, "clicked", PointToDict(cx, cy)));
            }

            Dictionary<string, object> clickTextRes = Dict(
                "ok", true,
                "action", "click_text",
                "query", query,
                "exact", exact,
                "language", ocrRes.Language ?? "",
                "button", button,
                "clicks", clicks,
                "background", usedBackground,
                "clicked", PointToDict(cx, cy),
                "match", foundDicts[index],
                "total_matches", foundMatches.Count
            );
            if (cursorRestored)
            {
                clickTextRes["cursor_restored"] = true;
            }
            return ToolJson(clickTextRes);
        }

        private static Rectangle BitmapRectToScreen(Rectangle bmpRect, Rectangle captureRect, Size bmpSize)
        {
            if (bmpSize.Width <= 0 || bmpSize.Height <= 0)
            {
                return new Rectangle(captureRect.X + bmpRect.X, captureRect.Y + bmpRect.Y, bmpRect.Width, bmpRect.Height);
            }
            double sx = (double)captureRect.Width / bmpSize.Width;
            double sy = (double)captureRect.Height / bmpSize.Height;
            int x = captureRect.X + (int)Math.Round(bmpRect.X * sx);
            int y = captureRect.Y + (int)Math.Round(bmpRect.Y * sy);
            int w = Math.Max(1, (int)Math.Round(bmpRect.Width * sx));
            int h = Math.Max(1, (int)Math.Round(bmpRect.Height * sy));
            return new Rectangle(x, y, w, h);
        }

        private static Dictionary<string, object> OcrLineToCompactDict(string text, Rectangle screenBounds, Rectangle captureRect)
        {
            int cx = screenBounds.X + screenBounds.Width / 2;
            int cy = screenBounds.Y + screenBounds.Height / 2;
            Dictionary<string, object> d = Dict(
                "text", text,
                "center", PointToDict(cx, cy)
            );
            if (captureRect.Width > 1 && captureRect.Height > 1)
            {
                int nx = ClampInt((int)Math.Round(((cx - captureRect.X) * 1000.0) / (captureRect.Width - 1)), 0, 1000);
                int ny = ClampInt((int)Math.Round(((cy - captureRect.Y) * 1000.0) / (captureRect.Height - 1)), 0, 1000);
                d["window_norm"] = PointToDict(nx, ny);
            }
            return d;
        }

        private static Dictionary<string, object> OcrRectToDict(string text, Rectangle screenBounds, Rectangle captureRect)
        {
            int cx = screenBounds.X + screenBounds.Width / 2;
            int cy = screenBounds.Y + screenBounds.Height / 2;
            Dictionary<string, object> d = Dict(
                "text", text,
                "bounds", RectToDict(screenBounds),
                "center", PointToDict(cx, cy)
            );
            if (captureRect.Width > 1 && captureRect.Height > 1)
            {
                int nx = ClampInt((int)Math.Round(((cx - captureRect.X) * 1000.0) / (captureRect.Width - 1)), 0, 1000);
                int ny = ClampInt((int)Math.Round(((cy - captureRect.Y) * 1000.0) / (captureRect.Height - 1)), 0, 1000);
                d["window_norm"] = PointToDict(nx, ny);
            }
            return d;
        }

        private static List<object> OcrMatchesToList(List<OcrTextMatch> matches, Rectangle captureRect)
        {
            List<object> list = new List<object>();
            for (int i = 0; i < matches.Count; i++)
            {
                Dictionary<string, object> d = OcrRectToDict(matches[i].Text, matches[i].ScreenBounds, captureRect);
                if (!string.IsNullOrEmpty(matches[i].LineText))
                {
                    d["line_text"] = matches[i].LineText;
                }
                list.Add(d);
            }
            return list;
        }

        private static string NormalizeOcrWhitespace(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length);
            bool inSpace = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!inSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        inSpace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    inSpace = false;
                }
            }
            if (sb.Length > 0 && sb[sb.Length - 1] == ' ')
            {
                sb.Length--;
            }
            return sb.ToString();
        }

        private static List<OcrTextMatch> FindOcrTextMatches(OcrPageResult page, Rectangle captureRect, Size bmpSize, string query, bool exact)
        {
            List<OcrTextMatch> matches = new List<OcrTextMatch>();
            if (page == null || page.Lines == null) return matches;

            string normQuery = NormalizeOcrWhitespace(query);
            if (normQuery.Length == 0) return matches;
            string compactQuery = normQuery.Replace(" ", "");

            for (int li = 0; li < page.Lines.Count; li++)
            {
                OcrLineResult line = page.Lines[li];
                string lineText = line.Text ?? "";
                List<OcrWordResult> words = line.Words;
                int beforeCount = matches.Count;

                if (words != null && words.Count > 0)
                {
                    if (exact)
                    {
                        for (int i = 0; i < words.Count; i++)
                        {
                            StringBuilder sb = new StringBuilder();
                            StringBuilder compactSb = new StringBuilder();
                            Rectangle unionRect = Rectangle.Empty;
                            bool matchedHere = false;
                            for (int j = i; j < words.Count; j++)
                            {
                                string wt = (words[j].Text ?? "").Trim();
                                if (sb.Length > 0 && wt.Length > 0) sb.Append(' ');
                                sb.Append(wt);
                                compactSb.Append(wt);
                                unionRect = unionRect.IsEmpty ? words[j].Bounds : Rectangle.Union(unionRect, words[j].Bounds);

                                string candidate = sb.ToString();
                                if (string.Equals(candidate, normQuery, StringComparison.OrdinalIgnoreCase) ||
                                    (compactQuery.Length > 0 && string.Equals(compactSb.ToString(), compactQuery, StringComparison.OrdinalIgnoreCase)))
                                {
                                    matches.Add(new OcrTextMatch
                                    {
                                        Text = candidate,
                                        LineText = lineText,
                                        ScreenBounds = BitmapRectToScreen(unionRect, captureRect, bmpSize)
                                    });
                                    i = j;
                                    matchedHere = true;
                                    break;
                                }
                                if (candidate.Length > normQuery.Length + 4)
                                {
                                    break;
                                }
                            }
                            if (matchedHere) continue;
                        }
                    }
                    else
                    {
                        // Space-joined word index mapping for accurate single-word AND multi-word phrase bounding boxes
                        int[] wStart = new int[words.Count];
                        int[] wEnd = new int[words.Count];
                        StringBuilder joined = new StringBuilder();
                        for (int k = 0; k < words.Count; k++)
                        {
                            if (k > 0) joined.Append(' ');
                            wStart[k] = joined.Length;
                            string wt = (words[k].Text ?? "").Trim();
                            joined.Append(wt);
                            wEnd[k] = joined.Length;
                        }
                        string joinedStr = joined.ToString();
                        int pos = 0;
                        while (pos < joinedStr.Length)
                        {
                            int foundIdx = joinedStr.IndexOf(normQuery, pos, StringComparison.OrdinalIgnoreCase);
                            if (foundIdx < 0) break;
                            int matchEnd = foundIdx + normQuery.Length;
                            Rectangle unionRect = Rectangle.Empty;
                            for (int k = 0; k < words.Count; k++)
                            {
                                if (wEnd[k] > foundIdx && wStart[k] < matchEnd)
                                {
                                    unionRect = unionRect.IsEmpty ? words[k].Bounds : Rectangle.Union(unionRect, words[k].Bounds);
                                }
                            }
                            if (unionRect.IsEmpty) unionRect = line.Bounds;
                            matches.Add(new OcrTextMatch
                            {
                                Text = joinedStr.Substring(foundIdx, normQuery.Length),
                                LineText = lineText,
                                ScreenBounds = BitmapRectToScreen(unionRect, captureRect, bmpSize)
                            });
                            pos = matchEnd;
                        }

                        // Compact-joined fallback (handles CJK or split-token words without spaces)
                        if (matches.Count == beforeCount && compactQuery.Length > 0)
                        {
                            int[] cStart = new int[words.Count];
                            int[] cEnd = new int[words.Count];
                            StringBuilder cJoined = new StringBuilder();
                            for (int k = 0; k < words.Count; k++)
                            {
                                cStart[k] = cJoined.Length;
                                cJoined.Append((words[k].Text ?? "").Trim());
                                cEnd[k] = cJoined.Length;
                            }
                            string cStr = cJoined.ToString();
                            int cPos = 0;
                            while (cPos < cStr.Length)
                            {
                                int foundIdx = cStr.IndexOf(compactQuery, cPos, StringComparison.OrdinalIgnoreCase);
                                if (foundIdx < 0) break;
                                int matchEnd = foundIdx + compactQuery.Length;
                                Rectangle unionRect = Rectangle.Empty;
                                for (int k = 0; k < words.Count; k++)
                                {
                                    if (cEnd[k] > foundIdx && cStart[k] < matchEnd)
                                    {
                                        unionRect = unionRect.IsEmpty ? words[k].Bounds : Rectangle.Union(unionRect, words[k].Bounds);
                                    }
                                }
                                if (unionRect.IsEmpty) unionRect = line.Bounds;
                                matches.Add(new OcrTextMatch
                                {
                                    Text = cStr.Substring(foundIdx, compactQuery.Length),
                                    LineText = lineText,
                                    ScreenBounds = BitmapRectToScreen(unionRect, captureRect, bmpSize)
                                });
                                cPos = matchEnd;
                            }
                        }
                    }
                }

                // Line-level fallback if words were empty or didn't produce a match
                if (matches.Count == beforeCount && !string.IsNullOrWhiteSpace(lineText))
                {
                    string normLine = NormalizeOcrWhitespace(lineText);
                    bool lineMatched = exact
                        ? string.Equals(normLine, normQuery, StringComparison.OrdinalIgnoreCase)
                        : normLine.IndexOf(normQuery, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (lineMatched && line.Bounds.Width > 0 && line.Bounds.Height > 0)
                    {
                        matches.Add(new OcrTextMatch
                        {
                            Text = lineText,
                            LineText = lineText,
                            ScreenBounds = BitmapRectToScreen(line.Bounds, captureRect, bmpSize)
                        });
                    }
                }
            }

            return matches;
        }

        // ==================== Screen-Diff Smart Wait Tool ====================

        private const int DiffThumbWidth = 64;
        private const int DiffThumbHeight = 36;
        private const int DiffLumaDeltaThreshold = 15;

        private static Dictionary<string, object> ExecuteWaitForChange(Dictionary<string, object> args)
        {
            string mode = (GetString(args, "mode", "change") ?? "change").Trim().ToLowerInvariant();
            if (mode != "change" && mode != "settle")
            {
                return ToolError("Invalid wait_for_change mode '" + mode + "'. Use 'change' or 'settle'.");
            }

            double thresholdPct = ClampDouble(GetDouble(args, "threshold_pct", 1.5), 0.0, 100.0);
            int stableMs = ClampInt(GetInt(args, "stable_ms", 500), 0, 60000);
            int timeoutMs = ClampInt(GetInt(args, "timeout_ms", 15000), 0, 60000);
            int pollMs = ClampInt(GetInt(args, "poll_ms", 150), 30, 5000);
            bool screenshotAfter = GetBool(args, "screenshot_after", false);
            bool allowProtected = GetBool(args, "allow_protected", false);
            bool clientArea = GetBool(args, "client_area", false);

            Rectangle captureRect;
            string captureTarget;
            IntPtr printWindowHwnd;
            WindowEntry capturedWin;
            string targetErr;
            bool targetBlocked;
            if (!ResolveCaptureTarget(args, false, false, allowProtected, out captureRect, out captureTarget, out printWindowHwnd, out capturedWin, out targetErr, out targetBlocked))
            {
                return ToolError(targetErr);
            }

            Stopwatch sw = Stopwatch.StartNew();
            byte[] baseline = CaptureGrayscaleThumbnail(captureRect, printWindowHwnd);
            byte[] prev = baseline;
            long stableStartMs = sw.ElapsedMilliseconds;
            double lastDiffPct = 0.0;
            int framesChecked = 0;
            bool matched = false;

            while (true)
            {
                if (KillSwitch.IsAborted())
                {
                    return BuildKillSwitchAbortResult(Dict("mode", mode, "elapsed_ms", (int)sw.ElapsedMilliseconds, "frames_checked", framesChecked, "target", captureTarget));
                }

                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    break;
                }

                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                int sleepMs = Math.Min(pollMs, Math.Max(20, remaining));
                if (!KillSwitch.SleepInterruptible(sleepMs))
                {
                    return BuildKillSwitchAbortResult(Dict("mode", mode, "elapsed_ms", (int)sw.ElapsedMilliseconds, "frames_checked", framesChecked, "target", captureTarget));
                }

                // Re-resolve dynamic window bounds if tracking a window
                if (capturedWin != null)
                {
                    WindowEntry refreshedWin = GetWindowEntry(capturedWin.Hwnd);
                    if (refreshedWin != null)
                    {
                        Rectangle liveRect = GetWindowTargetRect(refreshedWin, clientArea);
                        if (liveRect.Width > 0 && liveRect.Height > 0)
                        {
                            captureRect = liveRect;
                        }
                    }
                }

                byte[] current = CaptureGrayscaleThumbnail(captureRect, printWindowHwnd);
                framesChecked++;

                if (mode == "change")
                {
                    lastDiffPct = ComputeThumbnailDiffPercent(baseline, current);
                    bool changed = thresholdPct <= 0.0 ? (lastDiffPct > 0.0) : (lastDiffPct > thresholdPct);
                    if (changed)
                    {
                        matched = true;
                        break;
                    }
                }
                else
                {
                    lastDiffPct = ComputeThumbnailDiffPercent(prev, current);
                    prev = current;
                    if (lastDiffPct > thresholdPct)
                    {
                        stableStartMs = sw.ElapsedMilliseconds;
                    }
                    else if ((sw.ElapsedMilliseconds - stableStartMs) >= stableMs)
                    {
                        matched = true;
                        break;
                    }
                }
            }

            Dictionary<string, object> summary = new Dictionary<string, object>();
            summary["ok"] = matched;
            summary["matched"] = matched;
            if (!matched)
            {
                summary["timed_out"] = true;
            }
            summary["mode"] = mode;
            summary["diff_pct"] = Math.Round(lastDiffPct, 2);
            summary["threshold_pct"] = thresholdPct;
            if (mode == "settle")
            {
                summary["stable_ms"] = stableMs;
            }
            summary["elapsed_ms"] = (int)sw.ElapsedMilliseconds;
            summary["frames_checked"] = framesChecked;
            summary["target"] = captureTarget;
            summary["region"] = RectToDict(captureRect);
            if (clientArea && capturedWin != null)
            {
                summary["client_area"] = true;
            }

            if (screenshotAfter)
            {
                Dictionary<string, object> shotOpts = new Dictionary<string, object>();
                string[] copyKeys = new[] { "window", "active_window", "client_area", "region", "monitor", "use_print_window", "allow_protected" };
                for (int i = 0; i < copyKeys.Length; i++)
                {
                    if (args.ContainsKey(copyKeys[i]) && args[copyKeys[i]] != null)
                    {
                        shotOpts[copyKeys[i]] = args[copyKeys[i]];
                    }
                }
                Dictionary<string, object> shotResp = ExecuteTakeScreenshot(shotOpts);
                bool shotErr = GetBool(shotResp, "isError", false);
                if (!shotErr)
                {
                    List<object> shotContent = shotResp["content"] as List<object>;
                    if (shotContent != null && shotContent.Count >= 2)
                    {
                        Dictionary<string, object> textPart = shotContent[1] as Dictionary<string, object>;
                        if (textPart != null && textPart.ContainsKey("text"))
                        {
                            try { summary["screenshot"] = Json.Deserialize<Dictionary<string, object>>((string)textPart["text"]); } catch { }
                        }
                        List<object> combined = new List<object>();
                        combined.Add(shotContent[0]);
                        combined.Add(Dict("type", "text", "text", Json.Serialize(summary)));
                        return Dict("content", combined, "isError", false);
                    }
                }
                else
                {
                    summary["screenshot_error"] = ExtractToolTextPayload(shotResp);
                }
            }

            return ToolJson(summary);
        }

        private static byte[] CaptureGrayscaleThumbnail(Rectangle captureRect, IntPtr printWindowHwnd)
        {
            using (Bitmap raw = CaptureTargetBitmap(captureRect, printWindowHwnd))
            using (Bitmap thumb = new Bitmap(DiffThumbWidth, DiffThumbHeight, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(thumb))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.SmoothingMode = SmoothingMode.None;
                    g.DrawImage(raw, new Rectangle(0, 0, DiffThumbWidth, DiffThumbHeight));
                }

                byte[] luma = new byte[DiffThumbWidth * DiffThumbHeight];
                BitmapData bd = thumb.LockBits(new Rectangle(0, 0, DiffThumbWidth, DiffThumbHeight), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int stride = Math.Abs(bd.Stride);
                    byte[] pixels = new byte[stride * DiffThumbHeight];
                    Marshal.Copy(bd.Scan0, pixels, 0, pixels.Length);
                    int idx = 0;
                    for (int y = 0; y < DiffThumbHeight; y++)
                    {
                        int rowOffset = y * stride;
                        for (int x = 0; x < DiffThumbWidth; x++)
                        {
                            int p = rowOffset + x * 3;
                            int b = pixels[p];
                            int gVal = pixels[p + 1];
                            int r = pixels[p + 2];
                            luma[idx++] = (byte)((b * 29 + gVal * 150 + r * 77) >> 8);
                        }
                    }
                }
                finally
                {
                    thumb.UnlockBits(bd);
                }
                return luma;
            }
        }

        private static double ComputeThumbnailDiffPercent(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length == 0 || a.Length != b.Length)
            {
                return 0.0;
            }
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
            {
                int diff = a[i] - b[i];
                if (diff < 0) diff = -diff;
                if (diff > DiffLumaDeltaThreshold)
                {
                    changed++;
                }
            }
            return (changed * 100.0) / a.Length;
        }

        // ==================== Dedicated Clipboard Tool ====================

        private static Dictionary<string, object> ExecuteClipboard(Dictionary<string, object> args)
        {
            string action = (GetString(args, "action", "") ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                return ToolError("Missing required parameter 'action' ('get', 'set', or 'clear').");
            }

            if (action == "get")
            {
                int maxChars = ClampInt(GetInt(args, "max_chars", 50000), 1, 500000);
                bool hasText = false;
                string fullText = "";
                Exception lastEx = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        hasText = Clipboard.ContainsText();
                        fullText = hasText ? (Clipboard.GetText() ?? "") : "";
                        lastEx = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        if (attempt < 2) Thread.Sleep(25);
                    }
                }
                if (lastEx != null)
                {
                    return ToolError("Failed to read clipboard after 3 attempts: " + lastEx.Message);
                }

                bool truncated = fullText.Length > maxChars;
                string outText = truncated ? fullText.Substring(0, maxChars) : fullText;
                return ToolJson(Dict(
                    "ok", true,
                    "action", "get",
                    "has_text", hasText,
                    "text", outText,
                    "length", fullText.Length,
                    "returned_length", outText.Length,
                    "truncated", truncated
                ));
            }

            if (action == "set")
            {
                string text = GetString(args, "text", null);
                if (text == null)
                {
                    return ToolError("Missing required parameter 'text' for clipboard(action='set').");
                }
                Exception lastEx = ClipboardSetTextWithRetry(text);
                if (lastEx != null)
                {
                    return ToolError("Failed to write clipboard after 3 attempts: " + lastEx.Message);
                }
                return ToolJson(Dict("ok", true, "action", "set", "length", text.Length));
            }

            if (action == "clear")
            {
                Exception lastEx = ClipboardClearWithRetry();
                if (lastEx != null)
                {
                    return ToolError("Failed to clear clipboard after 3 attempts: " + lastEx.Message);
                }
                return ToolJson(Dict("ok", true, "action", "clear"));
            }

            return ToolError("Unknown clipboard action '" + action + "'. Use 'get', 'set', or 'clear'.");
        }

        private static Exception ClipboardSetTextWithRetry(string text)
        {
            Exception lastEx = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (string.IsNullOrEmpty(text))
                    {
                        Clipboard.Clear();
                    }
                    else
                    {
                        Clipboard.SetText(text);
                    }
                    return null;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (attempt < 2) Thread.Sleep(25);
                }
            }
            return lastEx;
        }

        private static Exception ClipboardClearWithRetry()
        {
            Exception lastEx = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Clipboard.Clear();
                    return null;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (attempt < 2) Thread.Sleep(25);
                }
            }
            return lastEx;
        }

        // ==================== User Failsafe Check ====================

        private static bool CheckUserFailsafe(bool checkMovement, out string reason)
        {
            reason = null;
            Native.POINT cur = GetCursorPosition();
            Rectangle vs = SystemInformation.VirtualScreen;

            if (cur.X <= vs.Left + 2 && cur.Y <= vs.Top + 2)
            {
                KillSwitch.ReleaseAllHeldInputs();
                reason = string.Format(
                    CultureInfo.InvariantCulture,
                    "Emergency failsafe triggered: cursor entered top-left corner ({0}, {1}).",
                    cur.X, cur.Y
                );
                return true;
            }

            if (checkMovement && _lastProgrammaticCursor.HasValue)
            {
                double dx = cur.X - _lastProgrammaticCursor.Value.X;
                double dy = cur.Y - _lastProgrammaticCursor.Value.Y;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > 120.0)
                {
                    KillSwitch.ReleaseAllHeldInputs();
                    reason = string.Format(
                        CultureInfo.InvariantCulture,
                        "Emergency failsafe triggered: user moved cursor {0}px away from expected position ({1},{2} -> {3},{4}).",
                        (int)Math.Round(dist),
                        _lastProgrammaticCursor.Value.X, _lastProgrammaticCursor.Value.Y,
                        cur.X, cur.Y
                    );
                    return true;
                }
            }

            return false;
        }

        // ==================== Batch Macro Tool (run_actions) ====================

        private static Dictionary<string, object> ExecuteRunActions(Dictionary<string, object> args)
        {
            List<Dictionary<string, object>> actions = GetDictList(args, "actions");
            if (actions.Count == 0)
            {
                return ToolError("Provide a non-empty 'actions' array.");
            }
            if (actions.Count > 100)
            {
                return ToolError("Too many actions in one batch (max 100).");
            }

            bool stopOnError = GetBool(args, "stop_on_error", true);
            bool failsafe = GetBool(args, "failsafe", true);
            bool hasTopRestoreCursor = args.ContainsKey("restore_cursor") && args["restore_cursor"] != null;
            bool topRestoreCursor = GetBool(args, "restore_cursor", false);
            bool hasTopHighlight = args.ContainsKey("highlight") && args["highlight"] != null;
            bool topHighlight = GetBool(args, "highlight", true);
            bool hasTopAllowProtected = args.ContainsKey("allow_protected") && args["allow_protected"] != null;
            bool topAllowProtected = GetBool(args, "allow_protected", false);
            int defaultDelayMs = ClampInt(GetInt(args, "default_delay_ms", 0), 0, 5000);
            bool screenshotAfter = GetBool(args, "screenshot_after", false);
            Dictionary<string, object> screenshotOpts = GetDict(args, "screenshot_options") ?? new Dictionary<string, object>();

            List<object> stepResults = new List<object>();
            int completed = 0;
            bool hadError = false;
            bool abortedByUser = false;
            string abortReason = null;
            bool hadAutomatedMouseStep = false;

            for (int i = 0; i < actions.Count; i++)
            {
                if (KillSwitch.IsAborted())
                {
                    KillSwitch.ReleaseAllHeldInputs();
                    abortedByUser = true;
                    abortReason = !string.IsNullOrEmpty(KillSwitch.AbortReason)
                        ? KillSwitch.AbortReason
                        : ("Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").");
                    hadError = true;
                    break;
                }

                if (failsafe)
                {
                    string fsReason;
                    if (CheckUserFailsafe(hadAutomatedMouseStep, out fsReason))
                    {
                        KillSwitch.ReleaseAllHeldInputs();
                        abortedByUser = true;
                        abortReason = fsReason;
                        hadError = true;
                        break;
                    }
                }

                Dictionary<string, object> step = actions[i];
                string stepType = (GetString(step, "type", "") ?? "").Trim().ToLowerInvariant();
                Dictionary<string, object> stepArgs = step;
                bool clonedStep = false;

                if ((stepType == "drag" || stepType == "mouse_drag") && !step.ContainsKey("failsafe"))
                {
                    stepArgs = CloneDict(step);
                    clonedStep = true;
                    stepArgs["failsafe"] = failsafe;
                }

                bool isClickStep = stepType == "click" || stepType == "mouse_click" || stepType == "ui_click" || stepType == "ocr_click" ||
                                   (stepType == "ocr" && string.Equals(GetString(step, "action", ""), "click_text", StringComparison.OrdinalIgnoreCase));
                if (isClickStep)
                {
                    if (hasTopRestoreCursor && !step.ContainsKey("restore_cursor"))
                    {
                        if (!clonedStep) { stepArgs = CloneDict(step); clonedStep = true; }
                        stepArgs["restore_cursor"] = topRestoreCursor;
                    }
                    if (hasTopHighlight && !step.ContainsKey("highlight"))
                    {
                        if (!clonedStep) { stepArgs = CloneDict(step); clonedStep = true; }
                        stepArgs["highlight"] = topHighlight;
                    }
                }

                if (hasTopAllowProtected && !step.ContainsKey("allow_protected"))
                {
                    if (!clonedStep) { stepArgs = CloneDict(step); clonedStep = true; }
                    stepArgs["allow_protected"] = topAllowProtected;
                }

                long moveSeqBefore = _programmaticMoveSeq;
                Dictionary<string, object> toolResp;

                try
                {
                    toolResp = DispatchBatchAction(stepType, stepArgs);
                }
                catch (Exception ex)
                {
                    toolResp = ToolError(ex.Message);
                }

                if (_programmaticMoveSeq > moveSeqBefore)
                {
                    hadAutomatedMouseStep = true;
                }

                bool isErr = GetBool(toolResp, "isError", false);
                object parsedPayload = ExtractToolTextPayload(toolResp);

                Dictionary<string, object> entry = new Dictionary<string, object>();
                entry["index"] = i;
                entry["type"] = stepType;
                entry["ok"] = !isErr;
                entry["result"] = parsedPayload;
                stepResults.Add(entry);

                Dictionary<string, object> payloadDict = parsedPayload as Dictionary<string, object>;
                if ((payloadDict != null && GetBool(payloadDict, "aborted_by_user", false)) || KillSwitch.IsAborted())
                {
                    KillSwitch.ReleaseAllHeldInputs();
                    abortedByUser = true;
                    abortReason = (payloadDict != null ? GetString(payloadDict, "abort_reason", null) : null)
                        ?? (!string.IsNullOrEmpty(KillSwitch.AbortReason) ? KillSwitch.AbortReason : "User failsafe triggered during action.");
                    hadError = true;
                    break;
                }

                if (isErr)
                {
                    hadError = true;
                    if (stopOnError)
                    {
                        break;
                    }
                }
                else
                {
                    completed++;
                }

                if (defaultDelayMs > 0 && i < actions.Count - 1)
                {
                    if (!KillSwitch.SleepInterruptible(defaultDelayMs))
                    {
                        KillSwitch.ReleaseAllHeldInputs();
                        abortedByUser = true;
                        abortReason = !string.IsNullOrEmpty(KillSwitch.AbortReason)
                            ? KillSwitch.AbortReason
                            : ("Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").");
                        hadError = true;
                        break;
                    }
                }
            }

            Dictionary<string, object> summary = new Dictionary<string, object>();
            summary["ok"] = !hadError && !abortedByUser;
            summary["completed"] = completed;
            summary["total"] = actions.Count;
            if (abortedByUser)
            {
                summary["aborted_by_user"] = true;
                summary["abort_reason"] = abortReason;
            }
            summary["active_window"] = GetActiveWindowInfo();
            summary["steps"] = stepResults;

            if (screenshotAfter && !abortedByUser)
            {
                Dictionary<string, object> effectiveShotOpts = screenshotOpts;
                if (hasTopAllowProtected && !screenshotOpts.ContainsKey("allow_protected"))
                {
                    effectiveShotOpts = CloneDict(screenshotOpts);
                    effectiveShotOpts["allow_protected"] = topAllowProtected;
                }
                Dictionary<string, object> shotResp = ExecuteTakeScreenshot(effectiveShotOpts);
                bool shotErr = GetBool(shotResp, "isError", false);
                if (!shotErr)
                {
                    List<object> shotContent = shotResp["content"] as List<object>;
                    if (shotContent != null && shotContent.Count >= 2)
                    {
                        Dictionary<string, object> textPart = shotContent[1] as Dictionary<string, object>;
                        if (textPart != null && textPart.ContainsKey("text"))
                        {
                            try
                            {
                                summary["screenshot"] = Json.Deserialize<Dictionary<string, object>>((string)textPart["text"]);
                            }
                            catch
                            {
                            }
                        }
                        List<object> combined = new List<object>();
                        combined.Add(shotContent[0]);
                        combined.Add(Dict("type", "text", "text", Json.Serialize(summary)));
                        return Dict("content", combined, "isError", hadError);
                    }
                }
                else
                {
                    summary["screenshot_error"] = ExtractToolTextPayload(shotResp);
                }
            }

            return Dict("content", new List<object> { Dict("type", "text", "text", Json.Serialize(summary)) }, "isError", hadError || abortedByUser);
        }

        private static Dictionary<string, object> DispatchBatchAction(string stepType, Dictionary<string, object> step)
        {
            switch (stepType)
            {
                case "launch":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "launch";
                    return ExecuteWindow(a);
                }
                case "focus":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "focus";
                    return ExecuteWindow(a);
                }
                case "wait_window":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "wait";
                    return ExecuteWindow(a);
                }
                case "window":
                    return ExecuteWindow(step);
                case "click":
                case "mouse_click":
                    return ExecuteMouseClick(step);
                case "move":
                case "mouse_move":
                    return ExecuteMouseMove(step);
                case "drag":
                case "mouse_drag":
                    return ExecuteMouseDrag(step);
                case "scroll":
                case "mouse_scroll":
                    return ExecuteMouseScroll(step);
                case "ui_click":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "click";
                    return ExecuteUi(a);
                }
                case "ui_set_text":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "set_text";
                    return ExecuteUi(a);
                }
                case "ui_select":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "select";
                    return ExecuteUi(a);
                }
                case "ui_toggle":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "toggle";
                    return ExecuteUi(a);
                }
                case "ui_scroll":
                case "ui_scroll_into_view":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "scroll_into_view";
                    return ExecuteUi(a);
                }
                case "ui_wait":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "wait";
                    return ExecuteUi(a);
                }
                case "ui_inspect":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "inspect";
                    return ExecuteUi(a);
                }
                case "ocr":
                    return ExecuteOcr(step);
                case "ocr_read":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "read";
                    return ExecuteOcr(a);
                }
                case "ocr_find":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "find_text";
                    return ExecuteOcr(a);
                }
                case "ocr_click":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "click_text";
                    return ExecuteOcr(a);
                }
                case "ocr_wait":
                {
                    Dictionary<string, object> a = CloneDict(step);
                    a["action"] = "wait_text";
                    return ExecuteOcr(a);
                }
                case "wait_for_change":
                    return ExecuteWaitForChange(step);
                case "clipboard":
                    return ExecuteClipboard(step);
                case "type":
                case "type_text":
                    return ExecuteTypeText(step);
                case "key":
                case "key_press":
                    return ExecuteKeyPress(step);
                case "hotkey":
                    return ExecuteHotkey(step);
                case "wait":
                    return ExecuteWait(step);
                default:
                    return ToolError("Unknown batch action type '" + stepType + "'.");
            }
        }

        private static object ExtractToolTextPayload(Dictionary<string, object> toolResp)
        {
            if (toolResp == null || !toolResp.ContainsKey("content"))
            {
                return null;
            }
            IList content = toolResp["content"] as IList;
            if (content == null) return null;
            for (int i = content.Count - 1; i >= 0; i--)
            {
                Dictionary<string, object> part = content[i] as Dictionary<string, object>;
                if (part != null && string.Equals(GetString(part, "type", ""), "text", StringComparison.Ordinal))
                {
                    string txt = GetString(part, "text", "");
                    if (txt.StartsWith("{") || txt.StartsWith("["))
                    {
                        try { return Json.DeserializeObject(txt); } catch { }
                    }
                    return txt;
                }
            }
            return null;
        }

        // ==================== Core Tools (Upgraded) ====================

        private static Dictionary<string, object> GetScreenInfoData(bool includeWindows)
        {
            Screen[] screens = Screen.AllScreens;
            List<object> monitors = new List<object>();

            for (int i = 0; i < screens.Length; i++)
            {
                Screen s = screens[i];
                double dpiScale = GetMonitorDpiScale(s.Bounds);
                Dictionary<string, object> m = new Dictionary<string, object>();
                m["index"] = i;
                m["device_name"] = s.DeviceName;
                m["is_primary"] = s.Primary;
                m["x"] = s.Bounds.X;
                m["y"] = s.Bounds.Y;
                m["width"] = s.Bounds.Width;
                m["height"] = s.Bounds.Height;
                m["working_area"] = RectToDict(s.WorkingArea);
                m["dpi_scale"] = Math.Round(dpiScale, 2);
                monitors.Add(m);
            }

            Native.POINT cursor = GetCursorPosition();
            List<string> protectedApps = ProtectedApps.GetProtectedProcessList() ?? new List<string>();
            Dictionary<string, object> result = new Dictionary<string, object>();
            result["virtual_screen"] = RectToDict(SystemInformation.VirtualScreen);
            result["monitors"] = monitors;
            result["cursor"] = PointToDict(cursor.X, cursor.Y);
            result["active_window"] = GetActiveWindowInfo();
            result["last_capture_region"] = RectToDict(_lastCaptureRect);
            result["kill_switch_hotkey"] = KillSwitch.HotkeyLabel;
            result["kill_switch_registered"] = KillSwitch.HotkeyRegistered;
            result["protected_apps_count"] = protectedApps.Count;
            result["protected_apps"] = protectedApps;

            if (includeWindows)
            {
                List<WindowEntry> wins = EnumerateVisibleWindows();
                List<object> winList = new List<object>();
                for (int i = 0; i < wins.Count; i++)
                {
                    winList.Add(WindowEntryToDict(wins[i]));
                }
                result["windows"] = winList;
            }
            return result;
        }

        private static bool ResolveCaptureTarget(
            Dictionary<string, object> args,
            bool allowAllMonitors,
            bool defaultFocusWindow,
            bool allowProtected,
            out Rectangle captureRect,
            out string captureTarget,
            out IntPtr printWindowHwnd,
            out WindowEntry capturedWin,
            out string errorMsg,
            out bool isProtectedBlock)
        {
            captureRect = Rectangle.Empty;
            captureTarget = null;
            printWindowHwnd = IntPtr.Zero;
            capturedWin = null;
            errorMsg = null;
            isProtectedBlock = false;

            bool activeWindowOnly = GetBool(args, "active_window", false);
            Dictionary<string, object> windowSel = GetDict(args, "window");
            bool clientArea = GetBool(args, "client_area", false);
            bool focusFirst = GetBool(args, "focus_first", defaultFocusWindow);
            bool usePrintWindow = GetBool(args, "use_print_window", false);
            bool allMonitors = allowAllMonitors && GetBool(args, "all_monitors", false);
            int? monitorIndex = GetNullableInt(args, "monitor");
            Dictionary<string, object> regionDict = GetDict(args, "region");

            if (regionDict != null)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    errorMsg = fgProtErr;
                    isProtectedBlock = true;
                    return false;
                }
                int rx = GetRequiredInt(regionDict, "x");
                int ry = GetRequiredInt(regionDict, "y");
                int rw = GetRequiredInt(regionDict, "width");
                int rh = GetRequiredInt(regionDict, "height");
                if (rw <= 0 || rh <= 0)
                {
                    errorMsg = "Region width and height must be positive integers.";
                    return false;
                }
                captureRect = new Rectangle(rx, ry, rw, rh);
                captureTarget = "region";
                return true;
            }

            if (windowSel != null)
            {
                capturedWin = FindFirstMatchingWindow(windowSel);
                if (capturedWin == null)
                {
                    errorMsg = "No visible window matched 'window' selector.";
                    return false;
                }
                string protErr = CheckProtectedWindow(capturedWin, allowProtected);
                if (protErr != null)
                {
                    errorMsg = protErr;
                    isProtectedBlock = true;
                    return false;
                }
                if (focusFirst)
                {
                    FocusWindowHandle(capturedWin.Hwnd);
                    Thread.Sleep(60);
                    capturedWin = GetWindowEntry(capturedWin.Hwnd) ?? capturedWin;
                }
                captureRect = GetWindowTargetRect(capturedWin, clientArea);
                if (captureRect.Width <= 0 || captureRect.Height <= 0)
                {
                    errorMsg = "Matched window has invalid or off-screen bounds (it may be minimized).";
                    return false;
                }
                captureTarget = "window:" + capturedWin.ProcessName;
                if (usePrintWindow)
                {
                    printWindowHwnd = capturedWin.Hwnd;
                }
                return true;
            }

            if (activeWindowOnly)
            {
                IntPtr fg = Native.GetForegroundWindow();
                capturedWin = fg != IntPtr.Zero ? GetWindowEntry(fg) : null;
                if (capturedWin == null)
                {
                    errorMsg = "No active foreground window found.";
                    return false;
                }
                string protErr = CheckProtectedWindow(capturedWin, allowProtected);
                if (protErr != null)
                {
                    errorMsg = protErr;
                    isProtectedBlock = true;
                    return false;
                }
                captureRect = GetWindowTargetRect(capturedWin, clientArea);
                if (captureRect.Width <= 0 || captureRect.Height <= 0)
                {
                    captureRect = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : SystemInformation.VirtualScreen;
                }
                captureTarget = "active_window:" + capturedWin.ProcessName;
                if (usePrintWindow)
                {
                    printWindowHwnd = capturedWin.Hwnd;
                }
                return true;
            }

            string defaultFgProtErr = CheckProtectedForeground(allowProtected);
            if (defaultFgProtErr != null)
            {
                errorMsg = defaultFgProtErr;
                isProtectedBlock = true;
                return false;
            }

            if (allMonitors)
            {
                captureRect = SystemInformation.VirtualScreen;
                captureTarget = "all_monitors";
                return true;
            }

            if (monitorIndex.HasValue)
            {
                Screen[] screens = Screen.AllScreens;
                if (monitorIndex.Value < 0 || monitorIndex.Value >= screens.Length)
                {
                    errorMsg = string.Format(CultureInfo.InvariantCulture, "Invalid monitor index {0}. Available monitors: 0..{1}.", monitorIndex.Value, screens.Length - 1);
                    return false;
                }
                captureRect = screens[monitorIndex.Value].Bounds;
                captureTarget = "monitor_" + monitorIndex.Value.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            captureRect = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : SystemInformation.VirtualScreen;
            captureTarget = "primary_monitor";
            return true;
        }

        private static Bitmap CaptureTargetBitmap(Rectangle captureRect, IntPtr printWindowHwnd)
        {
            return (printWindowHwnd != IntPtr.Zero ? CaptureWindowWithPrintWindow(printWindowHwnd, captureRect) : null) ?? CaptureScreenRegion(captureRect);
        }

        private static Dictionary<string, object> ExecuteTakeScreenshot(Dictionary<string, object> args)
        {
            int waitMs = ClampInt(GetInt(args, "wait_ms", 0), 0, 30000);
            if (waitMs > 0 && !KillSwitch.SleepInterruptible(waitMs))
            {
                return BuildKillSwitchAbortResult(null);
            }

            int maxWidth = GetInt(args, "max_width", 1280);
            string format = (GetString(args, "format", "jpeg") ?? "jpeg").Trim().ToLowerInvariant();
            int quality = ClampInt(GetInt(args, "quality", 80), 1, 100);
            bool drawCursor = GetBool(args, "draw_cursor", true);
            bool drawGrid = GetBool(args, "grid", false);
            int gridStep = ClampInt(GetInt(args, "grid_step", 100), 50, 500);
            bool clientArea = GetBool(args, "client_area", false);
            bool annotateUi = GetBool(args, "annotate_ui", false);
            int annotateMaxElements = ClampInt(GetInt(args, "annotate_max_elements", 60), 1, 150);
            string savePath = GetString(args, "save_path", null);
            bool allowProtected = GetBool(args, "allow_protected", false);

            if (format != "jpeg" && format != "jpg" && format != "png")
            {
                return ToolError("Invalid format '" + format + "'. Use 'jpeg' or 'png'.");
            }
            bool isPng = (format == "png");

            Rectangle captureRect;
            string captureTarget;
            IntPtr printWindowHwnd;
            WindowEntry capturedWin;
            string targetErr;
            bool targetBlocked;
            if (!ResolveCaptureTarget(args, true, false, allowProtected, out captureRect, out captureTarget, out printWindowHwnd, out capturedWin, out targetErr, out targetBlocked))
            {
                return ToolError(targetErr);
            }

            _lastCaptureRect = captureRect;
            Native.POINT cursor = GetCursorPosition();

            List<UiMatch> annotatedMatches = null;
            bool annotateTimedOut = false;
            WindowEntry annotatedWin = null;
            if (annotateUi)
            {
                annotatedMatches = new List<UiMatch>();
                annotatedWin = capturedWin;
                if (annotatedWin == null)
                {
                    IntPtr fg = Native.GetForegroundWindow();
                    if (fg != IntPtr.Zero)
                    {
                        annotatedWin = GetWindowEntry(fg);
                    }
                }
                if (annotatedWin != null)
                {
                    List<UiMatch> rawMatches = FindUiElementsWithTimeout(
                        annotatedWin.Hwnd,
                        null, null, null, null,
                        true,
                        false,
                        10,
                        annotateMaxElements + 30,
                        2500,
                        out annotateTimedOut
                    );
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < rawMatches.Count && annotatedMatches.Count < annotateMaxElements; i++)
                    {
                        UiMatch m = rawMatches[i];
                        if (m.Bounds.Width < 4 || m.Bounds.Height < 4) continue;
                        Rectangle inter = Rectangle.Intersect(m.Bounds, captureRect);
                        if (inter.Width < 4 || inter.Height < 4) continue;
                        string key = m.Bounds.X + "," + m.Bounds.Y + "," + m.Bounds.Width + "," + m.Bounds.Height + "|" + (m.ControlTypeName ?? "") + "|" + (m.Name ?? "");
                        if (seen.Add(key))
                        {
                            annotatedMatches.Add(m);
                        }
                    }
                    PopulateUiRefCache(annotatedWin.Hwnd, annotatedWin.Bounds, annotatedMatches);
                }
            }

            byte[] imageBytes;
            int outWidth;
            int outHeight;

            using (Bitmap raw = CaptureTargetBitmap(captureRect, printWindowHwnd))
            {
                Bitmap finalBmp = raw;
                Bitmap resized = null;
                try
                {
                    if (maxWidth > 0 && raw.Width > maxWidth)
                    {
                        outWidth = maxWidth;
                        outHeight = Math.Max(1, (int)Math.Round(raw.Height * ((double)maxWidth / raw.Width)));
                        resized = new Bitmap(outWidth, outHeight, PixelFormat.Format24bppRgb);
                        using (Graphics rg = Graphics.FromImage(resized))
                        {
                            rg.CompositingQuality = CompositingQuality.HighQuality;
                            rg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            rg.SmoothingMode = SmoothingMode.HighQuality;
                            rg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            rg.DrawImage(raw, new Rectangle(0, 0, outWidth, outHeight));
                        }
                        finalBmp = resized;
                    }
                    else
                    {
                        outWidth = raw.Width;
                        outHeight = raw.Height;
                    }

                    if (drawGrid)
                    {
                        DrawCoordinateGridOverlay(finalBmp, gridStep);
                    }

                    if (annotateUi && annotatedMatches != null && annotatedMatches.Count > 0)
                    {
                        DrawAnnotatedUiOverlay(finalBmp, captureRect, annotatedMatches);
                    }

                    if (drawCursor && captureRect.Contains(cursor.X, cursor.Y))
                    {
                        float cx = (float)((cursor.X - captureRect.X) * ((double)outWidth / captureRect.Width));
                        float cy = (float)((cursor.Y - captureRect.Y) * ((double)outHeight / captureRect.Height));
                        DrawCursorOverlay(finalBmp, cx, cy);
                    }

                    using (MemoryStream ms = new MemoryStream())
                    {
                        if (isPng)
                        {
                            finalBmp.Save(ms, ImageFormat.Png);
                        }
                        else
                        {
                            ImageCodecInfo jpegCodec = GetEncoder(ImageFormat.Jpeg);
                            if (jpegCodec != null)
                            {
                                using (EncoderParameters ep = new EncoderParameters(1))
                                {
                                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                                    finalBmp.Save(ms, jpegCodec, ep);
                                }
                            }
                            else
                            {
                                finalBmp.Save(ms, ImageFormat.Jpeg);
                            }
                        }
                        imageBytes = ms.ToArray();
                    }
                }
                finally
                {
                    if (resized != null)
                    {
                        resized.Dispose();
                    }
                }
            }

            string savedTo = null;
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                string fullPath = Path.GetFullPath(savePath);
                string parentDir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }
                File.WriteAllBytes(fullPath, imageBytes);
                savedTo = fullPath;
            }

            Dictionary<string, object> meta = new Dictionary<string, object>();
            meta["target"] = captureTarget;
            meta["region"] = RectToDict(captureRect);
            meta["image_size"] = Dict("width", outWidth, "height", outHeight);
            meta["scale_x"] = Math.Round((double)captureRect.Width / outWidth, 4);
            meta["scale_y"] = Math.Round((double)captureRect.Height / outHeight, 4);
            meta["format"] = isPng ? "png" : "jpeg";
            meta["bytes"] = imageBytes.Length;
            meta["cursor"] = PointToDict(cursor.X, cursor.Y);
            meta["active_window"] = GetActiveWindowInfo();
            if (capturedWin != null)
            {
                meta["captured_window"] = WindowEntryToDict(capturedWin);
                if (clientArea)
                {
                    meta["client_area"] = true;
                }
            }
            if (drawGrid)
            {
                meta["grid"] = true;
                meta["grid_step"] = gridStep;
            }
            if (savedTo != null)
            {
                meta["saved_path"] = savedTo;
            }
            if (annotateUi)
            {
                List<object> uiList = new List<object>();
                if (annotatedMatches != null)
                {
                    for (int i = 0; i < annotatedMatches.Count; i++)
                    {
                        Dictionary<string, object> item = UiMatchToDict(annotatedMatches[i], captureRect);
                        item["tag"] = i + 1;
                        uiList.Add(item);
                    }
                }
                meta["ui_elements"] = uiList;
                meta["annotated_count"] = uiList.Count;
                if (annotateTimedOut)
                {
                    meta["annotated_truncated"] = true;
                }
            }
            int annotatedCount = annotatedMatches != null ? annotatedMatches.Count : 0;
            if (annotateUi && annotatedCount > 0)
            {
                meta["coordinate_hint"] = string.Format(
                    CultureInfo.InvariantCulture,
                    "Use ui(action='click', ref='e1') for annotated tag 1 (e1..e{0}), OR pass physical screen pixels (x: {1}..{2}, y: {3}..{4}), OR normalized=true (0..1000).",
                    annotatedCount,
                    captureRect.X, captureRect.Right - 1, captureRect.Y, captureRect.Bottom - 1
                );
            }
            else if (drawGrid)
            {
                meta["coordinate_hint"] = string.Format(
                    CultureInfo.InvariantCulture,
                    "Grid lines mark 0..1000 normalized coordinates every {0} units — pass normalized=true with (x, y) directly from the grid labels, OR physical pixels (x: {1}..{2}, y: {3}..{4}).",
                    gridStep,
                    captureRect.X, captureRect.Right - 1, captureRect.Y, captureRect.Bottom - 1
                );
            }
            else
            {
                meta["coordinate_hint"] = string.Format(
                    CultureInfo.InvariantCulture,
                    "Pass physical screen pixels in region (x: {0}..{1}, y: {2}..{3}), OR set normalized=true with 0..1000 coordinates relative to this captured image.",
                    captureRect.X, captureRect.Right - 1, captureRect.Y, captureRect.Bottom - 1
                );
            }

            List<object> content = new List<object>();
            content.Add(Dict(
                "type", "image",
                "data", Convert.ToBase64String(imageBytes),
                "mimeType", isPng ? "image/png" : "image/jpeg"
            ));
            content.Add(Dict(
                "type", "text",
                "text", Json.Serialize(meta)
            ));

            return Dict("content", content, "isError", false);
        }

        private static Color GetSomColorForControlType(string controlTypeName)
        {
            if (string.IsNullOrEmpty(controlTypeName))
            {
                return Color.FromArgb(217, 119, 6);
            }
            string ct = controlTypeName.ToLowerInvariant();
            if (ct == "button" || ct == "splitbutton") return Color.FromArgb(220, 38, 38);
            if (ct == "edit" || ct == "combobox" || ct == "spinner") return Color.FromArgb(37, 99, 235);
            if (ct == "checkbox" || ct == "radiobutton" || ct == "slider") return Color.FromArgb(22, 163, 74);
            if (ct == "tabitem" || ct == "menuitem") return Color.FromArgb(147, 51, 234);
            if (ct == "hyperlink") return Color.FromArgb(8, 145, 178);
            return Color.FromArgb(217, 119, 6);
        }

        private static void DrawAnnotatedUiOverlay(Bitmap bmp, Rectangle captureRect, List<UiMatch> elements)
        {
            if (bmp == null || elements == null || elements.Count == 0 || captureRect.Width <= 0 || captureRect.Height <= 0)
            {
                return;
            }

            double scaleX = (double)bmp.Width / captureRect.Width;
            double scaleY = (double)bmp.Height / captureRect.Height;
            List<RectangleF> placedBadges = new List<RectangleF>();

            using (Graphics g = Graphics.FromImage(bmp))
            using (Font badgeFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point))
            using (Brush whiteText = new SolidBrush(Color.White))
            using (Pen whiteOutline = new Pen(Color.FromArgb(240, 255, 255, 255), 1.0f))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                for (int i = 0; i < elements.Count; i++)
                {
                    UiMatch m = elements[i];
                    Rectangle inter = Rectangle.Intersect(m.Bounds, captureRect);
                    if (inter.Width <= 0 || inter.Height <= 0) continue;

                    float rx = (float)((inter.X - captureRect.X) * scaleX);
                    float ry = (float)((inter.Y - captureRect.Y) * scaleY);
                    float rw = Math.Max(2f, (float)(inter.Width * scaleX));
                    float rh = Math.Max(2f, (float)(inter.Height * scaleY));

                    Color baseColor = GetSomColorForControlType(m.ControlTypeName);
                    using (Pen haloPen = new Pen(Color.FromArgb(150, 255, 255, 255), 3.0f))
                    using (Pen boxPen = new Pen(Color.FromArgb(230, baseColor), 1.6f))
                    using (SolidBrush badgeBg = new SolidBrush(Color.FromArgb(245, baseColor)))
                    {
                        g.DrawRectangle(haloPen, rx, ry, rw, rh);
                        g.DrawRectangle(boxPen, rx, ry, rw, rh);

                        string tag = (i + 1).ToString(CultureInfo.InvariantCulture);
                        SizeF textSize = g.MeasureString(tag, badgeFont);
                        float bw = Math.Max(15f, textSize.Width + 3f);
                        float bh = Math.Max(14f, textSize.Height);

                        RectangleF[] candidates = new RectangleF[]
                        {
                            ClampBadgeRect(new RectangleF(rx, ry, bw, bh), bmp.Width, bmp.Height),
                            ClampBadgeRect(new RectangleF(rx + rw - bw, ry, bw, bh), bmp.Width, bmp.Height),
                            ClampBadgeRect(new RectangleF(rx, ry - bh, bw, bh), bmp.Width, bmp.Height),
                            ClampBadgeRect(new RectangleF(rx, ry + rh - bh, bw, bh), bmp.Width, bmp.Height)
                        };

                        RectangleF chosenBadge = candidates[0];
                        for (int c = 0; c < candidates.Length; c++)
                        {
                            bool collides = false;
                            for (int p = 0; p < placedBadges.Count; p++)
                            {
                                if (placedBadges[p].IntersectsWith(candidates[c]))
                                {
                                    collides = true;
                                    break;
                                }
                            }
                            if (!collides)
                            {
                                chosenBadge = candidates[c];
                                break;
                            }
                        }

                        placedBadges.Add(chosenBadge);
                        g.FillRectangle(badgeBg, chosenBadge);
                        g.DrawRectangle(whiteOutline, chosenBadge.X, chosenBadge.Y, chosenBadge.Width, chosenBadge.Height);
                        float tx = chosenBadge.X + (chosenBadge.Width - textSize.Width) * 0.5f;
                        float ty = chosenBadge.Y + (chosenBadge.Height - textSize.Height) * 0.5f;
                        g.DrawString(tag, badgeFont, whiteText, tx, ty);
                    }
                }
            }
        }

        private static RectangleF ClampBadgeRect(RectangleF r, int bmpWidth, int bmpHeight)
        {
            float x = r.X;
            float y = r.Y;
            if (x < 1f) x = 1f;
            if (y < 1f) y = 1f;
            if (x + r.Width > bmpWidth - 1f) x = Math.Max(1f, bmpWidth - 1f - r.Width);
            if (y + r.Height > bmpHeight - 1f) y = Math.Max(1f, bmpHeight - 1f - r.Height);
            return new RectangleF(x, y, r.Width, r.Height);
        }

        private static void DrawCoordinateGridOverlay(Bitmap bmp, int gridStep)
        {
            if (bmp == null || bmp.Width < 20 || bmp.Height < 20)
            {
                return;
            }
            int step = ClampInt(gridStep, 50, 500);

            using (Graphics g = Graphics.FromImage(bmp))
            using (Pen shadowPen = new Pen(Color.FromArgb(75, 0, 0, 0), 2.0f))
            using (Pen gridPen = new Pen(Color.FromArgb(120, 6, 182, 212), 1.0f))
            using (Pen tickPen = new Pen(Color.FromArgb(180, 34, 211, 238), 1.2f))
            using (SolidBrush pillBg = new SolidBrush(Color.FromArgb(195, 15, 23, 42)))
            using (SolidBrush labelBrush = new SolidBrush(Color.FromArgb(245, 224, 242, 254)))
            using (Font labelFont = new Font("Segoe UI", 7.5f, FontStyle.Bold, GraphicsUnit.Point))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                for (int v = step; v < 1000; v += step)
                {
                    float x = (float)((v / 1000.0) * (bmp.Width - 1));
                    g.DrawLine(shadowPen, x, 0f, x, bmp.Height - 1f);
                    g.DrawLine(gridPen, x, 0f, x, bmp.Height - 1f);

                    string lbl = v.ToString(CultureInfo.InvariantCulture);
                    SizeF sz = g.MeasureString(lbl, labelFont);
                    float bw = sz.Width + 4f;
                    float bh = sz.Height + 1f;
                    float bx = Math.Max(1f, Math.Min(bmp.Width - bw - 1f, x - bw * 0.5f));
                    float by = 2f;
                    g.FillRectangle(pillBg, bx, by, bw, bh);
                    g.DrawString(lbl, labelFont, labelBrush, bx + 2f, by + 0.5f);
                }

                for (int v = step; v < 1000; v += step)
                {
                    float y = (float)((v / 1000.0) * (bmp.Height - 1));
                    g.DrawLine(shadowPen, 0f, y, bmp.Width - 1f, y);
                    g.DrawLine(gridPen, 0f, y, bmp.Width - 1f, y);

                    string lbl = v.ToString(CultureInfo.InvariantCulture);
                    SizeF sz = g.MeasureString(lbl, labelFont);
                    float bw = sz.Width + 4f;
                    float bh = sz.Height + 1f;
                    float bx = 2f;
                    float by = Math.Max(1f, Math.Min(bmp.Height - bh - 1f, y - bh * 0.5f));
                    g.FillRectangle(pillBg, bx, by, bw, bh);
                    g.DrawString(lbl, labelFont, labelBrush, bx + 2f, by + 0.5f);
                }

                // Subtle intersection ticks for easier reading in dense areas
                for (int vx = step; vx < 1000; vx += step)
                {
                    float x = (float)((vx / 1000.0) * (bmp.Width - 1));
                    for (int vy = step; vy < 1000; vy += step)
                    {
                        float y = (float)((vy / 1000.0) * (bmp.Height - 1));
                        g.DrawLine(tickPen, x - 3f, y, x + 3f, y);
                        g.DrawLine(tickPen, x, y - 3f, x, y + 3f);
                    }
                }
            }
        }

        private static void DrawCursorOverlay(Bitmap bmp, float cx, float cy)
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float r = 9f;
                using (Pen whiteOuter = new Pen(Color.FromArgb(230, 255, 255, 255), 3.5f))
                using (Pen redInner = new Pen(Color.FromArgb(240, 239, 68, 68), 1.8f))
                {
                    g.DrawEllipse(whiteOuter, cx - r, cy - r, r * 2, r * 2);
                    g.DrawLine(whiteOuter, cx - 14, cy, cx - 4, cy);
                    g.DrawLine(whiteOuter, cx + 4, cy, cx + 14, cy);
                    g.DrawLine(whiteOuter, cx, cy - 14, cx, cy - 4);
                    g.DrawLine(whiteOuter, cx, cy + 4, cx, cy + 14);

                    g.DrawEllipse(redInner, cx - r, cy - r, r * 2, r * 2);
                    g.DrawLine(redInner, cx - 14, cy, cx - 4, cy);
                    g.DrawLine(redInner, cx + 4, cy, cx + 14, cy);
                    g.DrawLine(redInner, cx, cy - 14, cx, cy - 4);
                    g.DrawLine(redInner, cx, cy + 4, cx, cy + 14);
                }
            }
        }

        private static Dictionary<string, object> ExecuteMouseMove(Dictionary<string, object> args)
        {
            double x = GetRequiredDouble(args, "x");
            double y = GetRequiredDouble(args, "y");
            bool relative = GetBool(args, "relative", false);
            bool normalized = GetBool(args, "normalized", false);
            int durationMs = ClampInt(GetInt(args, "duration_ms", 0), 0, 5000);
            bool allowProtected = GetBool(args, "allow_protected", false);

            Rectangle? refRect = ResolveOptionalWindowRect(args, GetBool(args, "focus_first", false), allowProtected);

            if (relative)
            {
                int dx = (int)Math.Round(x);
                int dy = (int)Math.Round(y);
                if (!MoveMouseRelative(dx, dy, durationMs))
                {
                    Native.POINT curRel = GetCursorPosition();
                    return BuildKillSwitchAbortResult(Dict("relative", true, "delta", PointToDict(dx, dy), "cursor", PointToDict(curRel.X, curRel.Y)));
                }
                Native.POINT actualRel = GetCursorPosition();
                return ToolJson(Dict("ok", true, "relative", true, "delta", PointToDict(dx, dy), "cursor", PointToDict(actualRel.X, actualRel.Y)));
            }

            int? monitorIndex = GetNullableInt(args, "monitor");
            Point target = ResolveCoordinates(x, y, normalized, monitorIndex, refRect);
            if (durationMs > 0)
            {
                string ignoredReason;
                if (MoveMouseSmoothWithFailsafe(target.X, target.Y, durationMs, Math.Max(4, durationMs / 15), false, out ignoredReason))
                {
                    Native.POINT curSmooth = GetCursorPosition();
                    return BuildKillSwitchAbortResult(Dict("target", PointToDict(target.X, target.Y), "cursor", PointToDict(curSmooth.X, curSmooth.Y)));
                }
            }
            else
            {
                MoveMouseTo(target.X, target.Y);
            }

            Native.POINT actual = GetCursorPosition();
            return ToolJson(Dict("ok", true, "target", PointToDict(target.X, target.Y), "cursor", PointToDict(actual.X, actual.Y)));
        }

        private static Dictionary<string, object> ExecuteMouseClick(Dictionary<string, object> args)
        {
            double? x = GetNullableDouble(args, "x");
            double? y = GetNullableDouble(args, "y");
            bool normalized = GetBool(args, "normalized", false);
            int? monitorIndex = GetNullableInt(args, "monitor");
            string button = (GetString(args, "button", "left") ?? "left").Trim().ToLowerInvariant();
            int clicks = ClampInt(GetInt(args, "clicks", 1), 1, 5);
            string action = (GetString(args, "action", "click") ?? "click").Trim().ToLowerInvariant();
            int waitAfterMs = ClampInt(GetInt(args, "wait_after_ms", 0), 0, 30000);
            bool background = GetBool(args, "background", false);
            bool restoreCursor = GetBool(args, "restore_cursor", false);
            bool highlight = GetBool(args, "highlight", true);
            bool allowProtected = GetBool(args, "allow_protected", false);

            if (x.HasValue != y.HasValue)
            {
                return ToolError("Both 'x' and 'y' must be provided together, or both omitted.");
            }

            if (background)
            {
                WindowEntry bgWin = ResolveBackgroundTargetWindow(args);
                if (bgWin == null)
                {
                    return ToolError("mouse_click with background=true requires a 'window' selector (or active_window=true) matching a visible window.");
                }
                string bgProtErr = CheckProtectedWindow(bgWin, allowProtected);
                if (bgProtErr != null)
                {
                    return ToolError(bgProtErr);
                }
                Rectangle winBounds = ClampRectToVirtualScreen(bgWin.Bounds);
                Point target;
                if (x.HasValue && y.HasValue)
                {
                    target = ResolveCoordinates(x.Value, y.Value, normalized, monitorIndex, winBounds);
                }
                else
                {
                    Rectangle refClient = !bgWin.ClientBounds.IsEmpty ? bgWin.ClientBounds : bgWin.Bounds;
                    target = new Point(refClient.X + refClient.Width / 2, refClient.Y + refClient.Height / 2);
                }

                IntPtr postedHwnd;
                Point clientPt;
                BackgroundClickAtScreenPoint(bgWin.Hwnd, IntPtr.Zero, target.X, target.Y, button, clicks, action, out postedHwnd, out clientPt);

                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("background", true, "button", button, "action", action));
                }

                return ToolJson(Dict(
                    "ok", true,
                    "background", true,
                    "button", button,
                    "action", action,
                    "clicks", action == "click" ? clicks : 1,
                    "hwnd", postedHwnd.ToInt64(),
                    "target", PointToDict(target.X, target.Y),
                    "client", PointToDict(clientPt.X, clientPt.Y)
                ));
            }

            bool hasWindowSel = GetDict(args, "window") != null;
            if (!hasWindowSel)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    return ToolError(fgProtErr);
                }
            }
            bool focusFirst = GetBool(args, "focus_first", hasWindowSel);
            Rectangle? refRect = ResolveOptionalWindowRect(args, focusFirst, allowProtected);

            bool cursorRestored = false;
            if (x.HasValue && y.HasValue)
            {
                Point target = ResolveCoordinates(x.Value, y.Value, normalized, monitorIndex, refRect);
                string ptProtErr = CheckProtectedAtPoint(target.X, target.Y, allowProtected);
                if (ptProtErr != null)
                {
                    return ToolError(ptProtErr);
                }
                Native.POINT origCursor = GetCursorPosition();
                ClickAtPoint(target.X, target.Y, button, clicks, action, highlight);
                if (restoreCursor)
                {
                    bool sleptRestore = KillSwitch.SleepInterruptible(25);
                    MoveMouseTo(origCursor.X, origCursor.Y);
                    cursorRestored = true;
                    if (!sleptRestore)
                    {
                        return BuildKillSwitchAbortResult(Dict("button", button, "action", action, "cursor_restored", true));
                    }
                }
            }
            else
            {
                Native.POINT curBefore = GetCursorPosition();
                string ptProtErr = CheckProtectedAtPoint(curBefore.X, curBefore.Y, allowProtected);
                if (ptProtErr != null)
                {
                    return ToolError(ptProtErr);
                }
                PerformMouseButtonAction(button, clicks, action);
                if (highlight && ClickHighlight.IsEnabledByEnv())
                {
                    ClickHighlight.FlashAt(curBefore.X, curBefore.Y, button);
                }
            }

            if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
            {
                return BuildKillSwitchAbortResult(Dict("button", button, "action", action));
            }

            Native.POINT actual = GetCursorPosition();
            Dictionary<string, object> clickResult = Dict(
                "ok", true,
                "button", button,
                "action", action,
                "clicks", action == "click" ? clicks : 1,
                "cursor", PointToDict(actual.X, actual.Y)
            );
            if (cursorRestored)
            {
                clickResult["cursor_restored"] = true;
            }
            return ToolJson(clickResult);
        }

        private static void ClickAtPoint(int x, int y, string button, int clicks, string action)
        {
            ClickAtPoint(x, y, button, clicks, action, false);
        }

        private static void ClickAtPoint(int x, int y, string button, int clicks, string action, bool highlight)
        {
            MoveMouseTo(x, y);
            Thread.Sleep(15);
            PerformMouseButtonAction(button, clicks, action);
            if (highlight && ClickHighlight.IsEnabledByEnv())
            {
                ClickHighlight.FlashAt(x, y, button);
            }
        }

        private static void PerformMouseButtonAction(string button, int clicks, string action)
        {
            uint downFlag;
            uint upFlag;
            GetMouseButtonFlags(button, out downFlag, out upFlag);

            if (action == "down")
            {
                SendMouseFlag(downFlag, 0);
            }
            else if (action == "up")
            {
                SendMouseFlag(upFlag, 0);
            }
            else if (action == "click")
            {
                for (int i = 0; i < clicks; i++)
                {
                    SendMouseFlag(downFlag, 0);
                    Thread.Sleep(22);
                    SendMouseFlag(upFlag, 0);
                    if (i < clicks - 1)
                    {
                        Thread.Sleep(45);
                    }
                }
            }
            else
            {
                throw new ArgumentException("Invalid action '" + action + "'. Use 'click', 'down', or 'up'.");
            }
        }

        private static Dictionary<string, object> ExecuteMouseDrag(Dictionary<string, object> args)
        {
            double sx = GetRequiredDouble(args, "start_x");
            double sy = GetRequiredDouble(args, "start_y");
            double ex = GetRequiredDouble(args, "end_x");
            double ey = GetRequiredDouble(args, "end_y");
            bool normalized = GetBool(args, "normalized", false);
            int? monitorIndex = GetNullableInt(args, "monitor");
            string button = (GetString(args, "button", "left") ?? "left").Trim().ToLowerInvariant();
            int durationMs = ClampInt(GetInt(args, "duration_ms", 250), 20, 10000);
            int steps = ClampInt(GetInt(args, "steps", 12), 2, 120);
            bool failsafe = GetBool(args, "failsafe", true);
            bool allowProtected = GetBool(args, "allow_protected", false);

            if (KillSwitch.IsAborted())
            {
                Native.POINT curKs = GetCursorPosition();
                return BuildKillSwitchAbortResult(Dict("button", button, "cursor", PointToDict(curKs.X, curKs.Y)));
            }

            if (failsafe)
            {
                string preAbortReason;
                if (CheckUserFailsafe(false, out preAbortReason))
                {
                    KillSwitch.ReleaseAllHeldInputs();
                    Native.POINT curPre = GetCursorPosition();
                    Dictionary<string, object> abortPayload = Dict(
                        "ok", false,
                        "aborted_by_user", true,
                        "abort_reason", preAbortReason,
                        "button", button,
                        "cursor", PointToDict(curPre.X, curPre.Y)
                    );
                    return Dict("content", new List<object> { Dict("type", "text", "text", Json.Serialize(abortPayload)) }, "isError", true);
                }
            }

            bool hasWindowSel = GetDict(args, "window") != null;
            if (!hasWindowSel)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    return ToolError(fgProtErr);
                }
            }

            Rectangle? refRect = ResolveOptionalWindowRect(args, GetBool(args, "focus_first", hasWindowSel), allowProtected);
            Point start = ResolveCoordinates(sx, sy, normalized, monitorIndex, refRect);
            Point end = ResolveCoordinates(ex, ey, normalized, monitorIndex, refRect);

            string startProtErr = CheckProtectedAtPoint(start.X, start.Y, allowProtected);
            if (startProtErr != null)
            {
                return ToolError(startProtErr);
            }
            string endProtErr = CheckProtectedAtPoint(end.X, end.Y, allowProtected);
            if (endProtErr != null)
            {
                return ToolError(endProtErr);
            }

            uint downFlag;
            uint upFlag;
            GetMouseButtonFlags(button, out downFlag, out upFlag);

            MoveMouseTo(start.X, start.Y);
            if (!KillSwitch.SleepInterruptible(30))
            {
                Native.POINT curPreDown = GetCursorPosition();
                return BuildKillSwitchAbortResult(Dict("button", button, "start", PointToDict(start.X, start.Y), "end", PointToDict(end.X, end.Y), "cursor", PointToDict(curPreDown.X, curPreDown.Y)));
            }
            SendMouseFlag(downFlag, 0);
            bool aborted = false;
            string abortReason = null;
            try
            {
                if (!KillSwitch.SleepInterruptible(30))
                {
                    aborted = true;
                    abortReason = !string.IsNullOrEmpty(KillSwitch.AbortReason)
                        ? KillSwitch.AbortReason
                        : ("Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").");
                }
                else
                {
                    aborted = MoveMouseSmoothWithFailsafe(end.X, end.Y, durationMs, steps, failsafe, out abortReason);
                    if (!aborted && !KillSwitch.SleepInterruptible(25))
                    {
                        aborted = true;
                        abortReason = !string.IsNullOrEmpty(KillSwitch.AbortReason)
                            ? KillSwitch.AbortReason
                            : ("Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").");
                    }
                }
            }
            finally
            {
                SendMouseFlag(upFlag, 0);
                if (aborted || KillSwitch.IsAborted())
                {
                    KillSwitch.ReleaseAllHeldInputs();
                }
            }

            Native.POINT actual = GetCursorPosition();
            if (aborted)
            {
                Dictionary<string, object> abortPayload = Dict(
                    "ok", false,
                    "aborted_by_user", true,
                    "abort_reason", abortReason,
                    "button", button,
                    "start", PointToDict(start.X, start.Y),
                    "end", PointToDict(end.X, end.Y),
                    "cursor", PointToDict(actual.X, actual.Y)
                );
                return Dict("content", new List<object> { Dict("type", "text", "text", Json.Serialize(abortPayload)) }, "isError", true);
            }

            return ToolJson(Dict(
                "ok", true,
                "button", button,
                "start", PointToDict(start.X, start.Y),
                "end", PointToDict(end.X, end.Y),
                "cursor", PointToDict(actual.X, actual.Y)
            ));
        }

        private static Dictionary<string, object> ExecuteMouseScroll(Dictionary<string, object> args)
        {
            int deltaY = GetInt(args, "delta_y", 0);
            int deltaX = GetInt(args, "delta_x", 0);
            double? x = GetNullableDouble(args, "x");
            double? y = GetNullableDouble(args, "y");
            bool normalized = GetBool(args, "normalized", false);
            int? monitorIndex = GetNullableInt(args, "monitor");
            bool allowProtected = GetBool(args, "allow_protected", false);

            if (deltaY == 0 && deltaX == 0)
            {
                return ToolError("Specify a non-zero 'delta_y' and/or 'delta_x'.");
            }

            if (GetDict(args, "window") == null)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    return ToolError(fgProtErr);
                }
            }

            Rectangle? refRect = ResolveOptionalWindowRect(args, GetBool(args, "focus_first", false), allowProtected);

            if (x.HasValue && y.HasValue)
            {
                Point target = ResolveCoordinates(x.Value, y.Value, normalized, monitorIndex, refRect);
                string ptProtErr = CheckProtectedAtPoint(target.X, target.Y, allowProtected);
                if (ptProtErr != null)
                {
                    return ToolError(ptProtErr);
                }
                MoveMouseTo(target.X, target.Y);
                Thread.Sleep(15);
            }
            else
            {
                Native.POINT curScroll = GetCursorPosition();
                string ptProtErr = CheckProtectedAtPoint(curScroll.X, curScroll.Y, allowProtected);
                if (ptProtErr != null)
                {
                    return ToolError(ptProtErr);
                }
            }

            if (deltaY != 0)
            {
                int wheelAmount = ClampInt(deltaY, -100, 100) * 120;
                SendMouseFlag(Native.MOUSEEVENTF_WHEEL, unchecked((uint)wheelAmount));
            }
            if (deltaX != 0)
            {
                int hwheelAmount = ClampInt(deltaX, -100, 100) * 120;
                SendMouseFlag(Native.MOUSEEVENTF_HWHEEL, unchecked((uint)hwheelAmount));
            }

            Native.POINT actual = GetCursorPosition();
            return ToolJson(Dict(
                "ok", true,
                "delta_y", deltaY,
                "delta_x", deltaX,
                "cursor", PointToDict(actual.X, actual.Y)
            ));
        }

        private static Dictionary<string, object> ExecuteTypeText(Dictionary<string, object> args)
        {
            string text = GetString(args, "text", null);
            if (text == null)
            {
                return ToolError("Missing required parameter 'text'.");
            }
            int intervalMs = ClampInt(GetInt(args, "interval_ms", 5), 0, 500);
            bool pasteFlag = GetBool(args, "paste", false);
            bool scancodeFlag = GetBool(args, "scancode", false);
            string explicitMode = GetString(args, "mode", null);
            string typingMode;
            if (!string.IsNullOrWhiteSpace(explicitMode))
            {
                typingMode = explicitMode.Trim().ToLowerInvariant();
                if (typingMode != "unicode" && typingMode != "scancode" && typingMode != "paste")
                {
                    return ToolError("Invalid type_text mode '" + explicitMode + "'. Use 'unicode', 'scancode', or 'paste'.");
                }
            }
            else if (pasteFlag)
            {
                typingMode = "paste";
            }
            else if (scancodeFlag)
            {
                typingMode = "scancode";
            }
            else
            {
                typingMode = "unicode";
            }

            int? rawRestoreDelay = GetNullableInt(args, "paste_restore_delay_ms");
            bool clearFirst = GetBool(args, "clear_first", false);
            bool pressEnter = GetBool(args, "press_enter", false);
            bool background = GetBool(args, "background", false);
            int waitAfterMs = ClampInt(GetInt(args, "wait_after_ms", 0), 0, 30000);
            bool allowProtected = GetBool(args, "allow_protected", false);

            if (background)
            {
                WindowEntry bgWin = ResolveBackgroundTargetWindow(args);
                if (bgWin == null)
                {
                    return ToolError("type_text with background=true requires a 'window' selector (or active_window=true) matching a visible window.");
                }
                string bgProtErr = CheckProtectedWindow(bgWin, allowProtected);
                if (bgProtErr != null)
                {
                    return ToolError(bgProtErr);
                }
                IntPtr targetHwnd = FindTextTargetHandle(bgWin.Hwnd);
                if (!BackgroundTypeTextToHandle(targetHwnd, text, clearFirst, pressEnter, intervalMs))
                {
                    return BuildKillSwitchAbortResult(Dict("background", true, "hwnd", targetHwnd.ToInt64()));
                }
                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("background", true, "hwnd", targetHwnd.ToInt64()));
                }
                return ToolJson(Dict(
                    "ok", true,
                    "background", true,
                    "mode", "background_wm_char",
                    "hwnd", targetHwnd.ToInt64(),
                    "length", text.Length,
                    "cleared_first", clearFirst,
                    "pressed_enter", pressEnter
                ));
            }

            if (GetDict(args, "window") == null)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    return ToolError(fgProtErr);
                }
            }

            FocusOptionalWindow(args, allowProtected);

            // Detect foreground process for auto RDP paste-restore delay
            string fgProcess = "";
            IntPtr fgHwnd = Native.GetForegroundWindow();
            if (fgHwnd != IntPtr.Zero)
            {
                WindowEntry fgWin = GetWindowEntry(fgHwnd);
                if (fgWin != null)
                {
                    fgProcess = fgWin.ProcessName ?? "";
                }
            }

            int effectiveRestoreDelayMs = 60;
            if (rawRestoreDelay.HasValue && rawRestoreDelay.Value >= 0)
            {
                effectiveRestoreDelayMs = ClampInt(rawRestoreDelay.Value, 0, 5000);
            }
            else if (IsRemoteCanvasProcess(fgProcess))
            {
                effectiveRestoreDelayMs = 300;
            }

            bool useScancodeMode = (typingMode == "scancode");
            bool usePasteMode = (typingMode == "paste");

            if (clearFirst)
            {
                SendKeyCombo(new ushort[] { 0xA2, 0x41 }, 20, useScancodeMode);
                if (!KillSwitch.SleepInterruptible(25))
                {
                    return BuildKillSwitchAbortResult(null);
                }
                SendVirtualKeyTap(0x08, 20, useScancodeMode);
                if (!KillSwitch.SleepInterruptible(25))
                {
                    return BuildKillSwitchAbortResult(null);
                }
            }

            int scancodeChars;
            int unicodeFallbackChars;
            if (!TypeTextInternal(text, intervalMs, typingMode, pressEnter, effectiveRestoreDelayMs, out scancodeChars, out unicodeFallbackChars))
            {
                return BuildKillSwitchAbortResult(null);
            }

            if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
            {
                return BuildKillSwitchAbortResult(null);
            }

            Dictionary<string, object> resp = Dict(
                "ok", true,
                "mode", typingMode,
                "length", text.Length,
                "pasted", usePasteMode,
                "cleared_first", clearFirst,
                "pressed_enter", pressEnter
            );
            if (useScancodeMode)
            {
                resp["scancode_chars"] = scancodeChars;
                if (unicodeFallbackChars > 0)
                {
                    resp["unicode_fallback_chars"] = unicodeFallbackChars;
                }
            }
            else if (usePasteMode)
            {
                resp["paste_restore_delay_ms"] = effectiveRestoreDelayMs;
                resp["clipboard_restored"] = (effectiveRestoreDelayMs > 0);
            }
            return ToolJson(resp);
        }

        private static bool TypeTextInternal(string text, int intervalMs, bool paste, bool pressEnter)
        {
            int sc;
            int fb;
            return TypeTextInternal(text, intervalMs, paste ? "paste" : "unicode", pressEnter, 60, out sc, out fb);
        }

        private static IntPtr GetActiveKeyboardLayout()
        {
            try
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    uint dummyPid;
                    uint fgThread = Native.GetWindowThreadProcessId(fg, out dummyPid);
                    if (fgThread != 0)
                    {
                        IntPtr hkl = Native.GetKeyboardLayout(fgThread);
                        if (hkl != IntPtr.Zero)
                        {
                            return hkl;
                        }
                    }
                }
            }
            catch
            {
            }
            return Native.GetKeyboardLayout(0);
        }

        private static bool TrySendScancodeChar(char ch, IntPtr hkl)
        {
            short vkShift = Native.VkKeyScanEx(ch, hkl);
            if (vkShift == -1)
            {
                return false;
            }
            ushort vk = (ushort)(vkShift & 0xFF);
            int shiftState = (vkShift >> 8) & 0xFF;
            // Reject unsupported modifier bits (only Shift=1, Ctrl=2, Alt=4 are standard)
            if (vk == 0 || (shiftState & ~0x07) != 0)
            {
                return false;
            }

            uint rawScan = Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC_EX);
            if (rawScan == 0)
            {
                rawScan = Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC);
            }
            if ((rawScan & 0xFF) == 0)
            {
                return false;
            }

            List<ushort> mods = new List<ushort>(3);
            if ((shiftState & 1) != 0) mods.Add(0xA0); // LShift
            if ((shiftState & 2) != 0) mods.Add(0xA2); // LCtrl
            if ((shiftState & 4) != 0) mods.Add(0xA4); // LAlt

            int pressed = 0;
            try
            {
                for (int i = 0; i < mods.Count; i++)
                {
                    SendVirtualKey(mods[i], false, true);
                    pressed = i + 1;
                    Thread.Sleep(6);
                }
                SendVirtualKeyTap(vk, 12, true);
            }
            finally
            {
                for (int i = pressed - 1; i >= 0; i--)
                {
                    SendVirtualKey(mods[i], true, true);
                    Thread.Sleep(4);
                }
            }
            return true;
        }

        private static bool TypeTextInternal(
            string text,
            int intervalMs,
            string mode,
            bool pressEnter,
            int pasteRestoreDelayMs,
            out int scancodeChars,
            out int unicodeFallbackChars)
        {
            scancodeChars = 0;
            unicodeFallbackChars = 0;
            if (KillSwitch.IsAborted())
            {
                return false;
            }
            bool usePaste = string.Equals(mode, "paste", StringComparison.OrdinalIgnoreCase);
            bool useScancode = string.Equals(mode, "scancode", StringComparison.OrdinalIgnoreCase);

            if (usePaste && text.Length > 0)
            {
                string prevClip = null;
                bool hadText = false;
                bool shouldRestore = (pasteRestoreDelayMs > 0);
                try
                {
                    if (shouldRestore && Clipboard.ContainsText())
                    {
                        prevClip = Clipboard.GetText();
                        hadText = true;
                    }
                    ClipboardSetTextWithRetry(text);
                    if (!KillSwitch.SleepInterruptible(20)) return false;
                    SendKeyCombo(new ushort[] { 0xA2, 0x56 }, 25, false);
                    if (shouldRestore)
                    {
                        if (!KillSwitch.SleepInterruptible(pasteRestoreDelayMs)) return false;
                    }
                    else
                    {
                        if (!KillSwitch.SleepInterruptible(40)) return false;
                    }
                }
                finally
                {
                    if (shouldRestore && hadText && prevClip != null)
                    {
                        ClipboardSetTextWithRetry(prevClip);
                    }
                }
            }
            else
            {
                IntPtr hkl = useScancode ? GetActiveKeyboardLayout() : IntPtr.Zero;
                for (int i = 0; i < text.Length; i++)
                {
                    if (KillSwitch.IsAborted())
                    {
                        return false;
                    }
                    char ch = text[i];
                    if (ch == '\r')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            i++;
                        }
                        SendVirtualKeyTap(0x0D, 15, useScancode);
                        if (useScancode) scancodeChars++;
                    }
                    else if (ch == '\n')
                    {
                        SendVirtualKeyTap(0x0D, 15, useScancode);
                        if (useScancode) scancodeChars++;
                    }
                    else if (ch == '\t')
                    {
                        SendVirtualKeyTap(0x09, 15, useScancode);
                        if (useScancode) scancodeChars++;
                    }
                    else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        char low = text[i + 1];
                        i++;
                        SendUnicodeSurrogatePair(ch, low);
                        if (useScancode) unicodeFallbackChars++;
                    }
                    else if (useScancode)
                    {
                        if (TrySendScancodeChar(ch, hkl))
                        {
                            scancodeChars++;
                        }
                        else
                        {
                            SendUnicodeChar(ch);
                            unicodeFallbackChars++;
                        }
                    }
                    else
                    {
                        SendUnicodeChar(ch);
                    }

                    if (intervalMs > 0 && !KillSwitch.SleepInterruptible(intervalMs))
                    {
                        return false;
                    }
                }
            }

            if (pressEnter)
            {
                if (!KillSwitch.SleepInterruptible(20))
                {
                    return false;
                }
                SendVirtualKeyTap(0x0D, 25, useScancode);
            }
            return !KillSwitch.IsAborted();
        }

        private static Dictionary<string, object> ExecuteKeyPress(Dictionary<string, object> args)
        {
            string keyName = GetString(args, "key", null);
            if (string.IsNullOrWhiteSpace(keyName))
            {
                return ToolError("Missing required parameter 'key'.");
            }
            string action = (GetString(args, "action", "press") ?? "press").Trim().ToLowerInvariant();
            int repeat = ClampInt(GetInt(args, "repeat", 1), 1, 100);
            int intervalMs = ClampInt(GetInt(args, "interval_ms", 35), 0, 2000);
            int holdMs = ClampInt(GetInt(args, "hold_ms", 30), 0, 5000);
            bool useScancode = GetBool(args, "scancode", false);
            bool background = GetBool(args, "background", false);
            int waitAfterMs = ClampInt(GetInt(args, "wait_after_ms", 0), 0, 30000);
            bool allowProtected = GetBool(args, "allow_protected", false);

            ushort vk;
            if (!TryResolveVirtualKey(keyName, out vk))
            {
                return ToolError("Unknown key name: '" + keyName + "'.");
            }

            if (background)
            {
                WindowEntry bgWin = ResolveBackgroundTargetWindow(args);
                if (bgWin == null)
                {
                    return ToolError("key_press with background=true requires a 'window' selector (or active_window=true) matching a visible window.");
                }
                string bgProtErr = CheckProtectedWindow(bgWin, allowProtected);
                if (bgProtErr != null)
                {
                    return ToolError(bgProtErr);
                }
                IntPtr targetHwnd = FindTextTargetHandle(bgWin.Hwnd);

                if (action == "down")
                {
                    PostBackgroundKey(targetHwnd, vk, false);
                }
                else if (action == "up")
                {
                    PostBackgroundKey(targetHwnd, vk, true);
                }
                else if (action == "press")
                {
                    for (int i = 0; i < repeat; i++)
                    {
                        if (KillSwitch.IsAborted())
                        {
                            return BuildKillSwitchAbortResult(Dict("background", true, "key", keyName, "action", action));
                        }
                        PostBackgroundKeyTap(targetHwnd, vk, holdMs);
                        if (i < repeat - 1 && intervalMs > 0 && !KillSwitch.SleepInterruptible(intervalMs))
                        {
                            return BuildKillSwitchAbortResult(Dict("background", true, "key", keyName, "action", action));
                        }
                    }
                }
                else
                {
                    return ToolError("Invalid action '" + action + "'. Use 'press', 'down', or 'up'.");
                }

                if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
                {
                    return BuildKillSwitchAbortResult(Dict("background", true, "key", keyName, "action", action));
                }

                return ToolJson(Dict("ok", true, "background", true, "hwnd", targetHwnd.ToInt64(), "key", keyName, "action", action, "repeat", action == "press" ? repeat : 1));
            }

            if (GetDict(args, "window") == null)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    return ToolError(fgProtErr);
                }
            }

            FocusOptionalWindow(args, allowProtected);

            if (action == "down")
            {
                SendVirtualKey(vk, false, useScancode);
            }
            else if (action == "up")
            {
                SendVirtualKey(vk, true, useScancode);
            }
            else if (action == "press")
            {
                for (int i = 0; i < repeat; i++)
                {
                    if (KillSwitch.IsAborted())
                    {
                        return BuildKillSwitchAbortResult(Dict("key", keyName, "action", action));
                    }
                    SendVirtualKeyTap(vk, holdMs, useScancode);
                    if (i < repeat - 1 && intervalMs > 0 && !KillSwitch.SleepInterruptible(intervalMs))
                    {
                        return BuildKillSwitchAbortResult(Dict("key", keyName, "action", action));
                    }
                }
            }
            else
            {
                return ToolError("Invalid action '" + action + "'. Use 'press', 'down', or 'up'.");
            }

            if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
            {
                return BuildKillSwitchAbortResult(Dict("key", keyName, "action", action));
            }

            return ToolJson(Dict("ok", true, "key", keyName, "action", action, "repeat", action == "press" ? repeat : 1, "scancode", useScancode));
        }

        private static Dictionary<string, object> ExecuteHotkey(Dictionary<string, object> args)
        {
            List<string> keys = GetStringList(args, "keys");
            if (keys.Count == 0)
            {
                string combo = GetString(args, "combo", null);
                if (!string.IsNullOrWhiteSpace(combo))
                {
                    string[] parts = combo.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        keys.Add(parts[i].Trim());
                    }
                }
            }
            else if (keys.Count == 1 && keys[0].IndexOf('+') >= 0)
            {
                string[] parts = keys[0].Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
                keys = new List<string>();
                for (int i = 0; i < parts.Length; i++)
                {
                    keys.Add(parts[i].Trim());
                }
            }

            if (keys.Count == 0)
            {
                return ToolError("Provide 'keys' (e.g. ['ctrl', 'c']) or 'combo' (e.g. 'ctrl+c').");
            }

            int holdMs = ClampInt(GetInt(args, "hold_ms", 30), 0, 2000);
            bool useScancode = GetBool(args, "scancode", false);
            int waitAfterMs = ClampInt(GetInt(args, "wait_after_ms", 0), 0, 30000);
            bool allowProtected = GetBool(args, "allow_protected", false);

            ushort[] vks = new ushort[keys.Count];
            for (int i = 0; i < keys.Count; i++)
            {
                ushort vk;
                if (!TryResolveVirtualKey(keys[i], out vk))
                {
                    return ToolError("Unknown key name in hotkey: '" + keys[i] + "'.");
                }
                vks[i] = vk;
            }

            if (GetDict(args, "window") == null)
            {
                string fgProtErr = CheckProtectedForeground(allowProtected);
                if (fgProtErr != null)
                {
                    return ToolError(fgProtErr);
                }
            }

            FocusOptionalWindow(args, allowProtected);
            SendKeyCombo(vks, holdMs, useScancode);

            if (waitAfterMs > 0 && !KillSwitch.SleepInterruptible(waitAfterMs))
            {
                return BuildKillSwitchAbortResult(Dict("keys", keys));
            }

            return ToolJson(Dict("ok", true, "keys", keys));
        }

        private static Dictionary<string, object> ExecuteWait(Dictionary<string, object> args)
        {
            int ms = ClampInt(GetRequiredInt(args, "ms"), 0, 60000);
            Stopwatch sw = Stopwatch.StartNew();
            if (KillSwitch.IsAborted())
            {
                return BuildKillSwitchAbortResult(Dict("waited_ms", 0));
            }
            if (ms > 0 && !KillSwitch.SleepInterruptible(ms))
            {
                return BuildKillSwitchAbortResult(Dict("waited_ms", (int)sw.ElapsedMilliseconds));
            }
            return ToolJson(Dict("ok", true, "waited_ms", ms));
        }

        // ==================== Background Input Helpers ====================

        private static WindowEntry ResolveBackgroundTargetWindow(Dictionary<string, object> args)
        {
            Dictionary<string, object> winSel = ExtractWindowSelector(args);
            if (winSel != null)
            {
                return FindFirstMatchingWindow(winSel);
            }
            if (GetBool(args, "active_window", false))
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (fg != IntPtr.Zero) return GetWindowEntry(fg);
            }
            return null;
        }

        private static IntPtr GetUiElementTargetHandle(AutomationElement el, IntPtr fallbackWindowHwnd)
        {
            if (el != null)
            {
                try
                {
                    int nativeHwnd = el.Current.NativeWindowHandle;
                    if (nativeHwnd != 0)
                    {
                        IntPtr h = new IntPtr(nativeHwnd);
                        if (Native.IsWindow(h)) return h;
                    }
                }
                catch { }
            }
            return FindTextTargetHandle(fallbackWindowHwnd);
        }

        private static IntPtr FindTextTargetHandle(IntPtr topHwnd)
        {
            if (topHwnd == IntPtr.Zero || !Native.IsWindow(topHwnd)) return topHwnd;
            try
            {
                uint pid;
                uint threadId = Native.GetWindowThreadProcessId(topHwnd, out pid);
                if (threadId != 0)
                {
                    Native.GUITHREADINFO gti = new Native.GUITHREADINFO();
                    gti.cbSize = Marshal.SizeOf(typeof(Native.GUITHREADINFO));
                    if (Native.GetGUIThreadInfo(threadId, ref gti) && gti.hwndFocus != IntPtr.Zero)
                    {
                        if (gti.hwndFocus == topHwnd || Native.IsChild(topHwnd, gti.hwndFocus))
                        {
                            return gti.hwndFocus;
                        }
                    }
                }
            }
            catch { }

            IntPtr foundEdit = IntPtr.Zero;
            try
            {
                Native.EnumChildWindows(topHwnd, delegate(IntPtr hChild, IntPtr lp)
                {
                    if (!Native.IsWindowVisible(hChild)) return true;
                    StringBuilder cls = new StringBuilder(128);
                    Native.GetClassName(hChild, cls, cls.Capacity);
                    string className = cls.ToString();
                    if (className.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        className.IndexOf("RichEdit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        className.IndexOf("Scintilla", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        foundEdit = hChild;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            return foundEdit != IntPtr.Zero ? foundEdit : topHwnd;
        }

        private static IntPtr FindDeepestChildAtScreenPoint(IntPtr rootHwnd, int screenX, int screenY)
        {
            IntPtr cur = rootHwnd;
            for (int depth = 0; depth < 16; depth++)
            {
                Native.POINT clientPt = new Native.POINT { X = screenX, Y = screenY };
                if (!Native.ScreenToClient(cur, ref clientPt))
                {
                    break;
                }
                IntPtr child = Native.ChildWindowFromPointEx(cur, clientPt, Native.CWP_SKIPINVISIBLE | Native.CWP_SKIPDISABLED);
                if (child == IntPtr.Zero || child == cur || !Native.IsWindow(child))
                {
                    break;
                }
                cur = child;
            }
            return cur;
        }

        private static bool TryBackgroundClickUiElement(
            UiMatch chosen,
            IntPtr topHwnd,
            string button,
            int clicks,
            out string methodUsed,
            out IntPtr postedHwnd,
            out Point clientPt)
        {
            methodUsed = null;
            postedHwnd = IntPtr.Zero;
            clientPt = Point.Empty;

            IntPtr childHwndHint = IntPtr.Zero;
            try
            {
                int nh = chosen.Element.Current.NativeWindowHandle;
                if (nh != 0)
                {
                    IntPtr h = new IntPtr(nh);
                    if (Native.IsWindow(h)) childHwndHint = h;
                }
            }
            catch { }

            if (button == "left" && clicks == 1 && childHwndHint != IntPtr.Zero &&
                string.Equals(chosen.ControlTypeName, "Button", StringComparison.OrdinalIgnoreCase))
            {
                Native.PostMessage(childHwndHint, Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                methodUsed = "win32_bm_click";
                postedHwnd = childHwndHint;
                return true;
            }

            if (chosen.Bounds.Width > 0 && chosen.Bounds.Height > 0)
            {
                int cx = chosen.Bounds.X + chosen.Bounds.Width / 2;
                int cy = chosen.Bounds.Y + chosen.Bounds.Height / 2;
                BackgroundClickAtScreenPoint(topHwnd, childHwndHint, cx, cy, button, clicks, "click", out postedHwnd, out clientPt);
                methodUsed = "win32_postmessage_click";
                return true;
            }

            if (childHwndHint != IntPtr.Zero)
            {
                Native.RECT r;
                if (Native.GetClientRect(childHwndHint, out r))
                {
                    int clX = (r.Right - r.Left) / 2;
                    int clY = (r.Bottom - r.Top) / 2;
                    PostBackgroundMouseMessages(childHwndHint, clX, clY, button, clicks, "click");
                    postedHwnd = childHwndHint;
                    clientPt = new Point(clX, clY);
                    methodUsed = "win32_postmessage_click";
                    return true;
                }
            }

            return false;
        }

        private static void BackgroundClickAtScreenPoint(
            IntPtr topHwnd,
            IntPtr childHwndHint,
            int screenX,
            int screenY,
            string button,
            int clicks,
            string action,
            out IntPtr postedHwnd,
            out Point clientPoint)
        {
            IntPtr targetHwnd = (childHwndHint != IntPtr.Zero && Native.IsWindow(childHwndHint))
                ? childHwndHint
                : FindDeepestChildAtScreenPoint(topHwnd, screenX, screenY);

            Native.POINT pt = new Native.POINT { X = screenX, Y = screenY };
            Native.ScreenToClient(targetHwnd, ref pt);

            PostBackgroundMouseMessages(targetHwnd, pt.X, pt.Y, button, clicks, action);
            postedHwnd = targetHwnd;
            clientPoint = new Point(pt.X, pt.Y);
        }

        private static void PostBackgroundMouseMessages(IntPtr hwnd, int clientX, int clientY, string button, int clicks, string action)
        {
            uint downMsg;
            uint upMsg;
            uint dblClkMsg;
            IntPtr downWParam;

            switch (button)
            {
                case "left":
                    downMsg = Native.WM_LBUTTONDOWN;
                    upMsg = Native.WM_LBUTTONUP;
                    dblClkMsg = Native.WM_LBUTTONDBLCLK;
                    downWParam = new IntPtr(Native.MK_LBUTTON);
                    break;
                case "right":
                    downMsg = Native.WM_RBUTTONDOWN;
                    upMsg = Native.WM_RBUTTONUP;
                    dblClkMsg = Native.WM_RBUTTONDBLCLK;
                    downWParam = new IntPtr(Native.MK_RBUTTON);
                    break;
                case "middle":
                    downMsg = Native.WM_MBUTTONDOWN;
                    upMsg = Native.WM_MBUTTONUP;
                    dblClkMsg = Native.WM_MBUTTONDBLCLK;
                    downWParam = new IntPtr(Native.MK_MBUTTON);
                    break;
                default:
                    throw new ArgumentException("Unknown mouse button '" + button + "'. Use 'left', 'right', or 'middle'.");
            }

            IntPtr lParam = MakeMouseLParam(clientX, clientY);
            if (action == "down")
            {
                Native.PostMessage(hwnd, downMsg, downWParam, lParam);
            }
            else if (action == "up")
            {
                Native.PostMessage(hwnd, upMsg, IntPtr.Zero, lParam);
            }
            else if (action == "click")
            {
                for (int i = 0; i < clicks; i++)
                {
                    uint msg = (i == 1) ? dblClkMsg : downMsg;
                    Native.PostMessage(hwnd, msg, downWParam, lParam);
                    Thread.Sleep(20);
                    Native.PostMessage(hwnd, upMsg, IntPtr.Zero, lParam);
                    if (i < clicks - 1)
                    {
                        Thread.Sleep(40);
                    }
                }
            }
            else
            {
                throw new ArgumentException("Invalid action '" + action + "'. Use 'click', 'down', or 'up'.");
            }
        }

        private static bool BackgroundTypeTextToHandle(IntPtr hwnd, string text, bool clearFirst, bool pressEnter, int intervalMs)
        {
            if (KillSwitch.IsAborted())
            {
                return false;
            }
            if (clearFirst)
            {
                Native.PostMessage(hwnd, Native.EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
                if (!KillSwitch.SleepInterruptible(15)) return false;
                Native.PostMessage(hwnd, Native.WM_CLEAR, IntPtr.Zero, IntPtr.Zero);
                PostBackgroundKeyTap(hwnd, 0x08, 15);
                if (!KillSwitch.SleepInterruptible(15)) return false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                if (KillSwitch.IsAborted())
                {
                    return false;
                }
                char ch = text[i];
                if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    PostBackgroundKeyTap(hwnd, 0x0D, 10);
                }
                else if (ch == '\n')
                {
                    PostBackgroundKeyTap(hwnd, 0x0D, 10);
                }
                else if (ch == '\t')
                {
                    PostBackgroundKeyTap(hwnd, 0x09, 10);
                }
                else
                {
                    Native.PostMessage(hwnd, Native.WM_CHAR, new IntPtr((int)ch), MakeKeyLParam(0, false, false));
                }
                if (intervalMs > 0 && !KillSwitch.SleepInterruptible(intervalMs))
                {
                    return false;
                }
            }

            if (pressEnter)
            {
                if (!KillSwitch.SleepInterruptible(15)) return false;
                PostBackgroundKeyTap(hwnd, 0x0D, 20);
            }
            return !KillSwitch.IsAborted();
        }

        private static void PostBackgroundKeyTap(IntPtr hwnd, ushort vk, int holdMs)
        {
            PostBackgroundKey(hwnd, vk, false);
            if (holdMs > 0)
            {
                Thread.Sleep(holdMs);
            }
            PostBackgroundKey(hwnd, vk, true);
        }

        private static void PostBackgroundKey(IntPtr hwnd, ushort vk, bool keyUp)
        {
            uint rawScan = Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC);
            ushort scan = (ushort)(rawScan & 0xFF);
            bool isExt = IsExtendedKey(vk);
            IntPtr lParam = MakeKeyLParam(scan, isExt, keyUp);
            Native.PostMessage(hwnd, keyUp ? Native.WM_KEYUP : Native.WM_KEYDOWN, new IntPtr(vk), lParam);
        }

        private static IntPtr MakeMouseLParam(int x, int y)
        {
            int packed = ((y & 0xFFFF) << 16) | (x & 0xFFFF);
            return new IntPtr(packed);
        }

        private static IntPtr MakeKeyLParam(ushort scanCode, bool isExtended, bool keyUp)
        {
            uint lp = 1u | ((uint)(scanCode & 0xFF) << 16);
            if (isExtended) lp |= (1u << 24);
            if (keyUp) lp |= (1u << 30) | (1u << 31);
            return new IntPtr((long)lp);
        }

        // ==================== Safety & Protected-App Helpers ====================

        private static Dictionary<string, object> BuildKillSwitchAbortResult(Dictionary<string, object> extra)
        {
            KillSwitch.ReleaseAllHeldInputs();
            string reason = KillSwitch.AbortReason;
            if (string.IsNullOrEmpty(reason))
            {
                reason = "Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").";
            }
            Dictionary<string, object> payload = new Dictionary<string, object>();
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> kv in extra)
                {
                    payload[kv.Key] = kv.Value;
                }
            }
            payload["ok"] = false;
            payload["aborted_by_user"] = true;
            payload["abort_reason"] = reason;
            return Dict("content", new List<object> { Dict("type", "text", "text", Json.Serialize(payload)) }, "isError", true);
        }

        private static string CheckProtectedWindow(WindowEntry win, bool allowProtected)
        {
            if (allowProtected || win == null) return null;
            return ProtectedApps.CheckAllowed(win.ProcessName, win.Title, allowProtected);
        }

        private static string CheckProtectedHwnd(IntPtr hwnd, bool allowProtected)
        {
            if (allowProtected || hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return null;
            IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOT);
            if (root != IntPtr.Zero && Native.IsWindow(root))
            {
                hwnd = root;
            }
            WindowEntry w = GetWindowEntry(hwnd);
            if (w == null) return null;
            return ProtectedApps.CheckAllowed(w.ProcessName, w.Title, allowProtected);
        }

        private static string CheckProtectedForeground(bool allowProtected)
        {
            if (allowProtected) return null;
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;
            return CheckProtectedHwnd(fg, allowProtected);
        }

        private static string CheckProtectedAtPoint(int screenX, int screenY, bool allowProtected)
        {
            if (allowProtected) return null;
            Native.POINT pt = new Native.POINT { X = screenX, Y = screenY };
            IntPtr h = Native.WindowFromPoint(pt);
            if (h == IntPtr.Zero) return null;
            return CheckProtectedHwnd(h, allowProtected);
        }

        // ==================== Coordinate & Input Helpers ====================

        private static void FocusOptionalWindow(Dictionary<string, object> args, bool allowProtected)
        {
            Dictionary<string, object> winSel = GetDict(args, "window");
            if (winSel == null) return;
            WindowEntry w = FindFirstMatchingWindow(winSel);
            if (w == null)
            {
                throw new InvalidOperationException("No visible window matched 'window' selector.");
            }
            string protErr = CheckProtectedWindow(w, allowProtected);
            if (protErr != null)
            {
                throw new InvalidOperationException(protErr);
            }
            FocusWindowHandle(w.Hwnd);
            Thread.Sleep(40);
        }

        private static Rectangle? ResolveOptionalWindowRect(Dictionary<string, object> args, bool focusFirst, bool allowProtected)
        {
            bool clientArea = GetBool(args, "client_area", false);
            Dictionary<string, object> winSel = GetDict(args, "window");
            if (winSel != null)
            {
                WindowEntry w = FindFirstMatchingWindow(winSel);
                if (w == null)
                {
                    throw new InvalidOperationException("No visible window matched 'window' selector.");
                }
                string protErr = CheckProtectedWindow(w, allowProtected);
                if (protErr != null)
                {
                    throw new InvalidOperationException(protErr);
                }
                if (focusFirst)
                {
                    FocusWindowHandle(w.Hwnd);
                    Thread.Sleep(40);
                    w = GetWindowEntry(w.Hwnd) ?? w;
                }
                Rectangle r = GetWindowTargetRect(w, clientArea);
                if (r.Width > 0 && r.Height > 0) return r;
            }
            else if (GetBool(args, "active_window", false))
            {
                IntPtr fg = Native.GetForegroundWindow();
                WindowEntry w = fg != IntPtr.Zero ? GetWindowEntry(fg) : null;
                if (w != null)
                {
                    string protErr = CheckProtectedWindow(w, allowProtected);
                    if (protErr != null)
                    {
                        throw new InvalidOperationException(protErr);
                    }
                    Rectangle r = GetWindowTargetRect(w, clientArea);
                    if (r.Width > 0 && r.Height > 0) return r;
                }
            }
            return null;
        }

        private static Point ResolveCoordinates(double x, double y, bool normalized, int? monitorIndex, Rectangle? overrideRect)
        {
            int px;
            int py;
            if (normalized)
            {
                Rectangle refRect = overrideRect.HasValue ? overrideRect.Value : _lastCaptureRect;
                if (!overrideRect.HasValue && monitorIndex.HasValue)
                {
                    Screen[] screens = Screen.AllScreens;
                    if (monitorIndex.Value < 0 || monitorIndex.Value >= screens.Length)
                    {
                        throw new ArgumentException("Invalid monitor index: " + monitorIndex.Value);
                    }
                    refRect = screens[monitorIndex.Value].Bounds;
                }
                else if (refRect.IsEmpty)
                {
                    refRect = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : SystemInformation.VirtualScreen;
                }

                double cx = Math.Max(0.0, Math.Min(1000.0, x));
                double cy = Math.Max(0.0, Math.Min(1000.0, y));
                px = refRect.X + (int)Math.Round((cx / 1000.0) * Math.Max(0, refRect.Width - 1));
                py = refRect.Y + (int)Math.Round((cy / 1000.0) * Math.Max(0, refRect.Height - 1));
            }
            else
            {
                px = (int)Math.Round(x);
                py = (int)Math.Round(y);
            }

            Rectangle vs = SystemInformation.VirtualScreen;
            px = ClampInt(px, vs.Left, vs.Right - 1);
            py = ClampInt(py, vs.Top, vs.Bottom - 1);
            return new Point(px, py);
        }

        private static void MoveMouseTo(int x, int y)
        {
            int vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
            int vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
            int vw = Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN);
            int vh = Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN);

            int absX = (int)Math.Round(((x - vx) * 65535.0) / Math.Max(1, vw - 1));
            int absY = (int)Math.Round(((y - vy) * 65535.0) / Math.Max(1, vh - 1));

            Native.INPUT[] inputs = new Native.INPUT[1];
            inputs[0].type = Native.INPUT_MOUSE;
            inputs[0].u.mi.dx = absX;
            inputs[0].u.mi.dy = absY;
            inputs[0].u.mi.dwFlags = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK;

            Native.SendInput(1, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            Native.SetCursorPos(x, y);

            Native.POINT actual = GetCursorPosition();
            _lastProgrammaticCursor = new Point(actual.X, actual.Y);
            _programmaticMoveSeq++;
        }

        private static bool MoveMouseRelative(int dx, int dy, int durationMs)
        {
            int steps = durationMs > 0 ? Math.Max(2, durationMs / 12) : 1;
            int sleepMs = steps > 1 ? Math.Max(1, durationMs / steps) : 0;
            int sentX = 0;
            int sentY = 0;

            for (int i = 1; i <= steps; i++)
            {
                if (KillSwitch.IsAborted())
                {
                    return false;
                }
                int targetX = (int)Math.Round(dx * ((double)i / steps));
                int targetY = (int)Math.Round(dy * ((double)i / steps));
                int stepDx = targetX - sentX;
                int stepDy = targetY - sentY;
                sentX = targetX;
                sentY = targetY;

                if (stepDx != 0 || stepDy != 0)
                {
                    Native.INPUT[] inputs = new Native.INPUT[1];
                    inputs[0].type = Native.INPUT_MOUSE;
                    inputs[0].u.mi.dx = stepDx;
                    inputs[0].u.mi.dy = stepDy;
                    inputs[0].u.mi.dwFlags = Native.MOUSEEVENTF_MOVE;
                    uint sent = Native.SendInput(1, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
                    if (sent == 0)
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw new InvalidOperationException("SendInput (relative mouse) failed with Win32 error " + err + ".");
                    }
                    Native.POINT actualRel = GetCursorPosition();
                    _lastProgrammaticCursor = new Point(actualRel.X, actualRel.Y);
                    _programmaticMoveSeq++;
                }
                if (i < steps && sleepMs > 0 && !KillSwitch.SleepInterruptible(sleepMs))
                {
                    return false;
                }
            }
            return !KillSwitch.IsAborted();
        }

        private static bool MoveMouseSmoothWithFailsafe(int endX, int endY, int durationMs, int steps, bool failsafe, out string abortReason)
        {
            abortReason = null;
            Native.POINT start = GetCursorPosition();
            int actualSteps = Math.Max(2, steps);
            int sleepPerStep = Math.Max(1, durationMs / actualSteps);

            for (int i = 1; i <= actualSteps; i++)
            {
                if (KillSwitch.IsAborted())
                {
                    abortReason = !string.IsNullOrEmpty(KillSwitch.AbortReason)
                        ? KillSwitch.AbortReason
                        : ("Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").");
                    return true;
                }
                if (failsafe && CheckUserFailsafe(true, out abortReason))
                {
                    return true;
                }
                double t = (double)i / actualSteps;
                int ix = (int)Math.Round(start.X + (endX - start.X) * t);
                int iy = (int)Math.Round(start.Y + (endY - start.Y) * t);
                MoveMouseTo(ix, iy);
                if (i < actualSteps)
                {
                    if (!KillSwitch.SleepInterruptible(sleepPerStep))
                    {
                        abortReason = !string.IsNullOrEmpty(KillSwitch.AbortReason)
                            ? KillSwitch.AbortReason
                            : ("Aborted by user kill-switch (" + KillSwitch.HotkeyLabel + ").");
                        return true;
                    }
                }
            }
            return false;
        }

        private static void GetMouseButtonFlags(string button, out uint downFlag, out uint upFlag)
        {
            switch (button)
            {
                case "left":
                    downFlag = Native.MOUSEEVENTF_LEFTDOWN;
                    upFlag = Native.MOUSEEVENTF_LEFTUP;
                    return;
                case "right":
                    downFlag = Native.MOUSEEVENTF_RIGHTDOWN;
                    upFlag = Native.MOUSEEVENTF_RIGHTUP;
                    return;
                case "middle":
                    downFlag = Native.MOUSEEVENTF_MIDDLEDOWN;
                    upFlag = Native.MOUSEEVENTF_MIDDLEUP;
                    return;
                default:
                    throw new ArgumentException("Unknown mouse button '" + button + "'. Use 'left', 'right', or 'middle'.");
            }
        }

        private static void SendMouseFlag(uint flag, uint mouseData)
        {
            Native.INPUT[] inputs = new Native.INPUT[1];
            inputs[0].type = Native.INPUT_MOUSE;
            inputs[0].u.mi.dwFlags = flag;
            inputs[0].u.mi.mouseData = mouseData;
            uint sent = Native.SendInput(1, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            if (sent == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException("SendInput (mouse) failed with Win32 error " + err + " (target window may be elevated/UIPI-protected).");
            }
        }

        private static void SendUnicodeChar(char ch)
        {
            Native.INPUT[] inputs = new Native.INPUT[2];
            inputs[0].type = Native.INPUT_KEYBOARD;
            inputs[0].u.ki.wVk = 0;
            inputs[0].u.ki.wScan = ch;
            inputs[0].u.ki.dwFlags = Native.KEYEVENTF_UNICODE;

            inputs[1].type = Native.INPUT_KEYBOARD;
            inputs[1].u.ki.wVk = 0;
            inputs[1].u.ki.wScan = ch;
            inputs[1].u.ki.dwFlags = Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP;

            uint sent = Native.SendInput(2, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            if (sent == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException("SendInput (unicode) failed with Win32 error " + err + ".");
            }
        }

        private static void SendUnicodeSurrogatePair(char high, char low)
        {
            Native.INPUT[] inputs = new Native.INPUT[4];
            inputs[0].type = Native.INPUT_KEYBOARD;
            inputs[0].u.ki.wScan = high;
            inputs[0].u.ki.dwFlags = Native.KEYEVENTF_UNICODE;

            inputs[1].type = Native.INPUT_KEYBOARD;
            inputs[1].u.ki.wScan = low;
            inputs[1].u.ki.dwFlags = Native.KEYEVENTF_UNICODE;

            inputs[2].type = Native.INPUT_KEYBOARD;
            inputs[2].u.ki.wScan = high;
            inputs[2].u.ki.dwFlags = Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP;

            inputs[3].type = Native.INPUT_KEYBOARD;
            inputs[3].u.ki.wScan = low;
            inputs[3].u.ki.dwFlags = Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP;

            Native.SendInput(4, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        private static void SendVirtualKeyTap(ushort vk, int holdMs, bool useScancode)
        {
            SendVirtualKey(vk, false, useScancode);
            if (holdMs > 0)
            {
                Thread.Sleep(holdMs);
            }
            SendVirtualKey(vk, true, useScancode);
        }

        private static void SendKeyCombo(ushort[] vks, int holdMs, bool useScancode)
        {
            int pressedCount = 0;
            try
            {
                for (int i = 0; i < vks.Length; i++)
                {
                    SendVirtualKey(vks[i], false, useScancode);
                    pressedCount = i + 1;
                    Thread.Sleep(15);
                }

                if (holdMs > 0)
                {
                    Thread.Sleep(holdMs);
                }
            }
            finally
            {
                for (int i = pressedCount - 1; i >= 0; i--)
                {
                    SendVirtualKey(vks[i], true, useScancode);
                    Thread.Sleep(10);
                }
            }
        }

        private static void SendVirtualKey(ushort vk, bool keyUp, bool useScancode)
        {
            uint rawScan = Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC_EX);
            if (rawScan == 0)
            {
                rawScan = Native.MapVirtualKey(vk, Native.MAPVK_VK_TO_VSC);
            }
            ushort scan = (ushort)(rawScan & 0xFF);
            bool isExt = ((rawScan & 0xFF00) == 0xE000) || IsExtendedKey(vk);

            uint flags = 0;
            if (isExt)
            {
                flags |= Native.KEYEVENTF_EXTENDEDKEY;
            }
            if (keyUp)
            {
                flags |= Native.KEYEVENTF_KEYUP;
            }

            ushort outVk = vk;
            if (useScancode && scan != 0)
            {
                flags |= Native.KEYEVENTF_SCANCODE;
                outVk = 0;
            }

            Native.INPUT[] inputs = new Native.INPUT[1];
            inputs[0].type = Native.INPUT_KEYBOARD;
            inputs[0].u.ki.wVk = outVk;
            inputs[0].u.ki.wScan = scan;
            inputs[0].u.ki.dwFlags = flags;

            uint sent = Native.SendInput(1, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            if (sent == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException("SendInput (key) failed with Win32 error " + err + ".");
            }
        }

        private static bool IsExtendedKey(ushort vk)
        {
            switch (vk)
            {
                case 0x21: // PageUp
                case 0x22: // PageDown
                case 0x23: // End
                case 0x24: // Home
                case 0x25: // Left
                case 0x26: // Up
                case 0x27: // Right
                case 0x28: // Down
                case 0x2C: // PrintScreen
                case 0x2D: // Insert
                case 0x2E: // Delete
                case 0x5B: // LWin
                case 0x5C: // RWin
                case 0x5D: // Apps
                case 0x6F: // Numpad Divide
                case 0x90: // NumLock
                case 0xA3: // RControl
                case 0xA5: // RMenu (RAlt)
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryResolveVirtualKey(string rawKey, out ushort vk)
        {
            vk = 0;
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                return false;
            }

            string k = rawKey.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");

            if (k.Length == 1)
            {
                char c = k[0];
                if (c >= 'a' && c <= 'z')
                {
                    vk = (ushort)(0x41 + (c - 'a'));
                    return true;
                }
                if (c >= '0' && c <= '9')
                {
                    vk = (ushort)(0x30 + (c - '0'));
                    return true;
                }
            }

            switch (k)
            {
                case "ctrl": case "control": case "lctrl": case "lcontrol": case "leftctrl": case "leftcontrol":
                    vk = 0xA2; return true;
                case "rctrl": case "rcontrol": case "rightctrl": case "rightcontrol":
                    vk = 0xA3; return true;
                case "shift": case "lshift": case "leftshift":
                    vk = 0xA0; return true;
                case "rshift": case "rightshift":
                    vk = 0xA1; return true;
                case "alt": case "menu": case "lalt": case "leftalt":
                    vk = 0xA4; return true;
                case "ralt": case "rightalt": case "altgr":
                    vk = 0xA5; return true;
                case "win": case "windows": case "meta": case "super": case "cmd": case "command": case "lwin": case "leftwin":
                    vk = 0x5B; return true;
                case "rwin": case "rightwin":
                    vk = 0x5C; return true;

                case "enter": case "return":
                    vk = 0x0D; return true;
                case "tab":
                    vk = 0x09; return true;
                case "esc": case "escape":
                    vk = 0x1B; return true;
                case "space": case "spacebar":
                    vk = 0x20; return true;
                case "backspace": case "bksp": case "back":
                    vk = 0x08; return true;
                case "delete": case "del":
                    vk = 0x2E; return true;
                case "insert": case "ins":
                    vk = 0x2D; return true;
                case "home":
                    vk = 0x24; return true;
                case "end":
                    vk = 0x23; return true;
                case "pageup": case "pgup": case "prior":
                    vk = 0x21; return true;
                case "pagedown": case "pgdn": case "next":
                    vk = 0x22; return true;
                case "left": case "arrowleft": case "leftarrow":
                    vk = 0x25; return true;
                case "up": case "arrowup": case "uparrow":
                    vk = 0x26; return true;
                case "right": case "arrowright": case "rightarrow":
                    vk = 0x27; return true;
                case "down": case "arrowdown": case "downarrow":
                    vk = 0x28; return true;

                case "capslock": case "caps":
                    vk = 0x14; return true;
                case "numlock":
                    vk = 0x90; return true;
                case "scrolllock":
                    vk = 0x91; return true;
                case "printscreen": case "prtsc": case "prtscn": case "snapshot":
                    vk = 0x2C; return true;
                case "pause": case "break":
                    vk = 0x13; return true;
                case "apps": case "contextmenu": case "application":
                    vk = 0x5D; return true;

                case "minus": case "dash":
                    vk = 0xBD; return true;
                case "plus": case "equal": case "equals": case "=": case "+":
                    vk = 0xBB; return true;
                case ",": case "comma":
                    vk = 0xBC; return true;
                case ".": case "period": case "dot":
                    vk = 0xBE; return true;
                case "/": case "slash":
                    vk = 0xBF; return true;
                case ";": case "semicolon":
                    vk = 0xBA; return true;
                case "'": case "quote": case "apostrophe":
                    vk = 0xDE; return true;
                case "[": case "lbracket": case "leftbracket":
                    vk = 0xDB; return true;
                case "]": case "rbracket": case "rightbracket":
                    vk = 0xDD; return true;
                case "\\": case "backslash":
                    vk = 0xDC; return true;
                case "`": case "backtick": case "grave": case "tilde": case "~":
                    vk = 0xC0; return true;

                case "volumemute": case "mute":
                    vk = 0xAD; return true;
                case "volumedown":
                    vk = 0xAE; return true;
                case "volumeup":
                    vk = 0xAF; return true;
                case "medianext": case "nexttrack":
                    vk = 0xB0; return true;
                case "mediaprev": case "prevtrack": case "mediaprevious":
                    vk = 0xB1; return true;
                case "mediastop":
                    vk = 0xB2; return true;
                case "mediaplaypause": case "playpause":
                    vk = 0xB3; return true;
            }

            if (rawKey.Trim() == "-")
            {
                vk = 0xBD;
                return true;
            }

            if (k.StartsWith("f", StringComparison.Ordinal) && k.Length >= 2 && k.Length <= 3)
            {
                int fn;
                if (int.TryParse(k.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out fn) && fn >= 1 && fn <= 24)
                {
                    vk = (ushort)(0x70 + (fn - 1));
                    return true;
                }
            }

            if (k.StartsWith("num", StringComparison.Ordinal) || k.StartsWith("numpad", StringComparison.Ordinal))
            {
                string suffix = k.StartsWith("numpad", StringComparison.Ordinal) ? k.Substring(6) : k.Substring(3);
                int digit;
                if (int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out digit) && digit >= 0 && digit <= 9)
                {
                    vk = (ushort)(0x60 + digit);
                    return true;
                }
            }

            return false;
        }

        // ==================== System / Window / DPI Helpers ====================

        private static bool HasWindowSelector(Dictionary<string, object> args)
        {
            if (args == null) return false;
            return GetNullableLong(args, "hwnd").HasValue ||
                   GetNullableInt(args, "pid").HasValue ||
                   !string.IsNullOrWhiteSpace(GetString(args, "process", null)) ||
                   !string.IsNullOrWhiteSpace(GetString(args, "title_contains", null)) ||
                   !string.IsNullOrWhiteSpace(GetString(args, "title_regex", null));
        }

        private static Dictionary<string, object> ExtractWindowSelector(Dictionary<string, object> args)
        {
            Dictionary<string, object> nested = GetDict(args, "window");
            if (nested != null && HasWindowSelector(nested))
            {
                return nested;
            }
            if (HasWindowSelector(args))
            {
                Dictionary<string, object> flat = new Dictionary<string, object>();
                CopyWindowSelector(args, flat);
                return flat;
            }
            return null;
        }

        private static void CopyWindowSelector(Dictionary<string, object> src, Dictionary<string, object> dst)
        {
            string[] keys = new[] { "hwnd", "pid", "process", "title_contains", "title_regex" };
            for (int i = 0; i < keys.Length; i++)
            {
                if (src.ContainsKey(keys[i]) && src[keys[i]] != null)
                {
                    dst[keys[i]] = src[keys[i]];
                }
            }
        }

        private static WindowEntry FindFirstMatchingWindow(Dictionary<string, object> selector)
        {
            List<WindowEntry> matches = FindMatchingWindows(selector);
            return matches.Count > 0 ? matches[0] : null;
        }

        private static List<WindowEntry> FindMatchingWindows(Dictionary<string, object> selector)
        {
            long? hwndFilter = GetNullableLong(selector, "hwnd");
            int? pidFilter = GetNullableInt(selector, "pid");
            string procFilter = GetString(selector, "process", null);
            string titleContains = GetString(selector, "title_contains", null);
            string titleRegex = GetString(selector, "title_regex", null);

            Regex regex = null;
            if (!string.IsNullOrWhiteSpace(titleRegex))
            {
                regex = new Regex(titleRegex, RegexOptions.IgnoreCase);
            }

            List<WindowEntry> all = EnumerateVisibleWindows();
            List<WindowEntry> result = new List<WindowEntry>();

            for (int i = 0; i < all.Count; i++)
            {
                WindowEntry w = all[i];
                if (hwndFilter.HasValue && w.Hwnd.ToInt64() != hwndFilter.Value) continue;
                if (pidFilter.HasValue && w.Pid != pidFilter.Value) continue;
                if (!string.IsNullOrWhiteSpace(procFilter) &&
                    (w.ProcessName == null || w.ProcessName.IndexOf(procFilter.Trim(), StringComparison.OrdinalIgnoreCase) < 0))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(titleContains) &&
                    (w.Title == null || w.Title.IndexOf(titleContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0))
                {
                    continue;
                }
                if (regex != null && !regex.IsMatch(w.Title ?? "")) continue;
                result.Add(w);
            }
            return result;
        }

        private static List<WindowEntry> EnumerateVisibleWindows()
        {
            List<WindowEntry> list = new List<WindowEntry>();
            IntPtr fg = Native.GetForegroundWindow();

            Native.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (!Native.IsWindowVisible(hwnd)) return true;

                // Skip cloaked UWP/virtual-desktop windows
                int cloaked = 0;
                if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out cloaked, Marshal.SizeOf(typeof(int))) == 0 && cloaked != 0)
                {
                    return true;
                }

                int titleLen = Native.GetWindowTextLength(hwnd);
                if (titleLen <= 0) return true;

                int exStyle = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                if ((exStyle & Native.WS_EX_TOOLWINDOW) != 0 && (exStyle & Native.WS_EX_APPWINDOW) == 0)
                {
                    return true;
                }

                WindowEntry entry = BuildWindowEntry(hwnd, fg);
                if (entry != null && (entry.IsMinimized || (entry.Bounds.Width > 0 && entry.Bounds.Height > 0)))
                {
                    list.Add(entry);
                }
                return true;
            }, IntPtr.Zero);

            return list;
        }

        private static WindowEntry GetWindowEntry(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return null;
            return BuildWindowEntry(hwnd, Native.GetForegroundWindow());
        }

        private static WindowEntry BuildWindowEntry(IntPtr hwnd, IntPtr fg)
        {
            StringBuilder titleBuf = new StringBuilder(512);
            Native.GetWindowText(hwnd, titleBuf, titleBuf.Capacity);

            Rectangle bounds = GetVisibleWindowRect(hwnd);
            Rectangle clientBounds = GetClientScreenRect(hwnd);

            uint pid = 0;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            string processName = "";
            if (pid != 0)
            {
                try
                {
                    using (Process p = Process.GetProcessById((int)pid))
                    {
                        processName = p.ProcessName;
                    }
                }
                catch
                {
                }
            }

            return new WindowEntry
            {
                Hwnd = hwnd,
                Title = titleBuf.ToString(),
                ProcessName = processName ?? "",
                Pid = (int)pid,
                Bounds = bounds,
                ClientBounds = clientBounds,
                IsActive = (hwnd == fg),
                IsMinimized = Native.IsIconic(hwnd),
                IsMaximized = Native.IsZoomed(hwnd),
                IsElevated = pid != 0 ? IsProcessElevated(pid) : (bool?)null
            };
        }

        private static Rectangle GetVisibleWindowRect(IntPtr hwnd)
        {
            Native.RECT rect;
            if (Native.DwmGetWindowAttributeRect(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf(typeof(Native.RECT))) == 0)
            {
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (w > 0 && h > 0)
                {
                    return new Rectangle(rect.Left, rect.Top, w, h);
                }
            }
            if (Native.GetWindowRect(hwnd, out rect))
            {
                return new Rectangle(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            }
            return Rectangle.Empty;
        }

        private static Rectangle GetClientScreenRect(IntPtr hwnd)
        {
            Native.RECT crect;
            if (!Native.GetClientRect(hwnd, out crect))
            {
                return Rectangle.Empty;
            }
            Native.POINT tl = new Native.POINT { X = crect.Left, Y = crect.Top };
            Native.POINT br = new Native.POINT { X = crect.Right, Y = crect.Bottom };
            if (!Native.ClientToScreen(hwnd, ref tl) || !Native.ClientToScreen(hwnd, ref br))
            {
                return Rectangle.Empty;
            }
            return new Rectangle(tl.X, tl.Y, Math.Max(0, br.X - tl.X), Math.Max(0, br.Y - tl.Y));
        }

        private static bool? IsProcessElevated(uint pid)
        {
            IntPtr hProc = IntPtr.Zero;
            IntPtr hToken = IntPtr.Zero;
            try
            {
                hProc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    return err == 5 ? (bool?)true : null;
                }
                if (!Native.OpenProcessToken(hProc, Native.TOKEN_QUERY, out hToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    return err == 5 ? (bool?)true : null;
                }
                int elevation = 0;
                int retLen = 0;
                if (Native.GetTokenInformation(hToken, Native.TokenElevation, out elevation, Marshal.SizeOf(typeof(int)), out retLen))
                {
                    return elevation != 0;
                }
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hToken != IntPtr.Zero) Native.CloseHandle(hToken);
                if (hProc != IntPtr.Zero) Native.CloseHandle(hProc);
            }
        }

        private static bool FocusWindowHandle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;

            if (Native.IsIconic(hwnd))
            {
                Native.ShowWindow(hwnd, Native.SW_RESTORE);
                Thread.Sleep(50);
            }

            if (Native.GetForegroundWindow() == hwnd)
            {
                return true;
            }

            IntPtr fg = Native.GetForegroundWindow();
            uint curThread = Native.GetCurrentThreadId();
            uint dummyPid;
            uint fgThread = fg != IntPtr.Zero ? Native.GetWindowThreadProcessId(fg, out dummyPid) : 0;
            uint targetThread = Native.GetWindowThreadProcessId(hwnd, out dummyPid);

            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                if (fgThread != 0 && fgThread != curThread)
                {
                    attachedFg = Native.AttachThreadInput(curThread, fgThread, true);
                }
                if (targetThread != 0 && targetThread != curThread && targetThread != fgThread)
                {
                    attachedTarget = Native.AttachThreadInput(curThread, targetThread, true);
                }

                Native.BringWindowToTop(hwnd);
                Native.SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) Native.AttachThreadInput(curThread, targetThread, false);
                if (attachedFg) Native.AttachThreadInput(curThread, fgThread, false);
            }

            if (Native.GetForegroundWindow() != hwnd)
            {
                // Fallback: synthetic Alt tap unlocks foreground lock on Windows
                try
                {
                    SendVirtualKeyTap(0xA4, 10, false);
                    Native.BringWindowToTop(hwnd);
                    Native.SetForegroundWindow(hwnd);
                }
                catch
                {
                }
            }

            for (int i = 0; i < 6; i++)
            {
                if (Native.GetForegroundWindow() == hwnd) return true;
                Thread.Sleep(25);
            }
            return Native.GetForegroundWindow() == hwnd;
        }

        private static Rectangle ClampRectToVirtualScreen(Rectangle rect)
        {
            Rectangle vs = SystemInformation.VirtualScreen;
            Rectangle inter = Rectangle.Intersect(rect, vs);
            return inter.Width > 0 && inter.Height > 0 ? inter : rect;
        }

        private static void EnableDpiAwareness()
        {
            try
            {
                if (Native.SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try
            {
                Native.SetProcessDpiAwareness(2);
                return;
            }
            catch { }
            try
            {
                Native.SetProcessDPIAware();
            }
            catch { }
        }

        private static double GetMonitorDpiScale(Rectangle bounds)
        {
            try
            {
                Native.POINT center = new Native.POINT
                {
                    X = bounds.X + bounds.Width / 2,
                    Y = bounds.Y + bounds.Height / 2
                };
                IntPtr hMon = Native.MonitorFromPoint(center, Native.MONITOR_DEFAULTTONEAREST);
                uint dpiX;
                uint dpiY;
                if (hMon != IntPtr.Zero && Native.GetDpiForMonitor(hMon, 0, out dpiX, out dpiY) == 0 && dpiX > 0)
                {
                    return dpiX / 96.0;
                }
            }
            catch { }
            return 1.0;
        }

        private static Native.POINT GetCursorPosition()
        {
            Native.POINT pt;
            Native.GetCursorPos(out pt);
            return pt;
        }

        private static Dictionary<string, object> GetActiveWindowInfo()
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            return WindowEntryToDict(GetWindowEntry(hwnd));
        }

        private static Bitmap CaptureWindowWithPrintWindow(IntPtr hwnd, Rectangle expectedRect)
        {
            try
            {
                Native.RECT fullRect;
                if (!Native.GetWindowRect(hwnd, out fullRect)) return null;
                int fw = fullRect.Right - fullRect.Left;
                int fh = fullRect.Bottom - fullRect.Top;
                if (fw <= 0 || fh <= 0) return null;

                using (Bitmap full = new Bitmap(fw, fh, PixelFormat.Format24bppRgb))
                {
                    bool ok;
                    using (Graphics g = Graphics.FromImage(full))
                    {
                        IntPtr hdc = g.GetHdc();
                        try
                        {
                            ok = Native.PrintWindow(hwnd, hdc, Native.PW_RENDERFULLCONTENT);
                        }
                        finally
                        {
                            g.ReleaseHdc(hdc);
                        }
                    }
                    if (!ok) return null;

                    int ox = Math.Max(0, expectedRect.X - fullRect.Left);
                    int oy = Math.Max(0, expectedRect.Y - fullRect.Top);
                    int cw = Math.Min(expectedRect.Width, fw - ox);
                    int ch = Math.Min(expectedRect.Height, fh - oy);
                    if (cw <= 0 || ch <= 0) return null;

                    Bitmap cropped = new Bitmap(cw, ch, PixelFormat.Format24bppRgb);
                    using (Graphics cg = Graphics.FromImage(cropped))
                    {
                        cg.DrawImage(full, new Rectangle(0, 0, cw, ch), new Rectangle(ox, oy, cw, ch), GraphicsUnit.Pixel);
                    }
                    return cropped;
                }
            }
            catch
            {
                return null;
            }
        }

        private static Bitmap CaptureScreenRegion(Rectangle captureRect)
        {
            Bitmap bmp = new Bitmap(captureRect.Width, captureRect.Height, PixelFormat.Format24bppRgb);
            bool captured = false;

            IntPtr screenDc = IntPtr.Zero;
            try
            {
                screenDc = Native.GetDC(IntPtr.Zero);
                if (screenDc != IntPtr.Zero)
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        IntPtr destDc = g.GetHdc();
                        try
                        {
                            captured = Native.BitBlt(
                                destDc, 0, 0,
                                captureRect.Width, captureRect.Height,
                                screenDc, captureRect.X, captureRect.Y,
                                Native.SRCCOPY | Native.CAPTUREBLT
                            );
                        }
                        finally
                        {
                            g.ReleaseHdc(destDc);
                        }
                    }
                }
            }
            catch
            {
                captured = false;
            }
            finally
            {
                if (screenDc != IntPtr.Zero)
                {
                    Native.ReleaseDC(IntPtr.Zero, screenDc);
                }
            }

            if (!captured)
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(captureRect.X, captureRect.Y, 0, 0, captureRect.Size, CopyPixelOperation.SourceCopy);
                }
            }

            return bmp;
        }

        private static ImageCodecInfo GetEncoder(ImageFormat format)
        {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == format.Guid) return codecs[i];
            }
            return null;
        }

        // ==================== JSON / Schema Helpers ====================

        private static Dictionary<string, object> ToolJson(object payload)
        {
            List<object> content = new List<object>();
            content.Add(Dict("type", "text", "text", Json.Serialize(payload)));
            return Dict("content", content, "isError", false);
        }

        private static Dictionary<string, object> ToolError(string message)
        {
            List<object> content = new List<object>();
            content.Add(Dict("type", "text", "text", message));
            return Dict("content", content, "isError", true);
        }

        private static Dictionary<string, object> MakeTool(string name, string description, Dictionary<string, object> inputSchema)
        {
            return Dict("name", name, "description", description, "inputSchema", inputSchema);
        }

        private static Dictionary<string, object> Schema(Dictionary<string, object> properties, string[] required)
        {
            Dictionary<string, object> schema = new Dictionary<string, object>();
            schema["type"] = "object";
            schema["properties"] = properties;
            if (required != null && required.Length > 0)
            {
                schema["required"] = required;
            }
            return schema;
        }

        private static Dictionary<string, object> Prop(string type, string description)
        {
            return Dict("type", type, "description", description);
        }

        private static Dictionary<string, object> EnumProp(string description, string[] values)
        {
            return Dict("type", "string", "description", description, "enum", values);
        }

        private static Dictionary<string, object> ArrayProp(string itemType, string description)
        {
            return Dict("type", "array", "description", description, "items", Dict("type", itemType));
        }

        private static Dictionary<string, object> ObjProp(string description, Dictionary<string, object> properties, string[] required)
        {
            Dictionary<string, object> obj = Schema(properties, required);
            obj["description"] = description;
            return obj;
        }

        private static Dictionary<string, object> Dict(params object[] kvPairs)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kvPairs.Length; i += 2)
            {
                d[(string)kvPairs[i]] = kvPairs[i + 1];
            }
            return d;
        }

        private static Dictionary<string, object> CloneDict(Dictionary<string, object> src)
        {
            Dictionary<string, object> dst = new Dictionary<string, object>();
            if (src != null)
            {
                foreach (KeyValuePair<string, object> kv in src)
                {
                    dst[kv.Key] = kv.Value;
                }
            }
            return dst;
        }

        private static Dictionary<string, object> RectToDict(Rectangle r)
        {
            return Dict("x", r.X, "y", r.Y, "width", r.Width, "height", r.Height);
        }

        private static Dictionary<string, object> PointToDict(int x, int y)
        {
            return Dict("x", x, "y", y);
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return null;
            return obj[key] as Dictionary<string, object>;
        }

        private static List<Dictionary<string, object>> GetDictList(Dictionary<string, object> obj, string key)
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return list;
            IEnumerable enumerable = obj[key] as IEnumerable;
            if (enumerable == null || obj[key] is string) return list;
            foreach (object item in enumerable)
            {
                Dictionary<string, object> d = item as Dictionary<string, object>;
                if (d != null) list.Add(d);
            }
            return list;
        }

        private static string GetString(Dictionary<string, object> obj, string key, string defaultValue)
        {
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return defaultValue;
            return Convert.ToString(obj[key], CultureInfo.InvariantCulture);
        }

        private static bool GetBool(Dictionary<string, object> obj, string key, bool defaultValue)
        {
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return defaultValue;
            object val = obj[key];
            if (val is bool) return (bool)val;
            bool parsed;
            if (bool.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), out parsed)) return parsed;
            return defaultValue;
        }

        private static int GetInt(Dictionary<string, object> obj, string key, int defaultValue)
        {
            int? v = GetNullableInt(obj, key);
            return v.HasValue ? v.Value : defaultValue;
        }

        private static int GetRequiredInt(Dictionary<string, object> obj, string key)
        {
            int? v = GetNullableInt(obj, key);
            if (!v.HasValue) throw new ArgumentException("Missing required integer parameter '" + key + "'.");
            return v.Value;
        }

        private static int? GetNullableInt(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return null;
            return Convert.ToInt32(Math.Round(Convert.ToDouble(obj[key], CultureInfo.InvariantCulture)));
        }

        private static long? GetNullableLong(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return null;
            return Convert.ToInt64(Math.Round(Convert.ToDouble(obj[key], CultureInfo.InvariantCulture)));
        }

        private static double GetDouble(Dictionary<string, object> obj, string key, double defaultValue)
        {
            double? v = GetNullableDouble(obj, key);
            return v.HasValue ? v.Value : defaultValue;
        }

        private static double GetRequiredDouble(Dictionary<string, object> obj, string key)
        {
            double? v = GetNullableDouble(obj, key);
            if (!v.HasValue) throw new ArgumentException("Missing required numeric parameter '" + key + "'.");
            return v.Value;
        }

        private static double? GetNullableDouble(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return null;
            return Convert.ToDouble(obj[key], CultureInfo.InvariantCulture);
        }

        private static double ClampDouble(double val, double min, double max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        private static List<string> GetStringList(Dictionary<string, object> obj, string key)
        {
            List<string> list = new List<string>();
            if (obj == null || !obj.ContainsKey(key) || obj[key] == null) return list;
            IEnumerable enumerable = obj[key] as IEnumerable;
            if (enumerable == null || obj[key] is string)
            {
                string single = Convert.ToString(obj[key], CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(single)) list.Add(single);
                return list;
            }
            foreach (object item in enumerable)
            {
                if (item != null)
                {
                    string s = Convert.ToString(item, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
            return list;
        }

        private static int ClampInt(int val, int min, int max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }
    }

    internal static class Native
    {
        public const uint INPUT_MOUSE = 0;
        public const uint INPUT_KEYBOARD = 1;

        public const uint MOUSEEVENTF_MOVE = 0x0001;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        public const uint MOUSEEVENTF_WHEEL = 0x0800;
        public const uint MOUSEEVENTF_HWHEEL = 0x1000;
        public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint KEYEVENTF_UNICODE = 0x0004;
        public const uint KEYEVENTF_SCANCODE = 0x0008;

        public const uint MAPVK_VK_TO_VSC = 0;
        public const uint MAPVK_VK_TO_VSC_EX = 4;
        public const uint MONITOR_DEFAULTTONEAREST = 2;

        public const int SM_XVIRTUALSCREEN = 76;
        public const int SM_YVIRTUALSCREEN = 77;
        public const int SM_CXVIRTUALSCREEN = 78;
        public const int SM_CYVIRTUALSCREEN = 79;

        public const uint SRCCOPY = 0x00CC0020;
        public const uint CAPTUREBLT = 0x40000000;

        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_APPWINDOW = 0x00040000;

        public const int SW_MINIMIZE = 6;
        public const int SW_MAXIMIZE = 3;
        public const int SW_RESTORE = 9;

        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;

        public const uint WM_CLOSE = 0x0010;
        public const uint BM_CLICK = 0x00F5;
        public const uint WM_KEYDOWN = 0x0100;
        public const uint WM_KEYUP = 0x0101;
        public const uint WM_CHAR = 0x0102;
        public const uint EM_SETSEL = 0x00B1;
        public const uint WM_CLEAR = 0x0303;
        public const uint WM_LBUTTONDOWN = 0x0201;
        public const uint WM_LBUTTONUP = 0x0202;
        public const uint WM_LBUTTONDBLCLK = 0x0203;
        public const uint WM_RBUTTONDOWN = 0x0204;
        public const uint WM_RBUTTONUP = 0x0205;
        public const uint WM_RBUTTONDBLCLK = 0x0206;
        public const uint WM_MBUTTONDOWN = 0x0207;
        public const uint WM_MBUTTONUP = 0x0208;
        public const uint WM_MBUTTONDBLCLK = 0x0209;
        public const int MK_LBUTTON = 0x0001;
        public const int MK_RBUTTON = 0x0002;
        public const int MK_MBUTTON = 0x0010;
        public const uint CWP_SKIPINVISIBLE = 0x0001;
        public const uint CWP_SKIPDISABLED = 0x0002;
        public const uint GA_ROOT = 2;
        public const int ASFW_ANY = -1;

        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const int DWMWA_CLOAKED = 14;
        public const uint PW_RENDERFULLCONTENT = 0x00000002;

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenElevation = 20;

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct GUITHREADINFO
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public InputUnion u; }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, POINT pt, uint uFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT Point);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll")]
        public static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern short VkKeyScanEx(char ch, IntPtr dwhkl);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("shcore.dll")]
        public static extern int SetProcessDpiAwareness(int value);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        public static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, out int TokenInformation, int TokenInformationLength, out int ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);
    }
}
