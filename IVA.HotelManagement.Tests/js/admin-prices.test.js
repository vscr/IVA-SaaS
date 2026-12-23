// Fiyatlar sayfası (23.11.2026): seçenek formunun yön + yüzdesi kayıttaki işaretli yüzdeye çevrilir ve canlı önizleme misafir
// sitesindeki hesapla (RatePlanPricing.Apply: tam liraya, yarım sıfırdan uzağa) aynı tutarı yazar. Metinler sunucudaki
// _OptionFields.cshtml ve RatePlanSummary.GuestSees ile aynı. Yön seçili, yüzde boşken önizleme "Fark yüzdesini girin" der.
const test = require('node:test'), assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path');
const prices = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-prices.js');
const web = path.join(__dirname, '../../IVA.HotelManagement.Web');

test('yön + işaretsiz yüzde → işaretli yüzde (RatePlanController.ApplyDirection)', () => {
    assert.equal(prices.signedPercent('cheaper', '10'), -10);
    assert.equal(prices.signedPercent('cheaper', '-10'), -10);    // eksi yazılsa da yön belirler
    assert.equal(prices.signedPercent('pricier', '15'), 15);
    assert.equal(prices.signedPercent('pricier', '12,5'), 12.5);
    assert.equal(prices.signedPercent('same', '40'), 0);
});

test('tutar misafir sitesindeki gibi yuvarlanır', () => {
    assert.equal(prices.applyPercent(2000, -10), 1800);
    assert.equal(prices.applyPercent(1005, -15), 854);             // 854,25 → 854
    assert.equal(prices.applyPercent(1001, -50), 501);             // 500,5 → 501 (yarım yukarı)
    assert.equal(prices.applyPercent(999, 15), 1149);              // 1148,85 → 1149
    assert.equal(prices.applyPercent(1500, 0), 1500);
    assert.equal(prices.applyPercent(0, 20), 0);
});

test('önizleme ve "Misafir görür" metinleri', () => {
    assert.equal(prices.previewText('Bungalov', 2000, -10), 'Bungalov, gecelik: 2.000,00 ₺ yerine 1.800,00 ₺');
    assert.equal(prices.previewText('', 2000, 25), '2.000,00 ₺ yerine 2.500,00 ₺');
    assert.equal(prices.previewText('Bungalov', 2000, 0), 'Bungalov, gecelik: Standart fiyatla aynı, 2.000,00 ₺');
    assert.equal(prices.previewText('Bungalov', 0, -10), '');
    assert.equal(prices.guestText('İade edilmez', 2000, -10, true), 'İade edilmez — 1.800,00 ₺/gece · ücretsiz iptal yok');
    assert.equal(prices.guestText('  ', 0, 15, false), 'Yeni seçenek · iptal koşulu sezona göre');
});

test('yön seçili, yüzde boş ya da 0: önizleme "Fark yüzdesini girin"; "Aynı" bugünkü gibi', () => {
    for (const dir of ['cheaper', 'pricier'])
        for (const amount of ['', '0', '0,0', ' ', null])
            assert.equal(prices.needsPercent(dir, amount), true, dir + ' ' + JSON.stringify(amount));
    assert.equal(prices.needsPercent('pricier', '15'), false);
    assert.equal(prices.needsPercent('cheaper', '-10'), false);
    assert.equal(prices.needsPercent('same', ''), false);
    assert.equal(prices.needsPercent('same', '0'), false);
    assert.equal(prices.previewText('Standart Oda', 2800, 0, true), 'Fark yüzdesini girin');
    assert.equal(prices.previewText('Standart Oda', 0, 0, true), 'Fark yüzdesini girin');
    assert.equal(prices.previewText('Standart Oda', 2800, 0, false), 'Standart Oda, gecelik: Standart fiyatla aynı, 2.800,00 ₺');
    assert.equal(prices.previewText('Standart Oda', 2800, 15), 'Standart Oda, gecelik: 2.800,00 ₺ yerine 3.220,00 ₺');
});

// Tarayıcısız küçük DOM: seçenek formunun canlı önizlemesi (refreshOption) olay ile çalışır.
function optionForm({ direction, amount, name = 'Yarım pansiyon', price = '2800' }) {
    const classes = new Set();
    const preview = {
        textContent: '', attrs: { 'data-example-name': 'Standart Oda', 'data-example-price': price },
        getAttribute(n) { return this.attrs[n] ?? null; },
        classList: { toggle(c, on) { if (on) classes.add(c); else classes.delete(c); }, contains: c => classes.has(c) }
    };
    const guest = { textContent: '' };
    const amountBox = { hidden: false };
    const radios = ['cheaper', 'pricier', 'same'].map(value => ({ name: 'priceDirection', value, checked: value === direction }));
    const fields = { AdjustmentPercent: { name: 'AdjustmentPercent', value: amount }, Name: { name: 'Name', value: name }, NonRefundable: { checked: false } };
    const form = {
        hasAttribute: a => a === 'data-rate-plan-form',
        elements: { namedItem: n => fields[n] || null },
        querySelector(sel) {
            if (sel === 'input[name="priceDirection"]:checked') return radios.find(r => r.checked) || null;
            return { '[data-option-amount]': amountBox, '[data-option-preview]': preview, '[data-option-guest-text]': guest }[sel] || null;
        }
    };
    for (const f of [...radios, ...Object.values(fields)]) f.form = form;
    return { form, preview, guest, amountBox, fields, radios };
}

function loadInPage() {
    const listeners = {};
    const sandbox = {
        document: { addEventListener: (t, fn) => { (listeners[t] ||= []).push(fn); }, getElementById: () => null },
        window: { addEventListener() {} }, location: { hash: '' }
    };
    const code = fs.readFileSync(path.join(web, 'wwwroot/js/pages/admin-prices.js'), 'utf8');
    new Function('document', 'window', 'location', 'module', code)(sandbox.document, sandbox.window, sandbox.location, undefined);
    return (type, target) => (listeners[type] || []).forEach(fn => fn({ type, target, isTrusted: false }));
}

test('canlı önizleme: Yarım pansiyon (pahalı, yüzde boş) yüzdeyi ister; yüzde girilince tutar, "Aynı" seçilince aynı fiyat', () => {
    const fire = loadInPage();
    const f = optionForm({ direction: 'pricier', amount: '' });
    fire('input', f.fields.AdjustmentPercent);
    assert.equal(f.preview.textContent, 'Fark yüzdesini girin');
    assert.equal(f.preview.classList.contains('is-waiting'), true);
    assert.equal(f.guest.textContent, 'Yarım pansiyon · iptal koşulu sezona göre');   // tutar yok: aynı fiyat gösterilmez
    assert.equal(f.amountBox.hidden, false);

    f.fields.AdjustmentPercent.value = '30';
    fire('input', f.fields.AdjustmentPercent);
    assert.equal(f.preview.textContent, 'Standart Oda, gecelik: 2.800,00 ₺ yerine 3.640,00 ₺');
    assert.equal(f.preview.classList.contains('is-waiting'), false);
    assert.equal(f.guest.textContent, 'Yarım pansiyon — 3.640,00 ₺/gece · iptal koşulu sezona göre');

    f.fields.AdjustmentPercent.value = '0';
    f.radios.forEach(r => { r.checked = r.value === 'cheaper'; });
    fire('change', f.radios[0]);
    assert.equal(f.preview.textContent, 'Fark yüzdesini girin');

    f.radios.forEach(r => { r.checked = r.value === 'same'; });
    fire('change', f.radios[2]);
    assert.equal(f.preview.textContent, 'Standart Oda, gecelik: Standart fiyatla aynı, 2.800,00 ₺');
    assert.equal(f.amountBox.hidden, true);
    assert.equal(f.guest.textContent, 'Yarım pansiyon — 2.800,00 ₺/gece · iptal koşulu sezona göre');
});

test('sunucu aynı metinleri yazar; görünüm betiği yükler, satır içi betik/stil yok', () => {
    const fields = fs.readFileSync(path.join(web, 'Views/Admin/Prices/_OptionFields.cshtml'), 'utf8');
    assert.ok(fields.includes('$"{prefix}Standart fiyatla aynı, {MoneyFormat.N2(examplePrice)} ₺"'));
    assert.ok(fields.includes('$"{prefix}{MoneyFormat.N2(examplePrice)} ₺ yerine {MoneyFormat.N2(RatePlanPricing.Apply(examplePrice, signed))} ₺"'));
    assert.ok(fields.includes('exampleName + ", gecelik: "'));
    assert.ok(fields.includes('if (missingPercent) return "Fark yüzdesini girin";'));
    assert.ok(fields.includes('var missingPercent = direction is "cheaper" or "pricier" && amount == 0;'));
    const summary = fs.readFileSync(path.join(web, '../IVA.HotelManagement.Core/Helpers/RatePlanSummary.cs'), 'utf8');
    assert.ok(summary.includes('var title = string.IsNullOrWhiteSpace(name) ? "Yeni seçenek" : name.Trim();'));
    assert.ok(summary.includes('(nonRefundable ? "ücretsiz iptal yok" : "iptal koşulu sezona göre")'));
    const dir = path.join(web, 'Views/Admin/Prices');
    for (const file of fs.readdirSync(dir)) {
        const view = fs.readFileSync(path.join(dir, file), 'utf8');
        assert.ok(!/\sstyle\s*=|\son[a-z]+\s*=|<script(?![^>]*\bsrc=)|<style/i.test(view), file);
    }
    // Gecelik fiyat: kahvaltı ücreti başlığın yanında adı belli küçük bağlantı (eski geniş "Diğer" alanı yok); alan adı aynı.
    const nightly = fs.readFileSync(path.join(dir, '_Nightly.cshtml'), 'utf8');
    assert.ok(!nightly.includes('<summary>Diğer</summary>'));
    assert.ok(!nightly.includes('BreakfastPricePerPersonPerNight'));
    assert.ok(nightly.includes('Kahvaltı fiyatı Fiyat seçeneklerinden gelir; acenteler de aynı seçenekleri görür.'));
    // Sezon formu: kutuda kesilen "boş = ..." ipucu yok; açıklama fiyatların üstünde tek satır.
    const seasonForm = fs.readFileSync(path.join(dir, '_SeasonForm.cshtml'), 'utf8');
    assert.ok(!seasonForm.includes('placeholder="boş'));
    assert.ok(seasonForm.includes('>Boş bırakılan tipte gecelik fiyat geçerli.</p>'));
    const index = fs.readFileSync(path.join(dir, 'Index.cshtml'), 'utf8');
    assert.ok(index.includes('<script src="~/js/pages/admin-prices.js" asp-append-version="true"></script>'));
    assert.ok(index.includes('<link rel="stylesheet" href="~/css/pages/admin-prices.css" asp-append-version="true" />'));
});
