using System;

namespace AudioForge.DSP.Analysis
{
    /// <summary>
    /// A callback invoked on every STFT frame, allowing in-place modification
    /// of the complex spectrum before inverse-FFT and overlap-add resynthesis.
    /// Used by spectral-subtraction denoisers, spectral repair, and other
    /// frequency-domain forensic processors.
    /// </summary>
    public interface ISpectralModifier
    {
        /// <summary>
        /// Modifies one frame's spectrum in place.
        /// </summary>
        /// <param name="re">Real part of the spectrum (fftSize bins, interleaved layout per channel caller).</param>
        /// <param name="im">Imaginary part of the spectrum.</param>
        /// <param name="channel">Channel index (0 for mono).</param>
        /// <param name="timeSeconds">Centre time of the frame in seconds.</param>
        void ProcessFrame(Span<float> re, Span<float> im, int channel, double timeSeconds);
    }

    /// <summary>
    /// Offline short-time Fourier transform engine with weighted overlap-add
    /// resynthesis. Unlike the streaming <see cref="FFT.ComputeSTFT"/> analysis
    /// helper, this performs a full forward-STFT → modify → inverse-STFT → OLA
    /// round trip, which is the foundation for spectral-subtraction dehiss,
    /// spectral repair, and other forensic enhancement stages.
    /// </summary>
    /// <remarks>
    /// Perfect-reconstruction is guaranteed when the modifier is a no-op:
    /// Hann/Hamming windows at hop ≤ fftSize/2 satisfy the COLA constraint and
    /// output is normalised by the accumulated squared-window weight.
    /// </remarks>
    public static class Stft
    {
        /// <summary>
        /// In-place inverse FFT. Implemented as IFFT(x) = conj(FFT(conj(x))) / N.
        /// </summary>
        public static void Inverse(float[] real, float[] imag)
        {
            int n = real.Length;
            for (int i = 0; i < n; i++) imag[i] = -imag[i];
            FFT.Compute(real, imag);
            float inv = 1f / n;
            for (int i = 0; i < n; i++)
            {
                real[i] *= inv;
                imag[i] = -imag[i] * inv;
            }
        }

        /// <summary>
        /// Processes one channel of audio through STFT → <paramref name="modifier"/>
        /// → inverse STFT → overlap-add. Output length equals input length.
        /// </summary>
        /// <param name="input">Mono channel samples.</param>
        /// <param name="output">Destination, at least input.Length.</param>
        /// <param name="modifier">Spectral modification callback (may be a no-op for passthrough).</param>
        /// <param name="sampleRate">Sample rate in Hz.</param>
        /// <param name="fftSize">Window/FFT size; must be a power of two ≥ 256.</param>
        /// <param name="hopSize">Frame hop in samples; 0 = fftSize/4.</param>
        /// <param name="window">Analysis/synthesis window type.</param>
        public static void ProcessChannel(
            ReadOnlySpan<float> input,
            Span<float> output,
            ISpectralModifier modifier,
            int sampleRate,
            int fftSize = 2048,
            int hopSize = 0,
            WindowType window = WindowType.Hann)
        {
            if (input.IsEmpty) return;
            if (output.Length < input.Length)
                throw new ArgumentException("Output span shorter than input.", nameof(output));
            if (fftSize < 256 || (fftSize & (fftSize - 1)) != 0)
                throw new ArgumentException("FFT size must be a power of two >= 256.", nameof(fftSize));
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

            int hop = hopSize > 0 ? hopSize : fftSize / 4;
            var w = WindowFunctions.GenerateProfile(window, fftSize);
            var w2 = new float[fftSize];
            for (int i = 0; i < fftSize; i++) w2[i] = w[i] * w[i];

            // Reflect-pad both ends by fftSize so every output sample sits in
            // the interior of the frame grid — edge samples then get full
            // COLA coverage instead of a truncated window sum.
            int outLen = input.Length;
            int pad = fftSize;
            var padded = new float[outLen + 2 * pad];
            for (int i = 0; i < pad; i++)
            {
                int src = Math.Min(i, outLen - 1);
                padded[pad - 1 - i] = input[src];
                padded[pad + outLen + i] = input[outLen - 1 - Math.Min(i, outLen - 1)];
            }
            input.Slice(0, outLen).CopyTo(padded.AsSpan(pad));
            int padLen = padded.Length;

            var ola = new float[padLen + fftSize];
            var norm = new float[padLen + fftSize];
            var re = new float[fftSize];
            var im = new float[fftSize];

            for (int offset = 0; offset < padLen; offset += hop)
            {
                int avail = Math.Min(fftSize, padLen - offset);
                for (int i = 0; i < fftSize; i++)
                {
                    re[i] = i < avail ? padded[offset + i] * w[i] : 0f;
                    im[i] = 0f;
                }

                FFT.Compute(re, im);
                modifier?.ProcessFrame(re, im, 0, (offset + fftSize * 0.5 - pad) / (double)sampleRate);
                Inverse(re, im);

                for (int i = 0; i < fftSize; i++)
                {
                    int pos = offset + i;
                    if (pos >= ola.Length) break;
                    ola[pos] += re[i] * w[i];
                    norm[pos] += w2[i];
                }
            }

            for (int i = 0; i < outLen; i++)
            {
                int pos = pad + i;
                output[i] = norm[pos] > 1e-8f ? ola[pos] / norm[pos] : ola[pos];
            }
        }

        /// <summary>
        /// Processes interleaved multi-channel audio channel-by-channel.
        /// </summary>
        public static void ProcessInterleaved(
            ReadOnlySpan<float> input,
            Span<float> output,
            int channels,
            ISpectralModifier modifier,
            int sampleRate,
            int fftSize = 2048,
            int hopSize = 0,
            WindowType window = WindowType.Hann)
        {
            if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
            long frames = input.Length / channels;
            if (output.Length < input.Length)
                throw new ArgumentException("Output span shorter than input.", nameof(output));

            // Deinterleave one channel at a time to keep memory bounded.
            var mono = new float[frames];
            var proc = new float[frames];
            var channelMod = new ChannelRoutingModifier(modifier);

            for (int c = 0; c < channels; c++)
            {
                for (long i = 0; i < frames; i++) mono[i] = input[(int)(i * channels + c)];
                channelMod.CurrentChannel = c;
                ProcessChannel(mono, proc, channelMod, sampleRate, fftSize, hopSize, window);
                for (long i = 0; i < frames; i++) output[(int)(i * channels + c)] = proc[i];
            }
        }

        /// <summary>Routes <see cref="ISpectralModifier.ProcessFrame"/> calls with the active channel index.</summary>
        private sealed class ChannelRoutingModifier : ISpectralModifier
        {
            private readonly ISpectralModifier _inner;
            public int CurrentChannel;
            public ChannelRoutingModifier(ISpectralModifier inner) { _inner = inner; }
            public void ProcessFrame(Span<float> re, Span<float> im, int channel, double timeSeconds)
                => _inner.ProcessFrame(re, im, CurrentChannel, timeSeconds);
        }
    }
}
