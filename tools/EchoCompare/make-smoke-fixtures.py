"""Exercise EchoCompare and the reviewed AEC3 exe with local synthetic WAVs only."""
from array import array
import hashlib
import json
from pathlib import Path
import struct
import subprocess
import tempfile
import wave

RATE = 16_000
ROOT = Path(__file__).resolve().parents[2]
ARTIFACTS = ROOT / "artifacts/EchoCompare"
EXE = ARTIFACTS / "build/bin/EchoCompare/release_win-x64/EchoCompare.exe"
AEC = ROOT / "artifacts/EchoAec/EchoAec.exe"
TRACKS = ("render.wav", "mic.wav")


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_wav(path, samples):
    with path.open("xb") as stream, wave.open(stream, "wb") as wav:
        wav.setparams((1, 2, RATE, 0, "NONE", ""))
        wav.writeframes(samples.tobytes())


def place(track, at, clip, gain=1):
    for i, sample in enumerate(clip, round(at * RATE)):
        track[i] = max(-32768, min(32767, track[i] + round(sample * gain)))


def synthetic_tracks():
    with wave.open(str(ROOT / "artifacts/sync-0.6.15-followup/synthetic-voice.wav"), "rb") as wav:
        assert (wav.getnchannels(), wav.getsampwidth(), wav.getframerate()) == (1, 2, RATE)
        voice = array("h", wav.readframes(wav.getnframes()))
    far, near = voice[: round(2.3 * RATE)], voice[round(2.65 * RATE) :]
    render = array("h", [0]) * (59 * RATE + 311)
    mic = array("h", render)
    ordinary = (1.0, 3.65, 13.0, 52.0)
    for start in (*ordinary, 24.0):
        place(render, start, far)
    for start in (7.0, 13.6, 53.1):
        place(mic, start, near)
    for start in ordinary:
        place(mic, start + 0.128, far, 0.68)
    place(mic, 24.0 + 3.08, far, 0.68)
    return render, mic


def create_tracks(folder, render, mic):
    folder.mkdir()
    for name, samples in zip(TRACKS, (render, mic), strict=True):
        write_wav(folder / name, samples)
    return {name: sha(folder / name) for name in TRACKS}


def run(folder, *flags, error=None):
    def results():
        return set(folder.glob("EchoCompare-*")) | set(folder.glob("DiagnosticOnly-*"))

    previous = results()
    result = subprocess.run([str(EXE), str(folder), *map(str, flags)], capture_output=True,
                            encoding="utf-8", errors="replace", timeout=90, cwd=ROOT)
    new = results() - previous
    if error is not None:
        assert result.returncode == 2 and error in result.stderr, (result.returncode, result.stderr)
        assert not new and "结果目录：" not in result.stdout
        return None
    assert result.returncode == 0, result.stderr
    output, = new
    stats = json.loads((output / "stats.json").read_text(encoding="utf-8"))
    assert stats["schemaVersion"] == 2 and stats["sampleKind"] == "synthetic-fixture-not-recording"
    assert stats["doubleTalkRequiresManualReview"] and "不可用于实录结论" in result.stdout
    assert not (output / "stats.pending").exists()
    assert '"text"' not in (output / "stats.json").read_text(encoding="utf-8")
    return output, stats


def publish(folder, manifest):
    tmp = folder / "diagnostic.json.tmp"
    tmp.write_text(json.dumps(manifest), encoding="utf-8")
    tmp.replace(folder / "diagnostic.json")


def main():
    root = Path(tempfile.mkdtemp(prefix="review-smoke-", dir=ARTIFACTS))
    fixture = root / "synthetic-voice"
    render, mic = synthetic_tracks()
    original = create_tracks(fixture, render, mic)
    stale = fixture / "clean-mic.wav"
    stale.write_bytes(b"stale output in the sample directory")
    manifest = {
        "captureComplete": True, "screeningPassed": True, "synthetic": True,
        "timeline": {"samplesPerTrack": len(render)},
        "renderSha256": original["render.wav"].upper(), "micSha256": original["mic.wav"],
    }
    diagnostic = fixture / "diagnostic.json"
    diagnostic.with_suffix(".json.tmp").write_text(json.dumps(manifest), encoding="utf-8")
    run(fixture, error="缺少已完整发布")
    run(fixture, "--diagnostic-only", error="缺少已完整发布")
    run(fixture, "--fixture", "--diagnostic-only", error="用法")
    diagnostic.write_text('{"captureComplete": true,', encoding="utf-8")
    run(fixture, error="不完整或不是有效 JSON")
    publish(fixture, manifest | {"captureComplete": False, "stopReason": "stopped", "screeningPassed": False})
    run(fixture, "--diagnostic-only", error="captureComplete 为 true")
    run(fixture, error="captureComplete 为 true")
    publish(fixture, manifest | {"screeningPassed": False})
    run(fixture, "--diagnostic-only", error="仅接受明确标记 synthetic 为 false")
    run(fixture, error="均为 true")
    publish(fixture, manifest | {"screeningPassed": "true"})
    run(fixture, error="均为 true")
    for invalid, name in (({"timeline": {"samplesPerTrack": len(render) + 1}}, "render.wav"),
                          ({"renderSha256": "0" * 64}, "render.wav"), ({"micSha256": "0" * 64}, "mic.wav")):
        publish(fixture, manifest | invalid)
        run(fixture, "--fixture", "--aec", AEC, error=name)
    publish(fixture, manifest)
    run(fixture, error="合成清单仅能用 --fixture")
    unverified = root / "unverified.exe"
    unverified.write_bytes(b"not a verified executable")
    run(fixture, "--fixture", "--aec", unverified, error="SHA-256 不符")
    output, stats = run(fixture, "--fixture", "--aec", AEC, "--mixes", "--transcripts")
    assert stats["manifestVerified"] and stats["sampleCount"] == len(render)
    assert [g["name"] for g in stats["groups"]] == ["raw-dual", "raw-mix", "clean-dual"]
    aec = stats["aec"]
    clean, = (output / "aec").iterdir()
    assert clean.name == "clean-mic.wav"
    assert aec == {"programSha256": sha(AEC), "renderSha256": original["render.wav"],
                   "micSha256": original["mic.wav"], "cleanMicSha256": sha(clean), "compensatedDelaySamples": 64}
    assert stats["input"] == {k: aec[k] for k in ("renderSha256", "micSha256")}
    assert {name: sha(fixture / name) for name in TRACKS} == original
    assert stale.read_bytes() == b"stale output in the sample directory"
    assert json.loads(diagnostic.read_text(encoding="utf-8")) == manifest
    for wav_path in (clean, output / "raw-mix.wav", output / "clean-mix.wav"):
        with wave.open(str(wav_path), "rb") as wav:
            assert (wav.getnchannels(), wav.getsampwidth(), wav.getframerate(), wav.getnframes()) == (1, 2, RATE, len(render))
    transcript = json.loads((output / "transcripts.json").read_text(encoding="utf-8"))
    assert len(transcript) == 3 and all(g["sampleKind"] == stats["sampleKind"] for g in transcript)
    assert any(p["kind"] == "cross-source" and p["timing"] == "delayed" and 2.9 < p["startDeltaSeconds"] < 3.2
               for p in stats["groups"][0]["duplicateCandidates"])

    silence = root / "silence"
    create_tracks(silence, array("h", [0]) * RATE, array("h", [0]) * RATE)
    (silence / "clean-mic.wav").write_bytes(b"stale output is ignored without --aec")
    silent_result, silent_stats = run(silence, "--fixture")
    assert not silent_stats["manifestVerified"] and silent_stats["aec"] is None
    assert {p.name for p in silent_result.iterdir()} == {"stats.json"}
    assert len(silent_stats["groups"]) == 2 and all(g["keptSegments"] == 0 for g in silent_stats["groups"])
    pair, = silent_stats["comparisons"]
    assert pair["editDistance"] is None and pair["editFraction"] is None

    mismatch = root / "length-mismatch"
    create_tracks(mismatch, render[:RATE], mic[:RATE - 1])
    run(mismatch, "--fixture", error="实际为 15999")

    oversized = root / "oversized"
    oversized.mkdir()
    size = (300 * RATE + 1) * 2
    with (oversized / "render.wav").open("xb") as wav:
        wav.write(struct.pack("<4sI8sIHHIIHH4sI", b"RIFF", 36 + size, b"WAVEfmt ", 16, 1, 1,
                              RATE, 2 * RATE, 2, 16, b"data", size))
        wav.truncate(44 + size)
    run(oversized, "--fixture", error="最长支持 300 秒")
    print("PASS: manifest publication and integrity faults; diagnostic-only rejects missing, incomplete and synthetic inputs; "
          "trusted AEC3 + real SenseVoice three-way; "
          "private staged output; two-way silence; track-count and duration guards")
    print(root)


if __name__ == "__main__":
    main()
