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
