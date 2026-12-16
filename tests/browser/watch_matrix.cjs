// Explicit, external-media opt-in. Invoke via watch_lab.py --browser (synthetic invitations only).
const {chromium}=require('playwright'),fs=require('node:fs'),path=require('node:path');
const link=process.env.LAB_URL, out=process.env.LAB_OUTPUT;
if(!/^http:\/\/127\.0\.0\.1:\d+\/watch\?session=/.test(link))throw Error('Loopback lab required');
const first='M7lc1UVf-VE',second='aqz-KE-bpKQ';
const sleep=ms=>new Promise(resolve=>setTimeout(resolve,ms));
const report={samples:[],errors:[],widths:[]};
const save=()=>{if(out)fs.writeFileSync(path.join(out,'measure.json'),JSON.stringify(report,null,2))};
const check=(ok,problem)=>{if(!ok)throw Error(problem)};
async function shot(p,name){if(out){await sleep(280);await p.screenshot({path:path.join(out,name+'.png')})}}
async function metrics(p){
 return p.evaluate(()=>({state:player?.getPlayerState?.(),pos:Math.round((player?.getCurrentTime?.()||0)*100)/100,ws:ws?.readyState,
  media:player?.getVideoData?.()?.video_id, blocked:playbackBlocked,sync:isSyncing,seeks:window.seeks,buffers:window.buffers,loads:window.loads,
  room:Math.round((pendingPlayback?.time||0)*100)/100,loaded:player?.getVideoLoadedFraction?.(),
  unconfirmed:window.unconfirmedSeeks,playerErrors:window.playerErrors,autoplay:window.autoplayBlocks,
  label:document.getElementById('playback-status').textContent}));
}
async function measure(name,pages,desired,at,limit=9000,id=first){
 const start=Date.now();let row,consecutive=0;
 do{
   const stats=await Promise.all(pages.map(metrics));
   const pos=stats.map(s=>s.pos),diff=Math.max(...pos)-Math.min(...pos);
   const match=stats.every(s=>s.ws===1&&s.media===id&&s.state===desired&&!s.blocked&&!s.sync&&
    (at==null||Math.abs(s.pos-at-(desired===1?(Date.now()-start)/1000:0))<2.3));
   consecutive=match&&diff<=1?consecutive+1:0;
   row={name,ms:Date.now()-start,spread:+diff.toFixed(2),ok:consecutive>=3,stats};
   if(row.ok)break;
   await sleep(180);
 }while(Date.now()-start<limit);
 report.samples.push(row);save();
 console.log(name,row.ok?'OK':'CHECK',row.ms,row.spread,statsLine(row));
 return row.ok;
}
function statsLine(r){return r.stats.map(s=>s.state+'@'+s.pos).join(' ')}
async function run(){
 const b=await chromium.launch({channel:'chrome',headless:true});
 try{
  const open=async(width,height,mobile=false)=>{
   const p=await b.newPage({viewport:{width,height},isMobile:mobile,hasTouch:mobile,locale:'ko-KR'});
   p.setDefaultTimeout(12000);
   p.on('pageerror',e=>{report.errors.push(e.name);console.log('page error',e.name)});
   if(process.env.LAB_WS_DELAY==='150'){
     await p.routeWebSocket('**/ws/**',channel=>{
       const server=channel.connectToServer();
       channel.onMessage(data=>setTimeout(()=>server.send(data),150));
       server.onMessage(data=>setTimeout(()=>channel.send(data),150));
     });
   }
   await p.goto(link,{waitUntil:'domcontentloaded'});
   await p.waitForFunction(()=>playerReady&&ws.readyState===1);
   await p.evaluate(()=>{
    window.seeks=window.buffers=window.loads=window.unconfirmedSeeks=window.autoplayBlocks=0;
    window.playerErrors=[];
    player.addEventListener('onError',e=>window.playerErrors.push(Number(e.data)));
    player.addEventListener('onAutoplayBlocked',()=>window.autoplayBlocks++);
    const seek=player.seekTo.bind(player),load=player.loadVideoById.bind(player);
    window.userSeek=t=>seek(t,true);
    player.seekTo=(...a)=>{window.seeks++;if(a[1]!==true)window.unconfirmedSeeks++;return seek(...a)};
    player.loadVideoById=(...a)=>{window.loads++;return load(...a)};
    player.addEventListener('onStateChange',e=>{if(e.data===3)window.buffers++});
   });
   return p;
  };
  const desktop=await open(1440,900),phone=await open(412,915,true);
  const two=[desktop,phone];
  await shot(desktop,'ready');await shot(phone,'ready-mobile');
  check(await desktop.isVisible('#queueBody')&&!await desktop.isVisible('#chatBody'),'desktop defaults');
  check(!await phone.isVisible('#queueBody')&&!await phone.isVisible('#chatBody'),'mobile defaults');
  const chat=async(p,s)=>{await p.fill('#chat-input',s);await p.press('#chat-input','Enter');await p.waitForFunction(()=>document.getElementById('chat-input').value==='')};
  await phone.click('#mc');await chat(phone,'다 같이 볼까요?');
  await desktop.locator('#unread').waitFor();
  await desktop.click('#chatToggle');await chat(desktop,'네, 재생할게요.');
  await phone.getByText('네, 재생할게요.',{exact:true}).waitFor();
  await phone.fill('#chat-input','회전 후에도 유지');await phone.click('#mc');
  const add=async id=>{await desktop.fill('#youtube-url-input','https://youtu.be/'+id);await desktop.press('#youtube-url-input','Enter')};
  await add(first);await desktop.locator('.pick').first().waitFor();
  await desktop.waitForFunction(()=>currentVideoId!==null);
  const resume=async p=>{if(await p.isVisible('#resume-playback-btn'))await p.click('#resume-playback-btn')};
  await sleep(900);await Promise.all(two.map(resume));
  await measure('start',two,1,null);
  await add(second);await phone.waitForFunction(()=>playlist.length===2);
  check(await desktop.innerText('#current-video-title')===await phone.innerText('#current-video-title'),'remote title');
  await desktop.mouse.move(5,5);await shot(desktop,'chat');await desktop.click('#chatToggle');await shot(desktop,'desktop');
  await desktop.click('#peeps');await shot(desktop,'people');await desktop.click('#peeps');
  await desktop.click('#theater');await shot(desktop,'theater');await desktop.click('#theater');
  await phone.evaluate(()=>scrollTo(0,0));await shot(phone,'mobile');
  await phone.click('#mq');await shot(phone,'queue');await phone.click('#mc');await shot(phone,'mobile-chat');
  for(const [width,height] of [[320,640],[390,844],[768,1024],[915,412],[412,915]]){
    await phone.setViewportSize({width,height});await sleep(280);
    await phone.evaluate(()=>scrollTo(0,0));
    const info=await phone.evaluate(()=>({w:innerWidth,page:document.documentElement.scrollWidth,h:document.querySelector('#yt-player').clientHeight,kept:document.querySelector('#chat-input').value.length>0}));
    report.widths.push(info);check(info.page<=info.w+1&&info.kept,'mobile layout');
    if([320,390,768,915].includes(width))await shot(phone,'size-'+width)
  }
  await phone.click('#mc');await phone.evaluate(()=>scrollTo(0,0));
  try{
   const frame=phone.frames().find(f=>f.url().includes('youtube.com/embed'));
   await phone.locator('#yt-player').hover();await frame.getByRole('button',{name:/전체 화면 열기|full screen|fullscreen/i}).first().click({timeout:2000});
   report.full=await phone.evaluate(()=>!!document.fullscreenElement);if(report.full){await shot(phone,'fullscreen');await phone.evaluate(()=>document.exitFullscreen())}
  }catch{report.full=false}
  await desktop.evaluate(()=>player.pauseVideo());await measure('pause',two,2,null,3200);
  await phone.evaluate(()=>player.playVideo());await measure('other-play',two,1,null,4200);
  await desktop.evaluate(()=>userSeek(20));await measure('seek20',two,1,20,5000);
  const third=await open(1024,768),three=[...two,third];await sleep(1200);await resume(third);
  await measure('join3',three,1,null,5500);
  await desktop.evaluate(()=>userSeek(31));await sleep(420);await phone.evaluate(()=>userSeek(14));
  await measure('opposite',three,1,14,5500);
  await third.evaluate(()=>ws.close(4008));await third.waitForFunction(()=>ws.readyState===1&&!awaitingHydration);
  await measure('rejoin',three,1,null,5000);
  await third.evaluate(()=>window.dispatchEvent(new PageTransitionEvent('pagehide',{persisted:true})));
  await sleep(800);await third.evaluate(()=>window.dispatchEvent(new PageTransitionEvent('pageshow',{persisted:true})));
  await measure('return',three,1,null,5000);
  if(process.env.LAB_WS_DELAY==='150'){
    check(report.samples.every(row=>row.ok)&&!report.errors.length,'delayed controls');
    return;
  }
  await desktop.evaluate(()=>userSeek(75));await sleep(400);await shot(phone,'buffer');
  if(!await measure('seek75',three,1,75,11500)&&out)await phone.screenshot({path:path.join(out,'timeout.png')});
  const late=await desktop.evaluate(()=>Math.floor(player.getDuration()*.85));
  if(late>80){
    await desktop.evaluate(()=>userSeek(20));await measure('back20',three,1,20,6000);
    await desktop.locator('.pick').first().click();await sleep(1400);await Promise.all(three.map(resume));
    await measure('recover-after-buffer',three,1,null,4500);
    await desktop.evaluate(t=>userSeek(t),late);await measure('late',three,1,late,9500)
  }
  await desktop.locator('.pick').nth(1).click();await sleep(1000);await Promise.all(three.map(resume));
  await measure('switch',three,1,null,7500,second);
  const short='jNQXAC9IVRw';
  await add(short);await desktop.waitForFunction(()=>playlist.length===3);
  await add(first);await desktop.waitForFunction(()=>playlist[1]?.video_url.includes('jNQXAC9IVRw'));
  await desktop.locator('.pick').nth(1).click();await sleep(1500);await Promise.all(three.map(resume));
  const shortOk=await measure('short',three,1,null,6000,short);
  if(shortOk){
    await desktop.evaluate(()=>userSeek(16));
    await measure('near-end',three,1,16,2200,short);
    await measure('auto-next',three,1,null,9500,first);
  }
  await desktop.locator('.del').first().click();await phone.waitForFunction(()=>playlist.length===2);
  await desktop.locator('.del').first().click();await phone.waitForFunction(()=>playlist.length===1);
  await desktop.route('**/api/playlist/*/add',r=>r.fulfill({status:503,body:'{}'}));
  await add(first);await desktop.locator('#queueError').waitFor();await shot(desktop,'error');
  await phone.context().setOffline(true);await phone.evaluate(()=>ws.close(4008));await sleep(350);await shot(phone,'retry');
  await phone.context().setOffline(false);
  await phone.waitForFunction(()=>ws.readyState===1);
  fs.writeFileSync(process.env.LAB_CLOSE,'close');await phone.waitForFunction(()=>terminal);
  await shot(phone,'closed');
  await phone.goto(new URL('/watch',link).href);await shot(phone,'expired');
  check(report.errors.length===0,'page error');
 }finally{save();await b.close()}
}
run().catch(e=>{console.log('stopped',e.name,e.stack.match(/watch_matrix.cjs:[0-9:]+/g));process.exitCode=1});
