using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

/// <summary>Easing curves defined on 0..1.</summary>
public static class Ease
{
    public static double Linear(double t) => Math.Clamp(t, 0d, 1d);

    public static double OutCubic(double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        double p = 1 - t;
        return 1 - p * p * p;
    }

    public static double OutQuint(double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        double p = 1 - t;
        return 1 - p * p * p * p * p;
    }

    public static double InOutCubic(double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    }

    public static double OutBack(double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        const double c1 = 1.12;
        const double c3 = c1 + 1;
        double p = t - 1;
        return 1 + c3 * p * p * p + c1 * p * p;
    }
}

/// <summary>All durations go through <see cref="Ms"/>; with system animations off every duration is 0 and tweens snap to their end state.</summary>
public static class Motion
{
    /// <summary>True when animations may play: not disabled, no high contrast, UI effects on.</summary>
    public static bool Enabled => ReadAnimationsEnabled();

    /// <summary>Scales a design duration; returns 0 when animations are disabled.</summary>
    public static int Ms(int milliseconds) => Enabled ? Math.Max(0, milliseconds) : 0;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadSystemParameter(uint action, uint uiParam, out int value, uint flags);

    private static bool ReadAnimationsEnabled()
    {
        // Read once per interaction, never from a render frame; no restart is needed after changing the setting.
        try
        {
            if (SystemInformation.HighContrast || !SystemInformation.UIEffectsEnabled) return false;
            return ReadSystemParameter(0x1042, 0, out int enabled, 0) && enabled != 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    // WM_TIMER granularity (~15.6 ms) caps WinForms timers at 30-40 Hz. Raise timer resolution
    // to 1 ms only while tweens play; holding it spins the whole system.
    private static int _hiResRefs;
    private static readonly object HiResGate = new();

    /// <summary>First active tween raises timer resolution to 1 ms.</summary>
    public static void BeginHiResClock()
    {
        lock (HiResGate)
        {
            if (_hiResRefs++ == 0)
            {
                try
                {
                    TimeBeginPeriod(1);
                }
                catch
                {
                    // winmm is unavailable in restricted containers; fall back to default resolution.
                }
            }
        }
    }

    /// <summary>Last active tween restores the default timer resolution.</summary>
    public static void EndHiResClock()
    {
        lock (HiResGate)
        {
            if (_hiResRefs == 0)
            {
                return;
            }

            if (--_hiResRefs == 0)
            {
                try
                {
                    TimeEndPeriod(1);
                }
                catch
                {
                }
            }
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);
}

/// <summary>Single-property tween; replay restarts from the current value. Progress comes from
/// real time, so a dropped frame is caught up rather than slowing the animation.</summary>
public sealed class Animator : IDisposable
{
    private const int FrameIntervalMs = 8;

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = FrameIntervalMs };
    private readonly Stopwatch _clock = new();
    private Action<double>? _onTick;
    private Action? _onDone;
    private int _duration;
    private double _from;
    private double _to;
    private Func<double, double> _ease = Ease.OutCubic;
    private bool _disposed;
    private bool _hiResHeld;

    /// <summary>Frames rendered in the last play; used by tests to measure frame rate.</summary>
    public int FrameCount { get; private set; }

    public Animator()
    {
        _timer.Tick += (_, _) => Step();
    }

    public bool IsRunning { get; private set; }

    public double Value { get; private set; }

    /// <summary>Zero duration or disabled animations jump to the end state and invoke callbacks synchronously.</summary>
    public void Play(double from, double to, int durationMs, Action<double> onTick,
        Action? onDone = null, Func<double, double>? ease = null)
    {
        if (_disposed)
        {
            return;
        }

        _from = from;
        _to = to;
        _onTick = onTick;
        _onDone = onDone;
        _ease = ease ?? Ease.OutCubic;
        _duration = Motion.Ms(durationMs);
        Value = from;
        FrameCount = 0;

        if (_duration <= 0)
        {
            Value = to;
            IsRunning = false;
            _timer.Stop();
            ReleaseHiResClock();
            _onTick?.Invoke(to);
            _onDone?.Invoke();
            return;
        }

        IsRunning = true;
        _clock.Restart();
        AcquireHiResClock();
        _timer.Start();
        _onTick?.Invoke(from);
    }

    private void Step()
    {
        FrameCount++;
        double raw = _clock.Elapsed.TotalMilliseconds / _duration;
        if (raw >= 1d)
        {
            _timer.Stop();
            IsRunning = false;
            Value = _to;
            _onTick?.Invoke(_to);
            var done = _onDone;
            _onDone = null;
            ReleaseHiResClock();
            done?.Invoke();
            return;
        }

        double eased = _ease(raw);
        Value = _from + (_to - _from) * eased;
        _onTick?.Invoke(Value);
    }

    public void Stop()
    {
        _timer.Stop();
        IsRunning = false;
        _onDone = null;
        ReleaseHiResClock();
    }

    private void AcquireHiResClock()
    {
        if (_hiResHeld)
        {
            return;
        }

        _hiResHeld = true;
        Motion.BeginHiResClock();
    }

    private void ReleaseHiResClock()
    {
        if (!_hiResHeld)
        {
            return;
        }

        _hiResHeld = false;
        Motion.EndHiResClock();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        ReleaseHiResClock();
    }
}
