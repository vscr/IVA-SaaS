const test=require('node:test'), assert=require('node:assert/strict');
const form=require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-room-type-form.js');
test('kaydet çubuğu seçili oda sayısını sunucuyla aynı metinle yazar',()=>{
    assert.equal(form.summary(0,false),'Oda seçilmedi');
    assert.equal(form.summary(1,false),'1 oda seçili');
    assert.equal(form.summary(3,false),'3 oda seçili');
});
test('tümüne uygula yalnız seçili oda varken özete eklenir',()=>{
    assert.equal(form.summary(2,true),'2 oda seçili · kapasite ve özellikler hepsine uygulanacak');
    assert.equal(form.summary(0,true),'Oda seçilmedi');
});
test('sunucu görünümü aynı metinleri üretir',()=>{
    const fs=require('node:fs'), path=require('node:path');
    const view=fs.readFileSync(path.join(__dirname,'../../IVA.HotelManagement.Web/Views/Admin/RoomType/Edit.cshtml'),'utf8');
    assert.ok(view.includes('"Oda seçilmedi"'));
    assert.ok(view.includes('$"{selectedCount} oda seçili"'));
    assert.ok(view.includes('" · kapasite ve özellikler hepsine uygulanacak"'));
});
