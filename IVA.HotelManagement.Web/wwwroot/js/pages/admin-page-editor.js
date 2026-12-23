// İçerik sayfası düzenleyici — /Admin/PageManagement/Edit
// Başlık yazılırken adresin (slug) nasıl görüneceğini gösterir ve rezerve adları uyarır.
// ⚠️ Kontrol yalnızca yardımcıdır; gerçek doğrulama sunucuda (PageService.ValidateSlugAsync).
(function () {
    'use strict';

    // "Kapak yap": görsel yolunu sayfa formundaki kapak alanına yazar; "Kaydet" ile uygulanır.
    document.addEventListener('click', function (e) {
        var button = e.target.closest('[data-cover-path]');
        var cover = document.getElementById('CoverImagePath');
        if (!button || !cover) return;
        cover.value = button.getAttribute('data-cover-path');
        cover.focus();
        cover.scrollIntoView({ block: 'center' });
    });

    document.addEventListener('DOMContentLoaded', function () {
        var titleInput = document.getElementById('pageTitle');
        var slugInput = document.getElementById('pageSlug');
        var hint = document.getElementById('slugHint');
        if (!titleInput || !slugInput || !hint) return;

        var defaultHint = hint.textContent;
        var timer = null;
        var slugTouched = slugInput.value.trim().length > 0;

        slugInput.addEventListener('input', function () { slugTouched = true; check(); });
        titleInput.addEventListener('input', function () { if (!slugTouched) check(); });

        function check() {
            clearTimeout(timer);
            timer = setTimeout(request, 250);
        }

        function request() {
            var text = slugTouched ? slugInput.value : titleInput.value;
            if (!text.trim()) {
                hint.className = '';
                hint.textContent = defaultHint;
                return;
            }

            fetch('/Admin/PageManagement/SlugPreview?text=' + encodeURIComponent(text))
                .then(function (r) { return r.ok ? r.json() : null; })
                .then(function (data) {
                    if (!data) return;

                    if (data.reserved) {
                        hint.className = 'slug-error';
                        hint.textContent = '"' + data.slug + '" sistem tarafından kullanılıyor, başka bir adres seçin.';
                    } else if (!data.valid) {
                        hint.className = 'slug-error';
                        hint.textContent = 'Bu başlıktan geçerli bir adres üretilemedi.';
                    } else {
                        hint.className = 'slug-ok';
                        hint.textContent = 'Adres: /' + data.slug;
                    }
                })
                .catch(function () { /* önizleme başarısızsa sessiz kal, kaydetme yine doğrular */ });
        }

        check();
    });
})();
