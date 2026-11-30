// The official page owns login, media delivery and quality. The room owns the media clock.
(() => {
    const bangumiPath = /^\/bangumi\/play\/(ep|ss)([1-9][0-9]{0,18})\/?$/;
    if (window.top !== window || location.origin !== 'https://www.bilibili.com' ||
        !/^\/video\/BV[A-Za-z0-9]{10}\/?$/.test(location.pathname) && !bangumiPath.test(location.pathname)) return;

    let settings = false;
    const style = document.createElement('style');
    style.textContent = [
        'html[data-twinplay-watch], html[data-twinplay-watch] body {overflow:hidden!important;background:#08090a!important}',
        'html[data-twinplay-watch] body {visibility:hidden!important}',
        'html[data-twinplay-watch] #bilibili-player {visibility:visible!important;position:fixed!important;inset:0!important;width:100vw!important;height:100vh!important;margin:0!important;z-index:2147483647!important;pointer-events:none!important}',
        'html[data-twinplay-watch] #bilibili-player :is(.bpx-player-container,.bpx-player-primary-area,.bpx-player-video-area,.bpx-player-video-wrap) {position:absolute!important;inset:0!important;width:100%!important;height:100%!important}',
        'html[data-twinplay-watch] #bilibili-player video {width:100%!important;height:100%!important;object-fit:contain!important}',
        'html[data-twinplay-watch] #bilibili-player :is(.bpx-player-control-wrap,.bpx-player-sending-area,.bpx-player-top-wrap,.bpx-player-ending-wrap,.bpx-player-context-area,.bpx-player-state-play,.bpx-player-toast-auto,.bpx-player-dialog-area) {display:none!important}',
        'html[data-twinplay-watch][data-twinplay-danmaku-measure] #bilibili-player :is(.bpx-player-sending-area,.bpx-player-dm-setting-wrap) {display:block!important;visibility:hidden!important}',
        'html[data-twinplay-danmaku-advanced] #bilibili-player .bpx-player-dm-setting-wrap {display:block!important}'
    ].join('\n');
    function layout() {
        const html = document.documentElement;
        if (!html) return;
        html.toggleAttribute('data-twinplay-watch', !settings);
        if (!settings) html.removeAttribute('data-twinplay-danmaku-advanced');
        if (!style.isConnected) html.append(style);
    }
    layout();
    if (!document.documentElement) document.addEventListener('DOMContentLoaded', layout, { once: true });
    const alignment = typeof alignmentOnly !== 'undefined' && alignmentOnly;
    const post = message => window.chrome?.webview?.postMessage(message);
    let officialControlEvent = false;
    let lastPointer = -Infinity;
    window.addEventListener('pointermove', () => {
        if (!settings && !alignment && performance.now() - lastPointer > 100) {
            lastPointer = performance.now();
            post('pointerMove');
        }
    }, true);
    for (const type of ['keydown', 'keyup', 'keypress', 'pointerdown', 'click', 'dblclick', 'contextmenu']) {
        window.addEventListener(type, event => {
            if (settings || officialControlEvent) return;
            if (!alignment && event.key === 'Tab') return;
            if (!alignment && type === 'keydown' && !event.repeat && !event.isComposing && event.keyCode !== 229 &&
                !event.target?.closest?.('input,textarea,select,[contenteditable]:not([contenteditable="false"])') &&
                !event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey) {
                const action = { ' ': 'playbackToggle', ArrowLeft: 'seekBack', ArrowRight: 'seekForward',
                    Escape: 'fullscreenExit', o: 'skipIntro', O: 'skipIntro' }[event.key];
                if (action) post(action);
            }
            if (!alignment && type === 'dblclick') post('fullscreenToggle');
            event.preventDefault();
            event.stopImmediatePropagation();
        }, true);
    }

    // WebView serializes some JS numbers with a decimal point. Keep identities as exact digits.
    function cidText(value) {
        if (typeof value === 'number')
            return Number.isSafeInteger(value) && value > 0 ? String(value) : null;
        if (typeof value !== 'string' || !/^[0-9]+(?:\.0+)?$/.test(value)) return null;
        const digits = value.split('.')[0].replace(/^0+/, '');
        return digits && (digits.length < 19 || digits.length === 19 && digits <= '9223372036854775807')
            ? digits : null;
    }

    let seasonList;
    function readSeason(command, result) {
        if (!seasonList) {
            seasonList = {};
            const query = command.episodeId ? 'ep_id=' + command.episodeId : 'season_id=' + command.seasonId;
            // Request only the season catalog, inside the official page's own WebView session.
            fetch('https://api.bilibili.com/pgc/view/web/season?' + query, { credentials: 'include' })
                .then(response => response.json())
                .then(response => {
                    const data = response.result;
                    const seasonId = cidText(data?.season_id);
                    if (response.code !== 0 || !seasonId || !Array.isArray(data.episodes) ||
                        command.seasonId && seasonId !== command.seasonId) {
                        seasonList = { listUnavailable: true };
                        return;
                    }
                    const parts = data.episodes.filter(episode => episode.section_type === 0 && !episode.is_view_hide)
                        .flatMap(episode => {
                            const id = cidText(episode.id);
                            const cid = cidText(episode.cid);
                            if (!id || !cid || !/^BV[A-Za-z0-9]{10}$/.test(episode.bvid)) return [];
                            return [{ episodeId: id, cid, bvid: episode.bvid,
                                title: String(episode.long_title || episode.show_title || episode.title || data.title || '').slice(0, 200) }];
                        });
                    seasonList = parts.length ? { seasonId, showTitle: String(data.title || '').slice(0, 200),
                        parts: parts.map((part, index) => ({ ...part, part: index + 1 })) } :
                        { listUnavailable: true };
                }).catch(() => { seasonList = { listUnavailable: true }; });
        }
        Object.assign(result, seasonList);
    }

    function matchesVideo(command) {
        return location.pathname.replace(/\/$/, '') === '/video/' + command.bvid &&
            Number(new URLSearchParams(location.search).get('p') || '1') === command.part;
    }

    function bangumiPlayer(command, result) {
        const page = location.pathname.match(bangumiPath);
        if (!page || (command.episodeId ? page[1] !== 'ep' || page[2] !== command.episodeId :
            page[1] !== 'ss' || page[2] !== command.seasonId)) {
            result.mismatch = true;
            return null;
        }
        if (command.pages) readSeason(command, result);

        const player = window.player;
        const root = document.getElementById('bilibili-player');
        const video = player?.mediaElement?.();
        const manifest = player?.getManifest?.();
        const response = window.__playinfo__;
        const playInfo = response?.result;
        const episodeId = cidText(playInfo?.play_view_business_info?.episode_info?.ep_id);
        const seasonId = cidText(playInfo?.play_view_business_info?.season_info?.season_id);
        const cid = cidText(playInfo?.arc?.cid);
        result.episodeId = episodeId || command.episodeId;
        if (!response) return null;
        if (episodeId && (command.episodeId && episodeId !== command.episodeId ||
            command.seasonId && seasonId && seasonId !== command.seasonId ||
            command.cid && cid && cid !== command.cid ||
            command.bvid && playInfo.arc?.bvid && playInfo.arc.bvid !== command.bvid)) {
            result.mismatch = true;
            if (!settings) video?.pause();
            return null;
        }
        if (response.code !== 0 || playInfo?.play_video_type !== 'whole') {
            if (!settings) video?.pause();
            result.access = playInfo?.play_video_type === 'preview' ? 'trial' : 'unavailable';
            return null;
        }
        if (!episodeId || !seasonId || !cid || !(video instanceof HTMLVideoElement) ||
            !root?.contains(video) || !manifest?.episodeId || !manifest.cid)
            return null;
        if (cidText(manifest.episodeId) !== episodeId || cidText(manifest.seasonId) !== seasonId ||
            cidText(manifest.cid) !== cid) {
            if (!settings) video.pause();
            result.mismatch = true;
            return null;
        }
        result.cid = cid;
        return { player, root, video };
    }

    if (typeof alignmentOnly !== 'undefined' && alignmentOnly) {
        const encrypted = new WeakSet();
        window.addEventListener('encrypted', event => encrypted.add(event.target), true);
        window.addEventListener('play', event => {
            if (event.target instanceof HTMLMediaElement) event.target.pause();
        }, true);
        let seek;
        Object.defineProperty(window, '__twinPlayAlignment', { value: command => {
            let video;
            if (command.episodeId) {
                const result = {};
                video = bangumiPlayer(command, result)?.video;
                if (result.mismatch) return { status: 'source' };
                if (result.access) return { status: 'access' };
                if (!video) return null;
            } else {
                if (!matchesVideo(command)) return { status: 'source' };
                const state = window.__INITIAL_STATE__;
                const pages = state?.videoData?.pages;
                if (!Array.isArray(pages)) return null;
                const cid = cidText(pages.find(page => page.page === command.part)?.cid);
                if (!cid || state.videoData.bvid !== command.bvid || cidText(state.cid) !== cid ||
                    command.cid && command.cid !== cid) return { status: 'source' };
                const player = window.player;
                video = player?.mediaElement?.();
                const identity = player?.__getUserParams?.()?.input;
                if (!(video instanceof HTMLVideoElement) || !document.getElementById('bilibili-player')?.contains(video) ||
                    identity?.bvid !== command.bvid || cidText(identity.cid) !== cid ||
                    (identity.p != null && Number(identity.p) !== command.part)) return null;
            }
            if (video.mediaKeys || encrypted.has(video)) return { status: 'protected' };
            if (video.error?.code === MediaError.MEDIA_ERR_SRC_NOT_SUPPORTED) return { status: 'unsupported' };
            if (!video.paused) video.pause();

            const duration = video.duration;
            if (!Number.isFinite(duration) || duration <= 0) return null;
            const result = { duration };
            const target = command.position;
            if (target < 0 || target >= duration) return { ...result, status: 'boundary' };
            const atTarget = () => Math.abs(video.currentTime - target) <= 0.015;
            if (!seek || seek.serial !== command.serial || seek.video !== video ||
                (!atTarget() && performance.now() - seek.issued >= 350)) {
                if (video.seeking || !video.videoWidth || !video.videoHeight) return result;
                if (seek?.callback != null) seek.video.cancelVideoFrameCallback(seek.callback);
                seek?.events.abort();
                seek = { serial: command.serial, video, issued: performance.now(), events: new AbortController(), fresh: false };
                if (Math.abs(video.currentTime - target) <= 0.001 && video.readyState >= 2) {
                    seek.fresh = true;
                } else {
                    const attempt = seek;
                    // A paused seek can decode without submitting a new compositor frame.
                    video.addEventListener('seeked', () => {
                        if (seek === attempt && atTarget()) attempt.fresh = true;
                    }, { once: true, signal: attempt.events.signal });
                    const waitForFrame = () => {
                        attempt.callback = video.requestVideoFrameCallback((_, frame) => {
                            attempt.callback = null;
                            if (seek !== attempt) return;
                            if (Math.abs(frame.mediaTime - target) <= 0.12) attempt.fresh = true;
                            else waitForFrame();
                        });
                    };
                    if (typeof video.requestVideoFrameCallback === 'function') waitForFrame();
                    video.currentTime = target;
                }
            }
            if (!seek.fresh || video.seeking || video.readyState < 2 || !video.videoWidth || !video.videoHeight ||
                !atTarget()) return result;

            const scale = Math.min(1, command.maxDimension / Math.max(video.videoWidth, video.videoHeight));
            const canvas = document.createElement('canvas');
            const prefix = 'data:image/jpeg;base64,';
            try {
                for (const size of [1, 0.7, 0.5]) {
                    canvas.width = Math.max(1, Math.round(video.videoWidth * scale * size));
                    canvas.height = Math.max(1, Math.round(video.videoHeight * scale * size));
                    canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
                    for (const quality of [0.78, 0.60, 0.40, 0.22]) {
                        const url = canvas.toDataURL('image/jpeg', quality);
                        if (url.startsWith(prefix) && url.length - prefix.length <= command.maxBase64)
                            return { ...result, jpeg: url.slice(prefix.length), position: video.currentTime };
                    }
                }
            } catch (error) {
                return error.name === 'SecurityError' ? { ...result, status: 'protected' } : result;
            }
            return { ...result, status: 'unsupported' };
        } });
        return;
    }

    let boundVideo, boundCid, serial, lastSeek = -Infinity, playingNearEnd = false, endSerial = null;
    let pendingPlay, lastPlaybackTime = 0;
    window.addEventListener('ended', event => {
        const video = event.target;
        if (video === boundVideo && playingNearEnd && !video.seeking &&
            Math.abs(video.duration - video.currentTime) < 0.4) endSerial = serial;
    }, true);

    function attach(video, cid) {
        boundVideo = video;
        boundCid = cid;
        lastSeek = -Infinity;
        endSerial = null;
        pendingPlay = null;
        playingNearEnd = false;
        lastPlaybackTime = video.currentTime;
        video.addEventListener('seeking', () => {
            if (video === boundVideo) playingNearEnd = false;
        });
    }

    function subtitleState(root, command, result) {
        // Use the site's current-P controls and renderer. Do not scrape subtitle
        // URLs or render a second caption layer, and never click its login prompt.
        const shown = node => node && getComputedStyle(node).display !== 'none';
        const login = root.querySelector('.bpx-player-ctrl-subtitle-language-unlogin');
        const rows = Array.from(root.querySelectorAll('.bpx-player-ctrl-subtitle-major-content .bpx-player-ctrl-subtitle-language-item[data-lan]'));
        result.subtitleOptions = rows.map(row => ({ id: row.dataset.lan,
            label: row.querySelector('.bpx-player-ctrl-subtitle-language-item-text')?.textContent?.trim() || row.dataset.lan
        })).filter(option => option.id && option.id.length <= 100);
        result.subtitleLoginRequired = !!shown(login);
        const noLanguage = root.querySelector('.bpx-player-ctrl-subtitle-nolan');
        // False means the official player has not supplied usable metadata yet.
        // True with [] means its current-P panel explicitly reports no subtitles.
        result.subtitleAvailable = !result.subtitleLoginRequired && (rows.length > 0 || !!shown(noLanguage));
        const off = root.querySelector('.bpx-player-ctrl-subtitle-close-switch');
        const observed = () => off?.classList.contains('bpx-state-active') ? '' :
            rows.find(row => row.classList.contains('bpx-state-active'))?.dataset.lan;
        const current = observed();
        const wanted = typeof command.subtitle === 'string' ? command.subtitle : '';
        if (!settings && result.subtitleAvailable && current !== wanted) {
            const target = wanted === '' ? off : rows.find(row => row.dataset.lan === wanted);
            if (target) {
                // Only our synchronous selection click bypasses the watch-mode
                // website input suppression. Real user website clicks stay blocked.
                officialControlEvent = true;
                try { target.click(); } finally { officialControlEvent = false; }
            }
        }
        const selected = observed();
        if (selected !== undefined) result.subtitle = selected;
    }

    function submissionPlayer(command, result) {
        if (!matchesVideo(command)) {
            result.mismatch = true;
            return null;
        }

        const state = window.__INITIAL_STATE__;
        const data = state?.videoData;
        if (data?.bvid !== command.bvid || !Array.isArray(data.pages)) return null;
        const entry = data.pages.find(page => page.page === command.part);
        if (!entry) { result.missingPart = true; return null; }
        const cid = cidText(entry.cid);
        const stateCid = cidText(state.cid);
        if (state.cid == null) return null;
        if (!cid || !stateCid) { result.invalidIdentity = true; return null; }
        if (stateCid !== cid || command.cid && command.cid !== cid) {
            result.mismatch = true;
            return null;
        }
        result.cid = cid;
        if (command.pages) {
            result.showTitle = String(data.title || '').slice(0, 200);
            result.parts = data.pages.map(page => ({
                part: page.page, cid: cidText(page.cid), title: String(page.part || data.title || '').slice(0, 200)
            }));
        }
        if (result.parts?.some(page => !page.cid)) { result.invalidIdentity = true; return null; }

        const player = window.player;
        const root = document.getElementById('bilibili-player');
        const video = player?.mediaElement?.();
        const identity = player?.__getUserParams?.()?.input;
        if (!(video instanceof HTMLVideoElement) || !root?.contains(video) || !identity) return null;
        if (identity.cid == null) return null;
        const playerCid = cidText(identity.cid);
        if (!playerCid) {
            video.pause();
            result.invalidIdentity = true;
            return null;
        }
        if (identity.bvid !== command.bvid || playerCid !== cid ||
            identity.p != null && Number(identity.p) !== command.part) {
            video.pause();
            result.mismatch = true;
            return null;
        }
        return { player, root, video };
    }

    const danmakuFilters = { scroll: 'typeScroll', fixed: 'typeTopBottom', color: 'typeColor', special: 'typeSpecial' };
    const danmakuChecks = { scale: 'fs', subtitles: 'ps', shield: 'mask' };
    const danmakuSliders = { area: 'area', opacity: 'opacity', size: 'fontsize', speed: 'speedplus' };
    const danmakuPages = { keywords: 'block-add', sync: 'block-sync', advanced: 'more' };

    function danmakuState(context, details) {
        const { player, root } = context;
        const engine = player.danmaku;
        const result = {};
        if (typeof engine?.isOpen === 'function' && !engine.isDisabled?.() &&
            typeof engine.open === 'function' && typeof engine.close === 'function') result.enabled = !!engine.isOpen();
        if (!details) return result;

        const nodes = {};
        const controls = result.controls = {};
        const find = selector => root.querySelector(selector);
        function add(id, target, state = {}, unavailable) {
            if (!target) return;
            const disabled = unavailable || (target.closest('[disabled],[aria-disabled="true"],.bui-disabled,.bpx-player-disabled') ||
                getComputedStyle(target).display === 'none' ? '当前官方播放器未开放此项' : null);
            controls[id] = disabled ? { unavailable: disabled } : state;
            if (!disabled) nodes[id] = target;
        }
        for (const [id, type] of Object.entries(danmakuFilters)) {
            const target = find('.bpx-player-block-filter-type[data-type="' + type + '"]');
            add(id, target, { checked: target?.classList.contains('bpx-player-active') });
        }
        for (const [id, type] of Object.entries(danmakuChecks)) {
            const target = find('.bpx-player-dm-setting-left-' + type + ' input[type="checkbox"]');
            add(id, target, { checked: target?.checked });
        }
        for (const [id, type] of Object.entries(danmakuSliders)) {
            const target = find('.bpx-player-dm-setting-left-' + type);
            const position = parseFloat(target?.querySelector('.bui-progress-bar')?.style.width);
            const label = target?.querySelector('.bui-progress-val')?.textContent.trim().slice(0, 24);
            if (Number.isFinite(position) && position >= 0 && position <= 100 && label)
                add(id, target.querySelector('.bui-progress-wrap'), { position, label });
        }
        const auxiliary = find('.bpx-player-auxiliary');
        const anonymous = auxiliary?.classList.contains('bpx-player-unlogin') || find('.bpx-player-block.bpx-player-unlogin') ||
            root.ownerDocument.querySelector('.header-avatar-unlogin-wrap,.unlogin-avatar');
        for (const [id, type] of Object.entries(danmakuPages)) {
            const syncLimit = anonymous ? '请先登录 B 站，再打开账号屏蔽列表' :
                !auxiliary ? '官方播放器正在确认账号权限' : null;
            add(id, find('.bpx-player-dm-setting-left-' + type), {},
                id === 'sync' ? syncLimit : null);
        }
        return { ...result, nodes };
    }

    function moveDanmakuSlider(track, value) {
        if (!Number.isFinite(value) || value < 0 || value > 100) return false;
        const html = document.documentElement;
        html.setAttribute('data-twinplay-danmaku-measure', '');
        try {
            const box = track.getBoundingClientRect();
            if (box.width <= 0 || box.height <= 0) return false;
            const clientX = box.left + box.width * value / 100;
            const clientY = box.top + box.height / 2;
            const mouse = (type, buttons) => new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, buttons, clientX, clientY });
            track.dispatchEvent(mouse('mousedown', 1));
            document.dispatchEvent(mouse('mouseup', 0));
            track.dispatchEvent(mouse('click', 0));
            return true;
        } finally { html.removeAttribute('data-twinplay-danmaku-measure'); }
    }

    function openDanmakuPage(root, nodes, id) {
        const target = id === 'sync' ? nodes.keywords : nodes[id];
        if (!target) return false;
        document.documentElement.toggleAttribute('data-twinplay-danmaku-advanced', id === 'advanced');
        target.click();
        requestAnimationFrame(() => {
            if (!settings || !target.isConnected) return;
            if (id === 'advanced') {
                target.closest('.bpx-player-dm-setting')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
                return;
            }
            const panel = root.querySelector('.bpx-player-block');
            panel?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
            if (id === 'sync') {
                const sync = panel?.querySelector('.bpx-player-block-sync-btn');
                if (sync) {
                    sync.tabIndex = 0;
                    sync.focus();
                }
            }
        });
        return true;
    }

    Object.defineProperty(window, '__twinPlayDanmaku', { value: command => {
        const context = command.episodeId ? bangumiPlayer(command, {}) : submissionPlayer(command, {});
        if (!context) return false;
        settings = command.settings;
        layout();
        const { player, root } = context;
        const { enabled, controls, nodes } = danmakuState(context, true);
        const { id, value } = command;
        if (settings) return Object.hasOwn(danmakuPages, id) && !!nodes[id] && openDanmakuPage(root, nodes, id);
        officialControlEvent = true;
        try {
            if (id === 'enabled' && enabled !== undefined && typeof value === 'boolean') {
                if (enabled === value) return true;
                const input = root.querySelector('.bpx-player-dm-switch input[type="checkbox"]');
                if (input && !input.disabled) input.click();
                else if (value) player.danmaku.open();
                else player.danmaku.close();
                return player.danmaku.isOpen() === value;
            }
            if (!Object.hasOwn(nodes, id)) return false;
            if (Object.hasOwn(danmakuSliders, id)) return moveDanmakuSlider(nodes[id], value);
            if (typeof controls[id].checked !== 'boolean' || typeof value !== 'boolean') return false;
            if (controls[id].checked !== value) nodes[id].click();
            return danmakuState(context, true).controls[id]?.checked === value;
        } finally { officialControlEvent = false; }
    } });

    Object.defineProperty(window, '__twinPlayStep', { value: command => {
        settings = command.settings;
        layout();
        const result = {};
        const context = command.episodeId || command.seasonId ? bangumiPlayer(command, result) : submissionPlayer(command, result);
        if (!context) return result;
        const { player, root, video } = context;
        if (command.hold) {
            video.pause();
            result.paused = video.paused;
            result.duration = Number.isFinite(video.duration) ? video.duration : 0;
            result.position = video.currentTime;
            return result;
        }
        if (video !== boundVideo || result.cid !== boundCid) attach(video, result.cid);
        if (serial !== command.serial) {
            serial = command.serial;
            endSerial = null;
            lastSeek = -Infinity;
            playingNearEnd = false;
            lastPlaybackTime = video.currentTime;
        }

        if (player.getAutoplay?.() === true) player.setAutoplay?.(false);
        if (player.getLoop?.() === true) player.setLoop?.(false);
        // The official 播完暂停 option controls multipart handoff separately from autoplay.
        const handoff = player.getHandoff?.();
        if (Number.isInteger(handoff) && handoff !== 2) player.setHandoff?.(2);
        video.loop = false;
        const rate = [0.5, 0.75, 1, 1.25, 1.5, 1.75, 2].includes(command.rate) ? command.rate : 1;
        // Set both the official preference and media element: official kernel rebinds
        // retain the preference, while the element is the actual playback readback.
        if (!settings) {
            if (command.roomWatch && player.getPlaybackRate?.() !== rate) player.setPlaybackRate?.(rate);
            if (video.playbackRate !== rate) video.playbackRate = rate;
            if (command.roomWatch) {
                const volume = Number.isFinite(command.volume) ? Math.max(0, Math.min(1, command.volume)) : 1;
                if (video.volume !== volume) video.volume = volume;
                if (video.muted !== !!command.muted) video.muted = !!command.muted;
            }
        }
        result.rate = video.playbackRate;
        result.volume = video.volume;
        result.muted = video.muted;
        if (command.roomWatch) {
            const { enabled, controls } = danmakuState(context, command.danmakuOptions === true);
            result.danmaku = enabled;
            result.danmakuOptions = controls;
        }
        if (command.roomWatch) subtitleState(root, command, result);

        const duration = video.duration;
        if (!Number.isFinite(duration) || duration <= 0 || !video.videoWidth) {
            video.pause();
            return result;
        }
        const now = performance.now();
        const actual = video.currentTime;
        if (video.ended && playingNearEnd && Math.abs(actual - duration) < 0.4)
            endSerial = serial;
        const roomEnd = command.position >= duration;
        const target = Math.max(0, Math.min(command.position, duration - Math.min(0.09, duration / 8)));
        // The room clock can reach the end a little before the decoded video. Let an
        // already playing tail reach its native end, even when the clocks straddle it.
        const finishing = roomEnd && playingNearEnd && !video.seeking &&
            command.position <= duration + 2.5 && actual >= duration - 1.5;
        const shouldPlay = command.play && (!roomEnd || finishing) && endSerial !== serial;
        const first = lastSeek === -Infinity;
        const threshold = first || !shouldPlay ? 0.07 : 0.55;
        const needsSeek = !finishing && (Math.abs(actual - target) > threshold || video.ended && target < duration - 0.25);

        if (!shouldPlay && !video.paused) video.pause();
        // Let buffering settle. Reassigning currentTime during every sample can starve the decoder.
        if (endSerial !== serial && needsSeek && !video.seeking &&
            (first || now - lastSeek >= 1000 && (video.readyState >= 2 || now - lastSeek >= 4500))) {
            video.currentTime = target;
            lastSeek = now;
            playingNearEnd = false;
        } else if (first && !video.seeking) {
            lastSeek = now;
        }
        if (shouldPlay && video.paused && !pendingPlay) {
            const promise = video.play();
            pendingPlay = promise;
            promise.catch(() => {}).finally(() => { if (pendingPlay === promise) pendingPlay = null; });
        }

        const advance = video.currentTime - lastPlaybackTime;
        if (!command.play || video.seeking || video.currentTime < duration - 1.5 ||
            Math.abs(video.currentTime - target) > 0.85 || advance < -0.05 || advance > 0.85 * Math.max(1, rate))
            playingNearEnd = false;
        else if (!video.paused && advance > 0.02)
            playingNearEnd = true;
        lastPlaybackTime = video.currentTime;

        result.ready = video.readyState >= 2 && !video.seeking;
        result.seeking = video.seeking;
        result.duration = duration;
        result.position = video.currentTime;
        result.paused = video.paused;
        result.ended = endSerial === serial;
        result.width = video.videoWidth;
        result.height = video.videoHeight;
        return result;
    } });

    Object.defineProperty(window, '__twinPlayFrame', { value: command => {
        const video = boundVideo;
        if (settings || serial !== command.serial || boundCid !== command.cid ||
            (command.episodeId ? bangumiPlayer(command, {}) : submissionPlayer(command, {}))?.video !== video)
            return null;
        if (video.mediaKeys) return { unavailable: true };
        if (!video.paused || video.seeking || video.readyState < 2 || !video.videoWidth || !video.videoHeight ||
            Math.abs(video.currentTime - command.position) > 0.20) return null;
        try {
            const scale = Math.min(1, 640 / Math.max(video.videoWidth, video.videoHeight));
            const canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(video.videoWidth * scale));
            canvas.height = Math.max(1, Math.round(video.videoHeight * scale));
            canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
            for (const quality of [0.78, 0.60, 0.40, 0.22]) {
                const url = canvas.toDataURL('image/jpeg', quality);
                const prefix = 'data:image/jpeg;base64,';
                if (url.startsWith(prefix) && url.length - prefix.length <= 65536)
                    return { jpeg: url.slice(prefix.length), position: video.currentTime };
            }
        } catch (_) {
            return { unavailable: true };
        }
        return { unavailable: true };
    } });
})();
