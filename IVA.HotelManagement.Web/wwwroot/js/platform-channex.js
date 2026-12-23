// Kısmi kayıttan sonra (partial:updated) kurulum formu yenilenir; dinleyiciler yeni forma yeniden bağlanır.
        (() => {
            const init = () => {
                const form = document.getElementById('channexForm');
                if (!form || form.dataset.bound === 'true') return;
                form.dataset.bound = 'true';
                const environment = document.getElementById('Environment');
                const confirmRow = document.getElementById('environmentConfirm');
                const confirmBox = confirmRow.querySelector('input');
                const syncEnvironment = () => {
                    const changed = !!environment.dataset.saved && environment.value !== environment.dataset.saved;
                    confirmRow.hidden = !changed;
                    confirmBox.required = changed;
                    if (!changed) confirmBox.checked = false;
                };
                environment.addEventListener('change', syncEnvironment);
                syncEnvironment();

                const list = document.getElementById('channexProperties');
                const button = document.getElementById('channexTest');
                // Test sonucu kısa bildirimdir (wwwroot/js/toast.js); bulunan oteller seçim düğmesi olarak kalır.
                const show = (type, text) => window.Toast?.show({ type, text });
                button.addEventListener('click', async () => {
                    button.disabled = true;
                    list.hidden = true;
                    list.replaceChildren();
                    try {
                        const response = await fetch(form.dataset.testUrl, { method: 'POST', body: new FormData(form) });
                        if (!response.ok) throw new Error();
                        const data = await response.json();
                        if (data.error) show('error', data.error);
                        else show('success', data.message);
                        for (const property of data.properties || []) {
                            const pick = document.createElement('button');
                            pick.type = 'button';
                            pick.className = 'btn btn-sm';
                            pick.textContent = property.title || property.id;
                            pick.title = property.id;
                            pick.addEventListener('click', () => { document.getElementById('PropertyId').value = property.id; });
                            list.append(pick);
                        }
                        list.hidden = list.childElementCount === 0;
                    } catch {
                        show('error', 'Bağlantı testi yapılamadı. Sayfayı yenileyip tekrar deneyin.');
                    } finally {
                        button.disabled = false;
                    }
                });
            };
            init();
            document.addEventListener('partial:updated', init);
        })();

// Taşınan destek araçlarında eski işlem onayları korunur.
document.addEventListener('submit', event => {
    const form = event.target;
    if (event.defaultPrevented || !form.closest('.channel-support')) return;
    const message = event.submitter?.getAttribute('data-confirm') || form.getAttribute('data-confirm');
    if (message && !window.confirm(message)) { event.preventDefault(); return; }
    // Delegation also covers tools replaced after a connection/property change.
    setTimeout(() => {
        if (event.defaultPrevented) return;
        const buttons = Array.from(form.querySelectorAll('button[type="submit"], button:not([type])'));
        if (form.id) buttons.push(...document.querySelectorAll('button[type="submit"][form="' + form.id + '"]'));
        buttons.forEach(button => { button.disabled = true; });
    }, 0);
}, true);
