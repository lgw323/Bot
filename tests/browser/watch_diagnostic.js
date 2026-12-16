// Included only in a temporary test build and the standalone comparison page.
(async function measure(watch, next) {
    const start = performance.now(), elapsed = () => Math.round(performance.now() - start);
    const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
    const points = [[20, 5000], [75, 11500], [20, 6000], [1142, 9500]];
    const events = [];
    const record = (event, value = 0) => events.push([elapsed(), event, Number(value) || 0]);
    const finish = reason => {
        record('finish', reason);
        location.replace(next + '#' + encodeURIComponent(JSON.stringify(events)));
    };
    const note = document.createElement('p');
    note.style.cssText = 'background:#142035;color:white;padding:8px 14px;margin:0;font:16px sans-serif';
    document.body.prepend(note);
    note.textContent = '자동 진단 중입니다. 창을 앞에 두고 잠시 기다려 주세요.';
    try {
        while (!playerReady || (watch && ws?.readyState !== 1)) {
            if (elapsed() > 15000) return finish(1);
            await wait(100);
        }
        record('ready');
        for (const event of ['onStateChange', 'onAutoplayBlocked', 'onError']) {
            player.addEventListener(event, e => record(event, e.data));
        }
        const seek = player.seekTo.bind(player);
        player.seekTo = (t, ahead) => {
            record(ahead === true ? 'seekConfirmed' : 'seekPreview', t);
            return seek(t, ahead);
        };
        player.mute();
        const id = 'M7lc1UVf-VE';
        if (watch) {
            const input = document.getElementById('youtube-url-input');
            input.value = 'https://youtu.be/' + id;
            input.form.requestSubmit();
        } else player.playVideo();
        const valid = () => player.getVideoData()?.video_id === id &&
            player.getPlayerState() === 1 && (!watch || (!isSyncing && !playbackBlocked && ws?.readyState === 1));
        const begin = elapsed();
        while (!valid() || player.getDuration() < 1145 || player.getCurrentTime() < .4) {
            if (elapsed() - begin > 22000) return finish(2);
            await wait(200);
        }
        record('duration', player.getDuration());
        for (const [target, limit] of points) {
            note.textContent = (watch ? 'WATCH RELAY' : 'YouTube IFrame') + ' · ' + target + '초 탐색 확인 중';
            record('target', target);
            const at = elapsed();
            player.seekTo(target, true);
            let last = target, streak = 0;
            while (elapsed() - at < limit) {
                await wait(230);
                const time = player.getCurrentTime();
                record('position', +Number(time).toFixed(2));
                record('loaded', +Number(player.getVideoLoadedFraction()).toFixed(4));
                const near = Math.abs(time - target - (elapsed() - at) / 1000) < 2.3;
                streak = valid() && near && time - last > .08 ? streak + 1 : 0;
                if (streak === 3) break;
                last = time;
            }
            record(streak === 3 ? 'pass' : 'check', target);
        }
        finish(0);
    } catch { finish(3); }
})(__IS_WATCH__, '__NEXT__');
