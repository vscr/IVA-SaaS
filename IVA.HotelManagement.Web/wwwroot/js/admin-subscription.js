// The server enforces the license rule. Prevent ordinary form submissions so the panel explains it first.
document.addEventListener('DOMContentLoaded', function () {
    const notice = document.getElementById('subscription-notice');
    if (notice?.dataset.readonly !== 'true') return;
    document.querySelectorAll('#adminContent form').forEach(function (form) {
        if (form.method.toUpperCase() === 'GET') return;
        form.querySelectorAll('button[type="submit"],button:not([type]),input[type="submit"],input[type="file"]').forEach(function (control) {
            control.disabled = true;
            control.title = 'Lisans nedeniyle panel salt okunur.';
        });
        form.addEventListener('submit', function (event) {
            event.preventDefault();
            notice.scrollIntoView({ block: 'center', behavior: 'smooth' });
        });
    });
});
