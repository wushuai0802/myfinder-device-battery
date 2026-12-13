using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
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

    // Single shared UI-thread 60fps animation driver.
    // Starts only when >= 1 spring subscriber is active and stops immediately when all settle (0% idle CPU).
    internal static class SharedMotionDriver {
        sealed class Entry {
            internal Func<float, bool> Step;
            internal bool Cancelled;
        }

        [ThreadStatic] static Timer timer;
        [ThreadStatic] static Stopwatch clock;
        [ThreadStatic] static long lastTickMs;
        [ThreadStatic] static List<Entry> entries;

        internal static bool MotionEnabled {
            get {
                var pref = DeviceSettings.Current;
                return !PopupPages.Reduced && !VisualDesign.HighContrast && (pref == null || pref.EnableMicroAnimations);
            }
        }

        internal static bool IsRunning {
            get { return timer != null && timer.Enabled; }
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
            if (entries.Count == 0 && timer != null && timer.Enabled) {
                timer.Stop();
            }
        }

        static void EnsureRunning() {
            if (clock == null) clock = Stopwatch.StartNew();
            if (timer == null) {
                timer = new Timer { Interval = 16 };
                timer.Tick += OnTick;
            }
            if (!timer.Enabled) {
                lastTickMs = clock.ElapsedMilliseconds;
                timer.Start();
            }
        }

        static void OnTick(object sender, EventArgs e) {
            if (entries == null || entries.Count == 0) {
                if (timer != null && timer.Enabled) timer.Stop();
                return;
            }
            long now = clock.ElapsedMilliseconds;
            float dt = Math.Max(0.004f, Math.Min(0.050f, (now - lastTickMs) / 1000f));
            lastTickMs = now;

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
                if (!keep || entry.Cancelled) {
                    entry.Cancelled = true;
                    entries.Remove(entry);
                }
            }
            if (entries.Count == 0 && timer != null && timer.Enabled) {
                timer.Stop();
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
}
