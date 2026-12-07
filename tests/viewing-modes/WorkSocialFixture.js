(social, bili, douyin) => {
    const checks = [];
    const isBili = location.hostname === 'www.bilibili.com';
    const isBangumi = location.pathname.startsWith('/bangumi/');
    const isDetail = !isBili && location.pathname.startsWith('/video/');
    const name = isBangumi ? 'bilibili-bangumi' : isBili ? 'bilibili' : isDetail ? 'douyin-detail' : 'douyin';
    const frame = document.querySelector('#frame');
    const check = (ok, message) => { if (!ok) throw Error(message); checks.push(message); };
    const perform = (action, workKey = 'fixture') => social({action}, panel => isBili ?
        bili({path:isBangumi ? '/bangumi/play/ep29096' : '/video/BV1Kb411W75N', part:isBangumi ? 0 : 2},
            null, {action,right:68,workKey}, panel,
            () => window.fixtureIdentity ? {episodeId:isBangumi ? '29096' : null} : null) :
        douyin({action:'workSocial',id:'7516480886684568891',social:action,right:68,workKey}, panel));
    const htmlPanel = () => document.querySelector('[data-twinplay-social-panel]');
    const bounds = node => node.getBoundingClientRect().toJSON();
    const frameBefore = bounds(frame);
    const counters = window.fixtureCounts;
    try {
        const loginMark = document.createElement('div');
        loginMark.className = 'header-avatar-unlogin-entry';
        const signedInNodes = isBili ? [] : [...document.querySelectorAll('#douyin-header,._KRDPUZX')];
        const parents = signedInNodes.map(node => node.parentElement);
        signedInNodes.forEach(node => node.remove());
        if (isBili) document.body.append(loginMark);
        check(perform('like').Outcome === 'signed-out' && perform('favorite').Outcome === 'signed-out' &&
            counters.like === 0 && counters.favorite === 0, 'signed-out write entries return the login outcome without dispatch');
        loginMark.remove();
        signedInNodes.forEach((node, index) => parents[index].append(node));
        check(perform('read').Liked === false && counters.like === 0, 'read unselected official marker without a write');
        check(perform('like').Outcome === 'requested' && counters.like === 1 && perform('read').Liked === true,
            'only explicit like dispatches one action and official marker reports it');
        check(perform('like').Outcome === 'requested' && counters.like === 2 && perform('read').Liked === false,
            'explicit unlike updates the official marker');
        check(perform('comments').Shown && htmlPanel().matches(':popover-open'), 'comment pane is owned by the existing document');
        const pane = htmlPanel();
        const scope = isBili ? pane.querySelector('bili-comments').shadowRoot : pane;
        check(getComputedStyle(scope.querySelector('#title')).display === 'none', 'comments heading is removed');
        const editor = scope.querySelector('textarea');
        editor.focus();
        editor.value = '本地模拟评论';
        check(counters.send === 0, 'editing the official input does not send');
        scope.querySelector('.send').click();
        check(counters.send === 1, 'explicit send reaches the mounted official control');
        if (isBili) window.fixtureIdentity = false;
        else history.replaceState(null, '', isDetail ? '/video/7707961535838080294' : '/jingxuan?modal_id=7707961535838080294');
        scope.querySelector('.send').click();
        check(counters.send === 1 && !htmlPanel(), 'stale open composer rejects the next write');
        check(perform('like').Outcome === 'mismatch' && counters.like === 2, 'stale like rejects the next write');
        if (isBili) window.fixtureIdentity = true;
        else history.replaceState(null, '', isDetail ? '/video/7516480886684568891' : '/jingxuan?modal_id=7516480886684568891');
        perform('close');
        if (isDetail) {
            check(perform('favorite','new').Outcome === 'unavailable' && counters.favorite === 0,
                'the detail route never turns its immediate star toggle into a chooser');
            check(perform('comments','new').Shown, 'the detail route can reopen its own comments');
        } else {
            check(perform('favorite','new').Shown && counters.favorite === (isBili ? 1 : 0) && counters.confirm === 0,
                'favorite picker opens without changing favorite membership');
            check(perform('favorite','new').Shown && counters.confirm === 0, 'polling the picker does not confirm');
            const choice = htmlPanel().querySelector('[type="checkbox"]');
            choice.click();
            check(choice.checked && counters.confirm === 0, 'choose a folder without confirming');
            htmlPanel().querySelector('.confirm').click();
            check(counters.confirm === 1 && counters.bulkLike === 0, 'only explicit confirmation writes the folder and a like never holds');
        }
        check(JSON.stringify(frameBefore) === JSON.stringify(bounds(frame)), 'opening the pane preserves all frame edges');
        const wide = bounds(htmlPanel());
        const wideViewport = innerWidth;
        window.fixtureMeasure = () => {
            const narrow = bounds(htmlPanel());
            const before = JSON.stringify(bounds(frame));
            perform('close');
            const after = JSON.stringify(bounds(frame));
            return { Ok: innerHeight > innerWidth && narrow.width < wide.width && narrow.right === innerWidth - 68 &&
                before === after && !htmlPanel(),
                name, wide, narrow, wideViewport, narrowViewport:[innerWidth, innerHeight], frameSame:before === after, stage:'portrait resize and close' };
        };
        return { Ok:true, name, checks, counters, wide, frame:frameBefore };
    } catch (error) {
        return { Ok:false, name, checks, counters, error:String(error) };
    }
}
