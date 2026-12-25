using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Small animation engine. Frames are paced by the desktop compositor
    /// (one tick per monitor refresh), positions come from a clock rather than
    /// from counting ticks, and nothing at all runs while nothing moves. A tick
    /// is skipped when the UI thread hasn't finished the previous one, so a
    /// busy moment drops frames instead of queueing them up.
    /// Everything here is used from the UI thread only.
    /// </summary>
    static class Anim
    {
        /// <summary>A running animation; Cancel stops it where it is.</summary>
        public sealed class Handle
        {
            internal Control Owner;
            internal double DelayMs, DurationMs, StartMs;
            internal Func<double, double> Ease;
            internal Action<double> Step;
            internal Action Done;
            internal bool Finished;

            public bool Running => !Finished;
            public void Cancel() => Finished = true;
        }

        private static readonly Stopwatch clock = Stopwatch.StartNew();
        private static readonly List<Handle> active = new List<Handle>();
        private static readonly AutoResetEvent wake = new AutoResetEvent(false);
        private static Control dispatcher;
        private static volatile bool anyActive;
        private static int tickPending;
        private static bool? enabled;

        // ---------- Easing ----------

        public static double Linear(double t) => t;
        /// <summary>Decelerates into place - for things arriving.</summary>
        public static double EaseOut(double t) { t = 1 - t; return 1 - t * t * t; }
        /// <summary>Accelerates away - for things leaving.</summary>
        public static double EaseIn(double t) => t * t * t;
        public static double EaseInOut(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

        // ---------- Setup ----------

        /// <summary>Call once from the UI thread with a control that lives as long as the app.</summary>
        public static void Attach(Control uiControl)
        {
            dispatcher = uiControl;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (s, e) => enabled = null;
            new Thread(PaceLoop) { IsBackground = true, Name = "PoroTool animation pacing" }.Start();
        }

        /// <summary>False when Windows is set to show no animations; everything then jumps to its end state.</summary>
        public static bool Enabled
        {
            get
            {
                if (enabled == null)
                {
                    bool on = true;
                    try { if (NativeMethods.SystemParametersInfo(0x1042, 0, out int value, 0)) on = value != 0; } catch { }
                    enabled = on;
                }
                return enabled.Value;
            }
        }

        /// <summary>Something is moving right now.</summary>
        public static bool Busy => anyActive;

        // ---------- Running ----------

        /// <summary>
        /// Calls step with the eased progress (0..1) every frame, then done.
        /// The owner's life bounds the animation: it ends silently when the
        /// owner is disposed.
        /// </summary>
        public static Handle Run(Control owner, double durationMs, Action<double> step, Func<double, double> ease = null,
                                 double delayMs = 0, Action done = null)
        {
            var handle = new Handle
            {
                Owner = owner, DurationMs = Math.Max(1, durationMs), DelayMs = delayMs, StartMs = clock.Elapsed.TotalMilliseconds,
                Ease = ease ?? EaseOut, Step = step, Done = done
            };

            if (dispatcher == null || !Enabled)
            {
                handle.Finished = true;
                step(1);
                done?.Invoke();
                return handle;
            }

            active.Add(handle);
            anyActive = true;
            wake.Set();
            return handle;
        }

        private static void PaceLoop()
        {
            while (true)
            {
                if (!anyActive) wake.WaitOne();

                // Waits for the next composed frame (6.9 ms on a 144 Hz screen).
                // Returns at once when composition is unavailable or the screen
                // is off, hence the floor.
                double before = clock.Elapsed.TotalMilliseconds;
                bool paced = false;
                try { paced = NativeMethods.DwmFlush() == 0; } catch { }
                double waited = clock.Elapsed.TotalMilliseconds - before;
                if (!paced || waited < 1) Thread.Sleep(paced ? 4 : 15);

                if (!anyActive) continue;
                if (Interlocked.CompareExchange(ref tickPending, 1, 0) != 0) continue;   // UI still busy with the last one
                try { dispatcher.BeginInvoke((Action)Tick); }
                catch { Interlocked.Exchange(ref tickPending, 0); Thread.Sleep(50); }
            }
        }

        private static void Tick()
        {
            Interlocked.Exchange(ref tickPending, 0);
            double now = clock.Elapsed.TotalMilliseconds;

            // Steps may start new animations; those join on the next frame.
            int count = active.Count;
            for (int i = 0; i < count; i++)
            {
                var a = active[i];
                if (a.Finished) continue;
                if (a.Owner != null && a.Owner.IsDisposed) { a.Finished = true; continue; }

                double t = (now - a.StartMs - a.DelayMs) / a.DurationMs;
                if (t < 0) continue;
                bool last = t >= 1;
                if (last) a.Finished = true;
                a.Step(last ? 1 : a.Ease(t));
                if (last) a.Done?.Invoke();
            }
            active.RemoveAll(a => a.Finished);
            anyActive = active.Count > 0;
#if DEBUG
            RecordFrame(now);
#endif
        }

#if DEBUG
        // Test runs: how evenly the frames came and how long the UI thread was
        // busy per frame (steps plus the painting they caused).
        private static readonly List<double> frameGaps = new List<double>();
        private static double lastFrameMs = -1;

        private static void RecordFrame(double now)
        {
            if (DevMode.PerfLog.Length == 0) return;
            if (lastFrameMs >= 0) frameGaps.Add(now - lastFrameMs);
            lastFrameMs = anyActive ? now : -1;
            if (anyActive || frameGaps.Count == 0) return;

            frameGaps.Sort();
            double sum = 0;
            foreach (double gap in frameGaps) sum += gap;
            System.IO.File.AppendAllText(DevMode.PerfLog, string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "frames={0} avg={1:0.0}ms median={2:0.0}ms p95={3:0.0}ms max={4:0.0}ms\n", frameGaps.Count, sum / frameGaps.Count,
                frameGaps[frameGaps.Count / 2], frameGaps[(int)(frameGaps.Count * 0.95)], frameGaps[frameGaps.Count - 1]));
            frameGaps.Clear();
        }
#endif

        private static class NativeMethods
        {
            [DllImport("dwmapi.dll")]
            public static extern int DwmFlush();

            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool SystemParametersInfo(int action, int param, out int value, int winIni);
        }
    }

    /// <summary>
    /// A number that glides to its target. Setting a new target mid-way starts
    /// from wherever it is now, so interrupted hovers never jump.
    /// </summary>
    sealed class AnimatedValue
    {
        private readonly Control owner;
        private readonly Action changed;
        private readonly double durationMs;
        private Anim.Handle handle;

        public double Value { get; private set; }
        public double Target { get; private set; }

        public AnimatedValue(Control owner, double initial, double durationMs, Action changed)
        {
            this.owner = owner;
            this.durationMs = durationMs;
            this.changed = changed;
            Value = Target = initial;
        }

        public void To(double target)
        {
            if (target == Target) return;
            Target = target;
            handle?.Cancel();
            double from = Value;
            handle = Anim.Run(owner, durationMs, t => { Value = from + (target - from) * t; changed(); });
        }

        /// <summary>Jumps straight to a value.</summary>
        public void Set(double value)
        {
            handle?.Cancel();
            Value = Target = value;
            changed();
        }
    }
}
