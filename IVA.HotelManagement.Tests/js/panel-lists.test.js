
const test=require('node:test'), assert=require('node:assert/strict');
const lists=require('../../IVA.HotelManagement.Web/wwwroot/js/panel-lists.js');
test('dar tabloda ad ve seçilen metrik; masaüstünde tüm sütunlar',()=>{
    assert.deepEqual([0,1,2,3].filter(i=>lists.visibleColumn(i,2,true)),[0,2]);
    assert.deepEqual([0,1,2,3].filter(i=>lists.visibleColumn(i,2,false)),[0,1,2,3]);
});
test('menü kimliği aynı kayıt için kalıcı ve kayıt türüne göre ayrı',()=>{
    assert.equal(lists.menuId('es-12'),'list-menu-es-12');
    assert.notEqual(lists.menuId('es-12'),lists.menuId('rt-12'));
});
test('pasifleştirme mevcut forma gider, kilitli veya bulunamayan kaydı göndermez',()=>{
    let sent=0; const checkbox={checked:true,disabled:false,form:{requestSubmit(){sent++;}}};
    const doc={getElementById:id=>id==='act-a'?checkbox:null},button={dataset:{listToggle:'act-a'}};
    assert.equal(lists.toggleState(button,doc),true);assert.equal(checkbox.checked,false);assert.equal(sent,1);
    checkbox.disabled=true;assert.equal(lists.toggleState(button,doc),false);assert.equal(sent,1);
    button.dataset.listToggle='missing';assert.equal(lists.toggleState(button,doc),false);
});
test('mevcut menü ikinci kez sarılmaz ve yetkisiz boş hücreye menü eklenmez',()=>{
    assert.doesNotThrow(()=>lists.wrap({querySelector:()=>({})},null));
    assert.doesNotThrow(()=>lists.wrap({querySelector:()=>null,children:[]},null));
});
