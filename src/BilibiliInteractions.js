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
        const result = {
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
        if (social.action === 'like') {
            result.Outcome = signedOut ? 'signed-out' : result.Liked === null ? 'unavailable' :
                click(like, !work.part) ? 'requested' : 'unavailable';
            return result;
        }
        if (social.action === 'comments') {
            if (!commentsHost?.querySelector('bili-comments')) return result;
            if (commentShadow && !commentShadow.querySelector('style[data-twinplay-social]')) {
                const style = document.createElement('style');
                style.setAttribute('data-twinplay-social', '');
                style.textContent = `
                    :host-context([data-twinplay-social-panel]) #title { display:none!important; }
                    :host-context([data-twinplay-social-panel]) {
                        display:flex; flex-direction:column; min-height:100%; --bili-comments-title-display:none;
                    }
                    :host-context([data-twinplay-social-panel]) #header {
                        order:1; position:sticky; bottom:0; z-index:1; margin-top:auto;
                        padding-top:8px; background:#191d20;
                    }
                `;
                commentShadow.append(style);
            }
            result.Shown = panel.show(commentsHost, social.right, guard, [], null);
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
                    /^(添加到收藏夹|收藏夹|收藏)$/.test(item.textContent.trim()) && !item.closest('li,label')), picker.querySelector('.group-list,.fav-list,.content'));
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
