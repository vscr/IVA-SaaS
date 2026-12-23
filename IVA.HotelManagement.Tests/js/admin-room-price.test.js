// Oda formu Fiyat bölümü (22.11.2026 fiyat sadeleştirme): tip değişince betiğin yazdığı salt okunur metin sunucu
// görünümüyle (_RoomPrice.cshtml, MoneyFormat.N2 tr-TR) aynı olmalı.
const test=require('node:test'), assert=require('node:assert/strict');
const fs=require('node:fs'), path=require('node:path');
const choice=require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-room-type-choice.js');
test('tutar tr-TR iki ondalıkla yazılır (MoneyFormat.N2 ile aynı)',()=>{
    assert.equal(choice.money(1500),'1.500,00');
    assert.equal(choice.money(45.5),'45,50');
    assert.equal(choice.money(0),'0,00');
});
test('salt okunur satır metinleri sunucu görünümüyle aynı',()=>{
    assert.equal(choice.priceText('PriceIncludesBreakfast',true),'Fiyata dahil');
    assert.equal(choice.priceText('PriceIncludesBreakfast',false),'Fiyata dahil değil');
    assert.equal(choice.priceText('BaseGuestCount',3),'3');
    assert.equal(choice.priceText('ExtraGuestPrice',120),'120,00');
    const view=fs.readFileSync(path.join(__dirname,'../../IVA.HotelManagement.Web/Views/Admin/RoomManagement/_RoomPrice.cshtml'),'utf8');
    assert.ok(view.includes('"Fiyata dahil" : "Fiyata dahil değil"'));
    for(const name of ['BasePrice','BaseGuestCount','ExtraGuestPrice','PriceIncludesBreakfast'])
        assert.ok(view.includes(`data-price-show="${name}"`),name);
    assert.ok(view.includes('href="/Admin/Prices#gecelik"'));
});
// 23.11.2026: düzenlemede fiyat tek satırdır; tip değişince betik sunucuyla aynı satırı yazar.
test('düzenlemedeki tek satır sunucu görünümüyle aynı',()=>{
    const v={BasePrice:2000,BaseGuestCount:2,ExtraGuestPrice:150};
    assert.equal(choice.viewLine('Bungalov',v),'Fiyatı: Bungalov tipi, 2.000,00 ₺/gece');
    assert.equal(choice.viewLine('',v),'Fiyatı: 2.000,00 ₺/gece · 2 kişi dahil · ek kişi 150,00 ₺');
    assert.equal(choice.viewLine('Bungalov',null),'');
    const view=fs.readFileSync(path.join(__dirname,'../../IVA.HotelManagement.Web/Views/Admin/RoomManagement/_RoomPrice.cshtml'),'utf8');
    assert.ok(view.includes('$"Fiyatı: {type.Name} tipi, {MoneyFormat.N2(Model.BasePrice)} ₺/gece"'));
    assert.ok(view.includes('$"Fiyatı: {MoneyFormat.N2(Model.BasePrice)} ₺/gece · {Model.BaseGuestCount} kişi dahil · ek kişi {MoneyFormat.N2(Model.ExtraGuestPrice)} ₺"'));
});
