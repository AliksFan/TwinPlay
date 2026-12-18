// Install before page scripts, including scripts in child frames.
(function (playerKeys) {
    const textTypes = new Set(['text', 'search', 'url', 'tel', 'email', 'password', 'number']);
    const editor = node => node instanceof HTMLElement && !node.matches(':disabled') &&
        (node.isContentEditable || node instanceof HTMLTextAreaElement ||
            node instanceof HTMLInputElement && textTypes.has(node.type));
    const focused = () => {
        let node = document.activeElement;
        while (node?.shadowRoot?.activeElement) node = node.shadowRoot.activeElement;
        return node;
    };
    let host;
    try { if (top.location.origin === location.origin) host = top.chrome?.webview; }
    catch (error) { if (!(error instanceof DOMException)) throw error; }
    let clickInProgress = false;
    for (const type of [HTMLElement, SVGElement]) {
        const focus = type.prototype.focus;
        type.prototype.focus = function (...args) {
            if (editor(this) && (clickInProgress || this === focused()))
                return focus.apply(this, args);
        };
    }

    // Parser or framework autofocus can bypass HTMLElement.focus().
    const suppressAutofocus = node => {
        if (!node.hasAttribute('autofocus')) return;
        node.removeAttribute('autofocus');
        if (node.inert) return;
        // Chromium can queue the candidate during parsing, before the observer runs.
        node.inert = true;
        requestAnimationFrame(() => requestAnimationFrame(() => { node.inert = false; }));
    };
    new MutationObserver(records => {
        for (const record of records) {
            if (record.type === 'attributes') suppressAutofocus(record.target);
            else for (const node of record.addedNodes) {
                if (node.nodeType !== Node.ELEMENT_NODE) continue;
                suppressAutofocus(node);
                for (const child of node.querySelectorAll('[autofocus]')) suppressAutofocus(child);
            }
        }
    }).observe(document, { subtree: true, childList: true, attributes: true, attributeFilter: ['autofocus'] });

    // A canceled mousedown leaves click, pointer capture and site drag handlers intact.
    const ordinary = 'button,a[href],area[href],label,input,select,summary,[tabindex],video[controls],audio[controls],' +
        ':is([role="button"],[role="link"],[role="checkbox"],[role="radio"],[role="switch"],[role="slider"],' +
        '[role="menuitem"],[role="menuitemcheckbox"],[role="menuitemradio"],[role="tab"],[role="option"],' +
        '[role="combobox"],[role="listbox"],[role="treeitem"])';
    let rangeDrag;
    function setRange(node, event) {
        const bounds = node.getBoundingClientRect();
        const style = getComputedStyle(node);
        const vertical = style.writingMode.startsWith('vertical');
        const length = vertical ? bounds.height : bounds.width;
        if (!length) return;
        let ratio = (vertical ? event.clientY - bounds.top : event.clientX - bounds.left) / length;
        if (style.direction === 'rtl') ratio = 1 - ratio;
        ratio = Math.max(0, Math.min(1, ratio));
        const min = node.min !== '' && Number.isFinite(Number(node.min)) ? Number(node.min) : 0;
        const max = node.max !== '' && Number.isFinite(Number(node.max)) ? Number(node.max) : 100;
        const previous = node.value;
        node.valueAsNumber = min + ratio * (max - min);
        if (node.value !== previous) node.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    }
    addEventListener('mousedown', event => {
        if (!event.isTrusted) return;
        endRange();
        const path = event.composedPath();
        const input = path.find(editor);
        const control = path.find(node => node.matches?.(ordinary));
        const prior = focused();
        if (editor(prior) && !path.includes(prior) && control?.control !== prior) prior.blur();
        if (input || editor(control?.control) || !control) return;
        event.preventDefault();
        if (event.button !== 0 || control.matches(':disabled')) return;
        if (control instanceof HTMLInputElement && control.type === 'range') {
            rangeDrag = { node: control, start: control.value };
            setRange(control, event);
        }
        if (control instanceof HTMLSelectElement && !control.multiple && control.size <= 1) {
            try { control.showPicker(); }
            catch (error) { if (!(error instanceof DOMException)) throw error; }
        }
    }, true);
    addEventListener('mousemove', event => {
        if (!rangeDrag || !event.isTrusted) return;
        if (event.buttons & 1) setRange(rangeDrag.node, event);
        else endRange();
    }, true);
    const endRange = () => {
        if (!rangeDrag) return;
        const { node, start } = rangeDrag;
        rangeDrag = null;
        if (node.value !== start) node.dispatchEvent(new Event('change', { bubbles: true }));
    };
    addEventListener('mouseup', endRange, true);
    addEventListener('blur', endRange);
    addEventListener('click', event => {
        if (event.isTrusted) {
            clickInProgress = true;
            setTimeout(() => { clickInProgress = false; }, 0);
        }
        const label = event.composedPath().find(node => node instanceof HTMLLabelElement);
        const control = label?.control;
        if (control && !editor(control) && !event.composedPath().includes(control)) {
            // The native label activation focuses the control before forwarding the click.
            event.preventDefault();
            if (!control.disabled) control.click();
        }
    }, true);
    addEventListener('submit', () => {
        const prior = focused();
        if (editor(prior)) setTimeout(() => prior.blur(), 0);
    }, true);

    for (const type of ['keydown', 'keyup', 'keypress']) {
        addEventListener(type, event => {
            if (!event.isTrusted || event.isComposing || event.keyCode === 229 || event.key === 'Dead') return;
            const input = event.composedPath().find(editor);
            if (event.key === 'Tab' || input && event.key === 'Escape') {
                if (input && type === 'keydown') input.blur();
                event.preventDefault();
                event.stopImmediatePropagation();
                return;
            }
            if (input) {
                if (type === 'keydown' && event.key === 'Enter' && input instanceof HTMLInputElement)
                    setTimeout(() => { if (focused() === input) input.blur(); }, 0);
                return;
            }
            if (!playerKeys || !host || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey)
                return;
            if (type === 'keydown' && !event.repeat && event.keyCode > 0) host.postMessage('shortcut:' + event.keyCode);
            event.preventDefault();
            event.stopImmediatePropagation();
        }, true);
    }
})
