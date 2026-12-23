// Fiyatlar → Sezonlar → "Satışa kapatma ve en az gece" (22.11.2026 Sezon ve takvim; 23.11.2026 Fiyatlar sayfasına taşındı).
// Kartın işlemi seçilmemişse ilk işlem (Satışa kapat) geçerlidir; yalnız katlı "Diğer" işlemleri o kısmı açar. Sezon fiyatı
// artık ayrı sezon formundadır (admin-prices.test.js). Görünüm betiğin okuduğu adları üretir.
const test = require('node:test'), assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path');
const pricing = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-pricing.js');
const views = path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Admin/Prices');

test('işlem seçilmemişse kartın ilk işlemi', () => {
    assert.equal(pricing.defaultAction(['Close', 'Open', 'MinStay']), 'Close');
    assert.equal(pricing.defaultAction([]), '');
    assert.equal(pricing.defaultAction(null), '');
});

test('yalnız "Diğer" işlemleri katlı kısmı açar; en az gece ana işlemdir', () => {
    for (const action of ['MaxStay', 'ArrivalDeparture', 'StopSell']) assert.equal(pricing.isAdvanced(action), true, action);
    for (const action of ['Close', 'Open', 'MinStay', 'SetPrice']) assert.equal(pricing.isAdvanced(action), false, action);
});

test('görünüm betiğin okuduğu adları üretir; fiyat işlemi yok, satır içi betik yok', () => {
    const view = fs.readFileSync(path.join(views, '_Restrictions.cshtml'), 'utf8');
    for (const attr of ['id="bulkForm"', 'id="bulkRows"', 'data-action', 'data-advanced', 'data-for=', 'id="pricingConfirm"',
        'data-preview-url="/Admin/RoomManagement/PricingPreview"', 'name="rows[@index].RoomTypeIds"', 'name="rows[@index].RoomIds"', 'data-room-all'])
        assert.ok(view.includes(attr), attr);
    assert.ok(view.includes('(BulkCalendarAction.MinStay, "En az gece")]'));
    assert.ok(!view.includes('BulkCalendarAction.SetPrice, "'));
    assert.ok(!/\sstyle\s*=|\son[a-z]+\s*=|<script/i.test(view));
    const index = fs.readFileSync(path.join(views, 'Index.cshtml'), 'utf8');
    assert.ok(index.includes('<script src="~/js/pages/admin-pricing.js" asp-append-version="true"></script>'));
});
