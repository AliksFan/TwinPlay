((command, configure) => {
    if (window.top !== window) return null;

    function restoreCommentLoginControl(element, display) {
        if (display.value) element.style.setProperty('display', display.value, display.priority);
        else element.style.removeProperty('display');
    }

    function showCommentLoginHint(panel, platform, signedOut, nativeComposer) {
        const drawer = panel.node;
        const gateControls = new Set();
        if (platform === 'bilibili' && signedOut && nativeComposer) gateControls.add(nativeComposer);
        if (platform === 'douyin' && signedOut) {
            const composer = '[data-e2e="comment-login"],[data-e2e="comment-login-placeholder"],[data-e2e="comment-editor"]';
            const actions = 'button,a[href],[role="button"],[data-e2e="comment-login"],[data-e2e="comment-login-placeholder"]';
            for (const element of drawer.querySelectorAll(actions)) {
                if (element.closest('[data-e2e="comment-item"]') ||
                    element.querySelector('[data-e2e="comment-list"],[data-e2e="comment-item"]')) continue;
                const label = (element.getAttribute('aria-label') || element.textContent).replace(/\s+/g, '');
                if (!/^(?:请先|立即)?登录(?:\/注册|后(?:发表评论|参与评论|评论|回复))?$/.test(label)) continue;
                const region = element.closest(composer);
                gateControls.add(region && region !== drawer &&
                    !region.querySelector('[data-e2e="comment-list"],[data-e2e="comment-item"]') ? region : element);
            }
            // An editor may mount before the account avatar. Keep an already usable editor intact.
            if (!gateControls.size && drawer.querySelector('textarea:not([disabled]):not([readonly]),[contenteditable="true"]'))
                signedOut = false;
        }
        const previous = panel.commentLoginControls || new Map();
        for (const [element, display] of previous)
            if (!gateControls.has(element)) restoreCommentLoginControl(element, display);
        panel.commentLoginControls = new Map();
        for (const element of gateControls) {
            const display = previous.get(element) || {
                value: element.style.getPropertyValue('display'),
                priority: element.style.getPropertyPriority('display')
            };
            if (element.style.getPropertyValue('display') !== 'none' || element.style.getPropertyPriority('display') !== 'important')
                element.style.setProperty('display', 'none', 'important');
            panel.commentLoginControls.set(element, display);
        }
        drawer.toggleAttribute('data-twinplay-comment-login', signedOut);
        if (signedOut && !panel.commentLoginHint) {
            const hint = document.createElement('p');
            hint.className = 'tp-social-comment-login';
            hint.textContent = '请在右上角「账号管理」登录后评论';
            drawer.append(hint);
            panel.commentLoginHint = hint;
        } else if (!signedOut && panel.commentLoginHint) {
            panel.commentLoginHint.remove();
            panel.commentLoginHint = null;
        }
    }

    function layoutComments(panel, platform, signedOut, nativeComposer) {
        const drawer = panel.node;
        if (!drawer) return;
        drawer.setAttribute('data-twinplay-comments', platform);
        showCommentLoginHint(panel, platform, signedOut, nativeComposer);
        const sections = [drawer];
        const scan = () => {
            const seen = new Set();
            for (const parent of sections) {
                if (seen.has(parent)) continue;
                seen.add(parent);
                const collect = parent === drawer ? Array.from(parent.children) : [];
                collect.push(...parent.querySelectorAll('bili-comments,bili-comments-header-renderer,bili-comment-thread-renderer,' +
                    'bili-comment-renderer,bili-comment-replies-renderer,bili-comment-reply-renderer,bili-comment-box,' +
                    'bili-comment-action-buttons-renderer,bili-comment-user-info'));
                for (const element of collect)
                    if (element.shadowRoot && !sections.includes(element.shadowRoot)) sections.push(element.shadowRoot);
            }
        };
        scan();

        if (platform === 'bilibili') {
            const host = drawer.querySelector('bili-comments');
            for (let box = host?.parentElement; box && box !== drawer; box = box.parentElement)
                box.setAttribute('data-twinplay-comment-shell', '');
        }
        if (platform === 'douyin') {
            const list = drawer.querySelector('[data-e2e="comment-list"],[data-e2e="comment-scroll-list"]');
            if (list && list !== drawer) {
                let block = list;
                while (block.parentElement && block.parentElement !== drawer && !block.parentElement.querySelector('textarea,[contenteditable="true"]'))
                    block = block.parentElement;
                block.setAttribute('data-twinplay-comment-scroll', '');
                list.setAttribute('data-twinplay-comment-list', '');
            }
        }
        for (const root of sections.slice(1)) {
            if (root.querySelector('style[data-twinplay-comment-style]')) continue;
            const style = document.createElement('style');
            style.setAttribute('data-twinplay-comment-style', '');
            if (root.host.localName === 'bili-comments') {
                style.textContent = `
                    :host-context([data-twinplay-comments]) {
                        display:flex!important; flex:1 1 0!important; flex-direction:column!important;
                        min-width:0!important; min-height:0!important; height:auto!important; max-height:100%!important;
                        --bili-comments-title-display:none;
                    }
                    :host-context([data-twinplay-comments]) #title {display:none!important}
                    :host-context([data-twinplay-comments]) #header {
                        order:2; position:static!important; flex:none; margin:0!important; padding:7px 0 0!important;
                        min-width:0!important; max-height:40%; overflow:auto; scrollbar-width:thin;
                    }
                    :host-context([data-twinplay-comment-login]) #limit-mask-tip,
                    :host-context([data-twinplay-comment-login]) #limit-mask-tip * {
                        visibility:hidden!important; pointer-events:none!important;
                    }
                    :host-context([data-twinplay-comments]) #end {flex:none; padding:0!important; margin:0!important}
                    :host-context([data-twinplay-comments]) .bottombar {padding:0!important; margin:3px 0!important; line-height:20px!important}
                    :host-context([data-twinplay-comments]) #limit-mask-tip {margin-inline-start:32px!important; white-space:normal}
                    :host-context([data-twinplay-comments]) #contents,
                    :host-context([data-twinplay-comments]) [data-e2e=comment-list] {
                        flex:1 1 0!important; height:0!important; min-height:0!important; min-width:0!important;
                        overflow-y:auto!important; overflow-x:hidden!important; overscroll-behavior:contain;
                        scrollbar-width:thin; padding-block:2px 12px!important;
                    }
                    :host-context([data-twinplay-comments]) #feed {padding-inline:0!important; min-width:0}
                    :host-context([data-twinplay-comments]) textarea {min-height:32px; max-height:96px; width:100%; box-sizing:border-box}
                `;
            } else if (root.host.localName === 'bili-comments-header-renderer') {
                style.textContent = `
                    :host-context([data-twinplay-comments]) #sort-actions[data-twinplay-social-sorting],
                    :host-context([data-twinplay-comments]) #navbar:has(#sort-actions[data-twinplay-social-sorting]) {display:none!important}
                    :host-context([data-twinplay-comments]) #commentbox {margin:0!important; min-width:0!important}
                    :host-context([data-twinplay-comments]) #user-avatar {display:none!important}
                    :host-context([data-twinplay-comments]) #edit {min-width:0!important; padding-inline:7px!important; box-sizing:border-box}
                    :host-context([data-twinplay-comments]) #edit button {white-space:nowrap; flex:none}
                `;
            } else {
                style.textContent = `
                    :host-context([data-twinplay-comments]) {max-width:100%; min-width:0}
                    :host-context([data-twinplay-comments]) :is(#main,#inner,#replies,#reply-container) {
                        min-width:0!important; margin-inline:0!important; padding-inline:0!important;
                    }
                    :host-context([data-twinplay-comments]) #body {min-width:0!important; padding:8px 0 3px 32px!important}
                    :host-context([data-twinplay-comments]) #expander {padding-inline:15px 0!important}
                    :host-context([data-twinplay-comments]) #div {margin-inline-start:32px!important; padding-block-end:5px!important}
                    :host-context([data-twinplay-comments]) #ornament {display:none!important}
                    :host-context([data-twinplay-comments]) :is(#content,#contents,#message,#user-name) {overflow-wrap:anywhere}
                    :host-context([data-twinplay-comments]) :is(#reply,#reply-button,#date,#time,#like,#like-count,.date,.time,time) {
                        white-space:nowrap!important; flex-shrink:0!important; overflow-wrap:normal;
                    }
                    :host-context([data-twinplay-comments]) :is(#actions,#footer,#interaction,.actions) {flex-wrap:wrap; column-gap:6px; row-gap:2px}
                    :host-context([data-twinplay-comments]) #user-avatar {
                        left:0!important; width:23px!important; height:23px!important; margin-inline-end:4px!important; flex:none!important;
                    }
                    :host-context([data-twinplay-comments]) #user-avatar :is(img,bili-avatar) {width:100%!important; height:100%!important}
                    :host-context([data-twinplay-comments]) bili-comment-reply-renderer {padding-inline-start:0!important; margin-inline-start:0!important}
                `;
            }
            if (root.host.localName === 'bili-comment-action-buttons-renderer')
                style.textContent += ':host-context([data-twinplay-comments]){flex-wrap:wrap!important;gap:3px 7px!important}';
            root.append(style);
        }

        let sorting, originals;
        for (const section of sections) {
            for (const node of section.querySelectorAll('#sort-actions,[data-e2e="comment-sort"],[role="tablist"]')) {
                const controls = [...node.querySelectorAll('bili-text-button,button,[role="button"],[role="tab"]')].filter(button =>
                    /^(最热|最新|按热度|按时间)$/.test(button.textContent.trim()));
                if (!controls.length) continue;
                sorting = node;
                originals = controls;
                break;
            }
            if (sorting) break;
        }
        if (!sorting) return;
        if (!panel.sortStrip) {
            panel.sortStrip = document.createElement('div');
            panel.sortStrip.className = 'tp-social-sort';
            drawer.prepend(panel.sortStrip);
        }
        const labels = originals.map(button => button.textContent.trim()).join('|');
        if (panel.sortStrip.dataset.labels !== labels) {
            panel.sortStrip.replaceChildren();
            panel.sortStrip.dataset.labels = labels;
            for (const [index, original] of originals.entries()) {
                const copy = document.createElement('button');
                copy.type = 'button';
                copy.className = 'tp-social-local-button';
                copy.textContent = original.textContent.trim();
                copy.addEventListener('click', () => {
                    if (panel.guard?.()) panel.sortButtons?.[index]?.click();
                });
                panel.sortStrip.append(copy);
            }
        }
        panel.sortButtons = originals;
        for (const [index, original] of originals.entries()) {
            const on = original.matches('[aria-pressed="true"],[aria-selected="true"],.active,.selected') ||
                (sorting.classList.contains('hot') && index === 0 || sorting.classList.contains('latest') && index === 1);
            panel.sortStrip.children[index].setAttribute('aria-pressed', String(on));
        }
        sorting.setAttribute('data-twinplay-social-sorting', '');
        panel.nativeSorting = sorting;
    }

    function installSocialDrafts(panel) {
        const editorSelector = 'textarea,[contenteditable="true"][role="textbox"],[contenteditable="plaintext-only"],[contenteditable="true"][data-placeholder]';
        const replySelector = '[data-twinplay-reply-id],[data-rpid],[data-comment-id],[data-cid],bili-comment-reply-renderer,bili-comment-thread-renderer';
        const positiveId = value => /^[1-9][0-9]{0,21}$/.test(String(value || '')) ? String(value) : null;
        const editors = new WeakMap();
        let draftSession = null;
        let restoring = false;
        const requests = [];
        const text = editor => editor instanceof HTMLTextAreaElement ? editor.value : editor.innerText;
        const post = change => window.chrome?.webview?.postMessage('workSocialDraft:' + JSON.stringify(change));
        const save = (record, value) => {
            if (record.text === value || value.length > 12000) return;
            record.session.values[record.target] = record.text = value;
            record.Revision++;
            post({
                Binding: record.session.key, Target: record.target, Text: value, Revision: record.Revision
            });
        };
        const targetFor = (editor, path) => {
            for (const element of path) {
                if (element === panel.node) break;
                if (!(element instanceof Element)) continue;
                if (element.hasAttribute('data-twinplay-main-comment') || element.id === 'commentbox' ||
                    element.localName === 'bili-comments-header-renderer') return 'main';
                if (!element.matches(replySelector)) continue;
                const id = positiveId(element.getAttribute('data-twinplay-reply-id') || element.getAttribute('data-rpid') ||
                    element.getAttribute('data-comment-id') || element.getAttribute('data-cid') ||
                    element.comment?.rpid_str || element.comment?.rpid || element.reply?.rpid_str || element.reply?.rpid ||
                    element.rpid || element.commentId);
                if (id) return 'reply:' + id;
                if (element.localName === 'bili-comment-reply-renderer') return null;
            }
            if (editor.getAttribute('aria-label')?.includes('回复') ||
                editor.getAttribute('placeholder')?.trim().startsWith('回复') ||
                editor.closest('.local-output,[class*="reply-editor"],[class*="replyEditor"]')) return null;
            return 'main';
        };
        const recordFor = (path, warn) => {
            if (!draftSession || !panel.guard?.()) return null;
            if (!path.includes(panel.node)) return null;
            const editor = path.find(element => element instanceof Element && element.matches(editorSelector));
            if (!editor) return null;
            let record = editors.get(editor);
            if (record?.session === draftSession) return record;
            const target = targetFor(editor, path);
            if (target === null) {
                if (warn) window.chrome?.webview?.postMessage('socialDraftUnavailable');
                return null;
            }
            record = { editor, target, session: draftSession, text: null, Revision: 0 };
            editors.set(editor, record);
            draftSession.records.set(target, record);
            return record;
        };
        const replaceText = (editor, value) => {
            restoring = true;
            try {
                if (editor instanceof HTMLTextAreaElement) {
                    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(editor, value);
                } else {
                    editor.textContent = value;
                }
                editor.dispatchEvent(new InputEvent('input', { bubbles: true, composed: true, data: value }));
            } finally { restoring = false; }
        };
        const restore = record => {
            if (record.text !== null) return;
            const { editor, session, target } = record;
            const draft = session.values[target];
            const current = text(editor);
            if (!current && draft) {
                replaceText(editor, draft);
                record.text = draft;
            } else {
                record.text = current;
            }
        };
        window.addEventListener('focusin', event => {
            const record = recordFor(event.composedPath(), true);
            if (record) restore(record);
        }, true);
        for (const type of ['input', 'compositionend']) {
            window.addEventListener(type, event => {
                if (restoring || event.isComposing || !event.isTrusted) return;
                const record = recordFor(event.composedPath(), false);
                if (record) save(record, text(record.editor));
            }, true);
        }
        const sendCandidate = event => {
            if (!draftSession || !panel.guard?.() || !event.isTrusted) return;
            const path = event.composedPath();
            if (!path.includes(panel.node)) return;
            const button = path.find(el => el instanceof Element && el.matches('button,[role="button"]') &&
                /^(发送|发布|发表评论|提交评论|回复)$/.test((el.getAttribute('aria-label') || el.textContent.trim())) &&
                (el.type === 'submit' || el.matches('.send,[class*="send"],[id*="send"],[class*="submit"],[id*="submit"],[data-e2e*="publish"]') ||
                    /^(发送|发布|发表评论|提交评论)$/.test((el.getAttribute('aria-label') || el.textContent.trim()))));
            if (event.type === 'click' && !button) return;
            const scope = button?.closest('form,[data-twinplay-reply-id],#commentbox,[class*="editor"],[class*="Editor"]');
            const records = [...draftSession.records.values()].filter(record => record.editor.isConnected && text(record.editor).trim() &&
                (scope ? scope.contains(record.editor) || record.editor.getRootNode() === scope.getRootNode() &&
                    !scope.querySelector(editorSelector) : true));
            const active = records.find(record => record.editor.getRootNode().activeElement === record.editor);
            const record = active || (records.length === 1 ? records[0] : null);
            if (!record) return;
            const value = text(record.editor);
            if (record.Revision === 0 && record.text === value) record.text = null;
            save(record, value);
            const now = performance.now();
            while (requests.length && now - requests[0].at > 10000) requests.shift();
            if (requests.length < 12) requests.push({
                record, revision: record.Revision, value, at: now, used: false
            });
        };
        window.addEventListener('click', sendCandidate, true);
        window.addEventListener('submit', sendCandidate, true);

        function claim(url, method, body) {
            if (String(method).toUpperCase() !== 'POST' || !requests.length) return null;
            let endpoint;
            try { endpoint = new URL(url, location.href); } catch { return null; }
            if (endpoint.protocol !== 'https:') return null;
            const bili = endpoint.hostname === 'api.bilibili.com' && endpoint.pathname === '/x/v2/reply/add';
            const douyin = endpoint.hostname === 'www.douyin.com' && endpoint.pathname === '/aweme/v1/web/comment/publish/';
            if (!bili && !douyin) return null;
            let fields;
            if (body instanceof URLSearchParams || body instanceof FormData) fields = body;
            else if (typeof body === 'string') {
                try {
                    const json = JSON.parse(body);
                    fields = { get: key => json[key] };
                } catch { fields = new URLSearchParams(body); }
            }
            if (!fields) return null;
            const message = fields.get(bili ? 'message' : 'text');
            const workId = fields.get(bili ? 'oid' : 'aweme_id');
            const reply = positiveId(fields.get(bili ? 'parent' : 'reply_to_reply_id')) ||
                positiveId(fields.get(bili ? 'root' : 'reply_id'));
            const target = reply ? 'reply:' + reply : 'main';
            const hit = [...requests].reverse().find(candidate => !candidate.used && performance.now() - candidate.at < 10000 &&
                candidate.record.session.platform === (bili ? 'bilibili' : 'douyin') &&
                candidate.record.session.workId && candidate.record.session.workId === String(workId) &&
                message === candidate.value && target === candidate.record.target);
            if (hit) hit.used = true;
            return hit ? { hit, bili } : null;
        }
        function finish(claimed, response) {
            if (!claimed) return;
            const { hit, bili } = claimed;
            const id = bili ? response?.data?.rpid_str || response?.data?.rpid || response?.data?.reply?.rpid_str :
                response?.comment?.cid || response?.comment?.cid_str;
            const record = hit.record;
            if ((bili ? response?.code : response?.status_code) !== 0 || !positiveId(id)) {
                if (record.Revision === hit.revision && record.session === draftSession &&
                    record.editor.isConnected && !text(record.editor))
                    replaceText(record.editor, hit.value);
                return;
            }
            post({ Binding: record.session.key, Target: record.target, Text: hit.value, Revision: hit.revision, Sent: true });
            if (record.Revision === hit.revision) {
                record.text = '';
                record.session.values[record.target] = '';
                if (record.session === draftSession && text(record.editor) === hit.value) replaceText(record.editor, '');
            }
        }
        const fetch = window.fetch;
        window.fetch = function (input, init) {
            let pending = null;
            try {
                if (typeof input === 'string' || input instanceof URL) pending = claim(input, init?.method, init?.body);
                else if (input instanceof Request) {
                    const method = init?.method || input.method;
                    pending = init?.body ? claim(input.url, method, init.body) :
                        requests.length && method === 'POST' && /\/(?:reply\/add|comment\/publish\/)$/.test(new URL(input.url).pathname) ?
                            input.clone().text().then(body => claim(input.url, method, body), () => null) : null;
                }
            } catch { }
            const result = fetch.apply(this, arguments);
            if (pending) {
                const responseBody = result.then(response => response.ok ? response.clone().json() : null).catch(() => null);
                Promise.all([pending, responseBody]).then(([match, data]) => finish(match, data)).catch(() => {});
            }
            return result;
        };
        const open = XMLHttpRequest.prototype.open;
        const send = XMLHttpRequest.prototype.send;
        const xhr = new WeakMap();
        XMLHttpRequest.prototype.open = function (method, url) {
            xhr.set(this, { method, url });
            return open.apply(this, arguments);
        };
        XMLHttpRequest.prototype.send = function (body) {
            const address = xhr.get(this);
            const match = address && claim(address.url, address.method, body);
            if (match) this.addEventListener('loadend', () => {
                let data = null;
                if (this.status >= 200 && this.status < 300)
                    try { data = this.responseType === 'json' ? this.response : JSON.parse(this.responseText); }
                    catch { }
                finish(match, data);
            }, { once: true });
            return send.apply(this, arguments);
        };
        function scanEditors(root, visit) {
            if (!root) return;
            for (const editor of root.querySelectorAll(editorSelector)) visit(editor);
            for (const host of root.querySelectorAll('bili-comments,bili-comments-header-renderer,bili-comment-thread-renderer,' +
                'bili-comment-renderer,bili-comment-replies-renderer,bili-comment-reply-renderer,bili-comment-box,[data-twinplay-editor-host]'))
                if (host.shadowRoot) scanEditors(host.shadowRoot, visit);
        }
        const pathToDrawer = editor => {
            const path = [];
            for (let node = editor; node; node = node.parentNode || node.host) {
                path.push(node);
                if (node === panel.node) break;
            }
            return path;
        };
        panel.bindDrafts = (context, platform, workId) => {
            if (!context?.Binding || !panel.node) return;
            if (draftSession?.key !== context.Binding) {
                if (draftSession) panel.stopDrafts();
                draftSession = { key: context.Binding, platform, workId: positiveId(workId),
                    values: { ...context.Drafts }, records: new Map() };
            }
            scanEditors(panel.node, editor => {
                if (!editor.getClientRects().length || getComputedStyle(editor).visibility === 'hidden') return;
                const record = recordFor(pathToDrawer(editor), false);
                if (record) restore(record);
            });
        };
        panel.stopDrafts = () => {
            draftSession = null;
            if (!panel.node?.hasAttribute('data-twinplay-comments')) return;
            scanEditors(panel.node, editor => { if (text(editor)) replaceText(editor, ''); });
        };
    }

    const key = Symbol.for('TwinPlay.WorkSocial');
    if (!window[key]) {
        const style = document.createElement('style');
        style.textContent = `
            [data-twinplay-social-panel] {
                visibility:visible!important; position:fixed!important; inset:62px var(--tp-social-right) 72px auto!important;
                display:block!important; width:min(var(--tp-social-width, 370px),calc(100vw - var(--tp-social-right) - 12px))!important;
                height:auto!important; min-width:0!important; max-width:none!important; min-height:0!important; max-height:none!important;
                margin:0!important; box-sizing:border-box!important; padding:38px 10px 10px!important;
                border:1px solid #373d40!important; border-radius:10px!important;
                overflow:auto!important; overscroll-behavior:contain!important; transform:none!important;
                color-scheme:dark; background:#191d20!important; color:#f3f4f2!important;
                --text1:#f3f4f2; --text2:#ccd3d5; --text3:#a6adb0; --bg1:#191d20; --bg2:#22282b; --line_regular:#373d40;
                pointer-events:auto!important; z-index:2147483647!important;
            }
            [data-twinplay-social-panel] { overflow-x:hidden!important; scrollbar-width:thin }
            [data-twinplay-social-panel][data-twinplay-comments] {
                display:flex!important; flex-direction:column!important; min-height:0!important;
                overflow:hidden!important; padding:34px 8px 8px!important;
            }
            [data-twinplay-comments] [data-twinplay-comment-shell] {
                display:flex!important; flex-direction:column!important; flex:1 1 0!important;
                width:100%!important; min-width:0!important; min-height:0!important; height:auto!important;
                padding:0!important; margin:0!important;
            }
            [data-twinplay-comments] > [data-twinplay-comment-scroll] {
                flex:1 1 auto!important; min-height:0!important; overflow:auto!important; overflow-x:hidden!important;
                overscroll-behavior:contain; scrollbar-width:thin; padding-bottom:12px!important;
            }
            [data-twinplay-comments] [data-twinplay-comment-list] {min-width:0!important; max-width:100%!important; overflow-wrap:anywhere!important}
            [data-twinplay-comments] [data-e2e=comment-item] {min-width:0!important; margin-inline:0!important; max-width:100%!important}
            [data-twinplay-comments] [data-e2e=comment-item] :is(button,time) {white-space:nowrap; flex-shrink:0}
            [data-twinplay-comments] [data-twinplay-social-sorting] {display:none!important}
            [data-twinplay-comments] textarea {max-width:100%!important; box-sizing:border-box; min-height:32px; max-height:96px}
            .tp-social-comment-login {
                flex:none; margin:0; padding:7px 4px 3px; border-top:1px solid #373d40;
                color:#d5dcde; font:13px/1.45 "Segoe UI","Microsoft YaHei UI",sans-serif;
                overflow-wrap:anywhere; pointer-events:none;
            }
            .tp-social-sort {position:absolute; top:3px; left:7px; z-index:3; display:flex; gap:4px;}
            .tp-social-local-button {
                appearance:none; padding:4px 8px; color:#f3f4f2; background:#24292b; border:1px solid #41494d;
                border-radius:5px; font:13px/18px "Segoe UI","Microsoft YaHei UI",sans-serif; cursor:pointer;
            }
            .tp-social-local-button[aria-pressed=true] {color:#aee5da;border-color:#83b3ab}
            [data-twinplay-social-panel]::backdrop { display:none!important; }
            [data-twinplay-social-panel] :focus-visible { outline:2px solid #9adace; outline-offset:1px; }
            [data-twinplay-social-panel] [data-twinplay-social-heading] { display:none!important; }
            [data-twinplay-social-panel] [data-twinplay-social-first] { padding-inline-end:30px!important; }
            [data-twinplay-social-panel].collection-m-exp .content { margin:0!important; }
            [data-twinplay-social-panel].collection-m-exp .layout { display:none!important; }
        `;
        document.documentElement.append(style);
        window[key] = {
            layoutComments(platform, signedOut, nativeComposer) { layoutComments(this, platform, signedOut, nativeComposer); },
            count(value) {
                if (typeof value === 'string') {
                    const text = value.trim();
                    if (!/^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)$/.test(text)) return null;
                    value = Number(text.replaceAll(',', ''));
                }
                return Number.isSafeInteger(value) && value >= 0 ? value : null;
            },
            node: null, hidden: [], first: null, guard: null, operation: null, restore: null,
            close() {
                this.stopDrafts?.();
                this.commentLoginHint?.remove();
                this.commentLoginHint = null;
                for (const [element, display] of this.commentLoginControls || [])
                    restoreCommentLoginControl(element, display);
                this.commentLoginControls = null;
                this.node?.removeAttribute('data-twinplay-comment-login');
                this.sortStrip?.remove();
                this.sortStrip = null;
                this.sortButtons = null;
                this.nativeSorting?.removeAttribute('data-twinplay-social-sorting');
                this.nativeSorting = null;
                this.node?.removeAttribute('data-twinplay-comments');
                this.node?.querySelectorAll('[data-twinplay-comment-scroll],[data-twinplay-comment-list],[data-twinplay-comment-shell]').forEach(element => {
                    element.removeAttribute('data-twinplay-comment-scroll');
                    element.removeAttribute('data-twinplay-comment-list');
                    element.removeAttribute('data-twinplay-comment-shell');
                });
                if (this.node) {
                    if (this.node.matches(':popover-open')) this.node.hidePopover();
                    this.node.removeAttribute('data-twinplay-social-panel');
                    this.node.style.removeProperty('--tp-social-right');
                    this.node.style.removeProperty('--tp-social-width');
                    if (this.popover === null) this.node.removeAttribute('popover');
                    else this.node.setAttribute('popover', this.popover);
                    if (this.tabIndex === null) this.node.removeAttribute('tabindex');
                    else this.node.setAttribute('tabindex', this.tabIndex);
                }
                this.hidden.forEach(node => node.removeAttribute('data-twinplay-social-heading'));
                this.first?.removeAttribute('data-twinplay-social-first');
                this.node = null;
                this.first = null;
                this.hidden = [];
                this.guard = null;
                this.operation = null;
                const restore = this.restore;
                this.restore = null;
                restore?.();
            },
            show(node, right, guard, hide, first, width = 370) {
                if (!node || !guard() || this.node && node !== this.node) return false;
                this.hidden.forEach(item => item.removeAttribute('data-twinplay-social-heading'));
                this.first?.removeAttribute('data-twinplay-social-first');
                this.hidden = hide.filter(item => item && node.contains(item));
                this.first = first;
                this.hidden.forEach(item => item.setAttribute('data-twinplay-social-heading', ''));
                this.first?.setAttribute('data-twinplay-social-first', '');
                node.style.setProperty('--tp-social-right', right + 'px');
                node.style.setProperty('--tp-social-width', width + 'px');
                if (node === this.node && node.matches(':popover-open')) return true;
                this.node = node;
                this.guard = guard;
                this.popover = node.getAttribute('popover');
                this.tabIndex = node.getAttribute('tabindex');
                node.setAttribute('data-twinplay-social-panel', '');
                node.setAttribute('popover', 'manual');
                node.setAttribute('tabindex', '-1');
                try { node.showPopover(); }
                catch { this.close(); return false; }
                return node.matches(':popover-open');
            }
        };
        const panel = window[key];
        installSocialDrafts(panel);
        for (const type of ['click', 'pointerdown', 'keydown', 'submit']) {
            window.addEventListener(type, event => {
                const path = event.composedPath();
                if (!panel.node || !path.includes(panel.node)) return;
                if (!panel.guard?.()) {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    panel.close();
                } else if (type === 'click') {
                    const login = path.some(element => {
                        if (!(element instanceof Element)) return false;
                        if (element.matches('#limit-mask-tip,a[href*="passport.bilibili.com"],a[href*="/login"],a[href*="sso.douyin.com"]'))
                            return true;
                        if (!element.matches('a,button,bili-text-button,[role="button"]'))
                            return false;
                        const label = (element.getAttribute('aria-label') || element.textContent).replace(/\s/g, '');
                        return /^(?:请先|立即)?登录(?:\/注册|后(?:查看|评论|发表).*)?$/.test(label);
                    });
                    const link = path.some(element => element instanceof Element &&
                        element.matches('a[href]:not([href^="#"]):not([href^="javascript:"])'));
                    if (login || link) {
                        event.preventDefault();
                        event.stopImmediatePropagation();
                        if (login) window.chrome?.webview?.postMessage('socialLogin');
                    }
                } else if (type === 'keydown' && event.key === 'Escape' && !event.isComposing) {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    window.chrome?.webview?.postMessage('closeWorkSocial');
                }
            }, true);
        }
    }
    const panel = window[key];
    const order = Number(command.context?.Order || 0);
    if (order && order < (panel.order || 0)) return null;
    if (order) panel.order = order;
    if (command.action === 'close') {
        panel.close();
        return null;
    }
    return configure(panel);
})
