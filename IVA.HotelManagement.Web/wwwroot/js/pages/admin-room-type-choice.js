// Oda formu: oda tipi seçimi (04.10.2026, YOL_HARITASI 2.9).
// "Tip değerlerini doldur" kapasite ve özellikleri seçili tipin değerleriyle doldurur; yeni odada tip seçilince otomatik.
// Formdaki değer tipten farklıysa hangi alanların farklı olduğu altta yazılır (oda değeri tipi ezer).
// 22.11.2026 (fiyat sadeleştirme): fiyat tipten gelir. Tip seçilince Fiyat bölümü (_RoomPrice.cshtml) salt okunur tipin
// değerlerini gösterir, gizli fiyat kutuları da aynı değeri taşır; tipsizde kutular açılır. Sunucu tipli odada fiyatı
// formdan okumaz (RoomFormService), betik yalnız ekranı sunucuyla aynı tutar.
// 23.11.2026 (Fiyatlar sayfası): oda düzenlemede fiyat tek satırdır (data-room-price-mode="view"); tip değişince satır yeni
// tipin fiyatını ve "kaydedince" notunu gösterir, tipsizde odanın kayıtlı değerlerini. Fiyat Fiyatlar sayfasında değişir.
(function (root) {
    'use strict';

    var priceFields = ['BasePrice', 'BaseGuestCount', 'ExtraGuestPrice', 'PriceIncludesBreakfast'];

    function money(value) {
        return Number(value || 0).toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    // Salt okunur satırların metni; sunucu görünümü aynı sözcükleri yazar.
    function priceText(name, value) {
        if (name === 'PriceIncludesBreakfast') return value ? 'Fiyata dahil' : 'Fiyata dahil değil';
        if (name === 'BaseGuestCount') return String(value);
        return money(value);
    }

    // Düzenlemedeki tek satır; sunucu görünümü (_RoomPrice.cshtml) aynı metni yazar.
    function viewLine(typeName, v) {
        if (!v) return '';
        if (typeName) return 'Fiyatı: ' + typeName + ' tipi, ' + money(v.BasePrice) + ' ₺/gece';
        return 'Fiyatı: ' + money(v.BasePrice) + ' ₺/gece · ' + v.BaseGuestCount + ' kişi dahil · ek kişi ' + money(v.ExtraGuestPrice) + ' ₺';
    }

    if (typeof module === 'object' && module.exports) { module.exports = { money: money, priceText: priceText, viewLine: viewLine }; return; }
    var doc = root.document;
    if (!doc) return;

    var box = doc.querySelector('[data-room-type-choice]');
    if (!box) return;
    var form = box.closest('form');
    var select = box.querySelector('select');
    var fillButton = box.querySelector('[data-room-type-fill]');
    var diff = box.querySelector('[data-room-type-diff]');
    var price = form.querySelector('[data-room-price]');

    var fields = [
        ['Capacity', 'Kapasite'], ['MaxChildren', 'Çocuk limiti'], ['AreaSqm', 'Alan'],
        ['BedLayout', 'Yatak düzeni'], ['ViewDescription', 'Manzara']
    ];

    function parse(text) {
        if (!text) return null;
        try { return JSON.parse(text); } catch (e) { return null; }
    }

    function values() {
        var option = select.options[select.selectedIndex];
        return option ? parse(option.dataset.values) : null;
    }

    function input(name) { return form.querySelector('[name="' + name + '"]:not([type=hidden])'); }

    function setInput(name, value) {
        var el = input(name);
        if (!el || value === null || value === undefined) return;
        if (el.type === 'checkbox') el.checked = !!value;
        else el.value = String(value);
    }

    function same(el, value) {
        if (el.type === 'checkbox') return el.checked === !!value;
        if (el.type === 'number') {
            var a = el.value === '' ? null : Number(el.value);
            var b = value === null || value === undefined || value === '' ? null : Number(value);
            return a === b;
        }
        return (el.value || '').trim() === String(value === null || value === undefined ? '' : value).trim();
    }

    function refresh() {
        var v = values();
        fillButton.hidden = !v;
        if (!v) { diff.hidden = true; return; }
        var different = fields.filter(function (f) {
            var el = input(f[0]);
            return el && !same(el, v[f[0]]);
        }).map(function (f) { return f[1]; });
        diff.hidden = different.length === 0;
        diff.textContent = different.length ? 'Tipten farklı: ' + different.join(', ') : '';
    }

    function fill() {
        var v = values();
        if (!v) return;
        fields.forEach(function (f) {
            var el = input(f[0]);
            if (!el) return;
            var value = v[f[0]];
            if (el.type === 'checkbox') el.checked = !!value;
            else el.value = value === null || value === undefined ? '' : String(value);
        });
        refresh();
    }

    // Fiyat bölümü: tipli → salt okunur değerler + "Fiyatı değiştir"; tipsiz → düzenlenebilir kutular.
    function showPrice() {
        if (!price) return;
        if (price.dataset.roomPriceMode === 'view') { showLine(); return; }
        var locked = price.querySelector('[data-room-price-locked]');
        var edit = price.querySelector('[data-room-price-edit]');
        var v = values();
        if (!v) {
            locked.hidden = true; edit.hidden = false;
            return;
        }
        var shown = v;
        priceFields.forEach(function (name) {
            var out = price.querySelector('[data-price-show="' + name + '"]');
            if (out) out.textContent = priceText(name, shown[name]);
            setInput(name, shown[name]);
        });
        price.querySelector('[data-price-type-name]').textContent = select.options[select.selectedIndex].text;
        locked.hidden = false; edit.hidden = true;
    }

    // Düzenleme: kendi tipinde ya da tipsizde odanın kayıtlı değerleri (sunucu korur), başka tipe geçince o tipin değerleri.
    function showLine() {
        var line = price.querySelector('[data-room-price-line]');
        var pending = price.querySelector('[data-room-price-pending]');
        var own = parse(price.dataset.currentValues);
        var v = values();
        var other = !!v && select.value !== price.dataset.currentType;
        var name = v ? select.options[select.selectedIndex].text : '';
        line.textContent = viewLine(name, other ? v : own);
        if (pending) pending.hidden = !other;
    }

    select.addEventListener('change', function () {
        showPrice();
        if (box.dataset.autoFill === 'true') fill(); else refresh();
    });
    fillButton.addEventListener('click', fill);
    form.addEventListener('input', refresh);
    form.addEventListener('change', refresh);
    refresh();
})(typeof window === 'undefined' ? globalThis : window);
