((work, action, social, panel, playbackIdentity) => {
    if (window.top !== window || location.origin !== 'https://www.bilibili.com') return null;
    if (location.pathname.replace(/\/$/, '') !== work.path) return null;
    if (work.part && Number(new URLSearchParams(location.search).get('p') || '1') !== work.part) return null;
    const comments = work.part ? '#commentapp' : '#comment-module';
    const selectors = work.part ? {
        Comments: comments, Like: '.video-toolbar-container .video-like',
        Favorite: '.video-toolbar-container .video-fav', Coin: '.video-toolbar-container .video-coin',
        Follow: '.up-info-container .follow-btn'
    } : {
        Comments: comments, Like: '.toolbar #like_info',
        Favorite: '.toolbar #ogv_weslie_tool_favorite_info', Coin: '.toolbar #ogv_weslie_tool_coin_info',
        Follow: '#ogv-weslie-media-info-follow, #player-follow'
    };
    function node(selector) {
        return Array.from(document.querySelectorAll(selector)).find(element =>
            element.getClientRects().length > 0 && !element.matches('[disabled],[aria-disabled="true"]'));
    }
    if (social) {
        const identity = playbackIdentity();
        if (!identity) return { Outcome: 'mismatch' };
        const guard = () => {
            const current = playbackIdentity();
            return current && current.episodeId === identity.episodeId &&
                location.pathname.replace(/\/$/, '') === work.path &&
                (!work.part || Number(new URLSearchParams(location.search).get('p') || '1') === work.part);
        };
        const like = node(selectors.Like);
        const favorite = node(selectors.Favorite);
        const state = (target, on, off) => {
            if (!target) return null;
            const pressed = target.getAttribute('aria-pressed');
            if (pressed === 'true' || pressed === 'false') return pressed === 'true';
            if (target.matches('.on,.active,.is-active,[data-state="active"]') ||
                target.querySelector('.on,.active,.is-active')) return true;
            const label = target.getAttribute('title') || target.getAttribute('aria-label') || '';
            return on.test(label) ? true : off.test(label) ? false : null;
        };
        const submission = work.part && window.__INITIAL_STATE__?.videoData;
        const data = submission?.bvid === work.path.split('/').at(-1) ? submission : null;
        const stat = data?.stat;
        const author = data?.owner;
        const follow = node(selectors.Follow);
        const authorId = author?.mid ? String(author.mid) : null;
        const followLabel = (follow?.getAttribute('aria-label') || follow?.innerText || '').trim();
        const result = {
            AuthorAvatar: author?.face || null,
            AuthorName: author?.name || null,
            AuthorId: authorId,
            PlayingEpisodeId: identity.episodeId ? String(identity.episodeId) : null,
            Following: authorId ? (/^(已关注|互相关注|取消关注)$/.test(followLabel) ? true :
                /^(?:[+＋]\s*)?关注$/.test(followLabel) ? false : null) : null,
            Likes: panel.count(stat?.like),
            Comments: panel.count(stat?.reply),
            Favorites: panel.count(stat?.favorite),
            Shares: panel.count(stat?.share),
            Coins: panel.count(stat?.coin),
            Danmaku: panel.count(stat?.danmaku),
            Liked: state(like, /已点赞|取消点赞/, /^点赞(?:$|[（(])/),
            Favorited: state(favorite, /已收藏|取消收藏/, /^收藏(?:$|[（(])/)
        };
        const commentsHost = node(selectors.Comments);
        const commentShadow = commentsHost?.querySelector('bili-comments')?.shadowRoot;
        const commentHeader = commentShadow?.querySelector('bili-comments-header-renderer');
        const signedOut = commentHeader?.commentBoxDisabledState?.source === 'unlogin' ||
            !!commentHeader?.shadowRoot?.querySelector('#disabled-commentbox #edit button') ||
            !!document.querySelector('.header-avatar-unlogin-entry,.header-avatar-unlogin-wrap,.header-login-entry');
        const click = (target, shortPress = false) => {
            if (!guard() || !target?.isConnected || target.matches('.disable,[disabled],[aria-disabled="true"]')) return false;
            target.setAttribute('data-twinplay-social-opener', '');
            try {
                if (shortPress) {
                    // Bangumi's toolbar distinguishes a short press from the triple-action hold.
                    target.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0, buttons: 1 }));
                    target.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, button: 0, buttons: 0 }));
                } else target.click();
            }
            finally { target.removeAttribute('data-twinplay-social-opener'); }
            return true;
        };
        if (social.action === 'read') return result;
        if (social.action === 'follow' || social.action === 'unfollow') {
            if (signedOut) return { ...result, Outcome: 'signed-out' };
            const desired = social.action === 'follow';
            if (!authorId || authorId !== social.context?.ExpectedAuthor || result.Following !== !desired)
                return { ...result, Outcome: 'unavailable' };
            // On some submission pages the followed button opens its native action list.
            // Only invoke an exact cancel-follow control in the same author's section.
            const section = follow?.closest('.up-info-container');
            const cancel = !desired && section && [...section.querySelectorAll('button,[role="button"],.follow-dropdown-item,.follow-btn-item')]
                .find(item => item !== follow && (item.getAttribute('aria-label') || item.textContent.trim()) === '取消关注');
            let sent;
            if (cancel) sent = click(cancel);
            else if (section && !desired && followLabel !== '取消关注' &&
                follow.querySelector('[class*="arrow"],[class*="dropdown"]')) {
                const event = new MouseEvent('mouseenter');
                follow.dispatchEvent(event);
                const target = [...section.querySelectorAll('button,[role="button"],.follow-dropdown-item,.follow-btn-item')]
                    .find(item => item !== follow && item.textContent.trim() === '取消关注');
                sent = click(target);
            } else sent = click(follow);
            return { ...result, Outcome: sent ? 'requested' : 'unavailable' };
        }
        if (social.action === 'coin') {
            if (signedOut) return { ...result, Outcome: 'signed-out' };
            const coin = node(selectors.Coin);
            if (!coin) return result;
            const pickerSelector = '.coin-wrap,.bili-dialog-m .coin-box,.bili-dialog-m .coin-dialog,.coin-dialog,[role="dialog"]';
            const findPicker = () => [...document.querySelectorAll(pickerSelector)].find(candidate =>
                candidate.getClientRects().length && /投币|硬币/.test(candidate.textContent) &&
                [...candidate.querySelectorAll('button,[role="button"],.coin-bottom .bi-btn')].some(button =>
                    /^(确定|确认|投币|确认投币|立即投币)$/.test(button.textContent.trim())));
            let picker = findPicker();
            if (panel.node && !picker) return { ...result, Outcome: 'closed' };
            if (!picker && panel.operation !== social.workKey) {
                panel.operation = social.workKey;
                click(coin);
                picker = findPicker();
            }
            if (picker) {
                panel.restore ||= () => { if (guard()) click(picker.closest('.bili-dialog-m,.coin-dialog,[role="dialog"]')
                    ?.querySelector('.close,.close-btn,.bili-dialog-close,[aria-label="关闭"]')); };
                result.Shown = panel.show(picker, social.right, guard, [], null, social.width);
            }
            return result;
        }
        if (social.action.startsWith('danmaku-')) {
            if (social.action === 'danmaku-sync' && signedOut) return { ...result, Outcome: 'signed-out' };
            const id = social.action.slice('danmaku-'.length);
            const find = () => window.__twinPlayDanmakuPanel?.(id, false);
            let view = find();
            if (panel.operation !== social.workKey) {
                panel.operation = social.workKey;
                window.__twinPlayDanmakuPanel?.(id, true);
                view = find();
            }
            if (view) {
                panel.restore ||= () => { if (guard()) window.__twinPlayDanmakuPanel?.(id, 'close'); };
                result.Shown = panel.show(view, social.right, guard, [], null, social.width);
            }
            return result;
        }
        if (social.action === 'like') {
            result.Outcome = signedOut ? 'signed-out' : result.Liked === null ? 'unavailable' :
                click(like, !work.part) ? 'requested' : 'unavailable';
            return result;
        }
        if (social.action === 'comments') {
            if (!commentsHost?.querySelector('bili-comments')) return result;
            result.Shown = panel.show(commentsHost, social.right, guard, [], null, social.width);
            if (result.Shown) panel.layoutComments('bilibili', signedOut,
                commentHeader?.shadowRoot?.querySelector('#disabled-commentbox'));
            if (result.Shown && !signedOut) panel.bindDrafts(social.context, 'bilibili',
                data?.aid ?? window.__playinfo__?.result?.arc?.aid);
            result.CommentCount = commentShadow?.querySelectorAll('bili-comment-thread-renderer').length || 0;
            return result;
        }
        if (social.action !== 'favorite') return result;
        if (signedOut || document.querySelector('.bili-mini-login,.mini-login-container'))
            return { ...result, Outcome: 'signed-out' };
        if (!favorite) return result;
        const pickerSelector = '.collection-m-exp,.bili-dialog-m .fav-wrap,.fav-dialog .fav-wrap,.fav-dialog,.favorite-dialog';
        const findPicker = () => node(pickerSelector) || [...document.querySelectorAll('[role="dialog"]')]
            .find(dialog => dialog.getClientRects().length && [...dialog.querySelectorAll('h1,h2,h3,[class*="title"]')]
                .some(title => title.textContent.trim() === '添加到收藏夹'));
        if (panel.node && (!panel.node.isConnected || panel.node.hidden || panel.node.style.display === 'none'))
            return { ...result, Outcome: 'closed' };
        let picker = findPicker();
        if (!picker && panel.operation !== social.workKey) {
            panel.operation = social.workKey;
            click(favorite);
        }
        picker ||= findPicker();
        if (picker) {
            if (!panel.restore) {
                const close = picker.closest('.collection-m-exp,.bili-dialog-m,.fav-dialog,.favorite-dialog,[role="dialog"]')
                    ?.querySelector('.close,.close-btn,.bili-dialog-close,[aria-label="关闭"]');
                panel.restore = () => { if (guard()) click(close); };
            }
            result.Shown = panel.show(picker, social.right, guard,
                [...picker.querySelectorAll('.fav-title,.dialog-title,.title')].filter(item =>
                    /^(添加到收藏夹|收藏夹|收藏)$/.test(item.textContent.trim()) && !item.closest('li,label')), picker.querySelector('.group-list,.fav-list,.content'), social.width);
        }
        return result;
    }
    if (action) {
        // A TwinPlay action opens and scrolls the official page. The user operates the page.
        const target = selectors[action] && node(selectors[action]);
        if (!target) return false;
        target.scrollIntoView({ block: action === 'Comments' ? 'start' : 'center', behavior: 'instant' });
        return true;
    }
    return {
        Comments: !!node(selectors.Comments), Danmaku: !!document.querySelector('#bilibili-player .bpx-player-dm-switch'),
        Like: !!node(selectors.Like), Favorite: !!node(selectors.Favorite), Coin: !!node(selectors.Coin),
        Follow: !!node(selectors.Follow)
    };
})
