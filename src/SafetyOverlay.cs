using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PcControlMcp
{
    internal static class KillSwitch
    {
        private const int HotkeyId = 1;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_NOREPEAT = 0x4000;
        private const uint WM_HOTKEY = 0x0312;
        private const uint PM_NOREMOVE = 0x0000;

        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;
        private const int VK_MBUTTON = 0x04;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_F12 = 0x7B;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;

        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MAPVK_VK_TO_VSC = 0;

        private static readonly object StateLock = new object();
        private static readonly object InitLock = new object();

        private static int _started = 0;
        private static bool _initComplete = false;
        private static int _hotkeyRegistered = 0;
        private static int _aborted = 0;
        private static string _abortReason = string.Empty;

        public static bool HotkeyRegistered
        {
            get { return Interlocked.CompareExchange(ref _hotkeyRegistered, 0, 0) != 0; }
        }

        public static string HotkeyLabel
        {
            get { return "Ctrl+Shift+F12"; }
        }

        public static string AbortReason
        {
            get
            {
                string val = Interlocked.CompareExchange(ref _abortReason, null, null);
                return val ?? string.Empty;
            }
        }

        public static void Start()
        {
            try
            {
                if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                {
                    return;
                }

                Thread worker = new Thread(RunMonitorThread);
                worker.IsBackground = true;
                worker.Name = "PcControl.KillSwitch";
                worker.Start();

                Stopwatch sw = Stopwatch.StartNew();
                lock (InitLock)
                {
                    while (!_initComplete)
                    {
                        long remaining = 250 - sw.ElapsedMilliseconds;
                        if (remaining <= 0)
                        {
                            break;
                        }
                        Monitor.Wait(InitLock, (int)remaining);
                    }
                }
            }
            catch
            {
                // Safe no-op in headless/sandbox environments.
            }
        }

        public static void ResetForCall()
        {
            try
            {
                if (IsKillComboDown())
                {
                    if (!IsAborted())
                    {
                        TriggerAbort("Aborted by global kill switch (" + HotkeyLabel + ").");
                    }
                    return;
                }

                lock (StateLock)
                {
                    Interlocked.Exchange(ref _aborted, 0);
                    Interlocked.Exchange(ref _abortReason, string.Empty);
                }
            }
            catch
            {
                lock (StateLock)
                {
                    Interlocked.Exchange(ref _aborted, 0);
                    Interlocked.Exchange(ref _abortReason, string.Empty);
                }
            }
        }

        public static bool IsAborted()
        {
            return Interlocked.CompareExchange(ref _aborted, 0, 0) != 0;
        }

        public static void TriggerAbort(string reason)
        {
            string effectiveReason = string.IsNullOrWhiteSpace(reason)
                ? "Aborted by global kill switch (" + HotkeyLabel + ")."
                : reason.Trim();

            lock (StateLock)
            {
                if (Interlocked.CompareExchange(ref _aborted, 0, 0) == 0 ||
                    string.IsNullOrEmpty(Interlocked.CompareExchange(ref _abortReason, null, null)))
                {
                    Interlocked.Exchange(ref _abortReason, effectiveReason);
                }
                Interlocked.Exchange(ref _aborted, 1);
            }

            ReleaseAllHeldInputs();
        }

        public static void ReleaseAllHeldInputs()
        {
            try
            {
                List<SafetyNative.INPUT> inputs = new List<SafetyNative.INPUT>(11);

                AddKeyUpIfDown(inputs, VK_LCONTROL, false);
                AddKeyUpIfDown(inputs, VK_RCONTROL, true);
                AddKeyUpIfDown(inputs, VK_LSHIFT, false);
                AddKeyUpIfDown(inputs, VK_RSHIFT, false);
                AddKeyUpIfDown(inputs, VK_LMENU, false);
                AddKeyUpIfDown(inputs, VK_RMENU, true);
                AddKeyUpIfDown(inputs, VK_LWIN, true);
                AddKeyUpIfDown(inputs, VK_RWIN, true);

                AddMouseUpIfDown(inputs, VK_LBUTTON, MOUSEEVENTF_LEFTUP);
                AddMouseUpIfDown(inputs, VK_RBUTTON, MOUSEEVENTF_RIGHTUP);
                AddMouseUpIfDown(inputs, VK_MBUTTON, MOUSEEVENTF_MIDDLEUP);

                if (inputs.Count > 0)
                {
                    SafetyNative.INPUT[] arr = inputs.ToArray();
                    SafetyNative.SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(SafetyNative.INPUT)));
                }
            }
            catch
            {
                // Never throw if desktop/input injection is unavailable.
            }
        }

        public static bool SleepInterruptible(int ms)
        {
            if (IsAborted())
            {
                return false;
            }
            if (ms <= 0)
            {
                return true;
            }

            Stopwatch sw = Stopwatch.StartNew();
            while (true)
            {
                if (IsAborted())
                {
                    return false;
                }

                long remaining = ms - sw.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    return !IsAborted();
                }

                int slice = remaining > 20 ? 20 : (int)remaining;
                Thread.Sleep(slice);
            }
        }

        private static void RunMonitorThread()
        {
            bool registered = false;
            try
            {
                SafetyNative.MSG initMsg;
                SafetyNative.PeekMessage(out initMsg, IntPtr.Zero, 0, 0, PM_NOREMOVE);

                registered = SafetyNative.RegisterHotKey(
                    IntPtr.Zero,
                    HotkeyId,
                    MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT,
                    (uint)VK_F12);

                Interlocked.Exchange(ref _hotkeyRegistered, registered ? 1 : 0);
                SignalInitComplete();

                if (registered)
                {
                    SafetyNative.MSG msg;
                    int ret;
                    while ((ret = SafetyNative.GetMessage(out msg, IntPtr.Zero, 0, 0)) > 0)
                    {
                        if (msg.message == WM_HOTKEY && msg.wParam.ToInt64() == HotkeyId)
                        {
                            TriggerAbort("Aborted by global kill switch (" + HotkeyLabel + ").");
                        }
                        SafetyNative.TranslateMessage(ref msg);
                        SafetyNative.DispatchMessage(ref msg);
                    }

                    if (ret == 0)
                    {
                        return;
                    }

                    // GetMessage returned -1: fall through to lightweight polling.
                    Interlocked.Exchange(ref _hotkeyRegistered, 0);
                }

                RunFallbackPollLoop();
            }
            catch
            {
                Interlocked.Exchange(ref _hotkeyRegistered, 0);
                SignalInitComplete();
            }
            finally
            {
                if (registered)
                {
                    try
                    {
                        SafetyNative.UnregisterHotKey(IntPtr.Zero, HotkeyId);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void SignalInitComplete()
        {
            lock (InitLock)
            {
                _initComplete = true;
                Monitor.PulseAll(InitLock);
            }
        }

        private static void RunFallbackPollLoop()
        {
            bool wasDown = false;
            while (true)
            {
                try
                {
                    bool isDown = IsKillComboDown();
                    if (isDown && !wasDown)
                    {
                        TriggerAbort("Aborted by global kill switch (" + HotkeyLabel + ").");
                        wasDown = true;
                        Thread.Sleep(200);
                        continue;
                    }
                    wasDown = isDown;
                }
                catch
                {
                    Thread.Sleep(250);
                }
                Thread.Sleep(35);
            }
        }

        private static bool IsKillComboDown()
        {
            try
            {
                bool ctrlDown = IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL);
                if (!ctrlDown)
                {
                    return false;
                }

                bool shiftDown = IsKeyDown(VK_SHIFT) || IsKeyDown(VK_LSHIFT) || IsKeyDown(VK_RSHIFT);
                if (!shiftDown)
                {
                    return false;
                }

                return IsKeyDown(VK_F12);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsKeyDown(int vk)
        {
            return (SafetyNative.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static void AddKeyUpIfDown(List<SafetyNative.INPUT> inputs, int vk, bool extended)
        {
            if (!IsKeyDown(vk))
            {
                return;
            }

            uint scan = SafetyNative.MapVirtualKey((uint)vk, MAPVK_VK_TO_VSC);
            SafetyNative.INPUT inp = new SafetyNative.INPUT();
            inp.type = INPUT_KEYBOARD;
            inp.u.ki.wVk = (ushort)vk;
            inp.u.ki.wScan = (ushort)scan;
            inp.u.ki.dwFlags = KEYEVENTF_KEYUP | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
            inp.u.ki.time = 0;
            inp.u.ki.dwExtraInfo = IntPtr.Zero;
            inputs.Add(inp);
        }

        private static void AddMouseUpIfDown(List<SafetyNative.INPUT> inputs, int vk, uint mouseUpFlag)
        {
            if (!IsKeyDown(vk))
            {
                return;
            }

            SafetyNative.INPUT inp = new SafetyNative.INPUT();
            inp.type = INPUT_MOUSE;
            inp.u.mi.dx = 0;
            inp.u.mi.dy = 0;
            inp.u.mi.mouseData = 0;
            inp.u.mi.dwFlags = mouseUpFlag;
            inp.u.mi.time = 0;
            inp.u.mi.dwExtraInfo = IntPtr.Zero;
            inputs.Add(inp);
        }
    }

    internal static class ClickHighlight
    {
        private const int OverlaySize = 56;
        private const int AnimationDurationMs = 260;
        private const int FrameIntervalMs = 16;

        private const int WM_APP_FLASH = 0x8001;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int WM_NCHITTEST = 0x0084;
        private const int MA_NOACTIVATE = 3;
        private const int HTTRANSPARENT = -1;

        private const uint WS_POPUP = 0x80000000u;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int SW_HIDE = 0;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOOWNERZORDER = 0x0200;

        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const uint ULW_ALPHA = 0x00000002;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly object Sync = new object();

        private static Thread _uiThread = null;
        private static bool _threadStarted = false;
        private static bool _uiUnavailable = false;
        private static IntPtr _formHwnd = IntPtr.Zero;

        private static bool _hasPending = false;
        private static int _pendingX = 0;
        private static int _pendingY = 0;
        private static string _pendingButton = "left";

        public static bool IsEnabledByEnv()
        {
            try
            {
                string val = Environment.GetEnvironmentVariable("PC_CONTROL_HIGHLIGHT");
                if (string.IsNullOrWhiteSpace(val))
                {
                    return true;
                }

                string trimmed = val.Trim();
                if (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }
            catch
            {
                return true;
            }
        }

        public static void FlashAt(int screenX, int screenY, string button)
        {
            try
            {
                if (!IsEnabledByEnv())
                {
                    return;
                }

                IntPtr targetHwnd = IntPtr.Zero;
                lock (Sync)
                {
                    if (_uiUnavailable)
                    {
                        return;
                    }

                    _pendingX = screenX;
                    _pendingY = screenY;
                    _pendingButton = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim();
                    _hasPending = true;

                    if (!_threadStarted)
                    {
                        _threadStarted = true;
                        _uiThread = new Thread(RunOverlayThread);
                        _uiThread.IsBackground = true;
                        _uiThread.Name = "PcControl.ClickHighlight";
                        _uiThread.SetApartmentState(ApartmentState.STA);
                        _uiThread.Start();
                    }
                    else
                    {
                        targetHwnd = _formHwnd;
                    }
                }

                if (targetHwnd != IntPtr.Zero)
                {
                    SafetyNative.PostMessage(targetHwnd, WM_APP_FLASH, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                // Visual highlight is strictly best-effort and must never throw.
            }
        }

        private static bool TryTakePending(out int screenX, out int screenY, out string button)
        {
            lock (Sync)
            {
                if (!_hasPending)
                {
                    screenX = 0;
                    screenY = 0;
                    button = "left";
                    return false;
                }

                screenX = _pendingX;
                screenY = _pendingY;
                button = _pendingButton;
                _hasPending = false;
                return true;
            }
        }

        private static void RunOverlayThread()
        {
            HighlightOverlayForm form = null;
            try
            {
                form = new HighlightOverlayForm();
                IntPtr hwnd = form.Handle;
                if (hwnd == IntPtr.Zero)
                {
                    MarkUnavailable();
                    return;
                }

                bool triggerNow;
                lock (Sync)
                {
                    _formHwnd = hwnd;
                    triggerNow = _hasPending;
                }

                if (triggerNow)
                {
                    form.TriggerFromPending();
                }

                Application.Run();
            }
            catch
            {
                MarkUnavailable();
            }
            finally
            {
                lock (Sync)
                {
                    _formHwnd = IntPtr.Zero;
                }

                if (form != null)
                {
                    try
                    {
                        form.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void MarkUnavailable()
        {
            lock (Sync)
            {
                _uiUnavailable = true;
                _formHwnd = IntPtr.Zero;
                _hasPending = false;
            }
        }

        private sealed class HighlightOverlayForm : Form
        {
            private readonly System.Windows.Forms.Timer _timer;
            private readonly Stopwatch _watch;
            private readonly Bitmap _canvas;

            private int _left;
            private int _top;
            private Color _primaryColor;
            private Color _accentColor;
            private bool _animating;

            public HighlightOverlayForm()
            {
                AutoScaleMode = AutoScaleMode.None;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                Size = new Size(OverlaySize, OverlaySize);
                TopMost = true;
                Enabled = false;

                _primaryColor = Color.FromArgb(37, 99, 235);
                _accentColor = Color.FromArgb(56, 189, 248);
                _watch = new Stopwatch();
                _canvas = new Bitmap(OverlaySize, OverlaySize, PixelFormat.Format32bppPArgb);

                _timer = new System.Windows.Forms.Timer();
                _timer.Interval = FrameIntervalMs;
                _timer.Tick += OnAnimationTick;
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.Style = unchecked((int)WS_POPUP);
                    cp.ExStyle |= WS_EX_LAYERED
                                | WS_EX_TRANSPARENT
                                | WS_EX_TOPMOST
                                | WS_EX_TOOLWINDOW
                                | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                // Layered window surface is rendered exclusively via UpdateLayeredWindow.
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_APP_FLASH)
                {
                    TriggerFromPending();
                    return;
                }
                if (m.Msg == WM_MOUSEACTIVATE)
                {
                    m.Result = new IntPtr(MA_NOACTIVATE);
                    return;
                }
                if (m.Msg == WM_NCHITTEST)
                {
                    m.Result = new IntPtr(HTTRANSPARENT);
                    return;
                }

                base.WndProc(ref m);
            }

            protected override void OnHandleDestroyed(EventArgs e)
            {
                lock (Sync)
                {
                    if (_formHwnd == Handle)
                    {
                        _formHwnd = IntPtr.Zero;
                    }
                }
                base.OnHandleDestroyed(e);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try
                    {
                        _timer.Stop();
                        _timer.Tick -= OnAnimationTick;
                        _timer.Dispose();
                    }
                    catch
                    {
                    }

                    try
                    {
                        _canvas.Dispose();
                    }
                    catch
                    {
                    }
                }
                base.Dispose(disposing);
            }

            public void TriggerFromPending()
            {
                try
                {
                    int x;
                    int y;
                    string button;
                    if (!TryTakePending(out x, out y, out button))
                    {
                        return;
                    }

                    _left = x - (OverlaySize / 2);
                    _top = y - (OverlaySize / 2);
                    ResolveColors(button, out _primaryColor, out _accentColor);

                    _animating = true;
                    _watch.Restart();

                    RenderFrame(0.0);

                    if (IsHandleCreated)
                    {
                        SafetyNative.SetWindowPos(
                            Handle,
                            HWND_TOPMOST,
                            _left,
                            _top,
                            OverlaySize,
                            OverlaySize,
                            SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
                    }

                    _timer.Start();
                }
                catch
                {
                    StopAndHide();
                }
            }

            private void OnAnimationTick(object sender, EventArgs e)
            {
                try
                {
                    if (!_animating)
                    {
                        StopAndHide();
                        return;
                    }

                    double progress = _watch.ElapsedMilliseconds / (double)AnimationDurationMs;
                    if (progress >= 1.0)
                    {
                        StopAndHide();
                        return;
                    }

                    RenderFrame(progress);
                }
                catch
                {
                    StopAndHide();
                }
            }

            private void StopAndHide()
            {
                _animating = false;
                try
                {
                    _timer.Stop();
                    _watch.Reset();
                    if (IsHandleCreated)
                    {
                        SafetyNative.ShowWindow(Handle, SW_HIDE);
                    }
                }
                catch
                {
                }
            }

            private static void ResolveColors(string button, out Color primary, out Color accent)
            {
                if (string.Equals(button, "right", StringComparison.OrdinalIgnoreCase))
                {
                    // Amber (#F59E0B)
                    primary = Color.FromArgb(245, 158, 11);
                    accent = Color.FromArgb(252, 211, 77);
                }
                else if (string.Equals(button, "middle", StringComparison.OrdinalIgnoreCase))
                {
                    // Purple (#A855F7)
                    primary = Color.FromArgb(168, 85, 247);
                    accent = Color.FromArgb(216, 180, 254);
                }
                else
                {
                    // Bright blue (#2563EB / #38BDF8)
                    primary = Color.FromArgb(37, 99, 235);
                    accent = Color.FromArgb(56, 189, 248);
                }
            }

            private void RenderFrame(double progress)
            {
                if (!IsHandleCreated)
                {
                    return;
                }

                if (progress < 0.0) progress = 0.0;
                if (progress > 1.0) progress = 1.0;

                double inv = 1.0 - progress;
                double easeOut = 1.0 - (inv * inv * inv);

                float center = OverlaySize * 0.5f;
                float radius = 7.0f + (float)(17.0 * easeOut); // expands 7px -> 24px inside 56x56

                int fillAlpha = ClampByte((int)(72.0 * inv * inv));
                int outerAlpha = ClampByte((int)(235.0 * inv));
                int accentAlpha = ClampByte((int)(255.0 * (1.0 - (progress * progress))));
                int dotAlpha = ClampByte((int)(240.0 * Math.Max(0.0, 1.0 - (progress * 1.8))));

                float outerWidth = 3.2f - (1.5f * (float)progress);
                float accentWidth = 1.6f - (0.6f * (float)progress);

                using (Graphics g = Graphics.FromImage(_canvas))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);

                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                    if (fillAlpha > 0)
                    {
                        using (SolidBrush haloBrush = new SolidBrush(Color.FromArgb(fillAlpha, _accentColor)))
                        {
                            g.FillEllipse(
                                haloBrush,
                                center - radius,
                                center - radius,
                                radius * 2.0f,
                                radius * 2.0f);
                        }
                    }

                    if (outerAlpha > 0)
                    {
                        using (Pen outerPen = new Pen(Color.FromArgb(outerAlpha, _primaryColor), outerWidth))
                        {
                            g.DrawEllipse(
                                outerPen,
                                center - radius,
                                center - radius,
                                radius * 2.0f,
                                radius * 2.0f);
                        }
                    }

                    if (accentAlpha > 0)
                    {
                        float innerRadius = Math.Max(3.0f, radius - 1.5f);
                        using (Pen accentPen = new Pen(Color.FromArgb(accentAlpha, _accentColor), accentWidth))
                        {
                            g.DrawEllipse(
                                accentPen,
                                center - innerRadius,
                                center - innerRadius,
                                innerRadius * 2.0f,
                                innerRadius * 2.0f);
                        }
                    }

                    if (dotAlpha > 0)
                    {
                        float dotR = 3.0f;
                        using (SolidBrush dotBrush = new SolidBrush(Color.FromArgb(dotAlpha, _accentColor)))
                        {
                            g.FillEllipse(
                                dotBrush,
                                center - dotR,
                                center - dotR,
                                dotR * 2.0f,
                                dotR * 2.0f);
                        }
                    }
                }

                IntPtr screenDc = IntPtr.Zero;
                IntPtr memDc = IntPtr.Zero;
                IntPtr hBitmap = IntPtr.Zero;
                IntPtr oldBitmap = IntPtr.Zero;

                try
                {
                    screenDc = SafetyNative.GetDC(IntPtr.Zero);
                    if (screenDc == IntPtr.Zero)
                    {
                        return;
                    }

                    memDc = SafetyNative.CreateCompatibleDC(screenDc);
                    if (memDc == IntPtr.Zero)
                    {
                        return;
                    }

                    hBitmap = _canvas.GetHbitmap(Color.FromArgb(0));
                    if (hBitmap == IntPtr.Zero)
                    {
                        return;
                    }

                    oldBitmap = SafetyNative.SelectObject(memDc, hBitmap);

                    SafetyNative.POINT topPos = new SafetyNative.POINT { X = _left, Y = _top };
                    SafetyNative.SIZE size = new SafetyNative.SIZE { CX = OverlaySize, CY = OverlaySize };
                    SafetyNative.POINT srcPos = new SafetyNative.POINT { X = 0, Y = 0 };
                    SafetyNative.BLENDFUNCTION blend = new SafetyNative.BLENDFUNCTION
                    {
                        BlendOp = AC_SRC_OVER,
                        BlendFlags = 0,
                        SourceConstantAlpha = 255,
                        AlphaFormat = AC_SRC_ALPHA
                    };

                    SafetyNative.UpdateLayeredWindow(
                        Handle,
                        screenDc,
                        ref topPos,
                        ref size,
                        memDc,
                        ref srcPos,
                        0u,
                        ref blend,
                        ULW_ALPHA);
                }
                finally
                {
                    if (memDc != IntPtr.Zero && oldBitmap != IntPtr.Zero)
                    {
                        SafetyNative.SelectObject(memDc, oldBitmap);
                    }
                    if (hBitmap != IntPtr.Zero)
                    {
                        SafetyNative.DeleteObject(hBitmap);
                    }
                    if (memDc != IntPtr.Zero)
                    {
                        SafetyNative.DeleteDC(memDc);
                    }
                    if (screenDc != IntPtr.Zero)
                    {
                        SafetyNative.ReleaseDC(IntPtr.Zero, screenDc);
                    }
                }
            }

            private static int ClampByte(int value)
            {
                if (value < 0) return 0;
                if (value > 255) return 255;
                return value;
            }
        }
    }

    internal static class ProtectedApps
    {
        private static readonly string[] DefaultProtectedProcesses = new string[]
        {
            "keepassxc",
            "keepass",
            "1password",
            "bitwarden",
            "dashlane",
            "lastpass",
            "enpass",
            "nordpass",
            "protonpass",
            "roboform",
            "authy",
            "winauth",
            "credentialuibroker",
            "consent",
            "logonui"
        };

        private static readonly object CacheLock = new object();
        private static string _cachedExtraEnv = null;
        private static string _cachedAllowEnv = null;
        private static HashSet<string> _cachedSet = null;

        public static List<string> GetProtectedProcessList()
        {
            HashSet<string> set = GetEffectiveSet();
            List<string> list = new List<string>(set);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        public static bool IsProtectedProcess(string processName)
        {
            string normalized = NormalizeProcessName(processName);
            if (normalized.Length == 0)
            {
                return false;
            }

            return GetEffectiveSet().Contains(normalized);
        }

        public static string CheckAllowed(string processName, string windowTitle, bool allowProtected)
        {
            if (allowProtected)
            {
                return null;
            }

            string normalized = NormalizeProcessName(processName);
            if (normalized.Length == 0 || !GetEffectiveSet().Contains(normalized))
            {
                return null;
            }

            string titleDetail = string.Empty;
            if (!string.IsNullOrWhiteSpace(windowTitle))
            {
                string trimmedTitle = windowTitle.Trim();
                if (trimmedTitle.Length > 80)
                {
                    trimmedTitle = trimmedTitle.Substring(0, 77) + "...";
                }
                titleDetail = "; window: '" + trimmedTitle + "'";
            }

            return "Blocked by protected-app safety policy: process '" + normalized +
                   "' is protected (password manager / OS security prompt" + titleDetail +
                   "). Pass allow_protected=true only with explicit user permission.";
        }

        private static HashSet<string> GetEffectiveSet()
        {
            string extraEnv = SafeGetEnv("PC_CONTROL_PROTECTED_APPS");
            string allowEnv = SafeGetEnv("PC_CONTROL_ALLOW_APPS");

            lock (CacheLock)
            {
                if (_cachedSet != null &&
                    string.Equals(_cachedExtraEnv, extraEnv, StringComparison.Ordinal) &&
                    string.Equals(_cachedAllowEnv, allowEnv, StringComparison.Ordinal))
                {
                    return _cachedSet;
                }

                HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string trimmedExtra = extraEnv.Trim();
                bool clearDefaults = string.Equals(trimmedExtra, "none", StringComparison.OrdinalIgnoreCase);

                if (!clearDefaults)
                {
                    for (int i = 0; i < DefaultProtectedProcesses.Length; i++)
                    {
                        set.Add(DefaultProtectedProcesses[i]);
                    }

                    if (trimmedExtra.Length > 0)
                    {
                        string[] extras = trimmedExtra.Split(',');
                        for (int i = 0; i < extras.Length; i++)
                        {
                            string norm = NormalizeProcessName(extras[i]);
                            if (norm.Length > 0)
                            {
                                set.Add(norm);
                            }
                        }
                    }
                }

                string trimmedAllow = allowEnv.Trim();
                if (trimmedAllow.Length > 0)
                {
                    string[] allows = trimmedAllow.Split(',');
                    for (int i = 0; i < allows.Length; i++)
                    {
                        string norm = NormalizeProcessName(allows[i]);
                        if (norm.Length > 0)
                        {
                            set.Remove(norm);
                        }
                    }
                }

                _cachedExtraEnv = extraEnv;
                _cachedAllowEnv = allowEnv;
                _cachedSet = set;
                return set;
            }
        }

        private static string NormalizeProcessName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string name = raw.Trim();
            int slashIdx = name.LastIndexOfAny(new char[] { '\\', '/' });
            if (slashIdx >= 0 && slashIdx + 1 < name.Length)
            {
                name = name.Substring(slashIdx + 1).Trim();
            }

            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - 4).Trim();
            }

            return name.ToLowerInvariant();
        }

        private static string SafeGetEnv(string name)
        {
            try
            {
                return Environment.GetEnvironmentVariable(name) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    internal static class SafetyNative
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SIZE
        {
            public int CX;
            public int CY;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct InputUnion
        {
            [FieldOffset(0)]
            public MOUSEINPUT mi;

            [FieldOffset(0)]
            public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        internal static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        internal static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        internal static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        internal static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern bool UpdateLayeredWindow(
            IntPtr hwnd,
            IntPtr hdcDst,
            ref POINT pptDst,
            ref SIZE psize,
            IntPtr hdcSrc,
            ref POINT pptSrc,
            uint crKey,
            ref BLENDFUNCTION pblend,
            uint dwFlags);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        internal static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern bool DeleteObject(IntPtr hObject);
    }
}
