// Admin, platform and setup only. Per-tab, per-path UI state; form values and query strings are never stored.
(() => {
    'use strict';
    if (window.__ivaKeepPlace) return;
    window.__ivaKeepPlace = true;
    const ttl = 30 * 60 * 1000;
    const prefix = 'iva:keep-place:';
    const path = location.pathname;
    // Capture before legacy tab scripts normalize the URL. Restore only an existing target.
    const requestedHash = location.hash;
    const key = prefix + path;
    const postKey = prefix + 'submitted';
    const now = () => Date.now();
    const read = name => {
        try {
            const raw = sessionStorage.getItem(name);
            if (!raw) return null;
            const value = JSON.parse(raw);
            if (!Number.isFinite(value.at) || now() - value.at > ttl || value.at > now() + 1000) {
                sessionStorage.removeItem(name); return null;
            }
            return value;
        } catch { return null; }
    };
    const write = (name, value) => { try { sessionStorage.setItem(name, JSON.stringify(value)); } catch {} };
    const remove = name => { try { sessionStorage.removeItem(name); } catch {} };
    const selectors = 'details[id], .collapse[id]';
    const validId = id => typeof id === 'string' && id.length > 0 && id.length <= 200;
    const initial = read(key);
    const sections = Object.create(null);
    if (initial && initial.sections && typeof initial.sections === 'object')
        Object.entries(initial.sections).slice(0, 500).forEach(([id, open]) => {
            if (validId(id) && typeof open === 'boolean') sections[id] = open;
        });
    let restoring = false;
    let scrollTimer;
    let userMoved = false;
    let serverOpen = new Set();
    const isOpen = node => node.tagName === 'DETAILS' ? node.open : node.classList.contains('show');
    const setOpen = (node, open) => {
        if (node.tagName === 'DETAILS') node.open = open;
        else {
            node.classList.toggle('show', open);
            document.querySelectorAll('[data-bs-target], [data-bs-toggle="collapse"][href]').forEach(button => {
                const target = button.getAttribute('data-bs-target') || button.getAttribute('href');
                if (target === '#' + node.id) {
                    button.setAttribute('aria-expanded', open ? 'true' : 'false');
                    button.classList.toggle('collapsed', !open);
                }
            });
        }
    };
    const capture = () => {
        document.querySelectorAll(selectors).forEach(node => { if (validId(node.id)) sections[node.id] = isOpen(node); });
    };
    // Dashboard uses an inner vertical pane; restoring window.scrollY alone cannot restore it.
    const captureScrollers = () => {
        const result = Object.create(null);
        document.querySelectorAll('[id]').forEach(node => {
            if (!validId(node.id) || !(node.clientHeight > 0 && node.scrollHeight > node.clientHeight)) return;
            if (window.getComputedStyle && !/auto|scroll/.test(window.getComputedStyle(node).overflowY)) return;
            result[node.id] = { x: node.scrollLeft || 0, y: node.scrollTop || 0 };
        });
        return result;
    };
    const restoreScrollers = value => {
        if (!value || typeof value !== 'object') return;
        Object.entries(value).slice(0, 500).forEach(([id, pos]) => {
            const node = byId(id);
            if (!node || !pos || !Number.isFinite(pos.x) || !Number.isFinite(pos.y)) return;
            const options = { left: Math.max(0, pos.x), top: Math.max(0, pos.y), behavior: 'instant' };
            if (typeof node.scrollTo === 'function') node.scrollTo(options);
            else { node.scrollLeft = options.left; node.scrollTop = options.top; }
        });
    };
    const save = () => {
        if (restoring) return;
        capture();
        write(key, { at: now(), sections, x: window.scrollX || 0, y: window.scrollY || 0, scrollers: captureScrollers() });
    };
    const restoreSections = () => {
        restoring = true;
        const nodes = [...document.querySelectorAll(selectors)];
        nodes.forEach(node => { if (isOpen(node)) serverOpen.add(node.id); });
        nodes.forEach(node => {
            if (Object.hasOwn(sections, node.id) && (sections[node.id] || !serverOpen.has(node.id)))
                setOpen(node, sections[node.id]);
        });
        restoring = false;
    };
    const reveal = node => {
        for (let current = node; current && current !== document.body; current = current.parentElement)
            if (current.matches && current.matches('details, .collapse')) setOpen(current, true);
    };
    const byId = id => validId(id) ? document.getElementById(id) : null;
    // A form without its own section resolves to the page shell (#adminContent, #main). Anchoring that, or any block
    // taller than the screen, puts the page start at the top; the saved scroll position is the better return point.
    const pageShells = new Set(['adminContent', 'main']);
    const tooLarge = node => {
        if (!node || pageShells.has(node.id) || node.tagName === 'MAIN' || node.tagName === 'BODY') return true;
        const view = window.innerHeight || 0;
        if (!view || !node.getBoundingClientRect) return false;
        return node.getBoundingClientRect().height > view;
    };
    const viewTop = node => {
        if (!node.getBoundingClientRect) return null;
        const top = node.getBoundingClientRect().top;
        return Number.isFinite(top) ? Math.round(top) : null;
    };
    const frame = fn => window.requestAnimationFrame(() => window.requestAnimationFrame(fn));
    // offset: the block's distance from the viewport top at submit, so it comes back where the user saw it.
    const anchor = (node, offset) => {
        if (!node) return false;
        reveal(node);
        frame(() => {
            if (userMoved) return;
            node.scrollIntoView({ block: 'start', behavior: 'instant' });
            // Forms can lack the page's section scroll margin. Keep their labels below sticky bars.
            if (!node.getBoundingClientRect || !window.getComputedStyle) return;
            let edge = 0;
            document.querySelectorAll('.admin-topbar, .pf-topbar, .section-nav').forEach(bar => {
                const rect = bar.getBoundingClientRect();
                const position = window.getComputedStyle(bar).position;
                if (/sticky|fixed/.test(position) && rect.height > 0 && rect.height < 120 && rect.top <= edge + 1)
                    edge = Math.max(edge, rect.bottom);
            });
            const top = node.getBoundingClientRect().top;
            const floor = edge > 0 ? edge + 8 : 0;
            const view = window.innerHeight || 0;
            const keep = Number.isFinite(offset) && offset > floor && (!view || offset < view * 0.8) ? offset : null;
            if (keep !== null) {
                if (Math.abs(top - keep) > 1)
                    window.scrollTo({ left: window.scrollX, top: Math.max(0, window.scrollY + top - keep), behavior: 'instant' });
            } else if (edge > 0 && top < floor && window.scrollY > 0)
                window.scrollTo({ left: window.scrollX, top: Math.max(0, window.scrollY + top - floor), behavior: 'instant' });
        });
        return true;
    };
    const hashTarget = (hash = location.hash) => {
        try { return byId(decodeURIComponent(hash.slice(1))); } catch { return null; }
    };
    const restorePosition = () => {
        const post = read(postKey);
        remove(postKey); // Also consume when a POST redirects to a different path.
        const hash = location.hash || (!userMoved ? requestedHash : '');
        if (hash) {
            const target = hashTarget(hash);
            if (target && !location.hash && !userMoved) {
                try { history.replaceState(history.state, '', path + (location.search || '') + hash); } catch {}
            }
            anchor(target); return;
        }
        const postTarget = post && post.path === path ? byId(post.id) : null;
        if (postTarget && !tooLarge(postTarget) && anchor(postTarget, post.top)) return;
        if (initial && Number.isFinite(initial.y) && Number.isFinite(initial.x)) {
            frame(() => {
                if (!userMoved) {
                    restoreScrollers(initial.scrollers);
                    window.scrollTo({ left: Math.max(0, initial.x), top: Math.max(0, initial.y), behavior: 'instant' });
                }
            });
        }
    };
    const init = () => {
        restoreSections();
        if (document.readyState === 'complete') restorePosition();
        else window.addEventListener('load', restorePosition, { once: true });
        document.addEventListener('toggle', event => {
            if (event.target.matches?.(selectors) && !restoring) save();
        }, true);
        ['shown.bs.collapse', 'hidden.bs.collapse'].forEach(name => document.addEventListener(name, save));
        const scrollChanged = () => { clearTimeout(scrollTimer); scrollTimer = setTimeout(save, 100); };
        window.addEventListener('scroll', scrollChanged, { passive: true });
        document.addEventListener('scroll', scrollChanged, { capture: true, passive: true });
        window.addEventListener('hashchange', () => { userMoved = false; anchor(hashTarget()); });
        ['wheel', 'touchstart', 'pointerdown', 'keydown'].forEach(name =>
            window.addEventListener(name, () => { userMoved = true; }, { passive: true, once: true }));
        window.addEventListener('pagehide', save);
        document.addEventListener('submit', event => {
            const form = event.target;
            if (!form || !form.tagName || form.tagName !== 'FORM') return;
            save();
            if ((form.method || 'get').toLowerCase() !== 'post') return;
            remove(postKey);
            let current = event.submitter?.parentElement || form;
            for (; current && current !== document.body; current = current.parentElement)
                if (validId(current.id) && !['INPUT','BUTTON','SELECT','TEXTAREA'].includes(current.tagName)) break;
            if (current && current !== document.body && validId(current.id) && !tooLarge(current)) {
                const top = viewTop(current);
                write(postKey, top === null ? { at: now(), path, id: current.id } : { at: now(), path, id: current.id, top });
            }
        }, true);
        document.addEventListener('partial:updated', () => {
            // Capture incoming server-open sections before restoring previous user disclosures.
            restoreSections();
            const post = read(postKey); remove(postKey);
            if (location.hash) { userMoved = false; anchor(hashTarget()); }
            else if (post && post.path === path) {
                const target = byId(post.id);
                if (target && !tooLarge(target)) { userMoved = false; anchor(target, post.top); }
            }
            save();
        });
    };
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init, { once: true });
    else init();
})();
