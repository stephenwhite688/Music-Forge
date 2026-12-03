using System;
using BenchmarkDotNet.Attributes;
using AudioForge.Core;
using AudioForge.DSP;
using AudioForge.DSP.GraphicEQ;
using AudioForge.Mixing;

namespace AudioForge.Benchmarks;

/// <summary>
/// Benchmarks a realistic MusicForge-style node chain end to end:
/// input meter → 31-band EQ → stereo mixer → true peak → output meter.
/// MemoryDiagnoser reports per-block allocations — the audio-thread
/// contract is zero allocation, so any nonzero value is a defect.
/// </summary>
[MemoryDiagnoser]
public class GraphChainBenchmarks
{
    private const int BlockFrames = 512;
    private const int Channels = 2;

    private IAudioNode[] _chain = null!;
    private float[] _block = null!;

    [GlobalSetup]
    public void Setup()
    {
        _block = new float[BlockFrames * Channels];
        var rng = new Random(42);
        for (int i = 0; i < _block.Length; i++)
            _block[i] = (float)(rng.NextDouble() * 2 - 1) * 0.5f;

        var eq = new GraphicEqNode(48000, Channels);
        for (int b = 0; b < 31; b += 3) eq.SetBandGain(b, 3f);

        var format = new AudioFormat(48000, Channels, isFloat: true, bitsPerSample: 32);
        _chain = new IAudioNode[]
        {
            new LevelMeterNode(48000, Channels, "InMeter"),
            eq,
            new StereoMixerNode(48000, Channels),
            new TruePeakNode(48000, Channels),
            new LevelMeterNode(48000, Channels, "OutMeter"),
        };
        foreach (var n in _chain) n.Prepare(format);
    }

    [Benchmark(Description = "5-node chain, 512 frames stereo (MusicForge path)")]
    public void ProcessChain()
    {
        foreach (var n in _chain)
            n.Process(_block);
    }

    /// <summary>
    /// Allocation contract check — processes 1000 blocks and reports the
    /// exact bytes allocated. Run outside BenchmarkDotNet for the verdict;
    /// any nonzero result means the audio-thread zero-alloc contract broke.
    /// </summary>
    public static long MeasureChainAllocation()
    {
        var bench = new GraphChainBenchmarks();
        bench.Setup();
        // Warm up JIT + any lazy allocations
        for (int i = 0; i < 100; i++) bench.ProcessChain();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) bench.ProcessChain();
        long after = GC.GetAllocatedBytesForCurrentThread();
        return after - before;
    }
}
