using System;
using AudioForge.DSP.Analysis;

namespace AudioForge.Mixing;

/// <summary>
/// Frequency-domain MVDR (Minimum Variance Distortionless Response) adaptive
/// beamformer for multi-microphone forensic captures. Computes per-frequency
/// weights that minimise output power subject to unity gain toward the look
/// direction — mathematically steering a "listening cone" at a target source
/// while placing adaptive nulls on interferers, using only the recorded
/// microphone signals (no training data, no neural network).
/// </summary>
/// <remarks>
/// Two passes over the STFT frames: pass 1 accumulates the cross-spectral
/// density matrix R(f) = Σ X X^H per frequency bin; pass 2 recomputes the
/// spectra and applies w(f) = R⁻¹d / (d^H R⁻¹d), where d(f) is the steering
/// vector for a plane wave arriving from the look direction. Diagonal
/// loading stabilises inversion on noisy/ill-conditioned captures.
/// Positions are in metres; the speed of sound defaults to 343 m/s.
/// </remarks>
public static class MvdrBeamformer
{
    private const double SpeedOfSound = 343.0;

    /// <summary>
    /// Beamforms an N-channel interleaved recording toward
    /// <paramref name="lookDirection"/> (unit vector in the mic-array
    /// coordinate frame; e.g. (0,1,0) for broadside of a linear x-array).
    /// </summary>
    /// <param name="input">Interleaved PCM, N channels.</param>
    /// <param name="output">Destination for the mono beam output (≥ input frames).</param>
    /// <param name="channels">Microphone count (2..16).</param>
    /// <param name="micPositions">N×3 microphone positions in metres (x,y,z flattened).</param>
    /// <param name="lookDirection">3-element unit-ish direction vector toward the target.</param>
    /// <param name="sampleRate">Sample rate in Hz.</param>
    /// <param name="fftSize">STFT size (power of two ≥ 512).</param>
    /// <param name="diagonalLoading">Fraction of mean diagonal added to R for stability (e.g. 0.01).</param>
    /// <returns>Diagnostics: mean interferer suppression is not directly
    /// measurable, but returns weight statistics for the report.</returns>
    public static MvdrStats Process(
        ReadOnlySpan<float> input,
        Span<float> output,
        int channels,
        ReadOnlySpan<double> micPositions,
        ReadOnlySpan<double> lookDirection,
        int sampleRate,
        int fftSize = 2048,
        double diagonalLoading = 0.01)
    {
        if (channels < 2 || channels > 16) throw new ArgumentOutOfRangeException(nameof(channels), "MVDR supports 2-16 channels.");
        if (micPositions.Length < channels * 3) throw new ArgumentException("micPositions needs 3 values per channel.", nameof(micPositions));
        if (lookDirection.Length < 3) throw new ArgumentException("lookDirection needs 3 values.", nameof(lookDirection));
        long frames = input.Length / channels;
        if (output.Length < frames) throw new ArgumentException("Output too short.", nameof(output));
        if (fftSize < 512 || (fftSize & (fftSize - 1)) != 0) throw new ArgumentException("fftSize must be a power of two >= 512.");

        int hop = fftSize / 4;
        var w = WindowFunctions.GenerateProfile(WindowType.Hann, fftSize);
        var w2 = new float[fftSize];
        for (int i = 0; i < fftSize; i++) w2[i] = w[i] * w[i];

        // Normalise look direction.
        double lx = lookDirection[0], ly = lookDirection[1], lz = lookDirection[2];
        double lnorm = Math.Sqrt(lx * lx + ly * ly + lz * lz);
        if (lnorm < 1e-9) throw new ArgumentException("lookDirection is zero.", nameof(lookDirection));
        lx /= lnorm; ly /= lnorm; lz /= lnorm;

        // Per-mic propagation delays toward the look direction (seconds).
        var tau = new double[channels];
        for (int m = 0; m < channels; m++)
        {
            double px = micPositions[m * 3], py = micPositions[m * 3 + 1], pz = micPositions[m * 3 + 2];
            tau[m] = (px * lx + py * ly + pz * lz) / SpeedOfSound;
        }

        // Reflect-pad each channel by fftSize.
        int pad = fftSize;
        int padLen = (int)frames + 2 * pad;
        var planar = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            var buf = new float[padLen];
            for (int i = 0; i < pad; i++)
            {
                int srcL = Math.Min(i, (int)frames - 1);
                int srcR = (int)frames - 1 - Math.Min(i, (int)frames - 1);
                buf[pad - 1 - i] = input[srcL * channels + c];
                buf[pad + (int)frames + i] = input[srcR * channels + c];
            }
            for (int i = 0; i < (int)frames; i++)
                buf[pad + i] = input[i * channels + c];
            planar[c] = buf;
        }

        int bins = fftSize;
        // Cross-spectral density accumulation: Rre/Rim[bin][m][n]
        var rre = new double[bins * channels * channels];
        var rim = new double[bins * channels * channels];
        var frameRe = new float[channels][];
        var frameIm = new float[channels][];
        for (int c = 0; c < channels; c++) { frameRe[c] = new float[bins]; frameIm[c] = new float[bins]; }

        int nFrames = 0;
        // ---- Pass 1: accumulate R(f) ----
        for (int offset = 0; offset < padLen; offset += hop)
               {
            ComputeFrameSpectra(planar, channels, offset, padLen, w, fftSize, frameRe, frameIm);
            for (int b = 0; b < bins; b++)
            {
                int rb = b * channels * channels;
                for (int m = 0; m < channels; m++)
                {
                    double xr = frameRe[m][b], xi = frameIm[m][b];
                    for (int n = 0; n < channels; n++)
                    {
                        // X_m · conj(X_n)
                        rre[rb + m * channels + n] += xr * frameRe[n][b] + xi * frameIm[n][b];
                        rim[rb + m * channels + n] += xi * frameRe[n][b] - xr * frameIm[n][b];
                    }
                }
            }
            nFrames++;
        }

        if (nFrames == 0) return new MvdrStats();
        double invFrames = 1.0 / nFrames;

        // ---- Solve weights per bin: w = R⁻¹d / (d^H R⁻¹d) ----
        // Stored as wre/wim[bin][m]; output uses conj(w)·X convention.
        var wre = new double[bins * channels];
        var wim = new double[bins * channels];
        var dre = new double[channels];
        var dim = new double[channels];
        var rr = new double[channels * channels];
        var ri = new double[channels * channels];
        var dr = new double[channels];   // R⁻¹d real
        var di = new double[channels];
        var invRe = new double[channels * channels];
        var invIm = new double[channels * channels];

        double meanWeightMag = 0;
        for (int b = 0; b < bins; b++)
        {
            // Signed frequency of this bin.
            int fb = b <= bins / 2 ? b : b - bins;
            double freq = fb * (double)sampleRate / fftSize;

            // Steering vector d_m = exp(-j2πf·τ_m).
            for (int m = 0; m < channels; m++)
            {
                double ph = -2.0 * Math.PI * freq * tau[m];
                dre[m] = Math.Cos(ph);
                dim[m] = Math.Sin(ph);
            }

            // Load R (scaled) + diagonal loading.
            double diagMean = 0;
            int rb = b * channels * channels;
            for (int m = 0; m < channels; m++) diagMean += rre[rb + m * channels + m];
            diagMean = diagMean / channels * invFrames;
            double load = Math.Max(diagMean * diagonalLoading, 1e-12);

            for (int m = 0; m < channels; m++)
                for (int n = 0; n < channels; n++)
                {
                    int idx = m * channels + n;
                    rr[idx] = rre[rb + idx] * invFrames;
                    ri[idx] = rim[rb + idx] * invFrames;
                }
            for (int m = 0; m < channels; m++) rr[m * channels + m] += load;

            if (!TryInvertComplex(rr, ri, channels, invRe, invIm)) continue;

            // v = R⁻¹ d
            for (int m = 0; m < channels; m++)
            {
                double sr = 0, si = 0;
                for (int n = 0; n < channels; n++)
                {
                    int idx = m * channels + n;
                    // (invRe + j invIm)·(dre + j dim)
                    sr += invRe[idx] * dre[n] - invIm[idx] * dim[n];
                    si += invRe[idx] * dim[n] + invIm[idx] * dre[n];
                }
                dr[m] = sr; di[m] = si;
            }

            // denom = d^H v = Σ conj(d_m)·v_m (should be ~real positive)
            double dnr = 0, dni = 0;
            for (int m = 0; m < channels; m++)
            {
                dnr += dre[m] * dr[m] + dim[m] * di[m];
                dni += dre[m] * di[m] - dim[m] * dr[m];
            }
            double dn2 = dnr * dnr + dni * dni;
            if (dn2 < 1e-18) continue;

            // w = v / (d^H v); store conj(w) so Y = Σ stored·X directly? We
            // store w and apply conj at use-site — store conj(w) here for Y=ΣcX.
            for (int m = 0; m < channels; m++)
            {
                // w_m = v_m / (dnr + j dni)
                double wr = (dr[m] * dnr + di[m] * dni) / dn2;
                double wi = (di[m] * dnr - dr[m] * dni) / dn2;
                // conj(w) for Y = Σ conj(w_m) X_m
                wre[b * channels + m] = wr;
                wim[b * channels + m] = -wi;
                meanWeightMag += Math.Sqrt(wr * wr + wi * wi);
            }
        }

        // ---- Pass 2: apply weights, IFFT, OLA ----
        var ola = new double[padLen + fftSize];
        var norm = new double[padLen + fftSize];
        var yre = new float[bins];
        var yim = new float[bins];
        var tRe = new float[bins];
        var tIm = new float[bins];

        for (int offset = 0; offset < padLen; offset += hop)
        {
            ComputeFrameSpectra(planar, channels, offset, padLen, w, fftSize, frameRe, frameIm);

            for (int b = 0; b < bins; b++)
            {
                double yr = 0, yi = 0;
                int wb = b * channels;
                for (int m = 0; m < channels; m++)
                {
                    // conj(w)·X = (wre - j wim)(xr + j xi)
                    yr += wre[wb + m] * frameRe[m][b] + wim[wb + m] * frameIm[m][b];
                    yi += wre[wb + m] * frameIm[m][b] - wim[wb + m] * frameRe[m][b];
                }
                yre[b] = (float)yr;
                yim[b] = (float)yi;
            }

            // IFFT → windowed OLA (reuse FFT.Conjugate trick via Stft.Inverse).
            Array.Copy(yre, tRe, bins);
            Array.Copy(yim, tIm, bins);
            Stft.Inverse(tRe, tIm);

            for (int i = 0; i < fftSize; i++)
            {
                int pos = offset + i;
                if (pos >= ola.Length) break;
                ola[pos] += tRe[i] * w[i];
                norm[pos] += w2[i];
            }
        }

        for (int i = 0; i < (int)frames; i++)
        {
            int pos = pad + i;
            output[i] = (float)(norm[pos] > 1e-8 ? ola[pos] / norm[pos] : ola[pos]);
        }

        return new MvdrStats
        {
            Channels = channels,
            FftSize = fftSize,
            Frames = nFrames,
            MeanWeightMagnitude = bins * channels > 0 ? meanWeightMag / (bins * channels) : 0,
        };
    }

    /// <summary>Computes windowed FFT spectra for all channels at one frame offset.</summary>
    private static void ComputeFrameSpectra(
        float[][] planar, int channels, int offset, int padLen,
        float[] window, int fftSize, float[][] reOut, float[][] imOut)
    {
        int avail = Math.Min(fftSize, padLen - offset);
        for (int c = 0; c < channels; c++)
        {
            var src = planar[c];
            var re = reOut[c];
            var im = imOut[c];
            for (int i = 0; i < fftSize; i++)
            {
                re[i] = i < avail ? src[offset + i] * window[i] : 0f;
                im[i] = 0f;
            }
            FFT.Compute(re, im);
        }
    }

    /// <summary>In-place complex matrix inverse via Gauss-Jordan with partial pivoting.</summary>
    private static bool TryInvertComplex(double[] re, double[] im, int n, double[] invRe, double[] invIm)
    {
        // Augment [A | I]
        var ar = new double[n * 2 * n];
        var ai = new double[n * 2 * n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                ar[i * 2 * n + j] = re[i * n + j];
                ai[i * 2 * n + j] = im[i * n + j];
                ar[i * 2 * n + n + j] = i == j ? 1 : 0;
            }

        for (int col = 0; col < n; col++)
        {
            // Partial pivot on magnitude.
            int piv = col;
            double best = -1;
            for (int r = col; r < n; r++)
            {
                double mag = ar[r * 2 * n + col] * ar[r * 2 * n + col] + ai[r * 2 * n + col] * ai[r * 2 * n + col];
                if (mag > best) { best = mag; piv = r; }
            }
            if (best < 1e-24) return false;
            if (piv != col)
                for (int j = 0; j < 2 * n; j++)
                {
                    (ar[col * 2 * n + j], ar[piv * 2 * n + j]) = (ar[piv * 2 * n + j], ar[col * 2 * n + j]);
                    (ai[col * 2 * n + j], ai[piv * 2 * n + j]) = (ai[piv * 2 * n + j], ai[col * 2 * n + j]);
                }

            // Normalise pivot row.
            double pr = ar[col * 2 * n + col], pi = ai[col * 2 * n + col];
            double pm = pr * pr + pi * pi;
            for (int j = 0; j < 2 * n; j++)
            {
                double vr = ar[col * 2 * n + j], vi = ai[col * 2 * n + j];
                ar[col * 2 * n + j] = (vr * pr + vi * pi) / pm;
                ai[col * 2 * n + j] = (vi * pr - vr * pi) / pm;
            }

            // Eliminate column from other rows.
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double er = ar[r * 2 * n + col], ei = ai[r * 2 * n + col];
                if (er == 0 && ei == 0) continue;
                for (int j = 0; j < 2 * n; j++)
                {
                    double arj = ar[col * 2 * n + j], aij = ai[col * 2 * n + j];
                    // row_r -= e · row_col  (complex)
                    ar[r * 2 * n + j] -= er * arj - ei * aij;
                    ai[r * 2 * n + j] -= er * aij + ei * arj;
                }
            }
        }

        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                invRe[i * n + j] = ar[i * 2 * n + n + j];
                invIm[i * n + j] = ai[i * 2 * n + n + j];
            }
        return true;
    }
}

/// <summary>Diagnostics returned by <see cref="MvdrBeamformer.Process"/>.</summary>
public sealed class MvdrStats
{
    public int Channels { get; init; }
    public int FftSize { get; init; }
    public int Frames { get; init; }
    /// <summary>Mean |w| across all bins and channels — large values indicate
    /// aggressive nulling (possible signal cancellation); ~1/channels is typical.</summary>
    public double MeanWeightMagnitude { get; init; }
}
