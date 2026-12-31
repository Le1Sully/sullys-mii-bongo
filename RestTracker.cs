using System.Text.Json;

namespace SullysMiiBongo;

sealed class RestTracker
{
    const long SleepAfterMs = 20_000, BrbSleepAfterMs = 6_000;

    readonly object _lock = new();
    long _last = Environment.TickCount64;
    long _brbSince, _nextPose;
    int _level;
    bool _brb, _enabled;
    double[]? _pad, _wheel, _pose;

    public long DelayMs { get; set; } = 5 * 60_000;
    public int Level => Volatile.Read(ref _level);
    public event Action? Changed;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled) return;
            _enabled = value;
            Volatile.Write(ref _last, Environment.TickCount64);
            _pad = _wheel = _pose = null;
            Tick();
        }
    }

    public bool Brb
    {
        get => _brb;
        set
        {
            if (value == _brb) return;
            long now = Environment.TickCount64;
            lock (_lock) { _brb = value; _brbSince = now; _level = value ? 1 : 0; }
            Volatile.Write(ref _last, now);
            Changed?.Invoke();
        }
    }

    public void Touch()
    {
        Volatile.Write(ref _last, Environment.TickCount64);
        if (Level != 0 && !_brb) Set(0);
    }

    public void Tick()
    {
        long now = Environment.TickCount64;
        if (_brb) { Set(now - _brbSince >= BrbSleepAfterMs ? 2 : 1); return; }
        long idle = now - Volatile.Read(ref _last);
        Set(!_enabled || idle < DelayMs ? 0 : idle < DelayMs + SleepAfterMs ? 1 : 2);
    }

    void Set(int level)
    {
        lock (_lock) { if (_level == level) return; _level = level; }
        Changed?.Invoke();
    }

    bool Watching => _enabled && !_brb;

    public void OnPad(string json)
    {
        if (!Watching || !json.StartsWith("{\"t\":\"pad\",")) return;
        Compare(ref _pad, Read(json, "b", "lx", "ly", "rx", "ry", "lt", "rt"), [0.5, 0.08, 0.08, 0.08, 0.08, 0.08, 0.08]);
    }

    public void OnWheel(string json)
    {
        if (!Watching || !json.StartsWith("{\"t\":\"drv\",")) return;
        Compare(ref _wheel, Read(json, "a", "g", "b", "c", "gear", "pl", "pr"), [4, 0.06, 0.06, 0.06, 0.5, 0.5, 0.5]);
    }

    public void OnVoice(double level)
    {
        if (Watching && level > 0.2) Touch();
    }

    public void OnPose(string json)
    {
        if (!Watching) return;
        long now = Environment.TickCount64;
        if (now < _nextPose) return;
        _nextPose = now + 150;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.GetProperty("t").GetString() != "vr") return;
            bool cam = r.TryGetProperty("cam", out var c) && c.ValueKind is JsonValueKind.True or JsonValueKind.Number;
            var v = new double[23];
            Array.Fill(v, double.NaN);
            int o = 0;
            foreach (var part in new[] { "h", "l", "r" })
            {
                if (r.TryGetProperty(part, out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 7)
                {
                    int i = 0;
                    double sign = p[6].GetDouble() < 0 ? -1 : 1;
                    foreach (var x in p.EnumerateArray()) { if (i >= 7) break; v[o + i] = x.GetDouble() * (i >= 3 ? sign : 1); i++; }
                }
                o += 7;
            }
            v[21] = r.TryGetProperty("tl", out var tl) && tl.ValueKind == JsonValueKind.Number ? tl.GetDouble() : 0;
            v[22] = r.TryGetProperty("tr", out var tr) && tr.ValueKind == JsonValueKind.Number ? tr.GetDouble() : 0;
            double pos = cam ? 0.035 : 0.025, rot = cam ? 0.06 : 0.035;
            var tol = new double[23];
            for (int i = 0; i < 21; i++) tol[i] = i % 7 < 3 ? pos : rot;
            tol[21] = tol[22] = 0.15;
            Compare(ref _pose, v, tol);
        }
        catch { }
    }

    static double[]? Read(string json, params string[] keys)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return keys.Select(k => doc.RootElement.TryGetProperty(k, out var x) && x.TryGetDouble(out var d) ? d : 0).ToArray();
        }
        catch { return null; }
    }

    void Compare(ref double[]? last, double[]? now, double[] tolerance)
    {
        if (now == null) return;
        if (last == null) { last = now; return; }
        bool moved = false;
        for (int i = 0; i < now.Length; i++)
        {
            if (double.IsNaN(now[i])) continue;
            if (double.IsNaN(last[i])) { last[i] = now[i]; continue; }
            if (Math.Abs(now[i] - last[i]) > tolerance[i]) moved = true;
        }
        if (!moved) return;
        for (int i = 0; i < now.Length; i++) if (!double.IsNaN(now[i])) last[i] = now[i];
        Touch();
    }
}
