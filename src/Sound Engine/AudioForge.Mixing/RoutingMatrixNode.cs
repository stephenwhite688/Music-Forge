using AudioForge.Core;
using AudioForge.DSP;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace AudioForge.Mixing;

/// <summary>
/// N-channel square routing/mixing matrix for multi-microphone and
/// multi-channel forensic material (surveillance arrays, courtroom rigs,
/// bodycams, ambisonic stems).
///
/// Signal flow per frame:
///   1. Each input channel is written to its own <see cref="DelayLine"/>
///      (per-input-channel delay — the steering delay used by
///      delay-and-sum beamforming).
///   2. Each output channel is the weighted sum of all delayed inputs:
///      out[c] = Σ in[i] · matrix[c][i].
///
/// Defaults are transparent: identity matrix, zero delay. Set a row to a
/// single 1.0 to isolate a channel; distribute gains across a row to sum
/// array channels; combine with per-input delays for beamforming.
///
/// Parameter surface:
///   in[{i}].delay   — delay of input channel i, in frames (0..MaxDelayFrames)
///   x[{o}][{i}].gain — matrix gain, output o from input i (0..4, 1.0 = unity)
/// </summary>
public sealed class RoutingMatrixNode : AudioNode
{
    /// <summary>Maximum per-input delay in frames (≈42 ms at 48 kHz).</summary>
    public const int MaxDelayFrames = 2048;

    private float[,] _matrix = new float[0, 0];
    private int[] _delays = Array.Empty<int>();
    private DelayLine[] _lines = Array.Empty<DelayLine>();
    private float[] _delayed = Array.Empty<float>();
    private float[] _out = Array.Empty<float>();
    private readonly object _gate = new();

    /// <param name="sampleRate">Sample rate.</param>
    /// <param name="channels">Channel count (square matrix N×N).</param>
    /// <param name="name">Node name.</param>
    public RoutingMatrixNode(int sampleRate, int channels, string name = "RoutingMatrix")
        : base(sampleRate, channels, name)
    {
        Configure(Math.Max(1, channels));
    }

    /// <summary>Current channel count (matrix is N×N).</summary>
    public int MatrixSize => _matrix.GetLength(0);

    /// <summary>Matrix gain, output <paramref name="o"/> from input <paramref name="i"/>.</summary>
    public float this[int o, int i]
    {
        get => _matrix[o, i];
        set => _matrix[o, i] = Math.Clamp(value, 0f, 4f);
    }

    /// <summary>Delay applied to input channel <paramref name="i"/>, in frames.</summary>
    public int GetInputDelay(int i) => _delays[i];

    /// <summary>Sets the delay for input channel <paramref name="i"/>, in frames (clamped).</summary>
    public void SetInputDelay(int i, int frames)
        => _delays[i] = Math.Clamp(frames, 0, MaxDelayFrames);

    /// <summary>Resets to identity matrix, zero delays.</summary>
    public void SetIdentity()
    {
        for (int o = 0; o < _matrix.GetLength(0); o++)
            for (int i = 0; i < _matrix.GetLength(1); i++)
                _matrix[o, i] = o == i ? 1f : 0f;
        Array.Clear(_delays, 0, _delays.Length);
        ResetLines();
    }

    private void Configure(int n)
    {
        _matrix = new float[n, n];
        _delays = new int[n];
        _lines = new DelayLine[n];
        for (int i = 0; i < n; i++)
        {
            _lines[i] = new DelayLine(MaxDelayFrames + 1);
            _matrix[i, i] = 1f;
        }
        _delayed = new float[n];
        _out = new float[n];
    }

    private void ResetLines()
    {
        foreach (var l in _lines) l.Reset();
    }

    public override void Prepare(AudioFormat format)
    {
        base.Prepare(format);
        int ch = Math.Max(1, format.Channels);
        lock (_gate)
        {
            if (ch != _matrix.GetLength(0))
            {
                Configure(ch);
            }
            else
            {
                ResetLines();
            }
            _delayed = new float[ch];
            _out = new float[ch];
        }
    }

    public override void Reset()
    {
        lock (_gate) ResetLines();
    }

    public override int LatencyFrames => MaxDelayFrames;

    public override void Process(Span<float> buffer)
    {
        int n = _matrix.GetLength(0);
        int frames = buffer.Length / n;
        if (frames <= 0 || n == 0) return;

        lock (_gate)
        {
            for (int f = 0; f < frames; f++)
            {
                int offset = f * n;

                // Push each input through its delay line, read delayed value.
                for (int i = 0; i < n; i++)
                {
                    float x = buffer[offset + i];
                    _lines[i].Write(x);
                    _delayed[i] = _delays[i] > 0 ? _lines[i].ReadInterpolated(_delays[i]) : x;
                }

                // out[c] = Σ_i matrix[c,i] * delayed[i]
                for (int o = 0; o < n; o++)
                {
                    float sum = 0f;
                    for (int i = 0; i < n; i++)
                        sum += _matrix[o, i] * _delayed[i];
                    buffer[offset + o] = sum;
                }
            }
        }
    }

    // ---- Parameter / state model ----

    private static bool TryParseMatrixParam(string name, out int o, out int i)
    {
        o = i = -1;
        const string prefix = "x[";
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int c1 = name.IndexOf(']', prefix.Length);
        if (c1 < 0 || c1 + 2 >= name.Length || name[c1 + 1] != '[') return false;
        int c2 = name.IndexOf(']', c1 + 2);
        if (c2 < 0 || c2 + 6 > name.Length || !name.AsSpan(c2 + 1, 5).SequenceEqual(".gain".AsSpan())) return false;
        return int.TryParse(name.AsSpan(prefix.Length, c1 - prefix.Length), out o)
            && int.TryParse(name.AsSpan(c1 + 2, c2 - c1 - 2), out i);
    }

    private static bool TryParseDelayParam(string name, out int i)
    {
        i = -1;
        const string prefix = "in[";
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int close = name.IndexOf(']', prefix.Length);
        if (close < 0 || close + 7 > name.Length || !name.AsSpan(close + 1, 6).SequenceEqual(".delay".AsSpan())) return false;
        return int.TryParse(name.AsSpan(prefix.Length, close - prefix.Length), out i);
    }

    public override IReadOnlyList<AudioParameterInfo> GetParameterInfo()
    {
        var list = new List<AudioParameterInfo>(_matrix.GetLength(0) * (_matrix.GetLength(0) + 1));
        for (int i = 0; i < _matrix.GetLength(0); i++)
            list.Add(new AudioParameterInfo($"in[{i}].delay", 0f, MaxDelayFrames, 0f, "frames"));
        for (int o = 0; o < _matrix.GetLength(0); o++)
            for (int i = 0; i < _matrix.GetLength(1); i++)
                list.Add(new AudioParameterInfo($"x[{o}][{i}].gain", 0f, 4f, o == i ? 1f : 0f));
        return list;
    }

    public override bool TryGetParameter(string name, out float value)
    {
        if (TryParseDelayParam(name, out int di))
        {
            value = di < _delays.Length ? _delays[di] : 0f;
            return di >= 0 && di < _delays.Length;
        }
        if (TryParseMatrixParam(name, out int o, out int i) &&
            o < _matrix.GetLength(0) && i < _matrix.GetLength(1))
        {
            value = _matrix[o, i];
            return true;
        }
        value = 0f;
        return false;
    }

    public override bool TrySetParameter(string name, float value)
    {
        if (TryParseDelayParam(name, out int di))
        {
            if (di < 0 || di >= _delays.Length) return false;
            _delays[di] = (int)Math.Clamp(value, 0f, MaxDelayFrames);
            return true;
        }
        if (TryParseMatrixParam(name, out int o, out int i) &&
            o < _matrix.GetLength(0) && i < _matrix.GetLength(1))
        {
            _matrix[o, i] = Math.Clamp(value, 0f, 4f);
            return true;
        }
        return false;
    }

    public override JsonObject GetState()
    {
        int n = _matrix.GetLength(0);
        var matrix = new JsonArray();
        for (int o = 0; o < n; o++)
        {
            var row = new JsonArray();
            for (int i = 0; i < n; i++) row.Add(_matrix[o, i]);
            matrix.Add(row);
        }
        var delays = new JsonArray();
        foreach (var d in _delays) delays.Add(d);
        return new JsonObject { ["matrix"] = matrix, ["delays"] = delays };
    }

    public override void SetState(JsonObject state)
    {
        if (state is null) return;
        int n = _matrix.GetLength(0);
        if (state["matrix"] is JsonArray rows)
        {
            for (int o = 0; o < Math.Min(rows.Count, n); o++)
            {
                if (rows[o] is not JsonArray row) continue;
                for (int i = 0; i < Math.Min(row.Count, n); i++)
                    if (row[i] is JsonValue v) _matrix[o, i] = Math.Clamp(v.GetValue<float>(), 0f, 4f);
            }
        }
        if (state["delays"] is JsonArray ds)
        {
            for (int i = 0; i < Math.Min(ds.Count, _delays.Length); i++)
                if (ds[i] is JsonValue v) _delays[i] = Math.Clamp((int)v.GetValue<float>(), 0, MaxDelayFrames);
        }
    }
}
