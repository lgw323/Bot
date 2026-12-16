// Opt-in external media lab. No persistent browser profile, cookie export, HAR or console text.
const { chromium } = require('playwright');
const fs = require('node:fs'), path = require('node:path'), http = require('node:http');
const { LAB_URL, LAB_OUTPUT, LAB_MODE, LAB_CLIP = 'api', LAB_VISIBLE } = process.env;
const clips = { api: 'M7lc1UVf-VE', bunny: 'aqz-KE-bpKQ', song: 'tgbNymZ7vqY' };
const id = clips[LAB_CLIP];
const visible = LAB_VISIBLE === '1';
const muted = process.env.LAB_MUTED === '1';
const first = process.env.LAB_FIRST;
const sleep = t => new Promise(resolve => setTimeout(resolve, t));
const clock = () => Math.round(performance.now());
const standalone = ['source', 'minimal'].includes(LAB_MODE);
if (!Object.hasOwn(clips, LAB_CLIP) || !LAB_OUTPUT ||
    !['source','minimal','python','relay'].includes(LAB_MODE) ||
    (first && !['20s','75s','back20','1142s','25%','50%','75%','95%','reverse','rapid'].includes(first)) ||
    (muted && LAB_MODE !== 'minimal') ||
    (!standalone && !/^http:\/\/127\.0\.0\.1:\d+\/watch\?session=/.test(LAB_URL)))
  throw Error('Choose a fixed clip, output directory and loopback lab');

// No Watch code is served by this endpoint. A real click starts the cued player.
const minimal = `<!doctype html><html lang="ko"><meta charset="utf-8">
<title>YouTube IFrame · 비교 진단</title><h1>YouTube IFrame · 비교 진단</h1>
<div id="yt"></div><p><button disabled onclick="player.playVideo()">재생</button></p>
<script>
let player, playerReady = false;
function onYouTubeIframeAPIReady() {
  player = new YT.Player("yt",{videoId:"${id}",width:800,height:450,
    playerVars:{origin:location.origin,playsinline:1},events:{onReady(){
      playerReady=true;document.querySelector("button").disabled=false;
    }}});
}
</script><script src="https://www.youtube.com/iframe_api"></script></html>`;

function monitor(page, report, now) {
  const requests = new WeakMap();
  page.on('request', req => {
    const url = new URL(req.url());
    if (!url.hostname.endsWith('.googlevideo.com') || url.pathname !== '/videoplayback') return;
    const item = { at:now(), method:req.method()==='POST'?'POST':'other' };
    report.media.push(item);
    requests.set(req,item);
  });
  page.on('response', res => {
    const item = requests.get(res.request());
    if (item) Object.assign(item, {status:res.status(), headers:now()});
  });
  page.on('requestfinished', async req => {
    const item = requests.get(req);
    if (!item) return;
    item.done = now();
    try { item.bytes = (await req.sizes()).responseBodySize; } catch { item.bytes = null; }
  });
  page.on('requestfailed', req => {
    const item = requests.get(req);
    if (!item) return;
    const reason = req.failure()?.errorText || '';
    item.error = /^net::ERR_[A-Z_]+$/.test(reason) ? reason : 'failure';
    item.done = now();
  });
  page.on('pageerror', () => report.exceptions++);
  page.on('console', msg => {
    if (msg.type() !== 'error') return;
    const category = msg.text().match(/ERR_[A-Z_]+|\b[45]\d\d\b|CORS|Content Security Policy/)?.[0] || 'other';
    report.console[category] = (report.console[category] || 0) + 1;
  });
}

function observePlayer() {
  window.trace = [];
  for (const name of ['onStateChange','onAutoplayBlocked','onError']) {
    player.addEventListener(name,e=>trace.push([Date.now(),name,Number(e.data)]));
  }
  for (const name of ['seekTo','playVideo','pauseVideo','loadVideoById','cueVideoById']) {
    const fn = player[name].bind(player);
    player[name] = (...args) => {
      trace.push([Date.now(),name,Number(args[0]?.startSeconds ?? args[0]),args[1]===true]);
      return fn(...args);
    };
  }
}

function videoState() {
  const v = document.querySelector('#movie_player video,video');
  if (!v) return null;
  const ranges = [];
  for (let i=0; i<v.buffered.length; i++)
    ranges.push([+v.buffered.start(i).toFixed(2),+v.buffered.end(i).toFixed(2)]);
  return { pos:+v.currentTime.toFixed(2), length:v.duration, ready:v.readyState,
    paused:v.paused, seeking:v.seeking, ranges, error:v.error?.code,
    frames:v.getVideoPlaybackQuality().totalVideoFrames, ad:!!document.querySelector('.ad-showing') };
}

async function inspect(page, mode, report, save, address) {
  const original = mode === 'source', watch = mode==='relay' || mode==='python';
  const epoch=Date.now(), start=clock(), now=()=>clock()-start;
  monitor(page, report, now);
  page.setDefaultTimeout(15000);
  report.stage = 'navigate';
  await page.goto(original ? 'https://www.youtube.com/watch?v='+id : watch ? LAB_URL : address,
    {waitUntil:'domcontentloaded'});
  report.stage = 'ready';
  if (original) {
    await page.waitForSelector('#movie_player video');
  } else {
    await page.waitForFunction(()=>playerReady);
    await page.evaluate(observePlayer);
  }
  report.readyMs=now();
  if (watch) {
    await page.waitForFunction(()=>ws?.readyState===1);
    await page.fill('#youtube-url-input','https://youtu.be/'+id);
    await page.press('#youtube-url-input','Enter');
  } else if (!original) {
    if (muted) await page.evaluate(()=>{player.mute(); player.playVideo()});
    else await page.click('button');
  }
  const frame = () => original ? page.mainFrame() : page.frames().find(f=>f.url().startsWith('https://www.youtube.com/embed/'));
  async function sample() {
    const html = await frame()?.evaluate(videoState);
    const api = original ? {} : await page.evaluate(({id,watch})=>({
      state:player.getPlayerState(), time:+Number(player.getCurrentTime()).toFixed(2),
      fraction:+Number(player.getVideoLoadedFraction()).toFixed(4), duration:player.getDuration(),
      same:player.getVideoData()?.video_id===id,
      ...(watch ? {blocked:playbackBlocked, syncing:isSyncing, connected:ws?.readyState===1} : {})
    }),{id,watch});
    return {at:now(),...api,html};
  }
  async function flush() {
    if (!original) {
      report.events = await page.evaluate(()=>trace);
      for (const entry of report.events) entry[0]-=epoch;
    }
    save();
  }
  report.stage = 'play';
  let clicked=false;
  for (let i=0;i<70;i++) {
    const s=await sample();
    if ((original?s.html?.length:s.duration)>0) report.durationMs ??= s.at;
    report.initial=s;
    if (s.html?.ad) { report.ad=true; await sleep(250); continue; }
    if (s.html?.pos>0.4 && !s.html.paused && s.html.ready>=3 &&
        (original || (s.same && s.state===1 && !s.blocked && !s.syncing && s.duration>0))) break;
    if (!clicked && i>=5) {
      if (original && s.html?.paused && await page.isVisible('.ytp-play-button')) {
        await page.click('.ytp-play-button'); clicked=true;
      } else if (watch && await page.isVisible('#resume-playback-btn')) {
        await page.click('#resume-playback-btn'); clicked=true;
      }
    }
    await sleep(220);
  }
  await flush();
  const initial=report.initial;
  if (!initial.html || initial.html.ad || initial.html.paused || initial.html.pos<=.4 ||
      (!original && (!initial.same || initial.state!==1 || initial.blocked || initial.syncing)))
    throw Error('play');
  const length=initial.duration || initial.html.length;
  const points=[['20s',20],['75s',75],['back20',20],['1142s',1142]];
  if (!muted) {
    for (const percent of [25,50,75,95]) points.push([percent+'%',Math.floor(length*percent/100)]);
    points.push(['reverse',Math.floor(length*.25)],['rapid',14]);
  }
  const seek=t=>original ? page.evaluate(t=>{
    document.querySelector('#movie_player video').currentTime=t;
  },t) : page.evaluate(t=>player.seekTo(t,true),t);
  report.stage='measure';
  if (first && !points.some(([n,t]) => n===first && t<length-3)) throw Error('Unsupported target');
  for (const [name,target] of points) {
    if (first && name !== first) continue;
    if (target>=length-3) continue;
    const before=await sample();
    if (before.html?.ad) { report.stage='advert';throw Error('ad'); }
    const row={name,target,before,buffered:before.html?.ranges.some(([a,b])=>a<=target&&target<=b),samples:[]};
    report.rows.push(row);
    if (name==='rapid') { await seek(31);await sleep(420); }
    row.at=now();
    await seek(target);
    let streak=0;
    const limit = name==='75s'?11500:name==='1142s'?9500:name==='20s'?5000:6000;
    while (now()-row.at < limit) {
      await sleep(200);
      const s=await sample(), v=s.html;
      row.samples.push(s);
      if (v?.ad) { report.ad=true;break; }
      const elapsed=(s.at-row.at)/1000;
      const near=x=>Math.abs(x-target-elapsed)<2.3;
      const ok=v && !v.seeking && !v.paused && v.ready>=3 && near(v.pos) &&
        (original || (s.same && s.state===1 && near(s.time) && !s.blocked && !s.syncing && s.connected!==false));
      streak=ok?streak+1:0;
      if (streak>=3 && v.pos-row.samples.at(-3).html.pos>.2 && v.frames>row.samples.at(-3).html.frames) {
        row.pass=true;break;
      }
    }
    row.ms=now()-row.at;
    row.pass ??= false;
    console.log(mode, LAB_CLIP, name, row.pass?'OK':'CHECK',row.ms);
    await flush();
  }
  report.stage='complete';
}

async function run() {
  const server=http.createServer((req,res)=>{
    if (req.url!=='/') return res.writeHead(404).end();
    res.writeHead(200,{'Content-Type':'text/html;charset=utf-8'}).end(minimal);
  });
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
  const address='http://127.0.0.1:'+server.address().port+'/';
  const browser=await chromium.launch({channel:'chrome',headless:!visible});
  try {
    const mode=LAB_MODE;
    const report={mode,clip:LAB_CLIP,visible,muted,chrome:browser.version(),console:{},exceptions:0,media:[],rows:[]};
    const file=path.join(LAB_OUTPUT,mode+'-'+LAB_CLIP+(visible?'-window':'')+(muted?'-muted':'')+(first?'-'+first:'')+'.json');
    fs.writeFileSync(file,'{}',{flag:'wx'});
    const save=()=>fs.writeFileSync(file,JSON.stringify(report));
    const page=await browser.newPage({viewport:{width:1280,height:800}});
    try { await inspect(page,mode,report,save,address); }
    catch { report.incomplete=true; console.log(mode,LAB_CLIP,'CHECK',report.stage); process.exitCode=1; }
    finally { await page.close().catch(()=>{});save(); }
  } finally { await browser.close();server.close(); }
}
run().catch(()=>{console.log('Diagnostic startup or shutdown failed');process.exit(1)});
