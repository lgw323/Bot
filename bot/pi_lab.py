"""Run in a private mktemp directory on the ARM64 host. No service changes."""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time
def guard():
    minute = int((time.time() + 32400) // 60) % 1440
    memory_kb = int(Path("/proc/meminfo").read_text().split("MemAvailable:")[1].split()[0])
    if memory_kb < 1572864 or int(Path("/sys/class/thermal/thermal_zone0/temp").read_text()) >= 75000:
        raise SystemExit("paused for memory or temperature")
    if min(abs(minute - m) for m in (0, 245, 250, 720, 1440)) <= 20:
        raise SystemExit("paused for backup window")
    load = os.getloadavg()[0]
    if load > 1.25:
        raise SystemExit(f"paused for load {load:.2f}")
    with open("/var/lib/discordbot-backup-health/summary.json", "rb") as f:
        row = json.loads(f.read(4097))
    if row.get("status") != "success" or row.get("due"):
        raise SystemExit("backup pending")
    units = subprocess.check_output(["systemctl", "list-units", "--no-legend", "--state=running,activating",
                                     "--type=service", "*backup*.service"], timeout=3)
    if units.strip():
        raise SystemExit("backup active")


if sys.argv[1:] == ["preflight"]:
    guard()
    raise SystemExit(0)

from policy import Progress, text_xp

base = Path.cwd().resolve()
if base.parent != Path("/tmp") or not base.name.startswith("bot-lab6.") or os.geteuid() == 0:
    raise SystemExit("isolation required")
os.environ.update(HOME=str(base), TMPDIR=str(base), DOTNET_CLI_HOME=str(base), DOTNET_PROCESSOR_COUNT="1", DOTNET_EnableDiagnostics="0", LAB_EXPIRY="1")
os.sched_setaffinity(0, {max(os.sched_getaffinity(0))})


def unit_sample():
    # The transient cgroup includes FFmpeg, the worker and this monitor.
    group = Path("/proc/self/cgroup").read_text().split("0::", 1)[1].splitlines()[0]
    root = Path("/sys/fs/cgroup") / group.lstrip("/")
    cpu = dict(line.split() for line in (root / "cpu.stat").read_text().splitlines())
    return time.monotonic(), int(cpu["usage_usec"]), int((root / "memory.current").read_text())


def checked(args, limit):
    guard()
    deadline = time.monotonic() + limit
    proc = subprocess.Popen(args, start_new_session=True)
    samples = []
    previous = time.monotonic()
    ticks = 0
    peak_children = 0
    try:
        last, usage, _ = unit_sample()
        while proc.poll() is None:
            try:
                proc.wait(2)
            except subprocess.TimeoutExpired:
                guard()
                if time.monotonic() - last >= 60:
                    at, current_cpu, memory = unit_sample()
                    temperature = int(Path("/sys/class/thermal/thermal_zone0/temp").read_text()) / 1000
                    print("unit", int(time.time()), "cpu_pct", round((current_cpu - usage) / (at - last) / 10000, 2),
                          "bytes", memory, "temp_c", temperature, "load", os.getloadavg()[0], flush=True)
                    last, usage = at, current_cpu
                try:
                    fields = Path(f"/proc/{proc.pid}/stat").read_text().split()
                    current = int(fields[13]) + int(fields[14])
                    children = {pid for f in Path(f"/proc/{proc.pid}/task").glob("*/children")
                                for pid in (f.read_text().split() if f.exists() else ())}
                    peak_children = max(peak_children, len(children))
                    now = time.monotonic()
                    samples.append(100 * (current - ticks) / os.sysconf("SC_CLK_TCK") / (now - previous))
                    ticks, previous = current, now
                except FileNotFoundError:
                    pass
                if time.monotonic() > deadline:
                    raise SystemExit("lab timeout")
        if samples:
            print("worker_cpu_pct", round(sum(samples) / len(samples), 2), round(max(samples), 2), "samples", len(samples), "peak_children", peak_children, flush=True)
        if proc.returncode:
            raise SystemExit("lab failed")
    finally:
        if samples and proc.returncode is None:
            print("interrupted worker_cpu_pct", round(sum(samples) / len(samples), 2),
                  round(max(samples), 2), "samples", len(samples), "peak_children", peak_children, flush=True)
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        proc.wait()


guard()
for path, target in (("libopus.so", "libopus.so.0"), ("libsodium.so", "libsodium.so.23")):
    source = Path("/lib/aarch64-linux-gnu") / target
    if not source.is_file():
        raise SystemExit("native dependency missing")
    link = base / "arm" / path
    if not link.is_symlink() or link.readlink() != source:
        link.symlink_to(source)
for binary in ("arm/libdave.so", "arm/libe_sqlite3.so", "arm/libopus.so", "arm/libsodium.so"):
    if b"not found" in subprocess.check_output(["ldd", binary]):
        raise SystemExit("unresolved dependency")
if sys.argv[1:] == ["lifecycle"]:
    from pi_lifecycle import run
    run(base, guard)
    raise SystemExit(0)

if len(sys.argv) == 3 and sys.argv[2] == "music":
    import resource
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    count = int(sys.argv[1])
    if not 1 <= count <= 360:
        raise SystemExit("rounds")
    guard()
    killed = subprocess.run(["arm/DiscordBot.Worker", "--music-lab", "0"], timeout=12)
    if killed.returncode != -signal.SIGKILL:
        raise SystemExit("kill check failed")
    checked(["arm/DiscordBot.Worker", "--music-lab", str(count)], 90 + 12 * count)
    guard()
    import audioop, threading
    from discord_audio import MusicMix
    music = Path("music.pcm").read_bytes()
    speech = Path("speech.pcm").read_bytes()
    mix = MusicMix(.6)
    check = 0
    t, start = time.process_time(), time.monotonic()
    for j in range(3000):
        if j % 100 == 0:
            assert mix.offer(speech)
        offset = j % 50 * 3840
        check += mix.read(music[offset:offset+3840])[2]
    print("python mix3000 sum", check, "ms", round((time.monotonic()-start)*1000, 2),
          "cpu_ms", round((time.process_time()-t)*1000, 2))
    print("children_cpu", resource.getrusage(resource.RUSAGE_CHILDREN)[:2])
    raise SystemExit(0)

start = time.process_time()
total = sum(Progress(text_xp("테스트 채팅 🎵! 가각"), i % 3600).level for i in range(300000))
print("python policy", total, "cpu_ms", round((time.process_time() - start) * 1000), flush=True)
if total != 504240:
    raise SystemExit("policy mismatch")
checked(["arm/DiscordBot.Worker", "--self-test"], 25)
count = int(sys.argv[1])
checked(["arm/DiscordBot.Worker", "--lab", "relay/WatchRelay", str(count)], 85 + 3 * count)
