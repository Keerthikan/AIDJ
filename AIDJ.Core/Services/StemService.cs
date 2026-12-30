using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ManagedBass;

namespace AIDJ.Core.Services
{
    /// <summary>
    /// On-demand 2-stem (Instrumental + Vocals) separator powered by UVR MDX-Net (Kim_Vocal_2.onnx).
    /// Separates only the needed transition window (~15-25s) and caches the resulting WAV stems on disk
    /// so CPU inference takes only a few seconds per transition and is instant on subsequent runs.
    /// </summary>
    public static class StemService
    {
        public readonly struct StemPair
        {
            public string InstrumentalWavPath { get; init; }
            public string VocalsWavPath { get; init; }
            public bool IsAvailable => !string.IsNullOrEmpty(InstrumentalWavPath)
                                       && !string.IsNullOrEmpty(VocalsWavPath)
                                       && File.Exists(InstrumentalWavPath)
                                       && File.Exists(VocalsWavPath);
        }

        private static string FindRepoRoot()
        {
            string[] starts = { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
            foreach (var start in starts)
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "AIDJ.sln")))
                        return dir.FullName;
                    dir = dir.Parent;
                }
            }
            return Directory.GetCurrentDirectory();
        }

        public static bool IsConfigured(out string pythonPath, out string scriptPath, out string modelPath)
        {
            string root = FindRepoRoot();
            pythonPath = Path.Combine(root, ".venv", "bin", "python");
            if (!File.Exists(pythonPath))
                pythonPath = Path.Combine(root, ".venv", "Scripts", "python.exe");

            scriptPath = Path.Combine(root, "AIDJ", "Scripts", "separate_stems.py");
            modelPath = Path.Combine(root, "AIDJ", "Models", "stems", "Kim_Vocal_2.onnx");

            return File.Exists(pythonPath) && File.Exists(scriptPath) && File.Exists(modelPath);
        }

        /// <summary>
        /// Extracts [startSec .. startSec + durationSec] from trackPath via ManagedBass and separates it into
        /// cached Instrumental + Vocals WAV files. Returns an empty StemPair if ONNX tooling is not installed.
        /// </summary>
        public static StemPair GetOrCreateWindowStems(string trackPath, double startSec, double durationSec)
        {
            if (string.IsNullOrEmpty(trackPath) || !File.Exists(trackPath) || durationSec <= 0.5)
                return default;

            if (!IsConfigured(out string pythonPath, out string scriptPath, out string modelPath))
                return default;

            string root = FindRepoRoot();
            string cacheDir = Path.Combine(root, "AIDJ", "MusicLibrary", "Stems");
            Directory.CreateDirectory(cacheDir);

            string cacheKey = ComputeCacheKey(trackPath, startSec, durationSec);
            string instPath = Path.Combine(cacheDir, $"{cacheKey}_inst.wav");
            string vocPath = Path.Combine(cacheDir, $"{cacheKey}_voc.wav");

            if (File.Exists(instPath) && File.Exists(vocPath))
            {
                return new StemPair { InstrumentalWavPath = instPath, VocalsWavPath = vocPath };
            }

            string tempMixPath = Path.Combine(cacheDir, $"{cacheKey}_mix.wav");
            try
            {
                if (!ExportAudioWindowToWav(trackPath, startSec, durationSec, tempMixPath))
                    return default;

                var psi = new ProcessStartInfo
                {
                    FileName = pythonPath,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add(scriptPath);
                psi.ArgumentList.Add(modelPath);
                psi.ArgumentList.Add(tempMixPath);
                psi.ArgumentList.Add(instPath);
                psi.ArgumentList.Add(vocPath);

                using var proc = Process.Start(psi);
                if (proc == null) return default;

                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(120_000);

                if (proc.ExitCode != 0 || !File.Exists(instPath) || !File.Exists(vocPath))
                {
                    Console.WriteLine($"  [StemService] Separation failed (exit {proc.ExitCode}): {stderr}");
                    return default;
                }

                return new StemPair { InstrumentalWavPath = instPath, VocalsWavPath = vocPath };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [StemService] Error: {ex.Message}");
                return default;
            }
            finally
            {
                if (File.Exists(tempMixPath))
                {
                    try { File.Delete(tempMixPath); } catch { }
                }
            }
        }

        private static string ComputeCacheKey(string trackPath, double startSec, double durationSec)
        {
            string raw = $"{Path.GetFileName(trackPath)}|{startSec:F2}|{durationSec:F2}|kim_vocal_2";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            string hex = Convert.ToHexString(hash).Substring(0, 12).ToLowerInvariant();
            return hex;
        }

        /// <summary>
        /// Reads the isolated vocals.wav stem and finds the nearest genuine vocal pause (low RMS valley)
        /// around targetSec (within [targetSec - searchBackSec .. targetSec + searchForwardSec])
        /// so vocal stem muting never chops a singer mid-word, even if LRCLIB timestamps drift slightly.
        /// </summary>
        public static double FindNearestVocalPauseSeconds(
            string vocalsWavPath,
            double targetSec,
            double searchBackSec = 0.8,
            double searchForwardSec = 1.4)
        {
            if (string.IsNullOrEmpty(vocalsWavPath) || !File.Exists(vocalsWavPath))
                return targetSec;

            try
            {
                byte[] bytes = File.ReadAllBytes(vocalsWavPath);
                if (bytes.Length <= 44) return targetSec;

                int sampleRate = BitConverter.ToInt32(bytes, 24);
                int channels = BitConverter.ToInt16(bytes, 22);
                int bits = BitConverter.ToInt16(bytes, 34);
                if (sampleRate <= 0 || channels <= 0 || bits != 16) return targetSec;

                int dataOffset = 44;
                int bytesPerFrame = channels * 2;
                int totalFrames = (bytes.Length - dataOffset) / bytesPerFrame;
                if (totalFrames <= 0) return targetSec;

                // Compute 25ms RMS envelope of the isolated vocal stem
                int winFrames = Math.Max(1, (int)(sampleRate * 0.025));
                int numBins = totalFrames / winFrames;
                if (numBins < 4) return targetSec;

                double[] rms = new double[numBins];
                double maxRms = 0.0;
                for (int b = 0; b < numBins; b++)
                {
                    double sumSq = 0.0;
                    int fStart = b * winFrames;
                    for (int f = 0; f < winFrames; f++)
                    {
                        int off = dataOffset + (fStart + f) * bytesPerFrame;
                        short sL = BitConverter.ToInt16(bytes, off);
                        double v = sL / 32768.0;
                        if (channels >= 2)
                        {
                            short sR = BitConverter.ToInt16(bytes, off + 2);
                            v = 0.5 * (v + sR / 32768.0);
                        }
                        sumSq += v * v;
                    }
                    rms[b] = Math.Sqrt(sumSq / winFrames);
                    if (rms[b] > maxRms) maxRms = rms[b];
                }

                if (maxRms < 1e-4) return targetSec;

                double quietThreshold = maxRms * 0.14;
                double binSec = (double)winFrames / sampleRate;

                int targetBin = Math.Clamp((int)Math.Round(targetSec / binSec), 0, numBins - 1);
                // If targetBin is already inside a quiet vocal pause, keep it!
                if (rms[targetBin] <= quietThreshold)
                    return targetSec;

                int minBin = Math.Max(0, (int)Math.Floor((targetSec - searchBackSec) / binSec));
                int maxBin = Math.Min(numBins - 1, (int)Math.Ceiling((targetSec + searchForwardSec) / binSec));

                // Prefer the earliest genuine pause AFTER targetSec (finish the current word!),
                // otherwise pick the quietest valley in the search window.
                for (int b = targetBin; b <= maxBin; b++)
                {
                    if (rms[b] <= quietThreshold)
                        return b * binSec;
                }

                int bestBin = targetBin;
                double bestScore = double.MaxValue;
                for (int b = minBin; b <= maxBin; b++)
                {
                    double distPenalty = Math.Abs(b - targetBin) * binSec * 0.04 * maxRms;
                    double score = rms[b] + distPenalty;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestBin = b;
                    }
                }

                return bestBin * binSec;
            }
            catch
            {
                return targetSec;
            }
        }

        /// <summary>
        /// Cross-correlates the actual ONNX isolated vocal RMS envelope against LRCLIB lyric intervals
        /// across [-maxShiftSec .. +maxShiftSec] in 50ms steps to measure the exact audio offset in milliseconds.
        /// Works on singing, reverb, and any language (including Kikuyu) where Whisper word-matching fails.
        /// </summary>
        public static bool TryEstimateOffsetFromVocalEnvelope(
            string vocalsWavPath,
            double windowStartSec,
            System.Collections.Generic.List<LyricLine> lrcLines,
            out double bestOffsetSec,
            out double confidence,
            double maxShiftSec = 3.5)
        {
            bestOffsetSec = 0.0;
            confidence = 0.0;
            if (string.IsNullOrEmpty(vocalsWavPath) || !File.Exists(vocalsWavPath) || lrcLines == null || lrcLines.Count < 3)
                return false;

            try
            {
                byte[] bytes = File.ReadAllBytes(vocalsWavPath);
                if (bytes.Length <= 44) return false;

                int sampleRate = BitConverter.ToInt32(bytes, 24);
                int channels = BitConverter.ToInt16(bytes, 22);
                int bits = BitConverter.ToInt16(bytes, 34);
                if (sampleRate <= 0 || channels <= 0 || bits != 16) return false;

                int dataOffset = 44;
                int bytesPerFrame = channels * 2;
                int totalFrames = (bytes.Length - dataOffset) / bytesPerFrame;
                int winFrames = Math.Max(1, (int)(sampleRate * 0.05)); // 50ms bins
                int nBins = totalFrames / winFrames;
                if (nBins < 40) return false;

                double[] rms = new double[nBins];
                double maxRms = 0.0;
                for (int b = 0; b < nBins; b++)
                {
                    double sumSq = 0.0;
                    int fStart = b * winFrames;
                    for (int f = 0; f < winFrames; f++)
                    {
                        int off = dataOffset + (fStart + f) * bytesPerFrame;
                        double v = BitConverter.ToInt16(bytes, off) / 32768.0;
                        if (channels >= 2)
                            v = 0.5 * (v + BitConverter.ToInt16(bytes, off + 2) / 32768.0);
                        sumSq += v * v;
                    }
                    rms[b] = Math.Sqrt(sumSq / winFrames);
                    if (rms[b] > maxRms) maxRms = rms[b];
                }

                if (maxRms < 1e-4) return false;

                // Convert RMS into centered binary vocal activity (-1 = quiet, +1 = singing)
                double thresh = maxRms * 0.14;
                double[] vocAct = new double[nBins];
                int activeCount = 0;
                for (int b = 0; b < nBins; b++)
                {
                    bool active = rms[b] >= thresh;
                    vocAct[b] = active ? 1.0 : -1.0;
                    if (active) activeCount++;
                }
                // Need both vocal and non-vocal bins in the window to correlate meaningfully
                if (activeCount < nBins * 0.08 || activeCount > nBins * 0.94)
                    return false;

                double binSec = (double)winFrames / sampleRate;
                double bestScore = double.NegativeInfinity;
                double zeroScore = 0.0;
                double bestShift = 0.0;

                for (double shift = -maxShiftSec; shift <= maxShiftSec; shift += 0.05)
                {
                    double score = 0.0;
                    for (int b = 0; b < nBins; b++)
                    {
                        double tAudio = windowStartSec + b * binSec;
                        // Under this shift, LRC line [Start, End] occurs at [Start + shift, End + shift]
                        double tLrc = tAudio - shift;
                        bool lrcActive = false;
                        for (int i = 0; i < lrcLines.Count; i++)
                        {
                            if (tLrc >= lrcLines[i].Start && tLrc <= lrcLines[i].End)
                            {
                                lrcActive = true;
                                break;
                            }
                        }
                        score += vocAct[b] * (lrcActive ? 1.0 : -1.0);
                    }

                    // Strong prior favoring small shifts so periodic 4-bar/8-bar vocal phrases never cause false jumps
                    double penalized = (score / nBins) - Math.Abs(shift) * 0.03;
                    if (Math.Abs(shift) < 0.025) zeroScore = score / nBins;
                    if (penalized > bestScore)
                    {
                        bestScore = penalized;
                        bestShift = shift;
                    }
                }

                confidence = bestScore;
                if (bestScore < 0.15) return false;

                // Only apply a non-zero shift if it meaningfully beats 0.0s (+0.08 margin); otherwise keep 0.0s verified!
                if (Math.Abs(bestShift) < 0.25 || (bestScore - zeroScore) < 0.08)
                {
                    bestOffsetSec = 0.0;
                }
                else
                {
                    bestOffsetSec = Math.Round(bestShift, 2);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ExportAudioWindowToWav(string trackPath, double startSec, double durationSec, string outWavPath)
        {
            const int targetRate = 44100;
            const int targetCh = 2;

            int src = Bass.CreateStream(trackPath, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (src == 0) return false;

            try
            {
                Bass.ChannelGetInfo(src, out var info);
                int srcRate = info.Frequency > 0 ? info.Frequency : targetRate;
                int srcCh = Math.Max(1, info.Channels);

                if (startSec > 0)
                    Bass.ChannelSetPosition(src, Bass.ChannelSeconds2Bytes(src, startSec));

                int totalOutFrames = (int)Math.Ceiling(durationSec * targetRate);
                int chunkOutFrames = 4410; // 100ms chunks

                using var pcmStream = new MemoryStream(totalOutFrames * targetCh * 2);
                using var bw = new BinaryWriter(pcmStream);

                int remaining = totalOutFrames;
                while (remaining > 0)
                {
                    int outFrames = Math.Min(chunkOutFrames, remaining);
                    int srcFrames = Math.Max(1, (int)Math.Round(outFrames * ((double)srcRate / targetRate)));
                    float[] raw = new float[srcFrames * srcCh];
                    int bytesRead = Bass.ChannelGetData(src, raw, (raw.Length * sizeof(float)) | (int)DataFlags.Float);

                    int framesRead = bytesRead > 0 ? (bytesRead / sizeof(float)) / srcCh : 0;
                    double ratio = (double)srcRate / targetRate;

                    for (int f = 0; f < outFrames; f++)
                    {
                        float left = 0f, right = 0f;
                        if (framesRead > 0)
                        {
                            int idx = Math.Min(framesRead - 1, (int)(f * ratio));
                            left = raw[idx * srcCh];
                            right = srcCh >= 2 ? raw[idx * srcCh + 1] : left;
                        }
                        bw.Write((short)(Math.Clamp(left, -1f, 1f) * 32767f));
                        bw.Write((short)(Math.Clamp(right, -1f, 1f) * 32767f));
                    }

                    remaining -= outFrames;
                }

                byte[] pcmBytes = pcmStream.ToArray();
                WriteWav(outWavPath, pcmBytes, targetRate, targetCh, 16);
                return true;
            }
            finally
            {
                Bass.StreamFree(src);
            }
        }

        private static void WriteWav(string path, byte[] pcmData, int sampleRate, int channels, int bitsPerSample)
        {
            using var fs = File.Create(path);
            using var bw = new BinaryWriter(fs);
            int byteRate = sampleRate * channels * (bitsPerSample / 8);
            short blockAlign = (short)(channels * (bitsPerSample / 8));
            bw.Write(new[] { 'R', 'I', 'F', 'F' });
            bw.Write(36 + pcmData.Length);
            bw.Write(new[] { 'W', 'A', 'V', 'E' });
            bw.Write(new[] { 'f', 'm', 't', ' ' });
            bw.Write(16);
            bw.Write((short)1);
            bw.Write((short)channels);
            bw.Write(sampleRate);
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write((short)bitsPerSample);
            bw.Write(new[] { 'd', 'a', 't', 'a' });
            bw.Write(pcmData.Length);
            bw.Write(pcmData);
        }
    }
}
