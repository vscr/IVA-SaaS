// ===== Hotel Management — Admin/Translation/Index sayfa scripti =====
(function () {
    'use strict';

    // === Inline Kaydetme (blur veya Enter ile) ===
    const antiForgeryToken = document.querySelector('input[name="__RequestVerificationToken"]')?.value;

    document.querySelectorAll('.translation-input').forEach(input => {
        function saveTranslation(el) {
            const key = el.dataset.key;
            const langCode = el.dataset.lang;
            const section = el.dataset.section;
            const value = el.value;
            const original = el.dataset.original;

            // Değişiklik yoksa kaydetme
            if (value === original) return;

            const indicator = el.parentElement.querySelector('.save-indicator');

            fetch('/Admin/Translation/SaveInline', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    'RequestVerificationToken': antiForgeryToken
                },
                body: JSON.stringify({ key, langCode, value, section })
            })
                .then(r => r.json())
                .then(data => {
                    if (data.success) {
                        el.dataset.original = value;
                        el.parentElement.classList.remove('missing');
                        indicator.style.display = 'inline';
                        setTimeout(() => indicator.style.display = 'none', 2000);

                        // Boşsa tekrar missing yap
                        if (!value.trim()) {
                            el.parentElement.classList.add('missing');
                        }
                    } else {
                        PanelDialog.toast('Hata: ' + data.error, { type: 'danger' });
                    }
                })
                .catch(err => {
                    console.error('Save error:', err);
                    PanelDialog.toast('Kaydetme sırasında hata oluştu.', { type: 'danger' });
                });
        }

        input.addEventListener('blur', function () {
            saveTranslation(this);
        });

        input.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                e.preventDefault();
                saveTranslation(this);
                // Sonraki input'a atla
                const allInputs = Array.from(document.querySelectorAll('.translation-input'));
                const currentIndex = allInputs.indexOf(this);
                if (currentIndex < allInputs.length - 1) {
                    allInputs[currentIndex + 1].focus();
                }
            }
        });

        // Tab ile geçişte de kaydet
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Tab') {
                saveTranslation(this);
            }
        });
    });

    // === Yeni Bölüm Input Toggle ===
    document.getElementById('sectionSelect')?.addEventListener('change', function () {
        const newInput = document.getElementById('newSectionInput');
        if (this.value === '__new__') {
            newInput.style.display = 'block';
            newInput.required = true;
            newInput.name = 'section';
            this.name = '';
        } else {
            newInput.style.display = 'none';
            newInput.required = false;
            newInput.name = '';
            this.name = 'section';
        }
    });
})();
