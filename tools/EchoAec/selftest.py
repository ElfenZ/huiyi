"""Run the delivered Windows executable against synthetic WAVs only."""

import array
import math
from pathlib import Path
import random
import struct
import subprocess
import tempfile
import time
import wave

RATE = 16000
DELAY = 64
HUIYI = Path(__file__).resolve().parents[2]
EXE = HUIYI / "artifacts" / "EchoAec" / "EchoAec.exe"
DEP = HUIYI / "artifacts" / "EchoDeps"


def pcm(values):
    return array.array("h", (round(x) for x in values)).tobytes()


def write_wav(path, data, *, rate=RATE, channels=1):
    with wave.open(str(path), "wb") as wav:
        wav.setparams((channels, 2, rate, 0, "NONE", "not compressed"))
        wav.writeframes(data)


def invoke(directory):
    return subprocess.run([EXE, directory], text=True, capture_output=True, timeout=30)


def no_temp(directory):
    assert not list(directory.glob("clean-mic.wav.*.tmp")), directory


def run_pair(directory, render, mic):
    directory.mkdir()
    write_wav(directory / "render.wav", pcm(render))
    write_wav(directory / "mic.wav", pcm(mic))
    result = invoke(directory)
    assert result.returncode == 0, result.stderr
    assert f"compensated_delay_samples={DELAY}" in result.stdout, result.stdout
    assert "WebRTC EchoCanceller3 (AEC3)" in result.stdout, result.stdout
    pad = (len(mic) + DELAY + 159) // 160 * 160 - len(mic)
    assert f"zero_pad_input_samples={pad} discard_output_tail_samples={pad-DELAY}" in result.stdout, result.stdout
    with wave.open(str(directory / "clean-mic.wav"), "rb") as wav:
        assert wav.getparams()[:4] == (1, 2, RATE, len(mic)), wav.getparams()
        out = array.array("h", wav.readframes(len(mic)))
        assert len(out) == len(mic)
    no_temp(directory)
    return out


def band_noise(n, seed, amplitude):
    random_source = random.Random(seed)
    slow = fast = 0.0
    samples = []
    for i in range(n):
        white = random_source.uniform(-1, 1)
        fast += 0.57 * (white - fast)
        slow += 0.12 * (white - slow)
        envelope = 0.64 + 0.26 * math.sin(2 * math.pi * 2.17 * i / RATE)
        samples.append(round(amplitude * envelope * (fast - slow)))
    return samples


def dot(x, y):
    return sum(a * b for a, b in zip(x, y, strict=True))


def fit(x, target):
    cross = dot(x, target)
    target_power = dot(target, target)
    return 20 * math.log10(cross / target_power), cross / math.sqrt(dot(x, x) * target_power)


def best_lag(render, echo, known_max):
    probe = list(range(known_max, known_max + 12011, 11))
    return max(range(known_max + 1), key=lambda lag: sum(render[i - lag] * echo[i] for i in probe))


def signal_checks(root):
    length = 9 * RATE + 37
    render = band_noise(length, 71, 14000)
    near = band_noise(length, 927, 12000)
    taps = [(960, 0.58), (1003, -0.14), (1079, 0.09)]
    echo = [round(sum(gain * render[i - lag] for lag, gain in taps if i >= lag)) for i in range(length)]
    lag = best_lag(render, echo, 1600)
    assert lag == taps[0][0], lag
    far = run_pair(root / "仅远端 (60 ms)", render, echo)
    steady = slice(3 * RATE, None)
    erle = 10 * math.log10(dot(echo[steady], echo[steady]) / dot(far[steady], far[steady]))
    assert erle >= 15, erle
    print(f"known acoustic delay: {lag} samples ({1000 * lag / RATE:.1f} ms); far-only ERLE: {erle:.2f} dB after 3 s")

    only_near = run_pair(root / "near only", [0] * length, near)
    gain, corr = fit(only_near, near)
    assert abs(gain) <= 0.5 and corr >= 0.99, (gain, corr)
    print(f"near-only: gain {gain:+.2f} dB, zero-lag correlation {corr:.5f}")

    # Let the filter learn the echo path, then keep both talkers active.
    dual = slice(4 * RATE, None)
    mic = echo[:dual.start] + [a + b for a, b in zip(echo[dual], near[dual], strict=True)]
    out = run_pair(root / "double talk", render, mic)
    gain, corr = fit(out[dual], near[dual])
    before_error = [a - b for a, b in zip(mic[dual], near[dual], strict=True)]
    after_error = [a - b for a, b in zip(out[dual], near[dual], strict=True)]
    improvement = 10 * math.log10(dot(before_error, before_error) / dot(after_error, after_error))
    assert -4 <= gain <= 1 and corr >= 0.80 and improvement >= 6, (gain, corr, improvement)
    print(f"double talk: near gain {gain:+.2f} dB, correlation {corr:.5f}, error vs near alone improved {improvement:.2f} dB")

    # Test both sides of the frame/flush boundary, including frames shorter than the processing delay.
    for n in (1, 64, 96, 97, 159, 160, 161):
        marker = [0] * n
        marker[-1] = 8000
        out = run_pair(root / f"tail-{n}", [0] * n, marker)
        assert out[-1] >= 7900 and max((abs(x) for x in out[:-1]), default=0) < 100, (n, out)
    print("timeline/tail: last-sample marker retained at its original index for 1, 64, 96, 97, 159, 160, 161 samples")


def bad_input_checks(root):
    def rejected(name, prepare, reason):
        directory = root / name
        directory.mkdir()
        mic = directory / "mic.wav"
        render = directory / "render.wav"
        out = directory / "clean-mic.wav"
        write_wav(render, pcm([0] * 193))
        prepare(mic, out)
        original = out.read_bytes() if out.exists() else None
        result = invoke(directory)
        assert result.returncode == 1 and reason in result.stderr, result
        assert (out.read_bytes() if out.exists() else None) == original, name
        no_temp(directory)

    rejected("missing", lambda *_: None, "cannot open")
    rejected("wrong-rate", lambda mic, _: write_wav(mic, pcm([0] * 193), rate=8000), "16 kHz mono PCM16")
    rejected("stereo", lambda mic, _: write_wav(mic, pcm([0] * 386), channels=2), "16 kHz mono PCM16")
    rejected("length", lambda mic, _: write_wav(mic, pcm([0] * 192)), "same sample count")
    rejected("empty", lambda mic, _: write_wav(mic, b""), "empty data chunk")
    rejected("truncated", lambda mic, _: mic.write_bytes(b"RIFF" + struct.pack("<I", 512) + b"WAVE"), "RIFF/WAVE length")
    rejected("exists", lambda _, out: out.write_bytes(b"must not be overwritten"), "already exists")
    result = subprocess.run([EXE], text=True, capture_output=True, timeout=10)
    assert result.returncode == 2 and "Usage:" in result.stderr, result
    result = invoke(r"\\echoaec-test.invalid\not-local")
    assert result.returncode == 1 and "not a network or device path" in result.stderr, result
    print("abnormal inputs: missing, wrong rate, stereo, unequal lengths, empty, truncated, existing output, no arguments and UNC path rejected")


def output_race(root):
    directory = root / "publish race"
    directory.mkdir()
    data = bytes(RATE * 2 * 120)
    render, mic = directory / "render.wav", directory / "mic.wav"
    write_wav(render, data)
    write_wav(mic, data)
    before = [path.read_bytes() for path in (render, mic)]
    output = directory / "clean-mic.wav"
    with subprocess.Popen([EXE, directory], text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
        # Wait until processing started, then simulate a competing producer of the final name.
        deadline = time.monotonic() + 10
        while not list(directory.glob("clean-mic.wav.*.tmp")) and child.poll() is None and time.monotonic() < deadline:
            time.sleep(0.002)
        with output.open("xb") as sentinel:
            sentinel.write(b"competing output")
        _, stderr = child.communicate(timeout=30)
    assert child.returncode == 1 and "cannot publish clean-mic.wav" in stderr, stderr
    assert output.read_bytes() == b"competing output"
    no_temp(directory)
    assert [path.read_bytes() for path in (render, mic)] == before
    print("late publish conflict: final file and both inputs unchanged; partial temporary WAV removed")


if __name__ == "__main__":
    DEP.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="selftest-", dir=DEP) as directory:
        root = Path(directory)
        signal_checks(root)
        bad_input_checks(root)
        output_race(root)
