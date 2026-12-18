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
        const recent = new Set(request.recent || []);
        const metadata = (root, video) => {
            const caption = root.querySelector('[data-e2e="video-desc"], [data-e2e="video-title"], [data-e2e="discover-video-title"]');
            const cardImage = root.querySelector('.jingxuanVideoCard picture img, .jingxuanVideoCard img');
            result.Title = (caption?.textContent || cardImage?.getAttribute('alt') || '').trim().slice(0, 160) || null;
            result.CoverUrl = video?.poster || cardImage?.currentSrc || cardImage?.src || null;
        };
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
            if (media?.videoWidth > 0 && media.videoHeight > 0 && Number.isFinite(media.duration) && media.duration > 0) {
                if (recent.has(id)) result.Repeated = true;
                else if (!request.exclude.includes(id)) {
                    result.WorkId = id;
                    metadata(slide, media);
                    return result;
                }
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
            if (!/^[1-9][0-9]{14,21}$/.test(id) || !visible(card) || excluded.has(id) && !recent.has(id)) continue;
            const href = card.querySelector('.jingxuanVideoCard[href]')?.getAttribute('href');
            if (!href) continue;
            const url = new URL(href, site);
            if (url.origin === site && url.pathname === `/video/${id}`) {
                if (recent.has(id)) result.Repeated = true;
                else {
                    result.WorkId = id;
                    metadata(card, card.querySelector("video"));
                    return result;
                }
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
    const detailPlayer = detail?.querySelector(`${official('player-container')}.video_${request.id}`);
    const detailId = detailPlayer?.getAttribute('data-e2e-vid');
    const player = modal ? active : (!detailId || detailId === request.id ? detailPlayer : null);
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
        const comment = find('feed-comment-icon') || detailActions?.[1];
        const share = detailActions?.[3] || find('video-player-share');
        const toolbarCount = target => {
            const exact = target?.querySelector('[data-e2e$="-count"]');
            return panel.count(exact?.textContent ?? target?.textContent);
        };
        const profile = root.querySelector(official('user-info'));
        const author = profile?.querySelector('a[href^="/user/"],a[href^="https://www.douyin.com/user/"]');
        const follow = find('feed-follow-icon') || [...(profile?.querySelectorAll('button,[role="button"]') || [])]
            .find(button => /^(?:[+＋]\s*)?(关注|已关注|互相关注|取消关注)$/.test((button.getAttribute('aria-label') || button.innerText || '').trim()));
        const authorId = author?.pathname.match(/^\/user\/([A-Za-z0-9_-]+)\/?$/)?.[1] || null;
        const followLabel = (follow?.getAttribute('aria-label') || follow?.innerText || '').trim();
        const result = {
            AuthorId: authorId,
            AuthorName: author?.textContent.trim().replace(/^@/, '') || null,
            AuthorAvatar: profile?.querySelector('img')?.currentSrc || null,
            Following: authorId ? (/^(已关注|互相关注|取消关注)$/.test(followLabel) ? true :
                /^(?:[+＋]\s*)?关注$/.test(followLabel) ? false : null) : null,
            Likes: toolbarCount(like),
            Comments: toolbarCount(comment),
            Favorites: toolbarCount(favorite),
            Shares: toolbarCount(share),
            Liked: marker(like, 'video-player-is-digged', 'video-player-no-digged') ??
                (like && like === detailActions?.[0] ? like.classList.contains('YY2jg5f8') : null),
            Favorited: marker(favorite, 'video-player-is-collected', 'video-player-no-collect') ??
                (favorite && favorite === detailActions?.[2] ? favorite.classList.contains('YY2jg5f8') : null)
        };
        if (request.social === 'read') return result;
        if (request.social === 'follow' || request.social === 'unfollow') {
            if (!signedIn) return { ...result, Outcome: 'signed-out' };
            const desired = request.social === 'follow';
            if (!follow || !guard() || !authorId || authorId !== request.context?.ExpectedAuthor || result.Following !== !desired)
                return { ...result, Outcome: 'unavailable' };
            follow.click();
            return { ...result, Outcome: 'requested' };
        }
        if (request.social === 'danmaku') {
            const toggle = [...player.querySelectorAll('button,[role="switch"],[role="button"]')].find(item =>
                /^(关闭|隐藏|开启|打开|显示)弹幕$/.test((item.getAttribute('aria-label') || item.textContent.trim())));
            if (!toggle) return { ...result, Outcome: 'unavailable' };
            let view = panel.node;
            if (!view) {
                view = document.createElement('div');
                const button = document.createElement('button');
                button.className = 'tp-social-local-button';
                button.addEventListener('click', () => { if (guard() && toggle.isConnected) toggle.click(); });
                view.append(button);
                document.body.append(view);
                panel.restore = () => view.remove();
            }
            const label = toggle.getAttribute('aria-label') || toggle.textContent.trim();
            view.firstElementChild.textContent = /^(关闭|隐藏)/.test(label) ? '显示弹幕：开' : '显示弹幕：关';
            result.Shown = panel.show(view, request.right, guard, [], null, request.width);
            return result;
        }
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
                const headings = [...target.querySelectorAll('[data-e2e="comment-title"]')];
                result.Shown = panel.show(target, request.right, guard, headings, target.querySelector(official('comment-item')), request.width);
                result.CommentCount = target.querySelectorAll(official('comment-item')).length;
                if (result.Shown) panel.layoutComments('douyin', !signedIn);
                if (result.Shown && signedIn) panel.bindDrafts(request.context, 'douyin', request.id);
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
        result.Shown = panel.show(picker, request.right, guard, [heading], picker.querySelector('[type="checkbox"]')?.closest('label'), request.width);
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

    if (request.action !== 'step' && request.action !== 'holdFrame' && request.action !== 'shortArtwork') return null;
    const alternatives = player?.querySelectorAll('video');
    const media = player?.querySelector('xg-video-container video') ||
        (alternatives?.length === 1 ? alternatives[0] : null);
    if (request.action === 'shortArtwork') {
        if (!media) return null;
        const caption = player.querySelector('[data-e2e="video-desc"], [data-e2e="video-title"]');
        const meta = name => modal ? null : document.querySelector('meta[property="' + name + '"]')?.content;
        const artwork = {
            Title: (caption?.textContent || meta('og:title') || (modal ? '' : document.title) || '').trim().slice(0, 160),
            CoverAddress: (media.poster || meta('og:image') || '').slice(0, 1800)
        };
        if (request.posterOnly || media.seeking || media.readyState < 2 || !media.videoWidth || !media.videoHeight || media.mediaKeys ||
            media.getVideoPlaybackQuality().totalVideoFrames <= 0)
            return artwork;
        try {
            const canvas = document.createElement('canvas');
            const scale = Math.min(1, request.maxDimension / Math.max(media.videoWidth, media.videoHeight));
            canvas.width = Math.max(1, Math.round(media.videoWidth * scale));
            canvas.height = Math.max(1, Math.round(media.videoHeight * scale));
            canvas.getContext('2d').drawImage(media, 0, 0, canvas.width, canvas.height);
            const prefix = 'data:image/jpeg;base64,';
            const jpeg = canvas.toDataURL('image/jpeg', .68);
            if (jpeg.startsWith(prefix) && jpeg.length - prefix.length <= request.maxBase64)
                artwork.Jpeg = jpeg.slice(prefix.length);
        } catch (error) {
            // Cross-origin video may permit playback while restricting pixel reads.
            if (error.name !== 'SecurityError') throw error;
        }
        return artwork;
    }
    if (!player && request.action === 'step') {
        const candidates = modal ? container?.querySelectorAll(official('feed-active-video')) :
            detail?.querySelectorAll(official('player-container'));
        const wrong = [...(candidates || [])].some(node => {
            const id = node.getAttribute('data-e2e-vid') ||
                [...node.classList].map(name => /^video_([1-9][0-9]{14,21})$/.exec(name)?.[1]).find(Boolean);
            return id && id !== request.id;
        });
        return { WorkId: request.id, Mismatch: wrong, OpeningStage: wrong ? 'wrong-work' : 'work-container' };
    }
    const stateKey = Symbol.for('TwinPlay.DouyinPlayback');
    let state = window[stateKey];
    if (!state) {
        state = window[stateKey] = { media: null, serial: null, ended: false, playing: false };
        const style = document.createElement('style');
        style.textContent = `html,body{overflow:hidden!important;background:#08090a!important}
            body :not([data-twinplay-social-panel],[data-twinplay-social-panel] *){visibility:hidden!important}
            video[data-twinplay-douyin]{visibility:visible!important;position:fixed!important;inset:0!important;
            width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;
            object-fit:contain!important;object-position:center!important;transform:none!important;z-index:2147483647!important;background:#08090a!important}`;
        state.layout = style;
        document.addEventListener('play', event => {
            if (!(event.target instanceof HTMLMediaElement) || !state.held && !style.isConnected) return;
            if (state.held || event.target !== state.media || !matchesWork(state.id) || !state.playing || state.ended) {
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
        state.media?.pause();
        state.media = media;
        state.serial = null;
        state.ended = false;
        state.frameWatch = null;
        state.prepared = false;
        state.pendingPlay = null;
        state.lastSeek = -Infinity;
        media?.setAttribute('data-twinplay-douyin', '');
    }
    state.id = request.id;
    state.playing = !!request.play;
    if (request.action === 'holdFrame') {
        state.held = !!request.park;
        state.serial = null;
        state.frameWatch = null;
        state.pendingPlay = null;
        const paused = state.held ? document.querySelectorAll('video,audio') : media ? [media] : [];
        for (const element of paused) {
            element.muted = true;
            element.pause();
        }
        if (media && request.replayHistory && (media.currentTime > 0.04 || media.ended)) media.currentTime = 0;
        return {};
    }
    state.held = false;
    if (!media) return { WorkId: request.id, OpeningStage: 'video-element' };
    if (media.readyState === 0 || !Number.isFinite(media.duration) || media.duration <= 0)
        return { WorkId: request.id, OpeningStage: 'video-metadata' };

    const quality = media.getVideoPlaybackQuality();
    const frames = Math.max(media.webkitDecodedFrameCount || 0, quality.totalVideoFrames - quality.droppedVideoFrames);
    // Leave the official page's layout alone while its player boots offscreen.
    // The matching media has decoded by the time the cinema layout is shown.
    if (frames && !state.layout.isConnected) document.documentElement.appendChild(state.layout);
    if (state.layout.isConnected) {
        for (const other of document.querySelectorAll('video,audio')) {
            if (other === media) continue;
            other.muted = true;
            if (!other.paused) other.pause();
        }
    }
    function bufferedAhead(media) {
        const position = media.currentTime;
        const ranges = media.buffered;
        for (let index = 0; index < ranges.length; index++) {
            if (ranges.start(index) <= position + 0.05 && ranges.end(index) > position)
                return ranges.end(index) - position;
        }
        return 0;
    }

    if (request.warm) {
        media.muted = true;
        media.loop = false;
        media.preload = 'auto';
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
            Ready: state.prepared, Duration: media.duration, BufferedSeconds: bufferedAhead(media)
        };
    }

    function watchShortFrame() {
        const watch = state.frameWatch = {
            presented: 0, startedAtPosition: media.currentTime, retryAt: performance.now() + 350
        };
        media.requestVideoFrameCallback?.((_, metadata) => {
            if (state.frameWatch === watch && !watch.returnToTarget) {
                watch.presented = 1;
                watch.position = metadata.mediaTime;
            }
        });
        return watch;
    }
    media.loop = false;
    media.muted = request.muted;
    media.volume = request.volume;
    media.playbackRate = request.rate;
    const changed = state.serial !== request.serial;
    const wasPrepared = state.prepared;
    state.prepared = false;
    state.serial = request.serial;
    if (changed) {
        state.ended = false;
        state.lastSeek = -Infinity;
        if (request.firstShortFrame) state.frameWatch = null;
    }
    if (!request.measurePresentation && request.firstShortFrame) state.frameWatch = null;
    state.ended ||= media.ended && !changed && !request.firstShortFrame;
    const end = request.firstShortFrame ? media.duration - Math.min(.12, media.duration / 8) : media.duration;
    const position = Math.max(0, Math.min(request.position, end));
    const tolerance = request.play ? .75 : .08;
    const now = performance.now();
    const first = state.lastSeek === -Infinity;
    const openAtBufferedFrame = request.firstShortFrame && request.play && !request.replayHistory && !request.alignOpening;
    if (request.firstShortFrame && state.frameWatch?.presented &&
        Math.abs(state.frameWatch.position - position) > (request.play ? tolerance : .12))
        state.frameWatch = null;
    const watchPresented = request.measurePresentation && !state.frameWatch;
    if (watchPresented) watchShortFrame();
    const watch = state.frameWatch;
    const stalledPlayingFrame = watch && request.play && request.alignOpening && media.readyState >= 3 &&
        Math.abs(media.currentTime - watch.startedAtPosition) < .06 && bufferedAhead(media) >= .25;
    const refreshFrame = watch && request.firstShortFrame && request.measurePresentation &&
        (!request.play || stalledPlayingFrame) && !watch.presented && !watch.refreshed &&
        now >= watch.retryAt && media.readyState >= 2;
    // A prepared player can report playing while its clock stays on the parked frame.
    // Request a new frame at the target on this page and keep the intermediate seek covered.
    if (!state.ended && !media.seeking && (watch?.returnToTarget || refreshFrame || watchPresented && !request.play ||
        !openAtBufferedFrame && (first || (!request.firstShortFrame || request.alignOpening) && now - state.lastSeek >= 900) &&
            Math.abs(media.currentTime - position) > (first && !wasPrepared ? .08 : tolerance))) {
        let seek = position;
        if (watch?.returnToTarget) {
            watchShortFrame().refreshed = true;
        } else if (refreshFrame) {
            if (request.play && !media.paused) media.pause();
            watch.returnToTarget = true;
            seek = position < media.duration / 2 ? Math.min(media.duration - 0.01, position + 0.18) : Math.max(0, position - 0.18);
        }
        media.currentTime = seek;
        state.lastSeek = now;
    } else if (first && !media.seeking) {
        state.lastSeek = now;
    }
    if (request.play && !state.ended && !media.ended && media.paused && !state.pendingPlay &&
        !state.frameWatch?.returnToTarget && (!(request.replayHistory || state.frameWatch?.refreshed) || !media.seeking)) {
        const pending = state.pendingPlay = media.play();
        pending.catch(() => {}).finally(() => { if (state.pendingPlay === pending) state.pendingPlay = null; });
    }
    if ((!request.play || state.ended) && !media.paused) media.pause();

    return {
        WorkId: request.id, Ready: media.readyState >= 2 && media.videoWidth > 0 && media.videoHeight > 0,
        Seeking: media.seeking, Duration: media.duration, Position: media.currentTime, Paused: media.paused,
        Ended: state.ended, Width: media.videoWidth, Height: media.videoHeight, Rate: media.playbackRate,
        Frames: frames, Presented: state.frameWatch?.presented || 0, PresentedPosition: state.frameWatch?.position ?? 0,
        BufferedSeconds: bufferedAhead(media),
        OpeningStage: state.frameWatch?.returnToTarget ?
            (request.play ? 'refreshing-playing-frame' : 'refreshing-paused-frame') :
            media.seeking ? 'seeking' : media.readyState < 2 ? 'buffering' :
            !frames ? 'decoding' : !state.frameWatch?.presented ? 'presenting' : ''
    };
}
