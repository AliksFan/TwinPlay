function douyinPage(request, panel) {
    'use strict';

    const site = 'https://www.douyin.com';
    if (location.origin !== site) return null;

    const visible = element => element && element.getClientRects().length > 0 &&
        getComputedStyle(element).visibility !== 'hidden';
    const official = name => `[data-e2e="${name}"]`;
    const isModal = id => location.pathname === '/jingxuan' && new URL(location.href).searchParams.get('modal_id') === id;
    const matchesWork = id => /^[1-9][0-9]{14,21}$/.test(id) &&
        (location.pathname === `/video/${id}` || location.pathname === `/video/${id}/` || isModal(id));

    if (request.action === 'account' || request.action === 'accountProfile') {
        const header = document.querySelector('#douyin-header');
        if (!header) return null;
        const login = [...header.querySelectorAll('button, [role="button"], a')]
            .some(element => visible(element) && /^(?:立即)?登录(?:\/注册)?$/.test((element.innerText || '').trim()));
        if (login) return { Outcome: 'signed-out' };

        const avatar = [...header.querySelectorAll(official('live-avatar'))].find(visible);
        const image = avatar?.querySelector('img[src]');
        if (!image || !visible(image) || !/^https:/.test(image.src)) return null;

        const profilePath = /^\/user\/(self|[A-Za-z0-9_-]{6,100})\/?$/;
        const profileId = url => {
            const match = url?.origin === site && profilePath.exec(url.pathname);
            return match && match[1] !== 'self' ? match[1] : null;
        };
        const accountText = text => {
            const value = text?.trim();
            return value && value.length <= 64 && !/^(头像|用户头像|个人主页|我|我的|avatar)$/i.test(value) ? value : null;
        };
        if (request.action === 'accountProfile') {
            if (!profilePath.test(location.pathname)) return null;
            const profile = document.querySelector('main, #douyin-right-container') || document.body;
            const accountNumber = profile?.innerText?.match(/(?:^|\n)\s*抖音号[：:]\s*([A-Za-z0-9_.-]{1,40})\b/);
            const uid = profile?.innerText?.match(/(?:^|\n)\s*UID[：:]\s*([0-9]{1,22})\b/i);
            const heading = profile.querySelector('[data-e2e="user-info-name"], [data-e2e="user-name"], h1');
            return { Outcome: 'signed-in', Handle: profileId(new URL(location.href)),
                Nickname: visible(heading) ? accountText(heading.innerText) : null,
                Number: accountNumber ? accountNumber[1] : null, Uid: uid ? uid[1] : null };
        }

        const ownLink = avatar.closest('a[href]') || avatar.querySelector('a[href]') ||
            document.querySelector('a[href="/user/self"], a[href="/user/self/"]');
        const ownPath = ownLink ? new URL(ownLink.href, site) : null;
        const nickname = [avatar.getAttribute('title'), image.getAttribute('alt'), ownLink?.getAttribute('title')]
            .map(accountText).find(Boolean);
        return { Outcome: 'signed-in', Nickname: nickname || null, Handle: profileId(ownPath),
            IdentityUrl: ownPath?.origin === site && profilePath.test(ownPath.pathname) ? site + ownPath.pathname : null };
    }

    if (request.action === 'feed') {
        const path = location.pathname;
        const text = document.body?.innerText || '';
        const result = { Matches: false, LoginRequired: false, CityRequired: false, Unavailable: false };
        const login = text.includes('扫码登录') && (text.includes('登录后') || text.includes('验证码'));
        if (request.channel !== 'Featured') {
            const query = new URL(location.href).searchParams;
            const loginButton = [...document.querySelectorAll('button')]
                .some(button => visible(button) && button.innerText.trim() === '登录');
            const expected = { Recommend: '/', Following: '/follow', Nearby: '/nearby' }[request.channel];
            result.LoginRequired = path === expected && (login || loginButton);
            result.CityRequired = request.channel === 'Nearby' &&
                /选择城市|切换城市/.test(text) && location.pathname === '/nearby';
            result.Unavailable = document.readyState === 'complete' && (
                text.includes('页面不见啦') || path !== expected && !!document.querySelector(official('douyin-navigation')));
            if (result.Unavailable || result.LoginRequired || query.has('modal_id') || path !== expected ||
                !(request.channel === 'Following' || request.channel === 'Recommend' && query.get('recommend') === '1'))
                return result;

            const active = [...document.querySelectorAll(official('feed-active-video'))].filter(visible);
            const avatar = [...document.querySelectorAll(`#douyin-header ${official('live-avatar')}`)].find(visible);
            if (!avatar)
                return result;
            const image = avatar.querySelector('img');
            if (image?.src) {
                const url = new URL(image.src);
                // This marker is used locally to invalidate deduplication. Signed query parameters are ignored.
                if (url.protocol === 'https:') result.AccountMarker = url.pathname;
            }
            result.Matches = true;
            if (active.length !== 1) return result;

            const slide = active[0];
            const id = slide.getAttribute('data-e2e-vid');
            if (!/^[1-9][0-9]{14,21}$/.test(id) || !slide.classList.contains(`video_${id}`)) return result;
            result.ActiveId = id;
            const media = slide.querySelector('xg-video-container video');
            if (!request.exclude.includes(id) && media?.videoWidth > 0 && media.videoHeight > 0 &&
                Number.isFinite(media.duration) && media.duration > 0) {
                result.WorkId = id;
                return result;
            }
            const box = slide.getBoundingClientRect();
            const x = Math.round((box.left + box.right) / 2);
            const y = Math.round(Math.min(innerHeight - 15, (box.top + box.bottom) / 2));
            if (slide.contains(document.elementFromPoint(x, y))) {
                result.ScrollX = x;
                result.ScrollY = y;
            }
            return result;
        }

        if (!/^\/jingxuan(?:\/|$)/.test(path) || new URL(location.href).searchParams.has('modal_id')) {
            result.Unavailable = document.readyState === 'complete';
            return result;
        }
        const list = document.querySelector('.jingxuanFeedList .jingxuan-scroll-element');
        result.Matches = !!list;
        if (!list) {
            result.LoginRequired = login;
            return result;
        }

        const excluded = new Set(request.exclude);
        const cards = [...list.querySelectorAll('.discover-video-card-item[data-aweme-id]')];
        for (const card of cards) {
            const id = card.getAttribute('data-aweme-id');
            if (excluded.has(id) || !/^[1-9][0-9]{14,21}$/.test(id) || !visible(card)) continue;
            const href = card.querySelector('.jingxuanVideoCard[href]')?.getAttribute('href');
            if (!href) continue;
            const url = new URL(href, site);
            if (url.origin === site && url.pathname === `/video/${id}`) {
                result.WorkId = id;
                return result;
            }
        }
        if (cards.length) cards[cards.length - 1].scrollIntoView({ block: 'end', behavior: 'instant' });
        result.LoginRequired = login;
        return result;
    }

    const interactions = request.action === 'interactions' || request.action === 'showComments' || request.action === 'locateInteraction';
    if (!matchesWork(request.id)) return { Mismatch: true, Outcome: 'mismatch' };
    const modal = isModal(request.id);
    const container = modal ? document.querySelector(official('modal-video-container')) : null;
    const active = container?.querySelector(`${official('feed-active-video')}[data-e2e-vid="${request.id}"].video_${request.id}`);
    const detail = document.querySelector(official('video-detail'));
    const player = modal ? active : detail?.querySelector(`${official('player-container')}.video_${request.id}`);
    if (request.action === 'workSocial' && panel) {
        if (!player) return null;
        const root = modal ? player : detail;
        const find = name => [...root.querySelectorAll(official(name))].find(node => node.getClientRects().length);
        const guard = () => player.isConnected && matchesWork(request.id) &&
            (!modal || document.querySelector(official('modal-video-container'))
                ?.querySelector(`${official('feed-active-video')}[data-e2e-vid="${request.id}"].video_${request.id}`) === player);
        // The detail route binds its toolbar to an explicit work ID but labels the stats
        // by position. Require the known four-item toolbar and the official share marker.
        const info = !modal && detail.querySelector(`${official('detail-video-info')}[data-e2e-aweme-id="${request.id}"]`);
        const stats = info?.querySelector?.('.NoBOOMd6');
        const detailActions = stats?.children.length === 4 &&
            Array.from(stats.children).slice(0, 3).every(node => node.matches('.o2tLobnl')) &&
            stats.children[3].matches(official('video-share-icon-container')) ? stats.children : null;
        const like = find('video-player-digg') || detailActions?.[0];
        const favorite = find('video-player-collect') || detailActions?.[2];
        const marker = (node, on, off) => {
            const state = node?.getAttribute('data-e2e-state');
            return state === on ? true : state === off ? false : null;
        };
        // Douyin's star click immediately mutates the default favorite. Its adjacent hover
        // popover is the official multi-folder chooser with its own Save button.
        const pickerSelector = '._KRDPUZX.semi-always-dark';
        const pickerScope = favorite?.parentElement;
        const picker = pickerScope?.querySelector(pickerSelector) ||
            pickerScope?.parentElement?.querySelector(pickerSelector);
        const signedIn = !!picker || !!document.querySelector('#douyin-header [data-e2e="live-avatar"] img[src]');
        const result = {
            Liked: marker(like, 'video-player-is-digged', 'video-player-no-digged') ??
                (like && like === detailActions?.[0] ? like.classList.contains('YY2jg5f8') : null),
            Favorited: marker(favorite, 'video-player-is-collected', 'video-player-no-collect') ??
                (favorite && favorite === detailActions?.[2] ? favorite.classList.contains('YY2jg5f8') : null)
        };
        if (request.social === 'read') return result;
        if (request.social === 'like') {
            if (!guard()) return { Outcome: 'mismatch' };
            if (!signedIn) return { ...result, Outcome: 'signed-out' };
            if (result.Liked === null) return { ...result, Outcome: 'unavailable' };
            like.click();
            return { ...result, Outcome: 'requested' };
        }
        if (request.social === 'comments') {
            let target = modal ? container.querySelector('#merge-all-comment-container') : detail.querySelector('#merge-all-comment-container');
            const opener = find('feed-comment-icon');
            if (modal && !target && opener && panel.operation !== request.workKey && guard()) {
                panel.operation = request.workKey;
                opener.click();
                panel.restore = () => {
                    if (guard() && container.querySelector('#merge-all-comment-container')) opener.click();
                };
                target = container.querySelector('#merge-all-comment-container');
            }
            target ||= (modal ? container : detail).querySelector(official('comment-list'));
            if (target) {
                const headings = [...target.querySelectorAll('[role="tablist"],[data-e2e="comment-title"]')];
                result.Shown = panel.show(target, request.right, guard, headings, target.querySelector(official('comment-item')));
                result.CommentCount = target.querySelectorAll(official('comment-item')).length;
            }
            return result;
        }
        if (request.social !== 'favorite') return result;
        if (!signedIn) return { ...result, Outcome: 'signed-out' };
        if (!picker && favorite && favorite === detailActions?.[2])
            return { ...result, Outcome: 'unavailable' };
        if (!picker || !favorite || !guard()) return result;

        if (panel.operation !== request.workKey) {
            panel.operation = request.workKey;
            const keepOpen = event => {
                if (guard() && (event.target === favorite || event.target === picker))
                    event.stopImmediatePropagation();
            };
            window.addEventListener('mouseleave', keepOpen, true);
            panel.restore = () => {
                window.removeEventListener('mouseleave', keepOpen, true);
                favorite.dispatchEvent(new MouseEvent('mouseleave'));
                picker.dispatchEvent(new MouseEvent('mouseleave'));
            };
            favorite.dispatchEvent(new MouseEvent('mouseenter'));
        }
        if (picker.classList.contains('SoCg1WZL')) {
            return panel.node === picker ? { ...result, Outcome: 'closed' } : result;
        }
        const heading = [...picker.querySelectorAll('span')].find(item => item.textContent.trim() === '选择收藏夹');
        result.Shown = panel.show(picker, request.right, guard, [heading], picker.querySelector('[type="checkbox"]')?.closest('label'));
        return result;
    }
    if (interactions) {
        const has = (root, name) => visible(root.querySelector(official(name)));
        const commentCount = root => [...root.querySelectorAll(official('comment-item'))].filter(visible).length;
        const danmakuCount = root => [...root.querySelectorAll('.danmu .danMuText')].filter(visible).length;
        if (request.action === 'locateInteraction') {
            if (!player) return {};
            const root = modal ? player : detail;
            const byText = (scope, pattern) => [...(scope?.querySelectorAll('button,[role="button"],[aria-label],[title]') || [])]
                .find(node => visible(node) && pattern.test((node.getAttribute('aria-label') || node.title || node.innerText || '').trim()));
            const find = name => [...root.querySelectorAll(official(name))].find(visible);
            let control;
            switch (request.target) {
                case 'Like': control = find('video-player-digg') || byText(root, /^(点赞|喜欢|取消点赞)$/); break;
                case 'Favorite': control = find('video-player-collect') || byText(root, /^(收藏|取消收藏)$/); break;
                case 'Follow': control = find('feed-follow-icon') ||
                    byText(root.querySelector(official('user-info')), /^(关注|已关注|互相关注)$/); break;
                case 'Danmaku': control = byText(player, /^(?:(?:开启|关闭|打开|显示|隐藏)弹幕|弹幕(?:开关|设置)?)$/) ||
                    [...player.querySelectorAll('[data-e2e*="danmaku"],[data-e2e*="danmu"]')]
                        .find(node => visible(node) && (node.matches('button,[role="button"],[role="switch"]') ||
                            /switch|toggle|setting/i.test(node.getAttribute('data-e2e')))) ||
                    [...player.querySelectorAll(official('danmaku-container'))].find(visible); break;
            }
            if (!control) return { WorkId: request.id, Ready: true, Located: false };
            control.scrollIntoView({ block: 'nearest', inline: 'nearest' });
            control.style.setProperty('outline', '2px solid #9fe2c3', 'important');
            control.style.setProperty('outline-offset', '3px', 'important');
            return { WorkId: request.id, Ready: true, Located: true };
        }
        if (modal) {
            if (!active) return {};
            const like = active.querySelector(official('video-player-digg'));
            const favorite = active.querySelector(official('video-player-collect'));
            const comments = active.querySelector(official('feed-comment-icon'));
            if (request.action === 'showComments' && !has(container, 'comment-list') && visible(comments)) comments.click();
            const toggleState = (node, on, off) => {
                const state = node?.getAttribute('data-e2e-state');
                return state === on ? true : state === off ? false : null;
            };
            return {
                WorkId: request.id, Ready: true,
                Danmaku: has(active, 'danmaku-container'), VisibleDanmaku: danmakuCount(active),
                Comments: visible(comments) || has(container, 'comment-list'), VisibleComments: commentCount(container),
                Like: visible(like), Favorite: visible(favorite),
                Follow: has(active, 'feed-follow-icon'), Share: has(active, 'video-player-share'),
                Liked: toggleState(like, 'video-player-is-digged', 'video-player-no-digged'),
                Favorited: toggleState(favorite, 'video-player-is-collected', 'video-player-no-collect')
            };
        }
        if (!player) return {};
        const comments = detail.querySelector(official('comment-list'));
        if (request.action === 'showComments' && visible(comments)) comments.scrollIntoView({ block: 'start' });
        const info = detail.querySelector(official('detail-video-info'));
        const author = detail.querySelector(official('user-info'));
        return {
            WorkId: request.id, Ready: true,
            Danmaku: has(player, 'danmaku-container'), VisibleDanmaku: danmakuCount(player),
            Comments: visible(comments), VisibleComments: commentCount(detail),
            Like: has(detail, 'video-player-digg') ||
                [...(info?.querySelectorAll('[aria-label], [title], [data-e2e]') || [])]
                    .some(node => visible(node) && /^(点赞|喜欢|取消点赞)$/.test(node.title || node.getAttribute('aria-label') || '')),
            Favorite: has(detail, 'video-player-collect') ||
                [...(info?.querySelectorAll('[aria-label], [title], [data-e2e]') || [])]
                    .some(node => visible(node) && /^(收藏|取消收藏)$/.test(node.title || node.getAttribute('aria-label') || '')),
            Follow: !!author && [...author.querySelectorAll('button')]
                .some(button => visible(button) && /^(关注|已关注|互相关注)$/.test(button.innerText.trim())),
            Share: has(detail, 'video-share-icon-container')
        };
    }

    if (request.action !== 'step') return null;
    const media = player?.querySelector('xg-video-container video');
    const stateKey = Symbol.for('TwinPlay.DouyinPlayback');
    let state = window[stateKey];
    if (!state) {
        state = window[stateKey] = { media: null, serial: null, ended: false, playing: false };
        const style = document.createElement('style');
        style.textContent = `html,body{overflow:hidden!important;background:#08090a!important}
            body :not([data-twinplay-social-panel],[data-twinplay-social-panel] *){visibility:hidden!important}
            video[data-twinplay-douyin]{visibility:visible!important;position:fixed!important;inset:0!important;
            width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;
            object-fit:cover!important;object-position:center!important;transform:none!important;z-index:2147483647!important;background:#08090a!important}
            video[data-twinplay-douyin][data-twinplay-portrait]{object-fit:contain!important}`;
        document.documentElement.appendChild(style);
        document.addEventListener('play', event => {
            if (!(event.target instanceof HTMLMediaElement)) return;
            if (event.target !== state.media || !matchesWork(state.id) || !state.playing || state.ended) {
                event.target.muted = true;
                event.target.pause();
            }
        }, true);
        document.addEventListener('ended', event => {
            if (event.target !== state.media || !matchesWork(state.id)) return;
            state.ended = true;
            // The room owns the decision to loop or select another work.
            event.stopImmediatePropagation();
        }, true);
    }

    if (media !== state.media) {
        state.media?.removeAttribute('data-twinplay-douyin');
        state.media?.removeAttribute('data-twinplay-portrait');
        state.media?.pause();
        state.media = media;
        state.serial = null;
        state.ended = false;
        state.frameWatch = null;
        state.prepared = false;
        media?.setAttribute('data-twinplay-douyin', '');
    }
    state.id = request.id;
    state.playing = request.play;
    for (const other of document.querySelectorAll('video,audio')) {
        if (other === media) continue;
        other.muted = true;
        if (!other.paused) other.pause();
    }
    if (!media || media.readyState === 0 || !Number.isFinite(media.duration) || media.duration <= 0) return {};

    media.toggleAttribute('data-twinplay-portrait', media.videoHeight > media.videoWidth);
    const quality = media.getVideoPlaybackQuality();
    const frames = Math.max(media.webkitDecodedFrameCount || 0, quality.totalVideoFrames - quality.droppedVideoFrames);
    if (request.warm) {
        media.muted = true;
        media.loop = false;
        state.playing = !frames;
        if (!frames && media.paused) media.play().catch(() => {});
        if (frames) {
            if (!media.paused) media.pause();
            if (!media.seeking && media.currentTime > 0.12) media.currentTime = 0;
        }
        state.prepared = frames > 0 && media.paused && !media.seeking && media.readyState >= 2 &&
            media.videoWidth > 0 && media.videoHeight > 0 && media.currentTime <= 0.12;
        return {
            WorkId: request.id, Width: media.videoWidth, Height: media.videoHeight, Frames: frames,
            Ready: state.prepared
        };
    }

    if (request.measurePresentation && !state.frameWatch) {
        const watch = state.frameWatch = { presented: 0 };
        media.requestVideoFrameCallback?.((_, metadata) => { watch.presented = metadata.presentedFrames; });
    }

    media.loop = false;
    media.muted = request.muted;
    media.volume = request.volume;
    media.playbackRate = request.rate;
    const position = Math.max(0, Math.min(request.position, media.duration));
    const changed = state.serial !== request.serial;
    const wasPrepared = state.prepared;
    state.prepared = false;
    state.serial = request.serial;
    if (changed) state.ended = false;
    state.ended ||= media.ended && !changed;
    const tolerance = request.play ? 0.75 : 0.08;
    if (!state.ended && !media.seeking && (changed && !wasPrepared || Math.abs(media.currentTime - position) > tolerance))
        media.currentTime = position;
    if (request.play && !state.ended && !media.ended && media.paused) media.play().catch(() => {});
    if ((!request.play || state.ended) && !media.paused) media.pause();

    return {
        WorkId: request.id, Ready: media.readyState >= 2 && media.videoWidth > 0 && media.videoHeight > 0,
        Seeking: media.seeking, Duration: media.duration, Position: media.currentTime, Paused: media.paused,
        Ended: state.ended, Width: media.videoWidth, Height: media.videoHeight, Rate: media.playbackRate,
        Frames: frames, Presented: state.frameWatch?.presented || 0
    };
}
