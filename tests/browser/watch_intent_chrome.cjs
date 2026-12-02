// D4R2 opt-in, installed Chrome + real YouTube, synthetic fixture only.
const {chromium}=require('playwright');
const fs=require('node:fs'), assert=require('node:assert/strict');
const root='http://127.0.0.1:8765';
const label=process.env.WATCH_TRACE_LABEL||'before';
const evidence={label,production:false,timeline:[],checkpoints:[]};
const output=`scratch/watch-browser/d4r2-${label}.json`;
const save=()=>fs.writeFileSync(output,JSON.stringify(evidence,null,2));
(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files/Google/Chrome/Application/chrome.exe',headless:false});
 evidence.browser=browser.version();
 const context=await browser.newContext();const page=await context.newPage();
 page.setDefaultTimeout(10000);
 const cdp=await context.newCDPSession(page);
 await cdp.send('Runtime.enable');await cdp.send('Runtime.addBinding',{name:'safeWatchTrace'});
 cdp.on('Runtime.bindingCalled',e=>{if(e.name==='safeWatchTrace')evidence.timeline.push(JSON.parse(e.payload));});
 let generation=0;
 page.on('framenavigated',f=>{if(f===page.mainFrame())generation++;});
 evidence.errors=[];page.on('pageerror',e=>evidence.errors.push(e.name));
 async function read(fn){const r=await cdp.send('Runtime.evaluate',{expression:`(${fn.toString()})()`,returnByValue:true,userGesture:false});if(r.exceptionDetails)throw Error('probe');return r.result.value;}
 async function wait(fn,ms=25000){const end=Date.now()+ms;while(Date.now()<end){if(await read(fn))return;await new Promise(r=>setTimeout(r,100));}throw Error('deadline');}
 const state=()=>({ready:playerReady,state:player?.getPlayerState?.(),position:player?.getCurrentTime?.(),intent:pendingPlayback?.state,
  target:pendingPlayback?playbackTime():null,blocked:playbackBlocked,syncing:isSyncing,hydrating:awaitingHydration,
  videoMatch:!!currentVideoId&&player?.getVideoData?.()?.video_id===currentVideoId,recovery:!document.getElementById('resume-playback-btn').hidden,
  activated:navigator.userActivation.hasBeenActive});
 async function record(name){evidence.checkpoints.push({name,generation,client:await read(state),server:await(await context.request.get(root+'/fixture/state')).json()});
  evidence.serverTimeline=await(await context.request.get(root+'/fixture/trace')).json();save();console.log(name);}
 await page.addInitScript(()=>{
  if(window.top!==window)return;
  const generation=Number(sessionStorage.getItem('safeGeneration')||0)+1;sessionStorage.setItem('safeGeneration',String(generation));
  let source='player',revision=0;
  const status=()=>{try{return {intent:pendingPlayback?.state,playerState:player?.getPlayerState?.(),hydrating:awaitingHydration,
   syncing:isSyncing,suspended:pageSuspended,videoMatch:!!currentVideoId&&player?.getVideoData?.()?.video_id===currentVideoId};}catch{return {};}};
  const mark=(event,data={})=>window.safeWatchTrace(JSON.stringify({monotonic:performance.now(),generation,revision,source,event,...status(),...data}));
  for(const name of ['beforeunload','pagehide','pageshow'])window.addEventListener(name,()=>mark(name),true);
  document.addEventListener('visibilitychange',()=>mark('visibility_'+document.visibilityState),true);
  const Socket=window.WebSocket;
  window.WebSocket=class extends Socket{
   constructor(...args){super(...args);this.addEventListener('message',e=>{const m=JSON.parse(e.data);
    if(['sync_response','state_change','seek'].includes(m.type)){const stale=m.revision<=revision;revision=Math.max(revision,m.revision);
     mark('receive_'+m.type,{proposed:m.state,stale});}});}
   send(raw){const m=JSON.parse(raw);if(['state_change','sync_response','seek','sync_request'].includes(m.type))mark('send_'+m.type,{proposed:m.state});return super.send(raw);}
  };
  const observer=new MutationObserver(()=>{
   if(typeof window.onYouTubeIframeAPIReady!=='function')return;observer.disconnect();
   const ready=window.onYouTubeIframeAPIReady;
   window.onYouTubeIframeAPIReady=function(){
    const Original=YT.Player;
    YT.Player=function(id,options){
     for(const event of ['onReady','onStateChange','onAutoplayBlocked','onError']){
      const original=options.events[event];
      options.events[event]=function(e){mark(event,{observed:event==='onStateChange'?e.data:undefined});
       if(event==='onReady')for(const method of ['loadVideoById','cueVideoById','seekTo','playVideo','pauseVideo']){
        const call=e.target[method];e.target[method]=function(...args){mark(method,{position:typeof args[0]==='object'?args[0].startSeconds:method==='seekTo'?args[0]:undefined});return call.apply(this,args);};
       }
       const previous=pendingPlayback?.state;const result=original?.(e);mark(event+'_return',{previous});return result;
      };
     }
     return new Original(id,options);
    };return ready();
   };
   for(const name of ['applyPlayback','acknowledgePlayback']){
    const original=window[name];window[name]=function(...args){const old=source;source=name;try{return original(...args);}finally{source=old;}};
   }
  });observer.observe(document,{childList:true,subtree:true});
 });
 try{
  const invite=await(await context.request.post(root+'/fixture/new')).json();
  await page.goto(root+'/watch?session='+invite.capability,{waitUntil:'domcontentloaded'});
  await wait(()=>playerReady&&ws?.readyState===1);
  await context.request.post(root+'/api/playlist/'+invite.capability+'/add',{headers:{origin:root,'x-watch-csrf':'1'},data:{video_url:'https://youtu.be/M7lc1UVf-VE',added_by:'Synthetic'}});
  await page.locator('.item-info').first().click();
  await wait(()=>!isSyncing&&player.getPlayerState()===1);
  // A real control gesture positions the synthetic media; passive probes stay gesture-free.
  await page.evaluate(()=>player.seekTo(80,true));
  await wait(()=>player.getCurrentTime()>85&&player.getPlayerState()===1&&!isSyncing);
  await record('playing_before_refresh');
  const previousGeneration=generation;
  if(process.env.WATCH_RELOAD==='native'){
   await read(()=>{document.title='D4R2 Synthetic Watch';return true;});
   fs.writeFileSync(`scratch/watch-browser/${label}.ready`,'ready');
   const end=Date.now()+120000;
   while(generation===previousGeneration&&Date.now()<end)await new Promise(r=>setTimeout(r,100));
   if(generation===previousGeneration)throw Error('deadline');
  }else if(process.env.WATCH_RELOAD==='keyboard'){
   await page.keyboard.press('Control+r');await page.waitForLoadState('domcontentloaded');
  }else await page.reload({waitUntil:'domcontentloaded'});
  assert.ok(generation>previousGeneration,'refresh must navigate');
  await wait(()=>playerReady&&pendingPlayback?.videoId&&(!isSyncing||playbackBlocked));
  await record('after_refresh');
  if(process.env.WATCH_PROBE_ONLY==='1'){
   evidence.status=evidence.checkpoints.at(-1).server.states.find(s=>s.clients===1).state==='paused'?'INTENT_LOSS_REPRODUCED':'INTENT_LOSS_NOT_REPRODUCED';return;
  }
  assert.equal(evidence.checkpoints.at(-1).server.states.find(s=>s.clients===1).state,'playing');
  if(await read(()=>playbackBlocked)){
   await page.locator('#resume-playback-btn').click();await wait(()=>!isSyncing&&player.getPlayerState()===1);
   await record('recovery_click');
  }
  await page.locator('iframe#yt-player').click();
  await wait(()=>pendingPlayback.state==='paused'&&player.getPlayerState()===2);await record('real_user_pause');
  await page.reload({waitUntil:'domcontentloaded'});
  await wait(()=>playerReady&&!isSyncing&&[2,5].includes(player.getPlayerState()));await record('paused_refresh');
  assert.equal(evidence.checkpoints.at(-1).client.intent,'paused');
  evidence.status='PASS';
 }catch(e){evidence.status='FAIL';evidence.failure=['probe','deadline'].includes(e.message)?e.message:'assertion';try{await record('failure');}catch{}process.exitCode=1;}
 finally{save();await browser.close();console.log(JSON.stringify({status:evidence.status,errors:evidence.errors}));}
})();
