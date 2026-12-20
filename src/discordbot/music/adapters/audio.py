"""Discord consumes bounded PCM frames; this adapter owns the FFmpeg child."""
import asyncio
import audioop
import threading
import logging
import queue
from typing import Any
from uuid import uuid4

from discordbot.music.adapters.processes import ProcessPool
from discordbot.music.ports.playback import Media
from discordbot.platform.errors import AuthorizationError, CapacityError, ExternalPermanentError
from discordbot.platform.tasks import TaskSpec

logger = logging.getLogger(__name__)


class MusicMix:
    """One attempt per source. Only the Discord player thread advances the PCM cursor."""
    FRAME = 3840  # 20 ms, 48 kHz, stereo signed 16-bit
    STEP = FRAME // 4  # 5 ms gain steps
    ATTACK, HOLD, RELEASE = 50, 20, 80

    def __init__(self, volume: float) -> None:
        self.volume = volume
        self.paused = False
        self._lock = threading.Lock()
        self._speech = b""
        self._offset = self._hold = 0
        self._gain = self._speech_gain = 1.
        self.closed = False

    @property
    def busy(self) -> bool:
        return bool(self._speech)

    def offer(self, pcm: bytes) -> bool:
        if not pcm or len(pcm) % 4:
            raise ExternalPermanentError("invalid announcement PCM")
        with self._lock:
            if self.closed or self._speech:
                return False
            self._speech_gain = min(2., 22000 / max(1, audioop.max(pcm, 2)))
            self._speech = pcm
            self._offset = 0
            return True

    def close(self) -> None:
        with self._lock:
            self.closed = True
            self._speech = b""

    def read(self, frame: bytes) -> bytes:
        with self._lock:
            if self.closed or not frame:
                return b""
            volume = min(2., self.volume)
            if not self._speech and self._gain == 1.:
                return audioop.mul(frame, 2, volume)
            result = bytearray()
            for i in range(0, len(frame), self.STEP):
                music = frame[i:i+self.STEP]
                speech = b""
                if self._speech and self._gain > .25:
                    self._gain = max(.25, round(self._gain - .75 / self.ATTACK, 6))
                elif self._speech:
                    # Preserve the opening syllable until the music is down.
                    speech = self._speech[self._offset:self._offset+self.STEP]
                    self._offset += len(speech)
                    if self._offset == len(self._speech):
                        self._speech = b""
                        self._hold = self.HOLD
                elif self._hold:
                    self._hold -= 1
                else:
                    self._gain = min(1., self._gain + .75 / self.RELEASE)
                gain = volume * self._gain
                if speech and volume:
                    voice = audioop.mul(speech.ljust(len(music), b"\0"), 2, self._speech_gain)
                    gain = min(gain, (32760 - audioop.max(voice, 2)) / max(1, audioop.max(music, 2)))
                    result.extend(audioop.add(audioop.mul(music, 2, gain), voice, 2))
                else:
                    result.extend(audioop.mul(music, 2, gain))
            return bytes(result)


class DiscordAudio:
    def __init__(self, bot: Any, guild_id: int, pool: ProcessPool, *, executable: str = "ffmpeg") -> None:
        self.bot, self.guild_id, self.pool, self.executable = bot, guild_id, pool, executable
        self.voice = None
        self._decoder = None
        self._source = None
        self._process = None
        self._admitted = False
        self._mix: MusicMix | None = None
        self._attempt: str | None = None
        self._speech_pool = ProcessPool(pool.supervisor, active=1, waiting=0, output_bytes=2 * 1024 * 1024)
        self._control_lock = asyncio.Lock()

    def voice_idle(self, expected: int | None) -> bool:
        """Check live SDK state even for a same-channel operation. Unknown is never empty."""
        guild = self.bot.get_guild(self.guild_id)
        if guild is None or guild.voice_client is not self.voice:
            raise AuthorizationError("voice client mismatch", safe_message="음성 연결 상태를 다시 확인해 주세요.")
        if expected is None and self.voice is None:
            return True
        if (not self.voice or not self.voice.is_connected() or self.voice.channel.id != expected
                or getattr(guild.me.voice, 'channel', None) != self.voice.channel):
            raise AuthorizationError("voice state changed", safe_message="음성 연결 상태를 다시 확인해 주세요.")
        channel = self.voice.channel
        if self.voice.is_playing() or self.voice.is_paused():
            return False
        # Missing member cache entries cannot establish that everyone is a bot.
        return all((member := guild.get_member(uid)) is not None and member.bot is True
                   for uid in channel.voice_states)

    async def connect(self, channel_id: int) -> None:
        channel = self.bot.get_channel(channel_id)
        if channel is None or channel.guild.id != self.guild_id:
            raise AuthorizationError("invalid Music voice channel")
        if self.voice and self.voice.is_connected():
            if self.voice.channel.id != channel_id:
                await self.voice.move_to(channel)
        else:
            self.voice = await channel.connect(timeout=20., self_deaf=True)

    async def start(self, media: Media, attempt: str, seek: int, volume: float, notify: Any) -> None:
        async with self._control_lock:
            await self._start(media, attempt, seek, volume, notify)

    async def _start(self, media: Media, attempt: str, seek: int, volume: float, notify: Any) -> None:
        import discord
        if self.voice is None or not self.voice.is_connected():
            raise ExternalPermanentError("Music voice is disconnected")
        await self._stop()
        if self.pool.closed or self.pool.admitted >= self.pool.capacity:
            raise CapacityError("FFmpeg capacity exhausted")
        self.pool.admitted += 1
        self._admitted = True
        frames: queue.Queue[bytes] = queue.Queue(maxsize=100)
        first_frame = asyncio.Event()
        finished = False
        failure = False
        loop = asyncio.get_running_loop()

        mix = MusicMix(volume)

        def pause_if_idle() -> None:
            if self._mix is mix and mix.paused and not mix.busy and self.voice:
                self.voice.pause()

        class Source(discord.AudioSource):
            def read(self):
                frame = bytes(MusicMix.FRAME) if mix.paused else self.next_music()
                had_speech = mix.busy
                output = mix.read(frame)
                if had_speech and not mix.busy and mix.paused:
                    loop.call_soon_threadsafe(pause_if_idle)
                return output

            def next_music(self):
                # discord.py owns its existing AudioPlayer thread. No new thread
                # or executor is created by this source.
                while not finished:
                    try: return frames.get(timeout=.1)
                    except queue.Empty: continue
                try: return frames.get_nowait()
                except queue.Empty: return b""
            def is_opus(self): return False
            def cleanup(self):
                nonlocal finished
                finished = True
                mix.close()

        async def decode(process):
            nonlocal finished, failure
            stderr_task = None
            try:
                async def stderr():
                    count = 0
                    while chunk := await process.stderr.read(4096):
                        count += len(chunk)
                        if count > 65536: raise CapacityError("FFmpeg stderr limit")
                identity = uuid4().hex
                stderr_task = self.pool.supervisor.start(TaskSpec("music.ffmpeg.stderr", "music.audio", identity, identity, 86400), stderr)
                while True:
                    try: frame = await asyncio.wait_for(process.stdout.readexactly(3840), 30)
                    except asyncio.IncompleteReadError as end:
                        frame = end.partial
                        if frame:
                            frame += b"\0" * (3840-len(frame))
                        else: break
                    while frames.full():
                        if stderr_task.done(): await stderr_task
                        await asyncio.sleep(.02)
                    frames.put_nowait(frame)
                    first_frame.set()
                if await process.wait() != 0:
                    raise ExternalPermanentError("FFmpeg decode failed")
                await stderr_task
            except asyncio.CancelledError:
                raise
            except Exception:
                failure = True
                logger.warning('music.decoder_failed', extra={'fields':{'stage':'pcm_decode', 'work_id':attempt}})
            finally:
                finished = True
                first_frame.set()
                if stderr_task:
                    stderr_task.cancel()
                    await asyncio.gather(stderr_task, return_exceptions=True)
                await self.pool.reap(process)
                if self._admitted:
                    self._admitted = False
                    self.pool.admitted -= 1

        try:
            network_options = ("-rw_timeout", "10000000", "-reconnect", "1", "-reconnect_delay_max", "3") if media.key.startswith("direct:") else ()
            self._process = await asyncio.create_subprocess_exec(self.executable, "-nostdin", "-loglevel", "error", *network_options,
                "-ss", str(seek), "-i", media.path, "-vn", "-f", "s16le", "-ar", "48000", "-ac", "2", "pipe:1",
                stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE)
            self.pool.children.add(self._process)
            logger.info('music.ffmpeg_started', extra={'fields':{'stage':'ffmpeg_start', 'work_id':attempt}})
            identity = uuid4().hex
            self._decoder = self.pool.supervisor.start(TaskSpec("music.ffmpeg.decode", "music.audio", identity, identity, 86400),
                                                        lambda process=self._process: decode(process))
            await asyncio.wait_for(first_frame.wait(), 5)
            if failure or frames.empty():
                raise ExternalPermanentError("FFmpeg produced no playable audio")
            logger.info('music.first_pcm', extra={'fields':{'stage':'first_pcm', 'work_id':attempt}})
            self._mix, self._attempt = mix, attempt
            self._source = Source()
            self.voice.play(self._source, after=lambda error: loop.call_soon_threadsafe(notify, attempt, bool(error) or failure))
            logger.info('music.playback_accepted', extra={'fields':{'stage':'voice_playback_acceptance', 'work_id':attempt}})
        except BaseException:
            if self._decoder:
                await self._stop()
            else:
                if self._process:
                    await self.pool.reap(self._process)
                if self._admitted:
                    self._admitted = False
                    self.pool.admitted -= 1
            raise

    def announcing(self) -> bool:
        return self._mix is not None and self._mix.busy

    async def announce(self, media: Media, attempt: str) -> None:
        mix = self._mix
        if mix is None or self._attempt != attempt:
            return
        pcm = await self._speech_pool.run((self.executable, "-nostdin", "-loglevel", "error",
            "-i", media.path, "-vn", "-f", "s16le", "-ar", "48000", "-ac", "2", "pipe:1"),
            seconds=5, name="announcement")
        # One decoded successor can wait without blocking the music producer.
        while self._mix is mix and not mix.closed and self._attempt == attempt:
            if mix.offer(pcm):
                if mix.paused and self.voice:
                    self.voice.resume()  # Only the announcement advances while paused.
                return
            await asyncio.sleep(.01)

    async def set_volume(self, volume: float) -> None:
        if self._mix is not None:
            self._mix.volume = volume

    async def stop(self) -> None:
        async with self._control_lock:
            await self._stop()

    async def _stop(self) -> None:
        if self._mix is not None:
            self._mix.close()
            self._mix = self._attempt = None
        failure = False
        if self.voice:
            try:
                self.voice.stop()
            except Exception:
                failure = True
        decoder, self._decoder = self._decoder, None
        if decoder:
            decoder.cancel()
            await asyncio.gather(decoder, return_exceptions=True)
        if self._process:
            await self.pool.reap(self._process)
        if self._admitted:
            self._admitted = False
            self.pool.admitted -= 1
        if self._source:
            self._source.cleanup()
            self._source = None
        self._process = None
        if failure:
            raise ExternalPermanentError("Music voice stop failed after decoder cleanup")

    async def pause(self) -> None:
        if self._mix:
            self._mix.paused = True
        if self.voice and not (self._mix and self._mix.busy):
            self.voice.pause()

    async def resume(self) -> None:
        if self._mix:
            self._mix.paused = False
        if self.voice:
            self.voice.resume()

    async def disconnect(self) -> None:
        async with self._control_lock:
            try:
                await self._stop()
            finally:
                if self.voice:
                    voice, self.voice = self.voice, None
                    async with asyncio.timeout(3):
                        await voice.disconnect(force=True)
