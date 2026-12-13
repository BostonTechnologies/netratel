// Keep fullscreen requests in the browser's user activation. Provider adapters
// pause their own input and refit their surface without opening a new session.
export function bindDesktopLayout(viewer, fullscreen, pause, focus) {
    const events = new AbortController();
    const options = { signal: events.signal };
    const maximize = viewer.querySelector('[data-viewer-maximize]');
    const immersiveEnter = viewer.querySelector('[data-immersive-enter]');
    const immersiveExit = viewer.querySelector('[data-immersive-exit]');
    const notice = viewer.querySelector('[data-viewer-notice]');

    function label(button, pressed, text) {
        if (!button) return;
        button.setAttribute('aria-pressed', String(pressed));
        const span = button.querySelector('span');
        if (span) span.textContent = text;
    }

    function update() {
        const full = document.fullscreenElement === viewer;
        const expanded = viewer.classList.contains('support-workspace-expanded');
        label(maximize, expanded, expanded ? 'Restore' : 'Maximize');
        label(fullscreen, full, full ? 'Exit fullscreen' : 'Fullscreen');
        if (maximize) maximize.hidden = full;
    }

    viewer.querySelector('[data-viewer-fit]')?.addEventListener('click', focus, options);
    maximize?.addEventListener('click', () => {
        pause();
        viewer.classList.toggle('support-workspace-expanded');
        update();
        focus();
    }, options);
    fullscreen?.addEventListener('click', async () => {
        pause();
        try {
            if (document.fullscreenElement === viewer) await document.exitFullscreen();
            else await viewer.requestFullscreen();
        } catch {
            if (notice) notice.textContent = 'Fullscreen unavailable. Use Maximize.';
        }
    }, options);

    function exitImmersive() {
        pause();
        viewer.classList.remove('support-immersive');
        update();
        immersiveEnter?.focus();
    }

    function enterImmersive() {
        pause();
        viewer.classList.add('support-immersive');
        immersiveExit?.focus();
        if (document.fullscreenElement === viewer) return;
        viewer.classList.add('support-workspace-expanded');
        viewer.requestFullscreen?.().catch(() => {
            // Keep the expanded viewport when the browser blocks fullscreen.
        });
    }

    function fullscreenChanged() {
        pause();
        if (document.fullscreenElement !== viewer && viewer.classList.contains('support-immersive')) {
            // Browser-level Escape can leave fullscreen before dispatching a key event.
            viewer.classList.add('support-workspace-expanded');
            exitImmersive();
        } else if (!viewer.classList.contains('support-immersive')) focus();
        update();
    }

    function immersiveKey(event) {
        if (event.key !== 'Escape' || !viewer.classList.contains('support-immersive')) return;
        event.preventDefault();
        event.stopPropagation();
        viewer.classList.add('support-workspace-expanded');
        exitImmersive();
    }

    immersiveEnter?.addEventListener('click', enterImmersive, options);
    immersiveExit?.addEventListener('click', exitImmersive, options);
    viewer.addEventListener('keydown', immersiveKey, { ...options, capture: true });
    document.addEventListener('fullscreenchange', fullscreenChanged, options);
    return () => {
        events.abort();
        viewer.classList.remove('support-immersive', 'support-workspace-expanded');
        if (document.fullscreenElement === viewer) document.exitFullscreen?.().catch(() => {});
        update();
    };
}
