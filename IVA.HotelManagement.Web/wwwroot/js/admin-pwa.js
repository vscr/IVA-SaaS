// Same-host panel links only. Destination authorization remains on the real panel endpoint.
(() => {
    'use strict';
    const panelPath = path => /^\/Admin(?:\/|$)/i.test(path);
    const destination = document.getElementById('panelDestination');
    if (destination) {
        let target;
        try { target = new URL(destination.getAttribute('href'), window.location.href); } catch { return; }
        if (target.origin === window.location.origin && !target.username && !target.password && panelPath(target.pathname))
            window.location.replace(target.pathname + target.search + target.hash);
        return;
    }

    function inApp() {
        return window.navigator?.standalone === true ||
            window.matchMedia?.('(display-mode: standalone), (display-mode: minimal-ui), (display-mode: fullscreen)').matches === true;
    }
    function rewrite(event) {
        if (inApp() || event.defaultPrevented || event.altKey ||
            (event.type === 'click' && event.button !== 0) || (event.type === 'auxclick' && event.button !== 1)) return;
        const element = event.target?.closest ? event.target : event.target?.parentElement;
        const anchor = element?.closest('a');
        if (!anchor || (anchor.getAttribute('target') || '').toLowerCase() !== '_blank' || anchor.hasAttribute('download')) return;
        let url;
        try { url = new URL(anchor.href, window.location.href); } catch { return; }
        if (url.origin !== window.location.origin || url.username || url.password || !panelPath(url.pathname)) return;
        const target = url.pathname + url.search + url.hash;
        if (target.length > 4096) return;
        anchor.setAttribute('href', '/panel-open?u=' + encodeURIComponent(target));
        anchor.relList.remove('opener');
        anchor.relList.add('noopener');
    }
    // Delegation includes calendar modals and reservation lists inserted after page load.
    document.addEventListener('click', rewrite, true);
    document.addEventListener('auxclick', rewrite, true);
})();
