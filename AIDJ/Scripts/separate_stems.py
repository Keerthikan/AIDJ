#!/usr/bin/env python3
"""
Lightweight CPU 2-stem vocal/instrumental separator using UVR MDX-Net (Kim_Vocal_2.onnx).
Requires only numpy + onnxruntime + Python stdlib wave (no PyTorch or ffmpeg).

Usage:
    separate_stems.py <model.onnx> <input.wav> <out_instrumental.wav> <out_vocals.wav>
"""

import sys
import wave
import numpy as np
import onnxruntime as ort

N_FFT = 6144
HOP = 1024
DIM_F = 3072
DIM_T = 256
COMPENSATE = 1.035


def read_wav_stereo_float32(path: str):
    with wave.open(path, "rb") as wf:
        ch = wf.getnchannels()
        sw = wf.getsampwidth()
        sr = wf.getframerate()
        n_frames = wf.getnframes()
        raw = wf.readframes(n_frames)

    if sw == 2:
        data = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0
    elif sw == 4:
        data = np.frombuffer(raw, dtype=np.int32).astype(np.float32) / 2147483648.0
    else:
        raise ValueError(f"Unsupported sample width: {sw}")

    data = data.reshape(-1, ch)
    if ch == 1:
        data = np.repeat(data, 2, axis=1)
    elif ch > 2:
        data = data[:, :2]
    # Return shape (2, N)
    return data.T.copy(), sr


def write_wav_stereo_int16(path: str, audio: np.ndarray, sr: int):
    # audio shape: (2, N), float32 in [-1, 1]
    clipped = np.clip(audio.T, -1.0, 1.0)
    pcm = (clipped * 32767.0).astype(np.int16)
    with wave.open(path, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(pcm.tobytes())


def stft_mdx(chunk: np.ndarray, window: np.ndarray) -> np.ndarray:
    """
    chunk: (2, chunk_size) where chunk_size = HOP * (DIM_T - 1)
    returns: (1, 4, DIM_F, DIM_T) float32 matching UVR MDX-Net input
    """
    pad = N_FFT // 2
    padded = np.pad(chunk, ((0, 0), (pad, pad)), mode="reflect")
    # Frame using stride tricks: shape (2, DIM_T, N_FFT)
    s0, s1 = padded.strides
    frames = np.lib.stride_tricks.as_strided(
        padded, shape=(2, DIM_T, N_FFT), strides=(s0, s1 * HOP, s1)
    )
    windowed = frames * window[None, None, :]
    spec = np.fft.rfft(windowed, n=N_FFT, axis=-1)  # (2, DIM_T, N_FFT//2 + 1)
    spec = spec[:, :, :DIM_F].transpose(0, 2, 1)  # (2, DIM_F, DIM_T)

    out = np.empty((1, 4, DIM_F, DIM_T), dtype=np.float32)
    out[0, 0] = spec[0].real
    out[0, 1] = spec[0].imag
    out[0, 2] = spec[1].real
    out[0, 3] = spec[1].imag
    return out


def istft_mdx(spec_out: np.ndarray, window: np.ndarray, chunk_size: int) -> np.ndarray:
    """
    spec_out: (1, 4, DIM_F, DIM_T) float32
    returns: (2, chunk_size) float32
    """
    n_bins = N_FFT // 2 + 1
    full = np.zeros((2, n_bins, DIM_T), dtype=np.complex64)
    full[0, :DIM_F, :] = spec_out[0, 0] + 1j * spec_out[0, 1]
    full[1, :DIM_F, :] = spec_out[0, 2] + 1j * spec_out[0, 3]

    # irfft over frequency axis -> (2, DIM_T, N_FFT)
    frames = np.fft.irfft(full.transpose(0, 2, 1), n=N_FFT, axis=-1).astype(np.float32)
    frames *= window[None, None, :]

    pad = N_FFT // 2
    out_len = chunk_size + 2 * pad
    y = np.zeros((2, out_len), dtype=np.float32)
    win_sq = np.zeros(out_len, dtype=np.float32)
    w2 = (window * window).astype(np.float32)

    for t in range(DIM_T):
        start = t * HOP
        y[:, start : start + N_FFT] += frames[:, t, :]
        win_sq[start : start + N_FFT] += w2

    # Avoid divide-by-zero at extreme edges
    win_sq = np.maximum(win_sq, 1e-8)
    y /= win_sq[None, :]
    return y[:, pad : pad + chunk_size]


def separate(model_path: str, input_wav: str, out_inst: str, out_vocals: str):
    mix, sr = read_wav_stereo_float32(input_wav)
    total_len = mix.shape[1]

    # Periodic Hann window matching torch.hann_window(N_FFT, periodic=True)
    window = np.hanning(N_FFT + 1)[:-1].astype(np.float32)

    chunk_size = HOP * (DIM_T - 1)  # 261,120 samples (~5.92s @ 44.1kHz)
    margin = sr // 2  # 0.5s overlap margin on each side for seamless crossfade
    step = chunk_size - 2 * margin
    if step <= 0:
        step = chunk_size // 2
        margin = (chunk_size - step) // 2

    # Pad input with margin on both sides so every real sample sits inside the clean center of a chunk
    padded_mix = np.pad(mix, ((0, 0), (margin, margin + chunk_size)), mode="reflect")

    # Smooth raised-cosine fade window for overlapping chunk margins
    fade = np.ones(chunk_size, dtype=np.float32)
    if margin > 0:
        ramp = 0.5 * (1.0 - np.cos(np.linspace(0, np.pi, margin, dtype=np.float32)))
        fade[:margin] = ramp
        fade[-margin:] = ramp[::-1]

    sess_opts = ort.SessionOptions()
    sess_opts.intra_op_num_threads = 4
    sess_opts.inter_op_num_threads = 1
    session = ort.InferenceSession(model_path, sess_options=sess_opts, providers=["CPUExecutionProvider"])
    input_name = session.get_inputs()[0].name

    vocals_acc = np.zeros_like(padded_mix, dtype=np.float32)
    weight_acc = np.zeros(padded_mix.shape[1], dtype=np.float32)

    pos = 0
    while pos < total_len + margin:
        chunk = padded_mix[:, pos : pos + chunk_size]
        if chunk.shape[1] < chunk_size:
            chunk = np.pad(chunk, ((0, 0), (0, chunk_size - chunk.shape[1])), mode="constant")

        inp = stft_mdx(chunk, window)
        pred = session.run(None, {input_name: inp})[0]
        est_vocals = istft_mdx(pred, window, chunk_size) * COMPENSATE

        end = min(pos + chunk_size, vocals_acc.shape[1])
        valid = end - pos
        vocals_acc[:, pos:end] += est_vocals[:, :valid] * fade[None, :valid]
        weight_acc[pos:end] += fade[:valid]
        pos += step

    weight_acc = np.maximum(weight_acc, 1e-8)
    vocals = (vocals_acc / weight_acc[None, :])[:, margin : margin + total_len]
    instrumental = mix - vocals

    write_wav_stereo_int16(out_inst, instrumental, sr)
    write_wav_stereo_int16(out_vocals, vocals, sr)


if __name__ == "__main__":
    if len(sys.argv) != 5:
        print("Usage: separate_stems.py <model.onnx> <input.wav> <out_instrumental.wav> <out_vocals.wav>", file=sys.stderr)
        sys.exit(1)
    separate(sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4])
