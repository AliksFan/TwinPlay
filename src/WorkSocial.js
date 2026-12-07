((command, configure) => {
    if (window.top !== window) return null;

    const key = Symbol.for('TwinPlay.WorkSocial');
    if (!window[key]) {
        const style = document.createElement('style');
        style.textContent = `
            [data-twinplay-social-panel] {
                visibility:visible!important; position:fixed!important; inset:62px var(--tp-social-right) 72px auto!important;
                display:block!important; width:min(370px,calc(100vw - var(--tp-social-right) - 12px))!important;
                height:auto!important; min-width:0!important; max-width:none!important; min-height:0!important; max-height:none!important;
                margin:0!important; box-sizing:border-box!important; padding:12px!important;
                border:1px solid #373d40!important; border-radius:10px!important;
                overflow:auto!important; overscroll-behavior:contain!important; transform:none!important;
                color-scheme:dark; background:#191d20!important; color:#f3f4f2!important;
                --text1:#f3f4f2; --text2:#ccd3d5; --text3:#a6adb0; --bg1:#191d20; --bg2:#22282b; --line_regular:#373d40;
                pointer-events:auto!important; z-index:2147483647!important;
            }
            [data-twinplay-social-panel]::backdrop { display:none!important; }
            [data-twinplay-social-panel] :focus-visible { outline:2px solid #9adace; outline-offset:1px; }
            [data-twinplay-social-panel] [data-twinplay-social-heading] { display:none!important; }
            [data-twinplay-social-panel] [data-twinplay-social-first] { padding-inline-end:30px!important; }
            [data-twinplay-social-panel].collection-m-exp .content { margin:0!important; }
            [data-twinplay-social-panel].collection-m-exp .layout { display:none!important; }
        `;
        document.documentElement.append(style);
        window[key] = {
            node: null, hidden: [], first: null, guard: null, operation: null, restore: null,
            close() {
                if (this.node) {
                    if (this.node.matches(':popover-open')) this.node.hidePopover();
                    this.node.removeAttribute('data-twinplay-social-panel');
                    this.node.style.removeProperty('--tp-social-right');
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
            show(node, right, guard, hide, first) {
                if (!node || !guard() || this.node && node !== this.node) return false;
                this.hidden.forEach(item => item.removeAttribute('data-twinplay-social-heading'));
                this.first?.removeAttribute('data-twinplay-social-first');
                this.hidden = hide.filter(item => item && node.contains(item));
                this.first = first;
                this.hidden.forEach(item => item.setAttribute('data-twinplay-social-heading', ''));
                this.first?.setAttribute('data-twinplay-social-first', '');
                if (node === this.node && node.matches(':popover-open')) return true;
                this.node = node;
                this.guard = guard;
                this.popover = node.getAttribute('popover');
                this.tabIndex = node.getAttribute('tabindex');
                node.style.setProperty('--tp-social-right', right + 'px');
                node.setAttribute('data-twinplay-social-panel', '');
                node.setAttribute('popover', 'manual');
                node.setAttribute('tabindex', '-1');
                try { node.showPopover(); }
                catch { this.close(); return false; }
                return node.matches(':popover-open');
            }
        };
        const panel = window[key];
        for (const type of ['click', 'pointerdown', 'keydown', 'submit']) {
            window.addEventListener(type, event => {
                if (!panel.node || !event.composedPath().includes(panel.node)) return;
                if (!panel.guard?.()) {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    panel.close();
                } else if (type === 'keydown' && event.key === 'Escape' && !event.isComposing) {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    window.chrome?.webview?.postMessage('closeWorkSocial');
                }
            }, true);
        }
    }
    const panel = window[key];
    if (command.action === 'close') {
        panel.close();
        return null;
    }
    return configure(panel);
})
