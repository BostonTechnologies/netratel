// An inline MudDialog closes asynchronously. Its native focus trap must leave
// the DOM before restoring a launcher that was disabled during detail loading.
export function waitForDismissal(bodyId) {
    const dialog = document.getElementById(bodyId)?.closest(".mud-dialog");
    if (!dialog) return Promise.resolve();

    return new Promise(resolve => {
        const observer = new MutationObserver(() => {
            if (!dialog.isConnected) {
                observer.disconnect();
                resolve();
            }
        });
        observer.observe(document.body, { childList: true, subtree: true });
        if (!dialog.isConnected) {
            observer.disconnect();
            resolve();
        }
    });
}

export function restoreFocus(...elementIds) {
    for (const id of elementIds) {
        const element = id ? document.getElementById(id) : null;
        if (!element || !element.isConnected || element.matches(":disabled, [aria-disabled='true']") ||
            element.getClientRects().length === 0) continue;

        element.focus({ preventScroll: true });
        if (document.activeElement === element) return;
    }
}

// Keep the return target on the source history entry. A new visit has no target,
// and an obsolete link can never restore focus outside this credential's dialog.
const linkedSections = new WeakSet();
export function linkPolicyFocus(section) {
    if (!section?.isConnected) return;
    if (!linkedSections.has(section)) {
        linkedSections.add(section);
        section.addEventListener("click", event => {
            if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
            const link = event.target.closest("a[data-linked-policy]");
            if (link) history.replaceState({ ...history.state, linkedPolicy: link.dataset.linkedPolicy }, "");
        });
    }

    const target = history.state?.linkedPolicy;
    if (!target) return;
    const { linkedPolicy, ...state } = history.state;
    history.replaceState(state, "");
    const link = Array.from(section.querySelectorAll("a[data-linked-policy]"))
        .find(item => item.dataset.linkedPolicy === target);
    if (link) requestAnimationFrame(() => {
        if (link.isConnected) link.focus();
    });
}
