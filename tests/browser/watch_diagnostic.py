"""One-click plain Chrome comparison. Temporary build, synthetic room, numeric results only."""
import argparse
import asyncio
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import tempfile

from aiohttp import web
import watch_lab


HERE = Path(__file__).resolve().parent
ROOT = watch_lab.ROOT
FIELDS = {"ready", "duration", "onStateChange", "onAutoplayBlocked", "onError",
          "seekConfirmed", "seekPreview", "target", "position", "loaded", "pass", "check", "finish"}


def clean(events):
    if not isinstance(events, list) or not 1 <= len(events) <= 1500:
        raise web.HTTPBadRequest()
    for row in events:
        if not isinstance(row, list) or len(row) != 3:
            raise web.HTTPBadRequest()
        ms, name, value = row
        if (type(ms) is not int or not 0 <= ms <= 300000 or not isinstance(name, str) or
                name not in FIELDS or type(value) not in (int, float) or not -2 <= value <= 86400):
            raise web.HTTPBadRequest()
    if events[-1][1] != "finish":
        raise web.HTTPBadRequest()
    return events


def build(stage, script):
    # Keep both the real HTML and its real compiled version untouched.
    directory = stage / "watch-server"
    directory.mkdir()
    for pattern in ("*.cs", "WatchRelay.csproj", "global.json", "Directory.Build.props",
                    "ledger.txt", "packages.lock.json", ".editorconfig"):
        for source in (ROOT / "watch-server").glob(pattern):
            shutil.copyfile(source, directory / source.name)
    template = Path("src/discordbot/watch/adapters/templates/player.html")
    (stage / template).parent.mkdir(parents=True)
    page = (ROOT / template).read_text(encoding="utf-8")
    if page.count("</body>") != 1:
        raise ValueError("Unexpected player template")
    page = page.replace("</body>", '<script nonce="__WATCH_NONCE__">' + script + "</script></body>")
    (stage / template).write_text(page, encoding="utf-8")
    sdk = os.environ.get("RELAY_DOTNET", "dotnet")
    version = subprocess.check_output([sdk, "--version"], cwd=directory, text=True).strip()
    print("Watch SDK", version, flush=True)
    for args in (["restore", "--disable-build-servers", "--locked-mode", "--source", str(Path.home()/".nuget/packages"),
                  "-p:NuGetAudit=false"], ["build", "-c", "Release", "--no-restore", "--disable-build-servers"]):
        subprocess.run([sdk, *args], cwd=directory, check=True, stdout=subprocess.DEVNULL)


def chrome_path():
    chrome = next((path for env in ("PROGRAMFILES", "PROGRAMFILES(X86)", "LOCALAPPDATA")
                   if env in os.environ and (path := Path(os.environ[env])/"Google/Chrome/Application/chrome.exe").is_file()), None)
    if not chrome:
        raise FileNotFoundError("Chrome")
    return chrome


def preflight():
    chrome_path()
    script = (HERE / "watch_diagnostic.js").read_text(encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="watch-diag-") as folder:
        build(Path(folder), script.replace("__IS_WATCH__", "true").replace("__NEXT__", "/relay"))
    sdk = os.environ.get("RELAY_DOTNET", "dotnet")
    runtimes = subprocess.check_output([sdk, "--list-runtimes"], text=True).splitlines()
    for framework in ("Microsoft.AspNetCore.App", "Microsoft.NETCore.App"):
        if not any(row.startswith(framework + " 10.0.") for row in runtimes):
            raise RuntimeError("Missing " + framework + " 10.0")
    print("Offline preflight passed. No room or browser started.")


async def run(output, automation_control):
    chrome = chrome_path()
    with tempfile.TemporaryDirectory(prefix="watch-diag-") as folder, socket.socket() as sock:
        stage = Path(folder)
        sock.bind(("127.0.0.1", 0))
        origin = f"http://127.0.0.1:{sock.getsockname()[1]}"
        route = "/" + secrets.token_hex(18)
        script = (HERE / "watch_diagnostic.js").read_text(encoding="utf-8")
        build(stage, script.replace("__IS_WATCH__", "true").replace("__NEXT__", origin + route + "/relay"))
        compare = script.replace("__IS_WATCH__", "false").replace("__NEXT__", origin + route + "/minimal")
        results = {"automationControl": automation_control}
        done = asyncio.Event()
        app = web.Application(client_max_size=65536)

        async def report(request):
            mode = request.match_info["mode"]
            if request.method == "GET":
                # A fragment transports only the numeric observations across loopback origins.
                return web.Response(content_type="text/html", text="""<!doctype html><meta charset=utf-8>
                    <title>WATCH RELAY · 재생 진단</title><body><p>진단 기록 중</p><script>
                    const body=decodeURIComponent(location.hash.slice(1));
                    history.replaceState(null,'',location.pathname);
                    fetch(location.pathname,{method:'POST',body}).then(r=>{
                      if(r.ok) location.replace(r.status===201?'compare':'finish');
                    });
                    </script></body>""")
            if request.headers.get("Origin") != origin or mode in results:
                raise web.HTTPForbidden()
            results[mode] = clean(await request.json())
            (output / "watch-diagnostic.json").write_text(json.dumps(results), encoding="utf-8")
            print(mode, "pass", [v for _, k, v in results[mode] if k == "pass"],
                  "check", [v for _, k, v in results[mode] if k == "check"], flush=True)
            return web.Response(status=201 if mode == "relay" else 204)

        async def minimal(request):
            return web.Response(content_type="text/html", text="""<!doctype html><meta charset=utf-8>
                <title>YouTube IFrame · 비교 진단</title><body><div id="yt"></div><script>
                let player, playerReady=false;
                function onYouTubeIframeAPIReady(){
                    player=new YT.Player("yt",{width:800,height:450,videoId:"M7lc1UVf-VE",
                       playerVars:{origin:location.origin},events:{onReady(){playerReady=true}}});
                }
                </script><script src="https://www.youtube.com/iframe_api" async></script>
                <script>""" + compare + "</script></body>")

        async def finish(request):
            if "relay" in results and "minimal" in results:
                done.set()
            return web.Response(content_type="text/html",
                                text="<meta charset=utf-8>측정을 마쳤습니다. 결과는 로컬 폴더에서 확인하세요.")

        async def scenario(client, public, internal, link, *args):
            async def start(request):
                raise web.HTTPFound(link, headers={"Referrer-Policy": "strict-origin-when-cross-origin"})

            app.router.add_get(route + "/start", start)
            app.router.add_get(route + "/compare", minimal)
            app.router.add_get(route + "/finish", finish)
            for method in ("GET", "POST"):
                app.router.add_route(method, route + "/{mode:relay|minimal}", report)
            runner = web.AppRunner(app, access_log=None)
            await runner.setup()
            try:
                await web.SockSite(runner, sock).start()
                with subprocess.Popen([str(chrome), "--no-first-run", "--no-default-browser-check",
                                       *(["--enable-automation"] if automation_control else []),
                                       "--user-data-dir=" + str(stage/"chrome"), origin + route + "/start"],
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as browser:
                    try:
                        async with asyncio.timeout(175):
                            while browser.poll() is None and not done.is_set():
                                await asyncio.sleep(.2)
                        if not done.is_set():
                            raise RuntimeError("Window closed")
                        await asyncio.sleep(1)
                    finally:
                        if browser.poll() is None:
                            browser.terminate()
            finally:
                await runner.cleanup()

        watch_lab.ROOT = stage
        try:
            args = argparse.Namespace(port=39851, python=False, binary=None, bench=False,
                                      recovery=False, preview=False, browser=None)
            await watch_lab.run(args, scenario=scenario)
        finally:
            watch_lab.ROOT = ROOT


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--output", type=Path)
    mode.add_argument("--preflight", action="store_true", help="Check local dependencies and build offline")
    parser.add_argument("--automation-control", action="store_true",
                        help="Add Chrome's automation indication for the paired negative control")
    options = parser.parse_args()
    if options.preflight:
        preflight()
        raise SystemExit(0)
    destination = options.output.resolve()
    destination.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="results-", dir=destination))
    print("Output folder", output.name, flush=True)
    try:
        asyncio.run(run(output, options.automation_control))
    except Exception as exc:
        print("Diagnostic incomplete", type(exc).__name__)
        raise SystemExit(1)
