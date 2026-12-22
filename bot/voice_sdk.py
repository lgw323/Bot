"""Prepare only the two Discord.Net 3.20.2 source trees with reviewed voice fixes."""
from pathlib import Path
import io
import subprocess
import sys
import tempfile
import zipfile

PIN = "be2c8de62d27e38c4e886c209eb1fd9fe4fca1f4"
ROOT = Path(__file__).resolve().parent
DAVE = "tools/Discord.Net.Dave"
WS = "src/Discord.Net.WebSocket"


def fix(path: Path, before: str, after: str, count: int = 1) -> None:
    text = path.read_text(encoding="utf-8")
    if text.count(before) != count:
        raise ValueError(f"unexpected Discord.Net source: {path.name}")
    path.write_text(text.replace(before, after), encoding="utf-8", newline="\n")


def prepare(repo: Path) -> None:
    # Read committed blobs only. Do not run third-party project files or build targets.
    packed = subprocess.check_output(["git", "-C", str(repo), "archive", "--format=zip", PIN, DAVE, WS, "LICENSE"])
    dest = ROOT / ".artifacts" / "voice-sdk"
    dest.parent.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=dest.parent) as tmp:
        stage = Path(tmp)
        with zipfile.ZipFile(io.BytesIO(packed)) as archive:
            for name in archive.namelist():
                if name.endswith(".cs") or name == "LICENSE":
                    archive.extract(name, stage)
        # discord-net/Discord.Net#3288. libdave needs terminated strings and the full roster.
        util = stage / DAVE / "Utils.cs"
        fix(util, "id.TryFormat(span,", "id.TryFormat(span[..^1],")
        fix(util, "str = new(ptr, sz);", "span[sz] = 0;\n        str = new(ptr, sz);")
        session = stage / WS / "Audio/DaveSessionManager.cs"
        fix(session, "ProcessWelcome(payload, _decryptors.Keys)", "ProcessWelcome(payload, GetRecognizedUserIds())")
        fix(session, "            _decryptors.Keys\n        );", "            GetRecognizedUserIds()\n        );")
        fix(session, "    private async Task OnMLSExternalSenderAsync",
            "    private HashSet<ulong> GetRecognizedUserIds() => [.._decryptors.Keys, SelfUserId];\n\n"
            "    private async Task OnMLSExternalSenderAsync")
        # #3306. Binary opcodes 29 and 30 use network byte order, just like the sequence.
        fix(session, "BitConverter.ToUInt16(data[..2].Span)", "BinaryPrimitives.ReadUInt16BigEndian(data.Span)", 2)
        fix(session, "        var seq = BinaryPrimitives", "        if (span.Length < 3 || (span[2] is 29 or 30 && span.Length < 5)) return;\n        var seq = BinaryPrimitives")
        # One SDK queue per connection. Clear must return both the array and the slot.
        queue = stage / WS / "Audio/Streams/BufferedWriteStream.cs"
        fix(queue, "private bool _isPreloaded;", "private volatile bool _isPreloaded;")
        fix(queue, "_silenceFrame = new byte[0];", "_silenceFrame = [0xF8, 0xFF, 0xFE];")
        fix(queue, """                                    }
                                    else
                                        await _client.SetSpeakingAsync(false).ConfigureAwait(false);
                                    nextTick += _ticksPerFrame;
                                    seq++;""", """                                        seq++;
                                    }
                                    else
                                        await _client.SetSpeakingAsync(false).ConfigureAwait(false);
                                    nextTick += _ticksPerFrame;""")
        fix(queue, """            do
                cancelToken.ThrowIfCancellationRequested();
            while (_queuedFrames.TryDequeue(out _));""", """            cancelToken.ThrowIfCancellationRequested();
            while (_queuedFrames.TryDequeue(out Frame frame))
            {
                _bufferPool.Enqueue(frame.Buffer);
                _queueLock.Release();
            }""")
        # A short final clip must start even if it never filled the initial queue.
        fix(queue, """                if (_queuedFrames.Count == 0)
                    return;
                await Task.Delay(250, cancelToken).ConfigureAwait(false);""", """                _cancelToken.ThrowIfCancellationRequested();
                if (_queueLock.CurrentCount == _queueLength) return;
                _isPreloaded = true;
                await Task.Delay(10, cancelToken).ConfigureAwait(false);""")
        if dest.exists():
            if {p.relative_to(dest) for p in dest.rglob("*.cs")} != {p.relative_to(stage) for p in stage.rglob("*.cs")}:
                raise ValueError("unexpected voice SDK source inventory")
        for file in stage.rglob("*"):
            if file.is_file():
                target = dest / file.relative_to(stage)
                target.parent.mkdir(parents=True, exist_ok=True)
                if not target.exists() or target.read_bytes() != file.read_bytes():
                    file.replace(target)


if __name__ == "__main__":
    prepare(Path(sys.argv[1]) if len(sys.argv) == 2 else ROOT / ".artifacts" / "Discord.Net")
