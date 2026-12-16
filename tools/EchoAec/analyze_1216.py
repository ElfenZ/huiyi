"""Local A/B for the authorized 185 s EchoProbe copy. Requires preinstalled NumPy."""

from pathlib import Path
import shutil
import subprocess
import tempfile
import wave

import numpy as np

RATE = 16000
ARTIFACTS = Path(__file__).resolve().parents[2] / "artifacts"
SOURCE = ARTIFACTS / "EchoAnalysis-1216"
RESULT = ARTIFACTS / "EchoAnalysis-1216-full"
EXE = ARTIFACTS / "EchoAec" / "EchoAec.exe"


def read(path, seconds=185):
    with wave.open(str(path), "rb") as stream:
        assert stream.getparams()[:4] == (1, 2, RATE, RATE * seconds), path
        samples = np.frombuffer(stream.readframes(RATE * seconds), dtype="<i2")
    assert samples.size == RATE * seconds, path
    return samples.astype(np.float64)


def write(path, pcm):
    with path.open("xb") as stream, wave.open(stream, "wb") as wav:
        wav.setparams((1, 2, RATE, 0, "NONE", "not compressed"))
        wav.writeframes(pcm.astype("<i2").tobytes())


def cut(x, lo, hi):
    return x[lo * RATE:hi * RATE]


def energy(x):
    return np.mean(x * x)


def db(p, ref):
    return 10 * np.log10(p / ref) if ref > 0 and p > 0 else (-np.inf if ref > 0 else np.nan)


def corr(x, y):
    x = x - x.mean()
    y = y - y.mean()
    scale = np.sqrt(energy(x) * energy(y))
    return np.mean(x * y) / scale if scale else np.nan


def render_peak(y, render, lo, hi):
    # Positive lag means render leads mic. All 4,001 candidates use the same mic samples.
    maxlag = RATE // 4
    y = cut(y, lo, hi)
    y = y - y.mean()
    r = render[lo * RATE - maxlag:hi * RATE]
    size = 1 << (len(y) + len(r) - 2).bit_length()
    convolution = np.fft.irfft(np.fft.rfft(y[::-1], size) * np.fft.rfft(r, size), size)
    starts = np.arange(maxlag + 1)
    ends = starts + len(y)
    s = np.r_[0., np.cumsum(r)]
    q = np.r_[0., np.cumsum(r * r)]
    den = np.sqrt(np.sum(y * y) * np.maximum(0., q[ends] - q[starts] - (s[ends] - s[starts]) ** 2 / len(y)))
    values = np.divide(convolution[ends - 1], den, out=np.zeros_like(den), where=den != 0)
    j = int(np.argmax(np.abs(values)))
    return values[j], (maxlag - j) * 1000 / RATE


def run(folder, mode):
    result = subprocess.run([EXE, folder, "--mode", mode], check=True, text=True, capture_output=True, timeout=30)
    print(f"{mode}: {result.stdout.splitlines()[1]}; {result.stdout.splitlines()[2]}")


def mix(r, m):
    combined = (r + m).astype(np.float32) / np.float32(32768)
    limited = np.clip(combined, np.float32(-0.98), np.float32(0.98))
    return limited * np.float32(32767), np.count_nonzero(combined != limited)


def main():
    render, mic, prior_linear = (read(SOURCE / name) for name in ("render.wav", "mic.wav", "clean-mic.wav"))
    RESULT.mkdir()
    for name in ("render.wav", "mic.wav"):
        shutil.copyfile(SOURCE / name, RESULT / name)
    run(RESULT, "full")
    full = read(RESULT / "clean-mic.wav")
    assert all((SOURCE / name).read_bytes() == (RESULT / name).read_bytes() for name in ("render.wav", "mic.wav"))

    with tempfile.TemporaryDirectory(prefix="aec-analysis-", dir=RESULT) as temp:
        work = Path(temp)
        for name in ("render.wav", "mic.wav"):
            shutil.copyfile(SOURCE / name, work / name)
        run(work, "linear")
        linear = read(work / "clean-mic.wav")
        assert np.array_equal(linear, prior_linear), "new and archived linear PCM differ"
        print("Real sample: current linear PCM equals archived linear PCM; copied tracks byte-identical.")
        for name, signal in (("raw-mix", mic), ("linear-clean-mix", linear), ("clean-mix", full)):
            pcm, clipped = mix(render, signal)
            write(RESULT / f"{name}.wav", pcm)
            assert np.array_equal(read(RESULT / f"{name}.wav"), pcm.astype("<i2"))
            print(f"{name}: {clipped} samples limited")

        print("\nFar-only: energy(x)/energy(render), peak |Pearson| with signed r / render lead")
        for name, signal in (("raw", mic), ("linear", linear), ("full", full)):
            rho, lag = render_peak(signal, render, 20, 63)
            print(f"{name:6} {db(energy(cut(signal,20,63)),energy(cut(render,20,63))):+7.2f} dB; r={rho:+.5f}; {lag:.2f} ms")

        print("\nNear-only 68–102 s: energy vs raw and Pearson r with raw (zero lag)")
        for name, signal in (("linear", linear), ("full", full)):
            n, x = cut(mic, 68, 102), cut(signal, 68, 102)
            print(f"{name:6} {db(energy(x),energy(n)):+.2f} dB; r={corr(x,n):.5f}")

        print("\nConstructed double talk: 34 s, both signals active from their original sample positions")
        n = cut(mic, 68, 102)
        echo = cut(mic, 20, 54)
        rr = cut(render, 20, 54)
        mixed = n + echo
        clipped = np.count_nonzero((mixed < -32768) | (mixed > 32767))
        assert not clipped, f"constructed sample exceeds PCM16 at {clipped} samples"
        print(f"PCM clipping: {clipped}; Pearson(n, echo)={corr(n,echo):+.5f}")
        cases = {"raw": mixed}
        for mode in ("linear", "full"):
            folder = work / mode
            folder.mkdir()
            write(folder / "render.wav", rr)
            write(folder / "mic.wav", mixed)
            run(folder, mode)
            cases[mode] = read(folder / "clean-mic.wav", 34)
        for name, x in cases.items():
            error = energy(x - n)
            projected = np.mean(x * echo) ** 2 / energy(echo)
            proj_gain = np.mean(x * n) / energy(n)
            gain = 20 * np.log10(abs(proj_gain))
            print(f"{name:6} SNR={db(energy(n),error):+.2f} dB; error={db(error,32768**2):.2f} dBFS; "
                  f"echo projection/raw echo={db(projected,energy(echo)):+.2f} dB; near gain={gain:+.2f} dB; r={corr(x,n):.5f}")

    print("\nQuiet 165–185 s: RMS/peak dBFS; residual vs raw (delta RMS dBFS), Pearson r with raw")
    n = cut(mic, 165, 185)
    for name, signal in (("render", render), ("raw", mic), ("linear", linear), ("full", full)):
        x = cut(signal, 165, 185)
        extra = "" if name in {"render", "raw"} else f"; delta {db(energy(x-n),32768**2):.2f}; r={corr(x,n):.5f}"
        print(f"{name:6} {db(energy(x),32768**2):.2f} / {db(np.max(np.abs(x))**2,32768**2):.2f}{extra}")

    print("\nEarly convergence: render RMS dBFS, mic/render energy dB (raw, linear, full)")
    for a, b in ((0, 5), (5, 7), (7, 10), (10, 15)):
        power = energy(cut(render, a, b))
        results = [db(energy(cut(x, a, b)), power) for x in (mic, linear, full)]
        print(f"{a:2}–{b:2} s: render {db(power,32768**2):.2f}; " + ", ".join(f"{d:+.2f}" for d in results))


if __name__ == "__main__":
    main()
