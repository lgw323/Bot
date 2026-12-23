const {chromium}=require('playwright');
process.chdir(require('node:path').resolve(__dirname, '..'));
const assert=require('node:assert/strict');
(async()=>{
const browser=await chromium.launch({executablePath:process.env.TRIAL_CHROMIUM,headless:true, args:['--disable-background-networking']});
try {
 const p=await browser.newPage({viewport:{width:1160,height:900}});
 p.setDefaultTimeout(5000);
 const errors=[];
 p.on('pageerror',e=>errors.push(e.message));
 p.on('dialog',dialog=>dialog.accept());
 await p.route('**/*',route=>route.request().url().startsWith('http://127.0.0.1:39754/')?route.continue():route.abort());
 await p.goto('http://127.0.0.1:39754/');
 await p.getByText('오프라인 리허설',{exact:true}).waitFor();
 const click=async t=>p.getByRole('button',{name:t,exact:true}).click();
 const wait=t=>p.locator('#title').getByText(t).waitFor();
 await p.screenshot({path:'.artifacts/guide-wide.png',fullPage:true});
 await click('문자로 보기');await p.locator('#checks').getByText(/✓ 문자 전환/).waitFor();
 await click('아이콘 복원');await p.locator('#checks').getByText(/✓ 아이콘 모드/).waitFor();
 await click('다음 →'); await wait('계급장과 순위');await click('109레벨');
 await p.locator('#note').fill('글자 간격 확인');await click('이상 있음');
 await p.getByText('저장했습니다.').waitFor();
 await click('다음 →');await wait('합성 생일 축하');await click('합성 생일 축하');
 await p.locator('#checks').getByText(/✓ 축하 발송/).waitFor();
 await p.setViewportSize({width:375,height:812});await p.screenshot({path:'.artifacts/guide-mobile.png',fullPage:true});
 await click('← 이전');await wait('계급장과 순위');
 assert.equal(await p.locator('#note').inputValue(),'글자 간격 확인');
 await click('정상');await click('끊김 시각 기록');await p.getByText('체감 기록 1회').waitFor();
 const n=await p.locator('#jump option').count();
 for(let j=2;j<n;j++){
 await p.locator('#jump').selectOption(String(j));await p.waitForFunction(j=>document.querySelector('#title').textContent===document.querySelectorAll('option')[j].textContent.split('　')[1],j);
 if(j===3)await click('건너뛰기');
 assert.equal(await p.evaluate(()=>document.documentElement.scrollWidth>innerWidth),false);
 if(await p.getByText('HTTP 403',{exact:true}).count())await click('HTTP 403');
 if(await p.getByText('합성 이벤트 시작').count()){await click('합성 이벤트 시작');await p.locator('#checks').getByText(/✓ 시나리오 종료/).waitFor()}
 }
 console.log('browser steps',n,'errors',errors);
 assert.deepEqual(errors,[]);
 await p.locator('#stop').click();await p.getByText(/종료를 요청/).waitFor();
}finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1})
