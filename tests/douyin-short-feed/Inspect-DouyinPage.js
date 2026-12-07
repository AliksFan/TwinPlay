(() => {
    const visible = element => element.getClientRects().length > 0 &&
        getComputedStyle(element).visibility !== 'hidden';
    const path = location.origin + location.pathname;
    const text = document.body?.innerText || '';
    const words = ['推荐', '关注', '同城', '精选', '选择城市', '切换城市', '登录后', '立即登录',
        '扫码登录', '安全验证', '评论', '收藏', '弹幕', '分享', '下一个视频', '页面不存在'];
    const modal = new URL(location.href).searchParams.get('modal_id');
    const safe = value => /^[\w-]{1,64}$/.test(value || '') ? value : null;
    const notes = element => [element.tagName, safe(element.id), safe(element.getAttribute('data-e2e')),
        safe(element.getAttribute('data-aweme-id')), safe(element.getAttribute('data-video-id'))];
    const videos = Array.from(document.querySelectorAll('video')).filter(visible).slice(0, 6).map(video => {
        const parents = [];
        for (let node = video; node && parents.length < 12; node = node.parentElement) parents.push(notes(node));
        return { ready: video.readyState, paused: video.paused, seconds: video.currentTime,
            duration: Number.isFinite(video.duration) ? video.duration : null, width: video.videoWidth,
            height: video.videoHeight, frames: video.getVideoPlaybackQuality().totalVideoFrames, parents };
    });
    const links = Array.from(document.querySelectorAll('a[href]')).filter(visible).map(a => {
        const url = new URL(a.href, location.href);
        const label = a.innerText.trim();
        const id = url.searchParams.get('modal_id');
        if (/^\/(?:video|note)\/\d+$/.test(url.pathname) || /^\d{15,22}$/.test(id || '') || /^(推荐|关注|同城|精选)$/.test(label))
            return { label: words.includes(label) ? label : null, host: url.hostname, path: url.pathname, id };
    }).filter(Boolean).slice(0, 25);
    const controls = Array.from(document.querySelectorAll('[data-e2e], [aria-label], [title]'))
        .filter(visible).filter(node => [node.getAttribute('aria-label'), node.getAttribute('title'),
            node.getAttribute('data-e2e')].some(value => value && /评论|弹幕|关注|喜欢|收藏|分享|下一个|登录|comment|danmu|follow|like|collect|share|next|login/i.test(value)))
        .slice(0, 35).map(node => [notes(node), ...['aria-label', 'title'].map(name => {
            const value = node.getAttribute(name);
            return value && /^(?:点击|打开|关闭|开启|发送|查看)?(?:评论|弹幕|关注|喜欢|点赞|收藏|分享|下一个视频|登录|复制链接)$/.test(value) ? value : null;
        })]);
    const gates = ['请登录', '登录后', '登录解锁', '验证码', '安全验证', '暂时没有', '暂无', '未关注',
        '加载失败', '网络异常', '获取失败', '异常', '验证', '同城', '定位', '选择城市', '切换城市',
        '立即登录', '点击登录', '未登录', '登录抖音', '首页', '正在加载'];
    const feedAttributes = [...new Set(Array.from(document.querySelectorAll('[data-e2e]'))
        .filter(visible).map(node => safe(node.getAttribute('data-e2e'))))].slice(0, 90);
    return { path, modal: /^\d{15,22}$/.test(modal || '') ? modal : null,
        state: document.readyState, markers: [...words, ...gates].filter(word => text.includes(word)),
        textLength: text.length, links, videos, controls, feedAttributes };
})()
