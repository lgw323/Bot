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
        # libdave 1.3.0 (discord/libdave@6bc06a0) moved recognized users to
        # the session. The old 7-argument proposals call misplaces both output pointers.
        binding = stage / DAVE / "libdave.cs"
        native = stage / DAVE / "DaveSession.cs"
        fix(binding, "        byte** recognizedUserIds,\n        nint recognizedUserIdsLength,\n", "")
        fix(binding, "        nint length,\n        byte** recognizedUserIds,\n        nuint recognizedUserIdsLength", "        nint length")
        fix(binding, '    [LibraryImport(LIBRARY_NAME, EntryPoint = "daveSessionProcessProposals")]', """
    [LibraryImport(LIBRARY_NAME, EntryPoint = "daveSessionAddRecognizedUser", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void AddUser(SessionHandle session, string id);
    [LibraryImport(LIBRARY_NAME, EntryPoint = "daveSessionRemoveRecognizedUser", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void RemoveUser(SessionHandle session, string id);

    [LibraryImport(LIBRARY_NAME, EntryPoint = "daveSessionProcessProposals")]""")
        fix(native, ",\n        ICollection<ulong> recognizedUserIds\n", "\n", 2)
        fix(native, "            using var ids = Utils.GetIds(recognizedUserIds);\n", "", 2)
        fix(native, "                    ids.Pointer,\n                    ids.Length,\n", "")
        fix(native, "welcome.Length,\n                        ids.Pointer,\n                        (nuint)ids.Length", "welcome.Length")
        fix(native, "            byte* welcomePtr;\n            nint welcomeLength;",
            "            byte* welcomePtr = null;\n            nint welcomeLength = 0;")
        fix(native, "            IsAlive = true;", "            IsAlive = false;")
        fix(native, "    /// <summary>\n    ///     Resets the current session.", """    public void Recognize(ulong id, bool present)
    {
        lock (_lock)
        {
            this.ThrowIfNotAlive();
            var user = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (present) libdave.AddUser(UnderlyingHandle, user);
            else libdave.RemoveUser(UnderlyingHandle, user);
        }
    }

    /// <summary>
    ///     Resets the current session.""")
        fix(stage / DAVE / "Dave.cs", "void OnMLSFailure(byte* sourcePtr, byte* reasonPtr)",
            "void OnMLSFailure(byte* sourcePtr, byte* reasonPtr, void* userData)")
        fix(session, "ProcessWelcome(payload, _decryptors.Keys)", "ProcessWelcome(payload)")
        fix(session, "            payload,\n            _decryptors.Keys\n", "            payload\n")
        # #3306. Binary opcodes 29 and 30 use network byte order, just like the sequence.
        fix(session, "BitConverter.ToUInt16(data[..2].Span)", "BinaryPrimitives.ReadUInt16BigEndian(data.Span)", 2)
        fix(session, "        var seq = BinaryPrimitives", "        if (span.Length < 3 || (span[2] is 29 or 30 && span.Length < 5)) return;\n        var seq = BinaryPrimitives")
        # Voice participants exist before the DAVE manager. Input streams are rebuilt
        # asynchronously and must not be used as the membership database.
        audio = stage / WS / "Audio/AudioClient.cs"
        guild = stage / WS / "Entities/Guilds/SocketGuild.cs"
        fix(guild, "        internal async Task RepopulateAudioStreamsAsync()", """
        internal IEnumerable<ulong> VoiceMembers(ulong channelId)
            => _voiceStates.Where(p => p.Value.VoiceChannel?.Id == channelId).Select(p => p.Key);

        internal async Task RepopulateAudioStreamsAsync()""")
        fix(session, "        _session = Dave.CreateSession();", """        _session = Dave.CreateSession();
        foreach (var id in client.Guild.VoiceMembers(client.ChannelId))
            AddUser(id);""")
        fix(session, "    public bool RemoveUser(ulong id)", """    internal void AddUser(ulong id) => _session.Recognize(id, true);

    public bool RemoveUser(ulong id)""")
        fix(audio, "_dave.GetOrCreateDecryptor(data.UserIds[i]);", "_dave.AddUser(data.UserIds[i]);")
        fix(session, "        if (_decryptors.TryRemove(id,", """        _session.Recognize(id, false);
        if (_decryptors.TryRemove(id,""")
        fix(session, "        foreach (var (_, decryptor) in _decryptors)", """        Encryptor.Dispose();
        _session.Dispose();
        foreach (var (_, decryptor) in _decryptors)""")
        fix(session, '_logger.DebugAsync($"MLS Failure: {source} -> {reason}")', '_logger.DebugAsync("MLS failure")')
        # Receive keys are prepared first. Switch the sender only on op 22 (or initial id 0).
        fix(session, "        UpdateEncryptorRatchet(protocolVersion);\n\n", "")
        fix(session, "            UpdateEncryptorRatchet(_session.ProtocolVersion);\n", "")
        fix(session, "        if (transitionId is Dave.InitTransitionId)\n        {",
            "        if (transitionId is Dave.InitTransitionId)\n        {\n            UpdateEncryptorRatchet(protocolVersion);")
        fix(session, "            Encryptor.IsInPassthroughMode = true;\n        }",
            """            Encryptor.Ratchet = null;
        }
        else
            UpdateEncryptorRatchet(protocolVersion);""")
        fix(session, "        _session.Initialize(", """        _preparedTransitions.Clear();
        _session.Initialize(""")
        # This bot never sends passthrough audio, even while waiting for initial keys.
        fix(session, "        Encryptor.IsInPassthroughMode = true;", "        Encryptor.IsInPassthroughMode = false;")
        fix(session, "        Encryptor.IsInPassthroughMode = isDisabled;", "        if (isDisabled) Encryptor.Ratchet = null;")
        stream = stage / WS / "Audio/Streams/DaveEncryptStream.cs"
        fix(stream, "        var result = _encryptor.Encrypt(", """        if (_encryptor.Ratchet is null) return;
        var result = _encryptor.Encrypt(""")
        fix(audio, "            if (_dave is null) return stream;", "            if (_dave is null) throw new InvalidOperationException();")
        # One audio client per Worker join. Never race an SDK resume, including
        # heartbeat loss and a late VOICE_SERVER_UPDATE. Main Gateway is unchanged.
        source = audio.read_text(encoding="utf-8")
        fix(audio, source[source.index("        private static readonly int[] BlacklistedResumeCodes"):
                          source.index("        private struct StreamPair")], "")
        fix(audio, "        private bool _resuming;", "        private int _started;")
        fix(audio, "            _url = url;", """            if (Interlocked.Exchange(ref _started, 1) != 0)
                throw new InvalidOperationException("Voice session already used");
            _url = url;""")
        fix(audio, "            if (!_resuming)\n", "")
        fix(audio, """            else
            {
                await _audioLogger.DebugAsync("Sending Resume").ConfigureAwait(false);
                await ApiClient.SendResume(_token, _sessionId).ConfigureAwait(false);
            }
""", "")
        fix(audio, "                        _resuming = false;\n", "")
        source = audio.read_text(encoding="utf-8")
        start = source.index("            if (_stopReason == StopReason.Unknown")
        end = source.index("            if (_stopReason == StopReason.Normal)", start)
        fix(audio, source[start:end], "            await FinishDisconnect(ex, true);\n\n")
        fix(audio, '            await _audioLogger.DebugAsync("Disconnecting ApiClient")',
            '            _connection.Cancel();\n            await _audioLogger.DebugAsync("Disconnecting ApiClient")')
        fix(guild, "if (promise.Task.IsCompleted && audioClient.IsFinished)", "if (audioClient.IsFinished)")
        fix(guild, "                            _audioClient = null;", "                            Interlocked.CompareExchange(ref _audioClient, null, audioClient);")
        # Upstream CompareExchange returns the previous pointer, not the new value.
        for name in ("AllocHandle", "IdsHandle", "DaveAllocatedSpan"):
            fix(stage / DAVE / (name + ".cs"), "CompareExchange(ref _pointer, 0, value) is 0",
                "CompareExchange(ref _pointer, 0, value) == value")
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
