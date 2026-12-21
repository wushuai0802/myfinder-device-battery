using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal enum SupporterConfettiStyle {
        Coffee = 0,
        Founder = 1
    }

    // Lightweight, click-through layered confetti/fireworks overlay shown when
    // coffee (>= ¥9.9) or founder supporters trigger a one-click direct update.
    internal sealed class SupporterConfettiOverlay : Form {
        const int WsExTransparent = 0x00000020;
        const int WsExToolWindow = 0x00000080;
        const int WsExLayered = 0x00080000;
        const int WsExNoActivate = 0x08000000;
        static SupporterConfettiOverlay activeOverlay;

        enum ParticleShape {
            Ribbon = 0,
            Dot = 1,
            Star = 2
        }

        sealed class Particle {
            internal float DelaySec;
            internal float StartX;
            internal float StartY;
            internal float X;
            internal float Y;
            internal float Vx;
            internal float Vy;
            internal float Gravity;
            internal float Drag;
            internal float Size;
            internal float Aspect;
            internal float Angle;
            internal float Spin;
            internal float WobblePhase;
            internal float WobbleSpeed;
            internal Color Color;
            internal Color GlowColor;
            internal ParticleShape Shape;
        }

        internal static bool SuppressAnimationForTests { get; set; }
        internal static int LaunchCount { get; private set; }
        internal static SupporterConfettiStyle? LastLaunchedStyle { get; private set; }
        internal static void ResetTestTelemetry() {
            LaunchCount = 0;
            LastLaunchedStyle = null;
        }

        static readonly Color[] CoffeePalette = {
            Color.FromArgb(245, 158, 11),
            Color.FromArgb(217, 119, 6),
            Color.FromArgb(56, 189, 248),
            Color.FromArgb(251, 113, 133),
            Color.FromArgb(52, 211, 153),
            Color.FromArgb(254, 243, 199)
        };

        static readonly Color[] FounderPalette = {
            Color.FromArgb(251, 191, 36),
            Color.FromArgb(253, 230, 138),
            Color.FromArgb(245, 158, 11),
            Color.FromArgb(253, 164, 175),
            Color.FromArgb(255, 255, 255)
        };

        readonly LayeredSurface surface = new LayeredSurface();
        readonly List<Particle> particles = new List<Particle>();
        object motionHandle;
        readonly Stopwatch clock = new Stopwatch();
        readonly float durationSec;
        readonly float dpiScale;
        readonly int particleSeed;
        Form boundOwner;
        double lastElapsedSec;
        bool closingStarted;

        internal static float SafeScale(float value) {
            if (Single.IsNaN(value) || Single.IsInfinity(value)) return 1f;
            return Math.Max(1f, Math.Min(4f, value));
        }

        SupporterConfettiOverlay(Form owner, Rectangle overlayBounds, PointF originLocal, SupporterConfettiStyle style, float scale) {
            boundOwner = owner;
            dpiScale = SafeScale(scale);
            durationSec = style == SupporterConfettiStyle.Founder ? 1.65f : 1.35f;
            particleSeed = unchecked((int)(DateTime.UtcNow.Ticks & 0x7FFFFFFF)) ^ 0x5A17C3;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = overlayBounds;
            TopMost = owner != null && owner.TopMost;

            BuildParticles(originLocal, style);

            if (boundOwner != null) {
                boundOwner.FormClosed += OnOwnerClosed;
                boundOwner.Disposed += OnOwnerDisposed;
            }
        }

        protected override bool ShowWithoutActivation {
            get { return true; }
        }

        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate;
                return cp;
            }
        }

        internal static bool LaunchFromControl(Form owner, Control originControl, SupporterConfettiStyle style) {
            LaunchCount++;
            LastLaunchedStyle = style;
            bool reduced = (DeviceSettings.Current != null && DeviceSettings.Current.ReducedMotion)
                || !SystemInformation.IsMenuAnimationEnabled;
            if (SuppressAnimationForTests || VisualDesign.HighContrast || reduced) return false;
            if (owner == null || owner.IsDisposed || !owner.IsHandleCreated) return false;

            SupporterConfettiOverlay overlay = null;
            try {
                if (activeOverlay != null && !activeOverlay.IsDisposed) {
                    activeOverlay.BeginShutdown();
                }
                float scale = SafeScale(DialogDpi.Scale(owner));
                int padX = (int)Math.Round(56f * scale);
                int padY = (int)Math.Round(72f * scale);
                Rectangle ownerRect = owner.Bounds;
                Screen screen = Screen.FromControl(owner);
                Rectangle rawOverlay = Rectangle.FromLTRB(
                    ownerRect.Left - padX,
                    ownerRect.Top - padY,
                    ownerRect.Right + padX,
                    ownerRect.Bottom + padY);
                Rectangle overlayBounds = screen != null ? Rectangle.Intersect(rawOverlay, screen.WorkingArea) : rawOverlay;
                if (overlayBounds.Width < 40 || overlayBounds.Height < 40) overlayBounds = ownerRect;
                if (overlayBounds.Width <= 0 || overlayBounds.Height <= 0) return false;

                Point screenOrigin;
                if (originControl != null && !originControl.IsDisposed && originControl.IsHandleCreated) {
                    screenOrigin = originControl.PointToScreen(new Point(originControl.Width / 2, Math.Max(0, originControl.Height / 3)));
                } else {
                    screenOrigin = new Point(ownerRect.Left + ownerRect.Width / 2, ownerRect.Bottom - (int)Math.Round(48f * scale));
                }
                float marginX = Math.Min(12f, overlayBounds.Width * 0.5f);
                float marginY = Math.Min(12f, overlayBounds.Height * 0.5f);
                var originLocal = new PointF(
                    Math.Max(marginX, Math.Min(overlayBounds.Width - marginX, screenOrigin.X - overlayBounds.Left)),
                    Math.Max(marginY, Math.Min(overlayBounds.Height - marginY, screenOrigin.Y - overlayBounds.Top)));

                overlay = new SupporterConfettiOverlay(owner, overlayBounds, originLocal, style, scale);
                overlay.StartOverlay();
                activeOverlay = overlay;
                return true;
            } catch (Exception ex) {
                if (overlay != null) {
                    try {
                        overlay.BeginShutdown();
                    } catch (Exception cleanupEx) {
                        SafeDiagnostic.Transition("updates", "confetti_cleanup:" + cleanupEx.GetType().Name);
                    }
                    if (!overlay.IsDisposed) {
                        try {
                            overlay.Dispose();
                        } catch (Exception disposeEx) {
                            SafeDiagnostic.Transition("updates", "confetti_dispose_fail:" + disposeEx.GetType().Name);
                        }
                    }
                    if (ReferenceEquals(activeOverlay, overlay)) activeOverlay = null;
                }
                SafeDiagnostic.Transition("updates", "confetti_failed:" + ex.GetType().Name);
                return false;
            }
        }

        void StartOverlay() {
            CreateHandle();
            Bounds = new Rectangle(Location, Size);
            clock.Start();
            CommitFrame(0.0);
            IntPtr insertAfter = (boundOwner != null && boundOwner.TopMost)
                ? NativeConfettiMethods.HwndTopMost
                : NativeConfettiMethods.HwndTop;
            NativeConfettiMethods.ShowWindow(Handle, NativeConfettiMethods.SwShowNoActivate);
            NativeConfettiMethods.SetWindowPos(
                Handle, insertAfter, Left, Top, Width, Height,
                NativeConfettiMethods.SwpNoActivate | NativeConfettiMethods.SwpShowWindow);
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                return OnFrameStep();
            });
        }

        void BuildParticles(PointF origin, SupporterConfettiStyle style) {
            var rng = new Random(particleSeed);
            bool founder = style == SupporterConfettiStyle.Founder;
            int wave1Count = founder ? 52 : 46;
            Color[] palette = founder ? FounderPalette : CoffeePalette;

            AddWave(rng, wave1Count, 0f, origin, palette, founder, 1.0f);
            if (founder) {
                var secondOrigin = new PointF(origin.X + ((float)(rng.NextDouble() - 0.5) * 34f * dpiScale), Math.Max(16f, origin.Y - 12f * dpiScale));
                AddWave(rng, 26, 0.16f, secondOrigin, palette, true, 0.92f);
            }
        }

        void AddWave(Random rng, int count, float delaySec, PointF origin, Color[] palette, bool founder, float speedBoost) {
            for (int i = 0; i < count; i++) {
                double spread = (rng.NextDouble() - 0.5) * (Math.PI * 0.96);
                double angleRad = -Math.PI / 2.0 + spread;
                float speed = (float)(220.0 + rng.NextDouble() * (founder ? 280.0 : 220.0)) * dpiScale * speedBoost;
                int shapePick = rng.Next(100);
                ParticleShape shape = founder
                    ? (shapePick < 42 ? ParticleShape.Star : shapePick < 78 ? ParticleShape.Ribbon : ParticleShape.Dot)
                    : (shapePick < 22 ? ParticleShape.Star : shapePick < 74 ? ParticleShape.Ribbon : ParticleShape.Dot);
                Color baseColor = palette[rng.Next(palette.Length)];
                particles.Add(new Particle {
                    DelaySec = delaySec + (float)(rng.NextDouble() * 0.045),
                    StartX = origin.X + (float)((rng.NextDouble() - 0.5) * 18.0 * dpiScale),
                    StartY = origin.Y + (float)((rng.NextDouble() - 0.5) * 8.0 * dpiScale),
                    X = origin.X,
                    Y = origin.Y,
                    Vx = (float)Math.Cos(angleRad) * speed,
                    Vy = (float)Math.Sin(angleRad) * speed,
                    Gravity = (float)(420.0 + rng.NextDouble() * 140.0) * dpiScale,
                    Drag = founder ? 1.85f : 2.1f,
                    Size = (float)(shape == ParticleShape.Star ? (6.5 + rng.NextDouble() * 5.0) : shape == ParticleShape.Ribbon ? (5.5 + rng.NextDouble() * 4.5) : (3.2 + rng.NextDouble() * 2.4)) * dpiScale,
                    Aspect = (float)(0.42 + rng.NextDouble() * 0.35),
                    Angle = (float)(rng.NextDouble() * 360.0),
                    Spin = (float)((rng.NextDouble() - 0.5) * 520.0),
                    WobblePhase = (float)(rng.NextDouble() * Math.PI * 2.0),
                    WobbleSpeed = (float)(7.0 + rng.NextDouble() * 6.0),
                    Color = baseColor,
                    GlowColor = founder ? Color.FromArgb(255, 251, 191, 36) : baseColor,
                    Shape = shape
                });
            }
        }

        bool OnFrameStep() {
            if (closingStarted || IsDisposed || !IsHandleCreated) {
                motionHandle = null;
                return false;
            }
            double elapsed = clock.Elapsed.TotalSeconds;
            if (elapsed >= durationSec || boundOwner == null || boundOwner.IsDisposed) {
                motionHandle = null;
                BeginShutdown();
                return false;
            }
            double dt = Math.Max(0.0, Math.Min(0.05, elapsed - lastElapsedSec));
            lastElapsedSec = elapsed;
            StepPhysics(elapsed, dt);
            CommitFrame(elapsed);
            return true;
        }

        void StepPhysics(double elapsed, double dt) {
            float fdt = (float)dt;
            for (int i = 0; i < particles.Count; i++) {
                var p = particles[i];
                if (elapsed < p.DelaySec) continue;
                float prevActive = (float)(elapsed - p.DelaySec - dt);
                if (prevActive <= 0f) {
                    p.X = p.StartX;
                    p.Y = p.StartY;
                }
                float damp = (float)Math.Exp(-p.Drag * dt);
                p.Vx *= damp;
                p.Vy = p.Vy * damp + p.Gravity * fdt;
                p.X += p.Vx * fdt + (float)Math.Sin(p.WobblePhase + elapsed * p.WobbleSpeed) * 18f * dpiScale * fdt;
                p.Y += p.Vy * fdt;
                p.Angle += p.Spin * fdt;
            }
        }

        void CommitFrame(double elapsed) {
            if (closingStarted || IsDisposed || !IsHandleCreated) return;
            surface.Commit(Handle, Location, Size, 1f, 255, delegate(Graphics g, SizeF canvas) {
                for (int i = 0; i < particles.Count; i++) {
                    var p = particles[i];
                    if (elapsed < p.DelaySec) continue;
                    float age = (float)(elapsed - p.DelaySec);
                    float life = Math.Max(0.25f, durationSec - p.DelaySec);
                    float progress = Math.Max(0f, Math.Min(1f, age / life));
                    if (progress >= 1f) continue;

                    float alphaFactor = progress < 0.12f ? (progress / 0.12f) : (progress > 0.68f ? (1f - progress) / 0.32f : 1f);
                    int alpha = Math.Max(0, Math.Min(255, (int)Math.Round(alphaFactor * 245f)));
                    if (alpha <= 4) continue;
                    if (p.X < -24f || p.X > canvas.Width + 24f || p.Y < -24f || p.Y > canvas.Height + 24f) continue;

                    DrawParticle(g, p, alpha);
                }
            });
        }

        static void DrawParticle(Graphics g, Particle p, int alpha) {
            if (p.Shape == ParticleShape.Dot) {
                using (var brush = new SolidBrush(Color.FromArgb(alpha, p.Color))) {
                    float d = p.Size;
                    g.FillEllipse(brush, p.X - d * 0.5f, p.Y - d * 0.5f, d, d);
                }
                return;
            }

            if (p.Shape == ParticleShape.Star) {
                var state = g.Save();
                try {
                    g.TranslateTransform(p.X, p.Y);
                    g.RotateTransform(p.Angle);
                    int haloAlpha = Math.Max(0, alpha / 4);
                    if (haloAlpha > 4) {
                        using (var halo = new SolidBrush(Color.FromArgb(haloAlpha, p.GlowColor))) {
                            float hr = p.Size * 1.15f;
                            g.FillEllipse(halo, -hr, -hr, hr * 2f, hr * 2f);
                        }
                    }
                    float outer = p.Size * 0.85f;
                    float inner = outer * 0.34f;
                    var pts = new PointF[8];
                    for (int k = 0; k < 8; k++) {
                        double theta = k * (Math.PI / 4.0);
                        float r = (k % 2 == 0) ? outer : inner;
                        pts[k] = new PointF((float)(Math.Cos(theta) * r), (float)(Math.Sin(theta) * r));
                    }
                    using (var starBrush = new SolidBrush(Color.FromArgb(alpha, p.Color))) {
                        g.FillPolygon(starBrush, pts);
                    }
                } finally {
                    g.Restore(state);
                }
                return;
            }

            float tumble = Math.Max(0.28f, Math.Abs((float)Math.Cos(p.Angle * (Math.PI / 180.0) * 1.4)));
            float rw = p.Size * 1.15f;
            float rh = Math.Max(1.6f, rw * p.Aspect * tumble);
            var rstate = g.Save();
            try {
                g.TranslateTransform(p.X, p.Y);
                g.RotateTransform(p.Angle);
                using (var brush = new SolidBrush(Color.FromArgb(alpha, p.Color))) {
                    g.FillRectangle(brush, -rw * 0.5f, -rh * 0.5f, rw, rh);
                }
            } finally {
                g.Restore(rstate);
            }
        }

        void OnOwnerClosed(object sender, FormClosedEventArgs e) {
            BeginShutdown();
        }

        void OnOwnerDisposed(object sender, EventArgs e) {
            BeginShutdown();
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            BeginShutdown();
            base.OnFormClosed(e);
        }

        void BeginShutdown() {
            if (closingStarted) return;
            closingStarted = true;
            if (ReferenceEquals(activeOverlay, this)) activeOverlay = null;
            var handle = motionHandle;
            motionHandle = null;
            if (handle != null) SharedMotionDriver.Unsubscribe(handle);
            if (!IsDisposed) {
                try { Close(); } catch (ObjectDisposedException ex) { SafeDiagnostic.Transition("updates", "confetti_close:" + ex.GetType().Name); }
                try { Dispose(); } catch (ObjectDisposedException ex) { SafeDiagnostic.Transition("updates", "confetti_dispose:" + ex.GetType().Name); }
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                closingStarted = true;
                if (ReferenceEquals(activeOverlay, this)) activeOverlay = null;
                var handle = motionHandle;
                motionHandle = null;
                if (handle != null) SharedMotionDriver.Unsubscribe(handle);
                if (boundOwner != null) {
                    boundOwner.FormClosed -= OnOwnerClosed;
                    boundOwner.Disposed -= OnOwnerDisposed;
                    boundOwner = null;
                }
                surface.Dispose();
            }
            base.Dispose(disposing);
        }

        static class NativeConfettiMethods {
            internal const int SwShowNoActivate = 4;
            internal const uint SwpNoActivate = 0x0010;
            internal const uint SwpShowWindow = 0x0040;
            internal static readonly IntPtr HwndTop = IntPtr.Zero;
            internal static readonly IntPtr HwndTopMost = new IntPtr(-1);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
            internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
            internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
        }
    }
}
