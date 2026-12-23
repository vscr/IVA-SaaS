// Only explicit, public static assets. Never persist panel HTML, API or reservation responses.
const CACHE_NAME = 'iva-admin-v5';
const PRECACHE = ['/images/pwa/icon-192x192.png', '/images/pwa/icon-512x512.png'];

function isStaticAsset(url) {
    return ['/css/', '/js/', '/lib/', '/images/', '/fonts/'].some(prefix => url.pathname.startsWith(prefix))
        && /\.(css|js|png|jpg|jpeg|webp|gif|svg|ico|woff2?|ttf|eot)$/.test(url.pathname);
}
function canCache(response) {
    const policy = ['Cache-Control', 'CDN-Cache-Control', 'Cloudflare-CDN-Cache-Control']
        .map(name => response.headers.get(name) || '').join(',');
    const type = response.headers.get('Content-Type') || '';
    return response.status === 200 && !response.redirected && /\bpublic\b/i.test(policy)
        && !/\b(no-store|private|no-cache)\b/i.test(policy)
        && /^(image\/|font\/|text\/(css|javascript)|application\/(javascript|font-woff|vnd.ms-fontobject))/i.test(type);
}
self.addEventListener('install', function (event) {
    event.waitUntil(caches.open(CACHE_NAME).then(cache => Promise.allSettled(PRECACHE.map(url =>
        fetch(url).then(response => { if (canCache(response)) return cache.put(url, response); })
    ))).then(() => self.skipWaiting()));
});
self.addEventListener('activate', function (event) {
    event.waitUntil(caches.keys().then(keys => Promise.all(keys
        .filter(key => key.startsWith('iva-admin-') && key !== CACHE_NAME)
        .map(key => caches.delete(key)))).then(() => self.clients.claim()));
});
self.addEventListener('fetch', function (event) {
    const url = new URL(event.request.url);
    if (url.origin !== self.location.origin || event.request.method !== 'GET') return;
    if (!isStaticAsset(url) || event.request.mode === 'navigate') {
        // Network errors can show a generic offline page, never a stored authenticated page.
        if (event.request.mode === 'navigate') event.respondWith(fetch(event.request).catch(offlineResponse));
        return;
    }
    event.respondWith(caches.open(CACHE_NAME).then(async function (cache) {
        const cached = await cache.match(event.request);
        if (cached && canCache(cached)) return cached;
        if (cached) await cache.delete(event.request);
        const response = await fetch(event.request);
        if (canCache(response)) await cache.put(event.request, response.clone());
        return response;
    }));
});

// ===== OFFLİNE FALLBACK SAYFASI =====
function offlineResponse() {
    var html = `<!DOCTYPE html>
<html lang="tr">
<head>
    <meta charset="UTF-8">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <title>Hotel Admin — Bağlantı Yok</title>
    <style>
        * { box-sizing: border-box; margin: 0; padding: 0; }
        body {
            font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif;
            background: #f0f2f5;
            min-height: 100vh;
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 1rem;
        }
        .card {
            background: #fff;
            border-radius: 16px;
            padding: 2.5rem 2rem;
            text-align: center;
            max-width: 380px;
            width: 100%;
            box-shadow: 0 4px 24px rgba(0,0,0,0.08);
        }
        .icon {
            width: 80px;
            height: 80px;
            background: #fff3cd;
            border-radius: 50%;
            display: flex;
            align-items: center;
            justify-content: center;
            margin: 0 auto 1.5rem;
            font-size: 2.2rem;
        }
        h1 {
            font-size: 1.3rem;
            font-weight: 700;
            color: #1a2744;
            margin-bottom: 0.75rem;
        }
        p {
            color: #6b7280;
            font-size: 0.95rem;
            line-height: 1.6;
            margin-bottom: 1.75rem;
        }
        .btn {
            display: inline-block;
            background: #1a2744;
            color: #fff;
            border: none;
            border-radius: 8px;
            padding: 0.75rem 2rem;
            font-size: 0.95rem;
            font-weight: 600;
            cursor: pointer;
            text-decoration: none;
            transition: opacity 0.2s;
        }
        .btn:hover { opacity: 0.85; }
        .logo {
            width: 64px;
            height: 64px;
            margin: 0 auto 1.5rem;
            display: block;
            border-radius: 12px;
        }
    </style>
</head>
<body>
    <div class="card">
        <img src="/images/pwa/icon-192x192.png" alt="Hotel Management" class="logo">
        <div class="icon">📡</div>
        <h1>İnternet Bağlantısı Yok</h1>
        <p>
            Yönetim paneline erişmek için internet bağlantısı gerekiyor.
            Lütfen bağlantınızı kontrol edip tekrar deneyin.
        </p>
        <button class="btn" onclick="window.location.reload()">
            Tekrar Dene
        </button>
    </div>
</body>
</html>`;

    return new Response(html, {
        status: 503,
        headers: { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' }
    });
}