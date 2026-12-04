using System;
using System.Collections.Generic;

namespace ARC;

/// <summary>
/// SPEC 4.3: grid sense without game types, so the offline run can test it.
/// A real power loss (no grid, or no supply on it) is kept apart from an
/// overload (supply present, load above what it delivers). Only a real loss
/// that lasts can lead to the 10 s cold shutdown; an overload never does.
/// </summary>
internal sealed class ArcPowerMonitor
{
    /// <summary>Below this many kW on the terminal grid there is no supply.</summary>
    internal const float NoSupplyKw = 1f;
    /// <summary>The terminal's own minimum voltage: at or above it power counts as back.</summary>
    internal const float GoodVoltage = 0.5f;
    internal const float LossStartSeconds = 1.5f;
    internal const float LossClearSeconds = 5f;
    internal const float ShutdownSeconds = 10f;
    internal const float OverloadStartSeconds = 3f;
    internal const float OverloadClearSeconds = 5f;

    internal enum PowerEvent
    {
        LossStarted,
        LossShutdown,
        LossCleared,
        OverloadStarted,
        OverloadCleared,
    }

    private float _lossStart;
    private float _lossClear;
    private float _countdown;
    private float _overStart;
    private float _overClear;

    internal bool LossActive { get; private set; }
    internal bool ShutdownDone { get; private set; }
    internal bool OverloadActive { get; private set; }
    /// <summary>Seconds of real loss counted so far (pauses on short returns).</summary>
    internal float Countdown => LossActive ? _countdown : _lossStart;

    /// <summary>No grid, or nothing supplying it.</summary>
    internal static bool IsRawLoss(bool connected, float gridPowerKw)
    {
        return !connected || gridPowerKw < NoSupplyKw;
    }

    /// <summary>
    /// Supply present and the load above both what is delivered and what the
    /// sources could deliver now (reactor maximum plus what the batteries
    /// actually put out). A reactor that is still ramping up is not an overload.
    /// </summary>
    internal static bool IsOverloaded(float loadKw, float deliveredKw, float capacityKw)
    {
        if (deliveredKw < NoSupplyKw)
        {
            return false;
        }

        float margin = Math.Max(1f, loadKw * 0.01f);
        return loadKw > deliveredKw + margin && loadKw > capacityKw + margin;
    }

    internal void ResetLoss()
    {
        LossActive = false;
        ShutdownDone = false;
        _lossStart = 0f;
        _lossClear = 0f;
        _countdown = 0f;
    }

    internal void ResetOverload()
    {
        OverloadActive = false;
        _overStart = 0f;
        _overClear = 0f;
    }

    /// <summary>
    /// One frame of the terminal grid. <paramref name="armed"/>: ARC was
    /// controlling in auto with supply and still owns a reactor; otherwise
    /// the state is cleared silently.
    /// </summary>
    internal void UpdateLoss(float dt, bool armed, bool connected, float gridPowerKw, float voltage, List<PowerEvent> events)
    {
        dt = Math.Max(dt, 0f);
        if (!armed)
        {
            ResetLoss();
            return;
        }

        bool raw = IsRawLoss(connected, gridPowerKw);
        bool good = !raw && voltage >= GoodVoltage;
        if (!LossActive)
        {
            if (raw)
            {
                _lossStart += dt;
                if (_lossStart >= LossStartSeconds)
                {
                    LossActive = true;
                    _countdown = _lossStart;
                    _lossClear = 0f;
                    events.Add(PowerEvent.LossStarted);
                }
            }
            else
            {
                _lossStart = 0f;
            }

            return;
        }

        if (raw)
        {
            _lossClear = 0f;
            if (!ShutdownDone)
            {
                _countdown += dt;
                if (_countdown >= ShutdownSeconds)
                {
                    ShutdownDone = true;
                    events.Add(PowerEvent.LossShutdown);
                }
            }

            return;
        }

        if (good)
        {
            _lossClear += dt;
            if (_lossClear >= LossClearSeconds)
            {
                ResetLoss();
                events.Add(PowerEvent.LossCleared);
            }
        }
        else
        {
            // Supply back but sagging (an overload): the countdown pauses and
            // the loss does not clear yet.
            _lossClear = 0f;
        }
    }

    /// <summary>One frame of the reactor grid.</summary>
    internal void UpdateOverload(float dt, bool enabled, float loadKw, float deliveredKw, float capacityKw, List<PowerEvent> events)
    {
        dt = Math.Max(dt, 0f);
        if (!enabled)
        {
            ResetOverload();
            return;
        }

        bool over = IsOverloaded(loadKw, deliveredKw, capacityKw);
        if (!OverloadActive)
        {
            _overClear = 0f;
            _overStart = over ? _overStart + dt : 0f;
            if (_overStart >= OverloadStartSeconds)
            {
                OverloadActive = true;
                _overStart = 0f;
                events.Add(PowerEvent.OverloadStarted);
            }

            return;
        }

        _overStart = 0f;
        _overClear = over ? 0f : _overClear + dt;
        if (_overClear >= OverloadClearSeconds)
        {
            OverloadActive = false;
            _overClear = 0f;
            events.Add(PowerEvent.OverloadCleared);
        }
    }
}

/// <summary>
/// SPEC 14.2: at most one alert per key per cooldown, separately for the
/// terminal (30 s), the radio (60 s) and the log (30 s).
/// </summary>
internal sealed class ArcAlertLimiter
{
    internal const double TerminalSeconds = 30.0;
    internal const double RadioSeconds = 60.0;
    internal const double LogSeconds = 30.0;

    private readonly Dictionary<string, double> _last = new();

    internal bool Allow(string channel, string key, double now, double cooldown)
    {
        string k = channel + "\u0001" + key;
        if (_last.TryGetValue(k, out double last) && now - last < cooldown && now >= last)
        {
            return false;
        }

        _last[k] = now;
        if (_last.Count > 512)
        {
            Prune(now);
        }

        return true;
    }

    internal void Clear()
    {
        _last.Clear();
    }

    private void Prune(double now)
    {
        var old = new List<string>();
        foreach (var pair in _last)
        {
            if (now - pair.Value > RadioSeconds)
            {
                old.Add(pair.Key);
            }
        }

        foreach (string k in old)
        {
            _last.Remove(k);
        }
    }
}