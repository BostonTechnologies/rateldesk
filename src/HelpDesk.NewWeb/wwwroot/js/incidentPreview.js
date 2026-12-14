// Only the currently open preview owns document listeners. MudPopover renders
// outside the row, so containment must include both ends of the interaction.
let current;

export function watch(anchor, id, receiver) {
    if (!anchor?.isConnected) return;
    if (current?.id === id) return;
    current?.close(false);
    const controller = new AbortController();
    const options = { capture: true, signal: controller.signal };
    const inside = target => document.getElementById(id)?.contains(target);
    const close = restore => {
        unwatch(id);
        receiver.invokeMethodAsync('ClosePreview', restore);
    };
    current = { id, close, controller };
    // The original email expands asynchronously. Keep the portal inside the
    // viewport so entering it never scrolls the document and dismisses it.
    const fit = () => {
        if (current?.id !== id) return;
        const body = document.getElementById(id);
        if (!body) { requestAnimationFrame(fit); return; }
        const popover = body.closest('.incident-preview-popover');
        if (!popover) return;
        const bounds = anchor.getBoundingClientRect();
        const below = window.innerHeight - bounds.bottom;
        const above = bounds.top;
        const openAbove = below < 300 && above > below;
        const available = Math.max(120, (openAbove ? above : below) - 24);
        popover.style.setProperty('--preview-left', bounds.left + 'px');
        popover.style.setProperty('--preview-height', available + 'px');
        popover.style.setProperty('--preview-top', (openAbove ? bounds.top - Math.min(600, available) - 16 : bounds.bottom) + 'px');
    };
    fit();
    window.addEventListener('resize', fit, options);
    document.addEventListener('pointerdown', e => {
        if (!inside(e.target) && !anchor.contains(e.target)) close(false);
    }, options);
    document.addEventListener('scroll', e => {
        const body = document.getElementById(id);
        if (body?.closest('.incident-preview-popover')?.contains(e.target)) return;
        if (!inside(e.target)) close(false);
    }, options);
    document.addEventListener('keydown', e => {
        if (e.key === 'Escape') close(true);
    }, options);
}

export function unwatch(id) {
    if (current?.id !== id) return;
    current.controller.abort();
    current = null;
}

// MudPopover renders through a separate provider. Its children may arrive
// after the originating row has finished rendering.
export function focusClose(id) {
    const focus = () => {
        if (current?.id !== id) return;
        const button = document.getElementById(id)?.querySelector('.incident-preview-close');
        if (button) button.focus({ preventScroll: true });
        else requestAnimationFrame(focus);
    };
    focus();
}
