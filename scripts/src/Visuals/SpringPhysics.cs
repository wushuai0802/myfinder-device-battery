using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    // Analytical closed-form damped harmonic oscillator parameters
    // (aligned with WinUI 3 SpringNaturalMotionAnimation & Apple CASpringAnimation physics).
    internal struct SpringParams {
        internal readonly float Stiffness;
        internal readonly float DampingRatio;
        internal readonly float PositionEpsilon;
        internal readonly float VelocityEpsilon;

        static float Sanitize(float value, float fallback, float min) {
            if (Single.IsNaN(value) || Single.IsInfinity(value)) return fallback;
            return Math.Max(min, value);
        }

        internal SpringParams(float stiffness, float dampingRatio, float positionEpsilon = 0.002f, float velocityEpsilon = 0.01f) {
            Stiffness = Sanitize(stiffness, 420f, 1f);
            DampingRatio = Sanitize(dampingRatio, 0.86f, 0.05f);
            PositionEpsilon = Sanitize(positionEpsilon, 0.002f, 0.0001f);
            VelocityEpsilon = Sanitize(velocityEpsilon, 0.01f, 0.001f);
        }

        // Crisp tactile spring (~2.5% gentle overshoot): WinUI 3 nav indicator & macOS switch knob
        internal static readonly SpringParams Snappy = new SpringParams(520f, 0.76f, 0.003f, 0.02f);
        // Silky low-overshoot glide: segmented control thumb & global search bar expand/collapse
        internal static readonly SpringParams Smooth = new SpringParams(420f, 0.86f, 0.003f, 0.02f);
        // Subtle zero-wobble easing: card hover & button feedback
        internal static readonly SpringParams Gentle = new SpringParams(320f, 0.94f, 0.004f, 0.02f);
        // Responsive tray popup opening glide
        internal static readonly SpringParams PopupOpen = new SpringParams(440f, 0.82f, 0.002f, 0.015f);
        // XiaXia tactile spring presets (clean-room physical parameters inspired by xiaxia-motion-library, MIT):
        // 26-switch-apple: elastic knob micro-stretch and crisp rebound
        internal static readonly SpringParams AppleSwitch = new SpringParams(560f, 0.72f, 0.002f, 0.015f);
        // 33-slider-snap: magnetic detent capture and crisp settle
        internal static readonly SpringParams SliderSnap = new SpringParams(620f, 0.74f, 0.002f, 0.015f);
        // 28-volume-braun: damped tactile depression and controlled recovery
        internal static readonly SpringParams BraunDetent = new SpringParams(480f, 0.84f, 0.002f, 0.015f);
        // 21-diffuse-pass: smooth focal 3D parallax tilt for honor certificate
        internal static readonly SpringParams CardTilt = new SpringParams(280f, 0.88f, 0.002f, 0.015f);
    }

    // Frame-rate independent, unconditionally stable closed-form spring channel.
    // Preserves momentum seamlessly when retargeted mid-flight and settles to exact Target.
    internal sealed class SpringChannel {
        float value;
        float velocity;
        float target;
        SpringParams spec;

        static float SafeFinite(float value, float fallback = 0f) {
            return (Single.IsNaN(value) || Single.IsInfinity(value)) ? fallback : value;
        }

        static SpringParams NormalizeSpec(SpringParams candidate) {
            if (candidate.Stiffness < 1f || Single.IsNaN(candidate.Stiffness) || Single.IsInfinity(candidate.Stiffness)
                || candidate.DampingRatio < 0.05f || Single.IsNaN(candidate.DampingRatio) || Single.IsInfinity(candidate.DampingRatio)) {
                return SpringParams.Smooth;
            }
            return candidate;
        }

        internal SpringChannel(float initial, SpringParams spec) {
            float safe = SafeFinite(initial, 0f);
            value = safe;
            target = safe;
            velocity = 0f;
            this.spec = NormalizeSpec(spec);
        }

        internal float Value { get { return value; } }
        internal float Velocity { get { return velocity; } }
        internal float Target { get { return target; } }
        internal bool Settled {
            get {
                return Math.Abs(value - target) <= spec.PositionEpsilon
                    && Math.Abs(velocity) <= spec.VelocityEpsilon;
            }
        }

        internal void Snap(float next) {
            float safe = SafeFinite(next, target);
            value = safe;
            target = safe;
            velocity = 0f;
        }

        internal void SetTarget(float next, bool allowMotion) {
            if (Single.IsNaN(next) || Single.IsInfinity(next)) return;
            target = next;
            if (!allowMotion) {
                value = next;
                velocity = 0f;
            }
        }

        internal void SetTarget(float next, SpringParams nextSpec, bool allowMotion) {
            spec = NormalizeSpec(nextSpec);
            SetTarget(next, allowMotion);
        }

        // Exact analytical integration of x'' + 2*zeta*wn*x' + wn^2*(x - target) = 0 over dt seconds.
        // Returns true if still animating, false once settled cleanly at target.
        internal bool Step(float dtSeconds) {
            spec = NormalizeSpec(spec);
            if (Single.IsNaN(value) || Single.IsInfinity(value) || Single.IsNaN(target) || Single.IsInfinity(target) || Single.IsNaN(velocity) || Single.IsInfinity(velocity)) {
                float safe = SafeFinite(target, SafeFinite(value, 0f));
                value = safe;
                target = safe;
                velocity = 0f;
                return false;
            }
            if (Settled) {
                value = target;
                velocity = 0f;
                return false;
            }
            double safeDt = (Single.IsNaN(dtSeconds) || Single.IsInfinity(dtSeconds)) ? 0.016 : dtSeconds;
            double dt = Math.Max(0.0001, Math.Min(0.064, safeDt));
            double x0 = value - target;
            double v0 = velocity;
            double wn = Math.Sqrt(spec.Stiffness);
            double zeta = spec.DampingRatio;

            double x, v;
            if (zeta < 0.9999) {
                // Underdamped: smooth natural spring with subtle tactile overshoot
                double wd = wn * Math.Sqrt(1.0 - zeta * zeta);
                double decay = Math.Exp(-zeta * wn * dt);
                double c1 = x0;
                double c2 = (v0 + zeta * wn * x0) / wd;
                double cos = Math.Cos(wd * dt);
                double sin = Math.Sin(wd * dt);
                x = decay * (c1 * cos + c2 * sin);
                v = decay * ((c2 * wd - c1 * zeta * wn) * cos - (c1 * wd + c2 * zeta * wn) * sin);
            } else if (zeta <= 1.0001) {
                // Critically damped: fastest possible convergence without overshoot
                double decay = Math.Exp(-wn * dt);
                double c1 = x0;
                double c2 = v0 + wn * x0;
                x = (c1 + c2 * dt) * decay;
                v = (c2 - wn * (c1 + c2 * dt)) * decay;
            } else {
                // Overdamped: smooth heavy deceleration (cancellation-free root pair)
                double rootSum = zeta + Math.Sqrt(zeta * zeta - 1.0);
                double r2 = -wn * rootSum;
                double r1 = -wn / rootSum;
                double denom = r1 - r2;
                if (denom > 0.0 && !double.IsInfinity(denom) && !double.IsNaN(denom)) {
                    double c1 = (v0 - r2 * x0) / denom;
                    double c2 = x0 - c1;
                    double e1 = Math.Exp(r1 * dt);
                    double e2 = Math.Exp(r2 * dt);
                    x = c1 * e1 + c2 * e2;
                    v = c1 * r1 * e1 + c2 * r2 * e2;
                } else {
                    double decay = Math.Exp(-wn * dt);
                    double c1 = x0;
                    double c2 = v0 + wn * x0;
                    x = (c1 + c2 * dt) * decay;
                    v = (c2 - wn * (c1 + c2 * dt)) * decay;
                }
            }

            float nextValue = (float)(target + x);
            float nextVelocity = (float)v;
            if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(v) || double.IsInfinity(v)
                || Single.IsNaN(nextValue) || Single.IsInfinity(nextValue)
                || Single.IsNaN(nextVelocity) || Single.IsInfinity(nextVelocity)) {
                value = target;
                velocity = 0f;
                return false;
            }

            value = nextValue;
            velocity = nextVelocity;
            if (Settled) {
                value = target;
                velocity = 0f;
                return false;
            }
            return true;
        }

        // Closed-form evaluation of a normalized 0 -> 1 spring response at elapsed seconds.
        internal static float EvaluateStepResponse(float elapsedSeconds, SpringParams p) {
            if (Single.IsNaN(elapsedSeconds) || elapsedSeconds <= 0f) return 0f;
            if (Single.IsPositiveInfinity(elapsedSeconds)) return 1f;
            p = NormalizeSpec(p);
            double t = elapsedSeconds;
            double wn = Math.Sqrt(p.Stiffness);
            double zeta = p.DampingRatio;
            double val;
            if (zeta < 0.9999) {
                double wd = wn * Math.Sqrt(1.0 - zeta * zeta);
                double decay = Math.Exp(-zeta * wn * t);
                val = 1.0 - decay * (Math.Cos(wd * t) + (zeta * wn / wd) * Math.Sin(wd * t));
            } else if (zeta <= 1.0001) {
                double dec = Math.Exp(-wn * t);
                val = 1.0 - dec * (1.0 + wn * t);
            } else {
                double rootSum = zeta + Math.Sqrt(zeta * zeta - 1.0);
                double r2 = -wn * rootSum;
                double r1 = -wn / rootSum;
                double denom = r1 - r2;
                if (denom > 0.0 && !double.IsInfinity(denom) && !double.IsNaN(denom)) {
                    double e1 = Math.Exp(r1 * t);
                    double e2 = Math.Exp(r2 * t);
                    val = 1.0 - (r1 * e2 - r2 * e1) / denom;
                } else {
                    double dec = Math.Exp(-wn * t);
                    val = 1.0 - dec * (1.0 + wn * t);
                }
            }
            if (double.IsNaN(val) || double.IsInfinity(val)) return 1f;
            float result = (float)val;
            return (Single.IsNaN(result) || Single.IsInfinity(result)) ? 1f : result;
        }
    }

    // Single shared UI-thread adaptive VSync animation driver (60Hz-540Hz+, 1080p-5K).
    // Uses DwmFlush() + HWND_MESSAGE PostMessage coalescing while >= 1 subscriber is active,
    // and blocks idle on AutoResetEvent with 0% CPU and zero global timeBeginPeriod changes.
    internal static class SharedMotionDriver {
        const int WM_APP_MOTION_TICK = 0x8241;
        static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct UnsignedRatio {
            internal uint uiNumerator;
            internal uint uiDenominator;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct DwmTimingInfo {
            internal uint cbSize;
            internal UnsignedRatio rateRefresh;
            internal ulong qpcRefreshPeriod;
            internal UnsignedRatio rateCompose;
            internal ulong qpcVBlank;
            internal ulong cRefresh;
            internal uint cDXRefresh;
            internal ulong qpcCompose;
            internal ulong cFrame;
            internal uint cDXPresent;
            internal ulong cRefreshFrame;
            internal ulong cFrameSubmitted;
            internal uint cDXPresentSubmitted;
            internal ulong cFrameConfirmed;
            internal uint cDXPresentConfirmed;
            internal ulong cRefreshConfirmed;
            internal uint cDXRefreshConfirmed;
            internal ulong cFramesLate;
            internal uint cFramesOutstanding;
            internal ulong cFrameDisplayed;
            internal ulong qpcFrameDisplayed;
            internal ulong cRefreshFrameDisplayed;
            internal ulong cFrameComplete;
            internal ulong qpcFrameComplete;
            internal ulong cFramePending;
            internal ulong qpcFramePending;
            internal ulong cFramesDisplayed;
            internal ulong cFramesComplete;
            internal ulong cFramesPending;
            internal ulong cFramesAvailable;
            internal ulong cFramesDropped;
            internal ulong cFramesMissed;
            internal ulong cRefreshNextDisplayed;
            internal ulong cRefreshNextPresented;
            internal ulong cRefreshesDisplayed;
            internal ulong cRefreshesPresented;
            internal ulong cRefreshStarted;
            internal ulong cPixelsReceived;
            internal ulong cPixelsDrawn;
            internal ulong cBuffersEmpty;
        }

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmFlush();

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DwmTimingInfo pTimingInfo);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        sealed class Entry {
            internal Func<float, bool> Step;
            internal bool Cancelled;
        }

        sealed class FrameSignalWindow : NativeWindow, IDisposable {
            readonly Action onTick;

            internal FrameSignalWindow(Action onTick) {
                this.onTick = onTick;
                try {
                    var cp = new CreateParams { Parent = HWND_MESSAGE };
                    CreateHandle(cp);
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("motion_driver", "msgwnd_create_err:" + ex.GetType().Name);
                }
            }

            protected override void WndProc(ref Message m) {
                if (m.Msg == WM_APP_MOTION_TICK) {
                    if (onTick != null) onTick();
                    return;
                }
                base.WndProc(ref m);
            }

            public void Dispose() {
                try {
                    if (Handle != IntPtr.Zero) DestroyHandle();
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("motion_driver", "msgwnd_destroy_err:" + ex.GetType().Name);
                }
            }
        }

        sealed class DriverHost : IDisposable {
            readonly Action dispatch;
            readonly Stopwatch clock = Stopwatch.StartNew();
            readonly AutoResetEvent wakeEvent = new AutoResetEvent(false);
            FrameSignalWindow signalWindow;
            IntPtr signalHwnd;
            Thread pumpThread;
            System.Windows.Forms.Timer fallbackTimer;
            int active;
            int framePending;
            int disposed;
            double detectedHz = 60.0;
            int baseStride = 1;
            int extraStride;
            int overStreak;
            int underStreak;
            long lastQueryTicks;
            long fallbackUntilTicks;
            double flushEmaMs;
            int badFlushStreak;
            long lastTickTicks;
            bool threadExitHooked;

            internal bool IsActive {
                get { return Volatile.Read(ref active) != 0 && Volatile.Read(ref disposed) == 0; }
            }

            internal double DetectedHz {
                get { return Volatile.Read(ref detectedHz); }
            }

            internal int CurrentStride {
                get { return Math.Max(1, Volatile.Read(ref baseStride) + Volatile.Read(ref extraStride)); }
            }

            internal DriverHost(Action dispatch) {
                this.dispatch = dispatch;
                detectedHz = QueryDwmRefreshHz(60.0);
                baseStride = ComputeBaseStride(detectedHz);
                lastQueryTicks = clock.ElapsedTicks;
                signalWindow = new FrameSignalWindow(OnSignalTick);
                signalHwnd = signalWindow.Handle;
                if (signalHwnd == IntPtr.Zero) {
                    fallbackTimer = new System.Windows.Forms.Timer { Interval = 16 };
                    fallbackTimer.Tick += delegate { OnSignalTick(); };
                } else {
                    pumpThread = new Thread(PumpLoop);
                    pumpThread.IsBackground = true;
                    pumpThread.Name = "MyFinder.VSyncMotion";
                    pumpThread.Start();
                }
                if (!threadExitHooked) {
                    threadExitHooked = true;
                    Application.ThreadExit += OnThreadExit;
                }
            }

            void OnThreadExit(object sender, EventArgs e) {
                if (ReferenceEquals(host, this)) {
                    host = null;
                }
                Dispose();
            }

            internal void SetActive(bool enabled) {
                if (Volatile.Read(ref disposed) != 0) return;
                if (enabled) {
                    if (Interlocked.Exchange(ref active, 1) == 0) {
                        lastTickTicks = clock.ElapsedTicks;
                        overStreak = 0;
                        underStreak = 0;
                        if (fallbackTimer != null) {
                            if (!fallbackTimer.Enabled) fallbackTimer.Start();
                        } else {
                            wakeEvent.Set();
                        }
                    }
                } else {
                    Interlocked.Exchange(ref active, 0);
                    Interlocked.Exchange(ref framePending, 0);
                    extraStride = 0;
                    overStreak = 0;
                    underStreak = 0;
                    if (fallbackTimer != null && fallbackTimer.Enabled) {
                        fallbackTimer.Stop();
                    }
                }
            }

            internal float ConsumeDeltaSeconds() {
                long now = clock.ElapsedTicks;
                long prev = lastTickTicks;
                lastTickTicks = now;
                if (prev <= 0 || now <= prev) return 0.016f;
                double dt = (now - prev) / (double)Stopwatch.Frequency;
                if (double.IsNaN(dt) || double.IsInfinity(dt)) return 0.016f;
                if (dt < 0.001) return 0.001f;
                if (dt > 0.050) return 0.050f;
                return (float)dt;
            }

            internal long NowTicks() {
                return clock.ElapsedTicks;
            }

            internal void RecordWorkDuration(long startTicks) {
                long endTicks = clock.ElapsedTicks;
                if (endTicks <= startTicks) return;
                double workMs = (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;
                double hz = Volatile.Read(ref detectedHz);
                int bStride = Volatile.Read(ref baseStride);
                int nextExtra = UpdateAdaptiveExtraStride(hz, bStride, Volatile.Read(ref extraStride), workMs, ref overStreak, ref underStreak);
                Volatile.Write(ref extraStride, nextExtra);
            }

            void OnSignalTick() {
                Interlocked.Exchange(ref framePending, 0);
                if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref active) == 0) return;
                dispatch();
            }

            void RefreshDisplayTimingIfDue(bool force) {
                long now = clock.ElapsedTicks;
                if (!force && now - lastQueryTicks < 2L * Stopwatch.Frequency) return;
                lastQueryTicks = now;
                double qHz = QueryDwmRefreshHz(Volatile.Read(ref detectedHz));
                if (qHz >= 24.0 && qHz <= 1000.0) {
                    Volatile.Write(ref detectedHz, qHz);
                    Volatile.Write(ref baseStride, ComputeBaseStride(qHz));
                }
            }

            void PumpLoop() {
                bool wasActive = false;
                while (Volatile.Read(ref disposed) == 0) {
                    if (Volatile.Read(ref active) == 0) {
                        wasActive = false;
                        try { wakeEvent.WaitOne(); }
                        catch (ObjectDisposedException) { return; }
                        continue;
                    }
                    if (!wasActive) {
                        wasActive = true;
                        flushEmaMs = 0.0;
                        badFlushStreak = 0;
                        RefreshDisplayTimingIfDue(true);
                    } else {
                        RefreshDisplayTimingIfDue(false);
                    }

                    int stride = CurrentStride;
                    double hz = Volatile.Read(ref detectedHz);
                    long nowTicks = clock.ElapsedTicks;
                    bool inFallback = nowTicks < fallbackUntilTicks;

                    if (inFallback) {
                        double safeHz = (hz >= 24.0 && hz <= 1000.0) ? hz : 60.0;
                        int sleepMs = (int)Math.Round(1000.0 / (safeHz / Math.Max(1, stride)));
                        if (sleepMs < 4) sleepMs = 4;
                        if (sleepMs > 34) sleepMs = 34;
                        Thread.Sleep(sleepMs);
                    } else {
                        bool failedThisFrame = false;
                        for (int s = 0; s < stride; s++) {
                            if (Volatile.Read(ref active) == 0 || Volatile.Read(ref disposed) != 0) break;
                            long fStart = clock.ElapsedTicks;
                            int hr = -1;
                            try {
                                hr = DwmFlush();
                            } catch (DllNotFoundException) {
                                hr = -1;
                            } catch (EntryPointNotFoundException) {
                                hr = -1;
                            }
                            if (Volatile.Read(ref active) == 0 || Volatile.Read(ref disposed) != 0) break;
                            double flushMs = (clock.ElapsedTicks - fStart) * 1000.0 / Stopwatch.Frequency;
                            if (hr != 0 || flushMs < 1.2) {
                                badFlushStreak++;
                                if (hr != 0 || badFlushStreak >= 3) {
                                    fallbackUntilTicks = clock.ElapsedTicks + 2L * Stopwatch.Frequency;
                                    badFlushStreak = 0;
                                    failedThisFrame = true;
                                    break;
                                }
                            } else {
                                badFlushStreak = 0;
                                if (flushMs >= 1.5 && flushMs <= 50.0) {
                                    flushEmaMs = flushEmaMs <= 0.0 ? flushMs : (flushEmaMs * 0.8 + flushMs * 0.2);
                                    double measuredHz = 1000.0 / flushEmaMs;
                                    double curHz = Volatile.Read(ref detectedHz);
                                    if (measuredHz >= 24.0 && measuredHz <= 600.0 && Math.Abs(measuredHz - curHz) > curHz * 0.12) {
                                        double blended = curHz * 0.5 + measuredHz * 0.5;
                                        Volatile.Write(ref detectedHz, blended);
                                        Volatile.Write(ref baseStride, ComputeBaseStride(blended));
                                    }
                                }
                            }
                        }
                        if (failedThisFrame) {
                            Thread.Sleep(8);
                        }
                    }

                    if (Volatile.Read(ref active) == 0 || Volatile.Read(ref disposed) != 0) continue;
                    IntPtr hwnd = signalHwnd;
                    if (hwnd == IntPtr.Zero) continue;
                    if (Interlocked.CompareExchange(ref framePending, 1, 0) == 0) {
                        bool posted = false;
                        try {
                            posted = PostMessage(hwnd, WM_APP_MOTION_TICK, IntPtr.Zero, IntPtr.Zero);
                        } catch (Exception ex) {
                            SafeDiagnostic.Transition("motion_driver", "post_err:" + ex.GetType().Name);
                            posted = false;
                        }
                        if (!posted) {
                            Interlocked.Exchange(ref framePending, 0);
                            Thread.Sleep(8);
                        }
                    }
                }
            }

            public void Dispose() {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                Interlocked.Exchange(ref active, 0);
                Interlocked.Exchange(ref framePending, 0);
                signalHwnd = IntPtr.Zero;
                if (threadExitHooked) {
                    threadExitHooked = false;
                    try { Application.ThreadExit -= OnThreadExit; }
                    catch (Exception ex) { SafeDiagnostic.Transition("motion_driver", "thread_exit_unhook_err:" + ex.GetType().Name); }
                }
                if (fallbackTimer != null) {
                    try { fallbackTimer.Stop(); fallbackTimer.Dispose(); }
                    catch (Exception ex) { SafeDiagnostic.Transition("motion_driver", "fallback_dispose_err:" + ex.GetType().Name); }
                    fallbackTimer = null;
                }
                try { wakeEvent.Set(); }
                catch (ObjectDisposedException ex) { SafeDiagnostic.Transition("motion_driver", "wake_disposed:" + ex.GetType().Name); }
                if (signalWindow != null) {
                    signalWindow.Dispose();
                    signalWindow = null;
                }
                if (pumpThread != null && !ReferenceEquals(Thread.CurrentThread, pumpThread)) {
                    try { pumpThread.Join(200); }
                    catch (Exception ex) { SafeDiagnostic.Transition("motion_driver", "pump_join_err:" + ex.GetType().Name); }
                    pumpThread = null;
                }
                try { wakeEvent.Dispose(); }
                catch (Exception ex) { SafeDiagnostic.Transition("motion_driver", "wake_dispose_err:" + ex.GetType().Name); }
            }
        }

        [ThreadStatic] static DriverHost host;
        [ThreadStatic] static List<Entry> entries;

        internal static int DwmTimingInfoSize {
            get { return Marshal.SizeOf(typeof(DwmTimingInfo)); }
        }

        internal static double DetectedRefreshHz {
            get {
                var h = host;
                return h != null ? h.DetectedHz : QueryDwmRefreshHz(60.0);
            }
        }

        internal static int EffectiveStride {
            get {
                var h = host;
                return h != null ? h.CurrentStride : ComputeBaseStride(QueryDwmRefreshHz(60.0));
            }
        }

        internal static int ComputeBaseStride(double refreshHz) {
            if (double.IsNaN(refreshHz) || double.IsInfinity(refreshHz) || refreshHz < 24.0 || refreshHz > 1000.0) {
                return 1;
            }
            if (refreshHz <= 168.0) return 1;
            return Math.Max(2, (int)Math.Ceiling(refreshHz / 150.0));
        }

        internal static int UpdateAdaptiveExtraStride(double refreshHz, int baseStride, int currentExtra, double workMs, ref int overStreak, ref int underStreak) {
            double safeHz = (double.IsNaN(refreshHz) || double.IsInfinity(refreshHz) || refreshHz < 24.0 || refreshHz > 1000.0) ? 60.0 : refreshHz;
            int safeBase = Math.Max(1, baseStride);
            int safeExtra = Math.Max(0, currentExtra);
            double safeWork = (double.IsNaN(workMs) || double.IsInfinity(workMs) || workMs < 0.0) ? 0.0 : workMs;

            int effectiveStride = safeBase + safeExtra;
            double budgetMs = 1000.0 / (safeHz / effectiveStride);
            int maxTotal = Math.Max(safeBase, Math.Max(2, (int)Math.Floor(safeHz / 30.0)));

            if (safeWork > budgetMs * 0.72) {
                overStreak++;
                underStreak = 0;
                if (overStreak >= 4 && effectiveStride < maxTotal) {
                    safeExtra++;
                    overStreak = 0;
                }
            } else if (safeExtra > 0) {
                int lowerStride = Math.Max(1, effectiveStride - 1);
                double nextBudgetMs = 1000.0 / (safeHz / lowerStride);
                if (safeWork < nextBudgetMs * 0.45) {
                    underStreak++;
                    overStreak = 0;
                    if (underStreak >= 18) {
                        safeExtra--;
                        underStreak = 0;
                    }
                } else {
                    overStreak = 0;
                    underStreak = 0;
                }
            } else {
                overStreak = 0;
                underStreak = 0;
            }
            return safeExtra;
        }

        static double QueryDwmRefreshHz(double fallbackHz) {
            double safeFallback = (double.IsNaN(fallbackHz) || double.IsInfinity(fallbackHz) || fallbackHz < 24.0 || fallbackHz > 1000.0) ? 60.0 : fallbackHz;
            try {
                var info = new DwmTimingInfo();
                info.cbSize = (uint)Marshal.SizeOf(typeof(DwmTimingInfo));
                int hr = DwmGetCompositionTimingInfo(IntPtr.Zero, ref info);
                if (hr == 0) {
                    if (info.rateRefresh.uiDenominator > 0 && info.rateRefresh.uiNumerator > 0) {
                        double hz = info.rateRefresh.uiNumerator / (double)info.rateRefresh.uiDenominator;
                        if (!double.IsNaN(hz) && !double.IsInfinity(hz) && hz >= 24.0 && hz <= 1000.0) {
                            return hz;
                        }
                    }
                    if (info.qpcRefreshPeriod > 0) {
                        double hz = Stopwatch.Frequency / (double)info.qpcRefreshPeriod;
                        if (!double.IsNaN(hz) && !double.IsInfinity(hz) && hz >= 24.0 && hz <= 1000.0) {
                            return hz;
                        }
                    }
                }
            } catch (DllNotFoundException) {
                return safeFallback;
            } catch (EntryPointNotFoundException) {
                return safeFallback;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("motion_driver", "query_hz_err:" + ex.GetType().Name);
            }
            return safeFallback;
        }

        internal static bool MotionEnabled {
            get {
                return !PopupPages.Reduced && !VisualDesign.HighContrast;
            }
        }

        internal static bool IsRunning {
            get { return host != null && host.IsActive; }
        }

        internal static int ActiveCount {
            get { return entries == null ? 0 : entries.Count; }
        }

        internal static object Subscribe(Func<float, bool> step) {
            if (step == null) return null;
            if (entries == null) entries = new List<Entry>();
            var entry = new Entry { Step = step };
            entries.Add(entry);
            EnsureRunning();
            return entry;
        }

        internal static void Unsubscribe(object handle) {
            var target = handle as Entry;
            if (target != null) target.Cancelled = true;
            if (handle == null || entries == null) return;
            for (int i = entries.Count - 1; i >= 0; i--) {
                if (ReferenceEquals(entries[i], handle)) {
                    entries.RemoveAt(i);
                    break;
                }
            }
            if (entries.Count == 0 && host != null) {
                host.SetActive(false);
            }
        }

        static void EnsureRunning() {
            if (host == null) {
                host = new DriverHost(DispatchFrame);
            }
            host.SetActive(true);
        }

        static void DispatchFrame() {
            if (entries == null || entries.Count == 0) {
                if (host != null) host.SetActive(false);
                return;
            }
            var h = host;
            if (h == null) return;
            float dt = h.ConsumeDeltaSeconds();
            long workStart = h.NowTicks();

            // Snapshot list so callbacks may safely subscribe/unsubscribe during tick
            var snapshot = entries.ToArray();
            for (int i = 0; i < snapshot.Length; i++) {
                var entry = snapshot[i];
                if (entry.Cancelled) {
                    entries.Remove(entry);
                    continue;
                }
                bool keep = false;
                try { keep = entry.Step(dt); }
                catch (ObjectDisposedException) { keep = false; }
                catch (InvalidOperationException) { keep = false; }
                catch (Exception ex) { SafeDiagnostic.Transition("motion_driver", "step_err:" + ex.GetType().Name); keep = false; }
                if (!keep || entry.Cancelled) {
                    entry.Cancelled = true;
                    entries.Remove(entry);
                }
            }
            if (entries.Count == 0) {
                h.SetActive(false);
            } else {
                h.RecordWorkDuration(workStart);
            }
        }

        internal static Color LerpColor(Color a, Color b, float t) {
            if (Single.IsNaN(t) || Single.IsNegativeInfinity(t)) return a;
            if (Single.IsPositiveInfinity(t)) return b;
            float c = t < 0f ? 0f : (t > 1f ? 1f : t);
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * c),
                (int)Math.Round(a.R + (b.R - a.R) * c),
                (int)Math.Round(a.G + (b.G - a.G) * c),
                (int)Math.Round(a.B + (b.B - a.B) * c));
        }
    }

    // Unified 3-tier visual/tactile mode and 4-tier commercial entitlement policy (reusing SupporterEntitlements.TierRank).
    // Trial state allows transient visual/sound experience but NEVER elevates permanent ownership.
    internal static class VisualTactilePolicy {
        internal const string ModeMinimal = "minimal";
        internal const string ModeStandard = "standard";
        internal const string ModeVivid = "vivid";

        internal static readonly string[] AllModes = new[] { ModeMinimal, ModeStandard, ModeVivid };
        static volatile bool trialVividRequested;

        // In-memory only: lets active trial users experience vivid particles/fireworks without persisting ownership.
        internal static bool TrialVividRequested {
            get {
                if (!SupporterTrialManager.IsTrialActive) {
                    trialVividRequested = false;
                    return false;
                }
                return trialVividRequested;
            }
        }

        internal static void SetTrialVivid(bool enabled) {
            trialVividRequested = enabled && SupporterTrialManager.IsTrialActive;
        }

        internal static int PermanentRank(SupporterBadgeInfo badge) {
            return SupporterEntitlements.TierRank(badge);
        }

        internal static int EffectiveRank(SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            int perm = SupporterEntitlements.TierRank(badge);
            // Paid tiers below founder can preview the top tier during a trial too; ownership stays with PermanentRank.
            if (perm < SupporterEntitlements.RankFounder && allowTrialExperience && SupporterTrialManager.IsTrialActive) {
                return SupporterEntitlements.RankFounder;
            }
            return perm;
        }

        internal static int RequiredRankForMode(string mode) {
            string norm = AudioBindings.NormalizeVisualTactileMode(mode);
            if (norm == ModeVivid) return SupporterEntitlements.RankSupporter;
            return SupporterEntitlements.RankFree;
        }

        internal static bool CanPersistMode(string mode, SupporterBadgeInfo badge) {
            return PermanentRank(badge) >= RequiredRankForMode(mode);
        }

        internal static bool CanExperienceMode(string mode, SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            return EffectiveRank(badge, allowTrialExperience) >= RequiredRankForMode(mode);
        }

        internal static bool AreTransitionsReduced(AudioBindings pref) {
            if (VisualDesign.HighContrast || !SystemInformation.IsMenuAnimationEnabled) return true;
            if (pref == null) return false;
            return pref.ReducedMotion || AudioBindings.NormalizeVisualTactileMode(pref.VisualTactileMode) == ModeMinimal;
        }

        internal static bool AreMicroAnimationsEnabled(AudioBindings pref) {
            if (VisualDesign.HighContrast || !SystemInformation.IsMenuAnimationEnabled) return false;
            if (pref == null) return true;
            return pref.EnableMicroAnimations && !pref.ReducedMotion && AudioBindings.NormalizeVisualTactileMode(pref.VisualTactileMode) != ModeMinimal;
        }

        internal static string ResolveEffectiveMode(AudioBindings pref, SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            if (PopupPages.Reduced || VisualDesign.HighContrast) return ModeMinimal;
            if (pref == null) return ModeStandard;
            string requested = AudioBindings.NormalizeVisualTactileMode(pref.VisualTactileMode);
            if (requested == ModeMinimal) return ModeMinimal;
            if (allowTrialExperience && TrialVividRequested) return ModeVivid;
            if (requested == ModeVivid && !CanExperienceMode(ModeVivid, badge, allowTrialExperience)) {
                return ModeStandard;
            }
            return requested;
        }

        internal static bool CanUseChargingPulse(SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            return EffectiveRank(badge, allowTrialExperience) >= SupporterEntitlements.RankSupporter;
        }

        internal static bool CanUseChargingParticles(SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            return EffectiveRank(badge, allowTrialExperience) >= SupporterEntitlements.RankCoffee;
        }

        internal static bool CanUseFounderFullChargeFireworks(SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            return EffectiveRank(badge, allowTrialExperience) >= SupporterEntitlements.RankFounder;
        }

        internal static int HonorHoloTierRank(SupporterBadgeInfo badge, bool allowTrialExperience = true) {
            return EffectiveRank(badge, allowTrialExperience);
        }

        internal static string ModeLabel(string mode) {
            string norm = AudioBindings.NormalizeVisualTactileMode(mode);
            if (norm == ModeMinimal) return "极简省电"; // hygiene:allow-cjk
            if (norm == ModeVivid) return "炫彩满血"; // hygiene:allow-cjk
            return "标准灵动"; // hygiene:allow-cjk
        }

        internal static string BuildUnlockNotice(int requiredRank, string featureName) {
            string tag = SupporterEntitlements.UnlockBadgeText(requiredRank);
            string feat = String.IsNullOrEmpty(featureName) ? "高级视效与操作音效" : featureName; // hygiene:allow-cjk
            if (String.IsNullOrEmpty(tag)) return feat;
            return tag + " · 激活对应支持者档位后永久解锁「" + feat + "」（试摆期间可即时体验）"; // hygiene:allow-cjk
        }
    }
}
