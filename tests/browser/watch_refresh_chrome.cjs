// Opt-in D4R: one synthetic room, one Chrome context, real YouTube iframe.
// No production configuration; observations never grant user activation.
const {chromium} = require('playwright');
const fs = require('node:fs');
const assert = require('node:assert/strict');
const mode = process.env.WATCH_AUTOPLAY || 'default';
const root = 'http://127.0.0.1:8765';
const result = {mode, production:false, stages:[]};
const out = `scratch/watch-browser/d4r-${mode}.json`;
const save = () => fs.writeFileSync(out, JSON.stringify(result, null, 2));
const snapshot = () => ({ready:playerReady, iframe:!!document.querySelector('iframe#yt-player'),
  videoCorrect:player?.getVideoData?.()?.video_id === 'M7lc1UVf-VE',
  state:player?.getPlayerState?.(), position:player?.getCurrentTime?.(),
  intent:pendingPlayback?.state, target:pendingPlayback ? playbackTime() : null,
  awaitingHydration, syncing:isSyncing, blocked:playbackBlocked,
  recovery:!document.getElementById('resume-playback-btn').hidden,
  recoveryVisible:document.getElementById('resume-playback-btn').getClientRects().length>0 &&
    getComputedStyle(document.getElementById('resume-playback-btn')).visibility!=='hidden',
  activation:navigator.userActivation.hasBeenActive, api:typeof window.YT?.Player,
  callback:typeof window.onYouTubeIframeAPIReady, trace:window.__refreshTrace});
(async () => {
  const browser = await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',
    headless:process.env.WATCH_HEADED !== '1',
    ignoreDefaultArgs:['--autoplay-policy=no-user-gesture-required'],
    args:mode === 'permitted' ? ['--autoplay-policy=no-user-gesture-required'] :
      mode === 'blocked' ? ['--autoplay-policy=document-user-activation-required'] : []});
  result.browser = browser.version();
  result.headless=process.env.WATCH_HEADED !== '1';
  const context = await browser.newContext();
  const page = await context.newPage();
  result.networkFailures=[];
  result.scriptErrors=[];
  page.on('requestfailed',r=>result.networkFailures.push({youtube:r.url().startsWith('https://www.youtube.com/'),error:r.failure()?.errorText}));
  page.on('pageerror',e=>result.scriptErrors.push({name:e.name,category:/constructor/.test(e.message)?'constructor':/read only/.test(e.message)?'readonly':'other'}));
  const cdp = await context.newCDPSession(page);
  async function read(fn) {
    const r = await cdp.send('Runtime.evaluate', {expression:`(${fn.toString()})()`,returnByValue:true,userGesture:false});
    if (r.exceptionDetails) throw new Error('passive probe failed');
    return r.result.value;
  }
  async function wait(fn, timeout=20000) {
    const end=Date.now()+timeout;
    while(Date.now()<end) { if(await read(fn)) return; await new Promise(r=>setTimeout(r,100)); }
    throw new Error('state deadline');
  }
  async function record(name) {
    result.stages.push({name, client:await read(snapshot),server:await (await context.request.get(root+'/fixture/state')).json()});
    save(); console.log(name);
  }
  await page.addInitScript(() => {
    if (window.top !== window) return;
    window.__refreshTrace=[];
    const mark=(event,data={})=>{if(window.__refreshTrace.length<200)window.__refreshTrace.push({ms:Math.round(performance.now()),event,...data});};
    const observer=new MutationObserver(()=>{
      if(typeof window.onYouTubeIframeAPIReady !== 'function') return;
      observer.disconnect();
      const fn=window.onYouTubeIframeAPIReady;
      window.onYouTubeIframeAPIReady=function(){
        const Original=YT.Player;
        YT.Player=function(id,options){
          for(const name of ['onReady','onStateChange','onAutoplayBlocked','onError']) {
            const callback=options.events[name];
            options.events[name]=function(e){mark(name,{state:name==='onStateChange'?e.data:undefined});
              if(name==='onReady')for(const method of ['loadVideoById','cueVideoById','playVideo','pauseVideo','seekTo']) {
                const original=e.target[method];
                e.target[method]=function(...args){mark(method,{position:typeof args[0]==='object'?args[0].startSeconds:method==='seekTo'?args[0]:undefined});return original.apply(this,args);};
              }
              return callback?.(e);
            };
          }
          return new Original(id,options);
        };
        return fn();
      };
    });
    observer.observe(document,{childList:true,subtree:true});
    document.addEventListener('DOMContentLoaded',()=>{
      const original=playbackNeedsGesture;
      playbackNeedsGesture=function(message){mark('needsGesture',{unconfirmed:message.includes('확인하지')});return original(message);};
    });
  });
  try {
    const invite=await (await context.request.post(root+'/fixture/new')).json();
    await page.goto(root+'/watch?session='+invite.capability,{waitUntil:'domcontentloaded'});
    await wait(()=>playerReady&&ws?.readyState===1);
    // Explicit setup gesture only; never counted as automatic resume evidence.
    await page.evaluate(()=>{player.loadVideoById({videoId:'M7lc1UVf-VE',startSeconds:40});
      sendWsMessage({type:'sync_response',videoId:'M7lc1UVf-VE',state:'playing',time:40});});
    await wait(()=>!isSyncing&&player.getPlayerState()===1&&player.getCurrentTime()>40.5);
    await record('genuinely_playing_before_refresh');
    await page.reload({waitUntil:'domcontentloaded'});
    await wait(()=>playerReady&&pendingPlayback?.videoId&&(!isSyncing||playbackBlocked));
    await record('playing_refresh_before_any_gesture');
    const refreshed=await read(snapshot);
    result.automaticResume=refreshed.state===1;
    assert.equal(refreshed.videoCorrect,true);
    assert.equal(refreshed.intent,'playing');
    assert.equal(refreshed.activation,false);
    assert.ok(refreshed.trace.some(x=>x.event==='loadVideoById'&&x.position>=39));
    assert.ok(!refreshed.trace.some(x=>x.event==='cueVideoById'));
    assert.ok(refreshed.target>=39);
    if(!refreshed.blocked) assert.ok(refreshed.position>=39);
    if(refreshed.blocked) {
      // Wait past the fallback deadline and verify no blind media retries or authority corruption.
      const end=Date.now()+6000;
      while(Date.now()<end) { await read(snapshot); await new Promise(r=>setTimeout(r,200)); }
      await record('blocked_no_gesture_no_retry');
      const before=await read(snapshot);
      assert.equal(before.recovery,true);
      assert.equal(before.recoveryVisible,true);
      assert.equal(before.syncing,true);
      assert.ok(before.trace.some(x=>x.event==='onAutoplayBlocked'));
      const mediaCalls=['loadVideoById','cueVideoById','playVideo','pauseVideo','seekTo'];
      assert.equal(before.trace.filter(x=>mediaCalls.includes(x.event)).length,
        refreshed.trace.filter(x=>mediaCalls.includes(x.event)).length);
      assert.equal(result.stages.at(-1).server.states.find(s=>s.clients===1).state,'playing');
      await page.locator('#resume-playback-btn').click();
      await wait(()=>!isSyncing&&player.getPlayerState()===1&&!playbackBlocked);
      await record('one_explicit_recovery_click');
      const recovered=await read(snapshot);
      assert.equal(recovered.recovery,false);
      assert.ok(Math.abs(recovered.position-recovered.target)<1.5);
    }
    await page.evaluate(()=>player.pauseVideo());
    await wait(()=>pendingPlayback?.state==='paused'&&player.getPlayerState()===2);
    const paused=await read(()=>player.getCurrentTime());
    await page.reload({waitUntil:'domcontentloaded'});
    await wait(()=>playerReady&&!isSyncing&&[2,5].includes(player.getPlayerState()));
    await record('paused_refresh');
    const pauseState=await read(snapshot);
    assert.ok(Math.abs(pauseState.target-paused)<1.5);
    assert.equal(pauseState.intent,'paused');
    assert.equal(pauseState.videoCorrect,true);
    assert.ok(pauseState.trace.some(x=>x.event==='cueVideoById'&&Math.abs(x.position-paused)<1.5));
    assert.ok(!pauseState.trace.some(x=>['loadVideoById','playVideo'].includes(x.event)));
    assert.equal(result.scriptErrors.length,0);
    result.status='PASS';
  } catch(e) {
    result.status='FAIL';result.failure=e.message==='state deadline'?'state_deadline':'assertion_or_probe';
    try {await record('failure');}catch{}
    process.exitCode=1;
  } finally {save();await browser.close();console.log(JSON.stringify({mode,status:result.status,automaticResume:result.automaticResume}));}
})();
