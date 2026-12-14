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
