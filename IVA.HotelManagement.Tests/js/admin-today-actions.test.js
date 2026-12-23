const test = require('node:test');
const assert = require('node:assert/strict');
const { returnUrl, createSubmit } = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-today-actions.js');
function form() {
    const buttons = [{disabled:false}];
    return {action:'/Admin/ReservationManagement/TodayCollect', inputs:{amountText:'125,50',method:'Cash',note:'koru'},buttons,
        querySelectorAll:()=>buttons, setAttribute(){},removeAttribute(){}};
}
test('returnUrl is local, includes tab/filter and reservation hash, invalid filter is normalized',()=>{
    assert.equal(returnUrl(123,'departures'),'/Admin/Dashboard?tab=today&f=departures#res-123');
    assert.equal(returnUrl(7,'late'),'/Admin/Dashboard?tab=today&f=overdue#res-7');
    assert.equal(returnUrl(9,'upcoming'),'/Admin/Dashboard?tab=today&f=upcoming#res-9');
    assert.equal(returnUrl(7,'https://outside.test'),'/Admin/Dashboard?tab=today&f=arrivals#res-7');
});
test('double tap and sequential replay of consumed form submit only once and refresh all lists',async()=>{
    let resolve, calls=0, refreshed=0;
    const gate=new Promise(r=>resolve=r);
    const submit=createSubmit({fetch:async()=>{calls++;await gate;return {ok:true,json:async()=>({success:true})};},
        data:f=>f.inputs,notice(){},error(){},refresh:async()=>refreshed++,updated:async()=>{}});
    const f=form(), first=submit(f);
    assert.equal(f.buttons[0].disabled,true);
    assert.equal(await submit(f),'busy');
    resolve();assert.equal(await first,'done');assert.equal(await submit(f),'busy');
    assert.equal(calls,1);assert.equal(refreshed,1);
});
test('validation and connection failures keep form values/context and unlock retry; errors use toast callback',async()=>{
    for(const mode of ['validation','network','forbidden']) {
        const errors=[];let refreshed=0;const f=form(), before=JSON.stringify(f.inputs);
        const submit=createSubmit({fetch:async()=>{if(mode==='network')throw Error('ağ');return {ok:mode!=='forbidden',
            json:async()=>({success:false,message:'Bakiye aşıldı'})};},
            data:x=>x.inputs,error:x=>errors.push(x),notice(){},refresh:async()=>refreshed++,updated:async()=>{}});
        assert.equal(await submit(f),'failed');assert.equal(JSON.stringify(f.inputs),before);
        assert.equal(f.buttons[0].disabled,false);assert.equal(refreshed,0);assert.equal(errors.length,1);
    }
});
const {setCollectMode,setMethod,isMenu,closeAndFocus}=require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-today-actions.js');
test('tam/kısmi seçimi girdiyi korur; tamamı sunucunun biçimlediği kalanı doldurur',()=>{
    const amount={value:'125,50'},fullCaption={hidden:false},partialCaption={hidden:true};
    const buttons=['full','partial'].map(mode=>({dataset:{collectMode:mode},setAttribute(k,v){this[k]=v;}}));
    const f={dataset:{remaining:'1.234,56'},querySelector:s=>s.includes('amountText')?amount:s.includes('full-caption')?fullCaption:partialCaption,querySelectorAll:()=>buttons};
    setCollectMode(f,'partial');assert.equal(amount.value,'125,50');assert.equal(partialCaption.hidden,false);assert.equal(buttons[1]['aria-pressed'],'true');
    setCollectMode(f,'full');assert.equal(amount.value,'1.234,56');assert.equal(fullCaption.hidden,false);assert.equal(buttons[0]['aria-pressed'],'true');
});
test('ödeme hapı mevcut formdaki yöntem alanını seçer',()=>{
    const select={value:'Cash'},buttons=['Cash','BankTransfer'].map(code=>({dataset:{collectMethod:code},setAttribute(k,v){this[k]=v;}}));
    setMethod({querySelector:()=>select,querySelectorAll:()=>buttons},'BankTransfer');
    assert.equal(select.value,'BankTransfer');assert.equal(buttons[1]['aria-pressed'],'true');
});
test('menü yalnız masaüstü ⋮ ile; kapatınca odak tetikleyiciye döner',()=>{
    assert.equal(isMenu('menu',true),true);assert.equal(isMenu('menu',false),false);assert.equal(isMenu('collect',true),false);
    let closed=false,focused=false;closeAndFocus(()=>closed=true,{isConnected:true,focus(){focused=true;}});
    assert.equal(closed,true);assert.equal(focused,true);
});
