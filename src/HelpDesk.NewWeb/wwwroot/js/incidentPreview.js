// Only the currently open preview owns document listeners. MudPopover renders
// outside the row, so containment must include both ends of the interaction.
let current;

export function watch(anchor, id, receiver) {
    if (!anchor?.isConnected) return;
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
