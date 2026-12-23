// Fiyat seçenekleri — formun 1. adımı "Ne sunuyorsunuz?" kartları (22.11.2026 hazır örnekler; 23.11.2026 Fiyatlar sayfası):
// kart formu doldurur, kaydetmez. Yön (Daha ucuz / Daha pahalı) + işaretsiz yüzde; sahibin yazdığı ad korunur; yeni seçenekte
// sitelerde satış kapalı kalır, kayıtlı seçenekte dokunulmaz; "Kendim ayarlayayım" hiçbir alanı değiştirmez.
const test = require('node:test'), assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path');
const presets = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-rate-plan-presets.js');
const views = path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Admin/Prices');

function fakeForm(initial, direction) {
    const fields = {};
    for (const [name, value] of Object.entries(initial))
        fields[name] = typeof value === 'boolean' ? { name, checked: value } : { name, value, placeholder: '' };
    const radios = ['cheaper', 'pricier', 'same'].map(value => ({ name: 'priceDirection', value, checked: value === direction }));
    fields.priceDirection = Object.assign(radios, { length: radios.length });
    return { fields, radios, elements: { namedItem: name => fields[name] || null }, submitted: false, submit() { this.submitted = true; } };
}
const blank = (name = '') => fakeForm({ Name: name, AdjustmentPercent: '25', BoardType: 'HalfBoard', IncludesNote: 'not', SortOrder: '3',
    NonRefundable: false, SellOnChannels: true }, 'pricier');
const direction = form => form.radios.find(r => r.checked)?.value;

test('İade edilmez: daha ucuz %10, iade yok, öğün Standart gibi; yeni seçenekte sitelerde satış kapalı', () => {
    const form = blank();
    const focus = presets.apply(form, 'nonrefundable', true);
    const f = form.fields;
    assert.equal(f.Name.value, 'İade edilmez');
    assert.equal(direction(form), 'cheaper');
    assert.equal(f.AdjustmentPercent.value, '10');          // eksi işareti yok; sunucu yönle işaretler
    assert.equal(f.NonRefundable.checked, true);
    assert.equal(f.BoardType.value, '');
    assert.equal(f.SellOnChannels.checked, false);
    assert.equal(f.IncludesNote.value, 'not');               // dokunulmaz
    assert.equal(f.SortOrder.value, '3');
    assert.equal(focus, f.AdjustmentPercent);
    assert.equal(form.submitted, false);                      // kaydetmez
});

test('Kahvaltılı ve Yarım pansiyon: daha pahalı, yüzde boş + yer tutucu, odak yüzdede', () => {
    for (const [key, name, board, hint] of [['breakfast', 'Kahvaltılı', 'BedAndBreakfast', 'Ör. 15'], ['halfboard', 'Yarım pansiyon', 'HalfBoard', 'Ör. 30']]) {
        const form = blank();
        const focus = presets.apply(form, key, true);
        const f = form.fields;
        assert.equal(f.Name.value, name);
        assert.equal(direction(form), 'pricier');
        assert.equal(f.BoardType.value, board);
        assert.equal(f.AdjustmentPercent.value, '');
        assert.equal(f.AdjustmentPercent.placeholder, hint);
        assert.equal(f.NonRefundable.checked, false);
        assert.equal(focus, f.AdjustmentPercent);
    }
    const form = blank();
    presets.apply(form, 'breakfast', true);
    presets.apply(form, 'nonrefundable', true);
    assert.equal(form.fields.AdjustmentPercent.placeholder, '10');
});

test('sahibin yazdığı ad korunur; başka bir örneğin adı değişir', () => {
    const own = blank('Hafta içi fırsatı');
    presets.apply(own, 'nonrefundable', true);
    assert.equal(own.fields.Name.value, 'Hafta içi fırsatı');
    const preset = blank('Kahvaltılı');
    presets.apply(preset, 'halfboard', true);
    assert.equal(preset.fields.Name.value, 'Yarım pansiyon');
});

test('kayıtlı seçenekte sitelerde satışa dokunulmaz; "Kendim ayarlayayım" hiçbir alanı değiştirmez', () => {
    const saved = blank('Erken');
    presets.apply(saved, 'nonrefundable', false);
    assert.equal(saved.fields.SellOnChannels.checked, true);
    const custom = blank('Erken');
    assert.equal(presets.apply(custom, 'custom', true), custom.fields.Name);
    assert.equal(custom.fields.AdjustmentPercent.value, '25');
    assert.equal(direction(custom), 'pricier');
    assert.equal(custom.fields.SellOnChannels.checked, true);
});

test('dört kart var; bilinmeyen anahtar formu değiştirmez', () => {
    assert.deepEqual(Object.keys(presets.PRESETS), ['nonrefundable', 'breakfast', 'halfboard', 'custom']);
    const form = blank('Eski');
    assert.equal(presets.apply(form, 'longstay', true), null);
    assert.equal(form.fields.Name.value, 'Eski');
});

test('görünüm kartları ve betiği bağlar; değerler seçenek formunun alan adları; satır içi betik yok', () => {
    const fields = fs.readFileSync(path.join(views, '_OptionFields.cshtml'), 'utf8');
    for (const key of ['nonrefundable', 'breakfast', 'halfboard', 'custom']) assert.ok(fields.includes(`("${key}", "bi-`), key);
    assert.ok(fields.includes('data-rate-plan-preset="@o.Key"'));
    for (const name of ['Name', 'AdjustmentPercent', 'BoardType', 'IncludesNote', 'NonRefundable', 'IsActive', 'SellOnChannels', 'priceDirection'])
        assert.ok(fields.includes(`name="${name}"`), name);
    assert.ok(fields.includes('BoardTypes.All') && fields.includes('b.ToString()'));   // "BedAndBreakfast" seçenek değeri
    assert.ok(!/\sstyle\s*=|\son[a-z]+\s*=|<script/i.test(fields));
    const options = fs.readFileSync(path.join(views, '_Options.cshtml'), 'utf8');
    assert.ok(options.includes('data-new-plan="true"'));
    const index = fs.readFileSync(path.join(views, 'Index.cshtml'), 'utf8');
    assert.ok(index.includes('<script src="~/js/pages/admin-rate-plan-presets.js" asp-append-version="true"></script>'));
});
