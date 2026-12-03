using System;

namespace AudioForge.DSP.Analysis
{
    /// <summary>
    /// Single-channel Weighted Prediction Error (WPE) dereverberation —
    /// the deterministic, training-free algorithm that strips late room
    /// reflections from a single microphone recording. For each STFT
    /// frequency bin, the current frame is predicted from a window of past
    /// frames (the "late" reverberation field); subtracting that prediction
    /// suppresses the diffuse tail while leaving the direct sound largely
    /// intact.
    /// </summary>
    /// <remarks>
    /// This is the single-channel variant of Nakatani's multichannel WPE,
    /// reduced to per-channel linear prediction — appropriate for the common
    /// forensic case of one microphone. Fully deterministic and CPU-only.
    /// </remarks>
    public static class WpeDereverb
    {
        /// <summary>
        /// Dereverberates one channel of audio.
        /// </summary>
        /// <param name="input">Mono samples.</param>
        /// <param name="output">Destination, at least input.Length.</param>
        /// <param name="sampleRate">Sample rate in Hz.</param>
        /// <param name="fftSize">STFT size (power of two ≥ 512).</param>
        /// <param name="hopSize">Frame hop; 0 = fftSize/4.</param>
        /// <param name="firstTap">First prediction lag in frames (skip the
        /// direct-sound region; ~2-3 frames typical).</param>
        /// <param name="lastTap">Last prediction lag in frames (~10-20 typical).</param>
        /// <param name="iterations">WPE refinement passes (1 = plain
        /// linear-prediction dereverb; 2-3 = weighted iterations).</param>
        public static void ProcessChannel(
            ReadOnlySpan<float> input,
            Span<float> output,
            int sampleRate,
            int fftSize = 2048,
            int hopSize = 0,
            int firstTap = 3,
            int lastTap = 15,
            int iterations = 1)
        {
            if (input.IsEmpty) return;
            if (output.Length < input.Length)
                throw new ArgumentException("Output span shorter than input.", nameof(output));
            if (fftSize < 512 || (fftSize & (fftSize - 1)) != 0)
                throw new ArgumentException("fftSize must be a power of two >= 512.", nameof(fftSize));
            if (lastTap <= firstTap) throw new ArgumentException("lastTap must exceed firstTap.");

            int hop = hopSize > 0 ? hopSize : fftSize / 4;
            int taps = lastTap - firstTap + 1;
            var window = WindowFunctions.GenerateProfile(WindowType.Hann, fftSize);

            // Reflect-pad by fftSize on both ends (same scheme as Stft).
            int outLen = input.Length;
            int pad = fftSize;
            int padLen = outLen + 2 * pad;
            var padded = new float[padLen];
            for (int i = 0; i < pad; i++)
            {
                int srcL = Math.Min(i, outLen - 1);
                int srcR = outLen - 1 - Math.Min(i, outLen - 1);
                padded[pad - 1 - i] = input[srcL];
                padded[pad + outLen + i] = input[srcR];
            }
            input.CopyTo(padded.AsSpan(pad));

            // ---- STFT: store complex spectra for all frames ----
            int frameCount = (padLen + hop - 1) / hop;
            int bins = fftSize / 2 + 1; // one-sided; we process 0..N/2 and mirror via Hermitian
            var specRe = new float[frameCount][];
            var specIm = new float[frameCount][];
            var re = new float[fftSize];
            var im = new float[fftSize];
            for (int f = 0; f < frameCount; f++)
            {
                specRe[f] = new float[fftSize];
                specIm[f] = new float[fftSize];
            }
            for (int f = 0; f < frameCount; f++)
            {
                int offset = f * hop;
                int avail = Math.Min(fftSize, padLen - offset);
                for (int i = 0; i < fftSize; i++)
                {
                    re[i] = i < avail ? padded[offset + i] * window[i] : 0f;
                    im[i] = 0f;
                }
                FFT.Compute(re, im);
                Array.Copy(re, specRe[f], fftSize);
                Array.Copy(im, specIm[f], fftSize);
            }

            // ---- Per-bin linear prediction of the late field ----
            // Work on all fftSize bins (upper half mirrors automatically if we
            // predict each bin independently — Hermitian symmetry is preserved
            // because X[N-b] = conj(X[b]) and real coefficients g keep it so;
            // we solve with complex g anyway and process every bin).
            var gRe = new double[taps];
            var gIm = new double[taps];
            var accRe = new double[taps * taps];
            var accIm = new double[taps * taps];
            var rhsRe = new double[taps];
            var rhsIm = new double[taps];
            var origRe = new double[frameCount];
            var origIm = new double[frameCount];

            // Desired-signal power per frame, per bin — refined each iteration.
            var dPow = new double[frameCount];

            for (int b = 0; b < fftSize; b++)
            {
                int t0 = lastTap;
                int t1 = frameCount - 1;
                if (t1 - t0 < taps + 2) continue;

                // Snapshot the bin's original series (predictor must read
                // unmodified past frames — otherwise subtraction becomes an
                // IIR recursion that can diverge).
                for (int t = 0; t < frameCount; t++)
                {
                    origRe[t] = specRe[t][b];
                    origIm[t] = specIm[t][b];
                    dPow[t] = origRe[t] * origRe[t] + origIm[t] * origIm[t];
                }

                double meanPow = 0;
                for (int t = t0; t <= t1; t++) meanPow += dPow[t];
                meanPow /= Math.Max(1, t1 - t0 + 1);
                double eps = Math.Max(meanPow * 1e-3, 1e-12);

                bool solved = false;
                for (int iter = 0; iter < Math.Max(1, iterations); iter++)
                {
                    Array.Clear(accRe); Array.Clear(accIm);
                    Array.Clear(rhsRe); Array.Clear(rhsIm);

                    for (int t = t0; t <= t1; t++)
                    {
                        double wt = 1.0 / (dPow[t] + eps);
                        double xr = origRe[t], xi = origIm[t];
                        for (int i = 0; i < taps; i++)
                        {
                            int li = firstTap + i;
                            double pr = origRe[t - li], pi = origIm[t - li];
                            rhsRe[i] += wt * (xr * pr + xi * pi);
                            rhsIm[i] += wt * (xi * pr - xr * pi);
                        }
                        for (int i = 0; i < taps; i++)
                        {
                            int li = firstTap + i;
                            double ar = origRe[t - li], ai = origIm[t - li];
                            for (int j = 0; j <= i; j++)
                            {
                                int lj = firstTap + j;
                                double br = origRe[t - lj], bi = origIm[t - lj];
                                accRe[i * taps + j] += wt * (ar * br + ai * bi);
                                accIm[i * taps + j] += wt * (ar * bi - ai * br);
                            }
                        }
                    }
                    for (int i = 0; i < taps; i++)
                        for (int j = i + 1; j < taps; j++)
                        {
                            accRe[i * taps + j] = accRe[j * taps + i];
                            accIm[i * taps + j] = -accIm[j * taps + i];
                        }

                    double trace = 0;
                    for (int i = 0; i < taps; i++) trace += accRe[i * taps + i];
                    double reg = Math.Max(trace / taps * 1e-3, 1e-9);
                    for (int i = 0; i < taps; i++) accRe[i * taps + i] += reg;

                    if (!SolveComplex(accRe, accIm, rhsRe, rhsIm, taps, gRe, gIm)) break;
                    bool bad = false;
                    for (int i = 0; i < taps; i++)
                        if (!double.IsFinite(gRe[i]) || !double.IsFinite(gIm[i]) ||
                            gRe[i] * gRe[i] + gIm[i] * gIm[i] > 1e6) { bad = true; break; }
                    if (bad) break;
                    solved = true;

                    // Update desired-power estimate: s_t = x_t − Σ g_i x_{t−li}.
                    for (int t = t0; t <= t1; t++)
                    {
                        double pr = 0, pi = 0;
                        for (int i = 0; i < taps; i++)
                        {
                            int li = firstTap + i;
                            double hr = origRe[t - li], hi = origIm[t - li];
                            pr += gRe[i] * hr - gIm[i] * hi;
                            pi += gRe[i] * hi + gIm[i] * hr;
                        }
                        double sr = origRe[t] - pr, si = origIm[t] - pi;
                        dPow[t] = sr * sr + si * si;
                    }
                }
                if (!solved) continue;

                // Final dereverberated spectrum for this bin.
                for (int t = t0; t <= t1; t++)
                {
                    double pr = 0, pi = 0;
                    for (int i = 0; i < taps; i++)
                    {
                        int li = firstTap + i;
                        double hr = origRe[t - li], hi = origIm[t - li];
                        pr += gRe[i] * hr - gIm[i] * hi;
                        pi += gRe[i] * hi + gIm[i] * hr;
                    }
                    specRe[t][b] = (float)(origRe[t] - pr);
                    specIm[t][b] = (float)(origIm[t] - pi);
                }
            }

            // ---- ISTFT + OLA ----
            var ola = new double[padLen + fftSize];
            var norm = new double[padLen + fftSize];
            var or_ = new float[fftSize];
            var oi = new float[fftSize];
            for (int f = 0; f < frameCount; f++)
            {
                Array.Copy(specRe[f], or_, fftSize);
                Array.Copy(specIm[f], oi, fftSize);
                Stft.Inverse(or_, oi);
                int offset = f * hop;
                for (int i = 0; i < fftSize; i++)
                {
                    int pos = offset + i;
                    if (pos >= ola.Length) break;
                    ola[pos] += or_[i] * window[i];
                    norm[pos] += window[i] * window[i];
                }
            }
            for (int i = 0; i < outLen; i++)
            {
                int pos = pad + i;
                output[i] = (float)(norm[pos] > 1e-8 ? ola[pos] / norm[pos] : ola[pos]);
            }
        }

        /// <summary>Processes interleaved multi-channel audio per channel.</summary>
        public static void ProcessInterleaved(
            ReadOnlySpan<float> input, Span<float> output, int channels,
            int sampleRate, int fftSize = 2048, int hopSize = 0,
            int firstTap = 3, int lastTap = 15, int iterations = 1)
        {
            if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
            long frames = input.Length / channels;
            var mono = new float[frames];
            var proc = new float[frames];
            for (int c = 0; c < channels; c++)
            {
                for (long i = 0; i < frames; i++) mono[i] = input[(int)(i * channels + c)];
                ProcessChannel(mono, proc, sampleRate, fftSize, hopSize, firstTap, lastTap, iterations);
                for (long i = 0; i < frames; i++) output[(int)(i * channels + c)] = proc[i];
            }
        }

        /// <summary>Solve A·g = rhs for complex A (taps×taps), Gauss-Jordan.</summary>
        private static bool SolveComplex(double[] ar, double[] ai, double[] br, double[] bi,
            int n, double[] gr, double[] gi)
        {
            // Augment [A | b]
            int w = n + 1;
            var mRe = new double[n * w];
            var mIm = new double[n * w];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) { mRe[i * w + j] = ar[i * n + j]; mIm[i * w + j] = ai[i * n + j]; }
                mRe[i * w + n] = br[i]; mIm[i * w + n] = bi[i];
            }
            for (int col = 0; col < n; col++)
            {
                int piv = col; double best = -1;
                for (int r = col; r < n; r++)
                {
                    double mag = mRe[r * w + col] * mRe[r * w + col] + mIm[r * w + col] * mIm[r * w + col];
                    if (mag > best) { best = mag; piv = r; }
                }
                if (best < 1e-24) return false;
                if (piv != col)
                    for (int j = 0; j < w; j++)
                    {
                        (mRe[col * w + j], mRe[piv * w + j]) = (mRe[piv * w + j], mRe[col * w + j]);
                        (mIm[col * w + j], mIm[piv * w + j]) = (mIm[piv * w + j], mIm[col * w + j]);
                    }
                double pr = mRe[col * w + col], pi = mIm[col * w + col];
                double pm = pr * pr + pi * pi;
                for (int j = 0; j < w; j++)
                {
                    double vr = mRe[col * w + j], vi = mIm[col * w + j];
                    mRe[col * w + j] = (vr * pr + vi * pi) / pm;
                    mIm[col * w + j] = (vi * pr - vr * pi) / pm;
                }
                for (int r = 0; r < n; r++)
                {
                    if (r == col) continue;
                    double er = mRe[r * w + col], ei = mIm[r * w + col];
                    if (er == 0 && ei == 0) continue;
                    for (int j = 0; j < w; j++)
                    {
                        double arj = mRe[col * w + j], aij = mIm[col * w + j];
                        mRe[r * w + j] -= er * arj - ei * aij;
                        mIm[r * w + j] -= er * aij + ei * arj;
                    }
                }
            }
            for (int i = 0; i < n; i++) { gr[i] = mRe[i * w + n]; gi[i] = mIm[i * w + n]; }
            return true;
        }
    }
}
