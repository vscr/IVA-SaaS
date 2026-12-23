const test=require('node:test'), assert=require('node:assert/strict'),vm=require('node:vm'),fs=require('node:fs');
const source=fs.readFileSync(require.resolve('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-dashboard-approval.js'),'utf8');
function run(search,hash) {
    const changes=[], tabs=[{dataset:{hash:''}},{dataset:{hash:'takvim'}}];
    const panes=tabs.map(()=>({dataset:{},removeAttribute(){},setAttribute(){}}));
    tabs.forEach(t=>Object.assign(t,{classList:{toggle(){}},setAttribute(){},addEventListener(){}}));
    const pager={children:panes,scrollLeft:0,clientWidth:375,addEventListener(){},scrollTo(){}};
    const location={pathname:'/Admin/Dashboard',search,hash};
    const document={body:{classList:{toggle(){}}},getElementById:id=>id==='dashPager'?pager:null,
        querySelectorAll:()=>tabs,querySelector:()=>null,addEventListener(){}};
    const window={document,addEventListener(){},matchMedia:()=>({matches:true})};
    vm.runInNewContext(source,{window,document,location,history:{replaceState:(s,x,url)=>changes.push(url)},
        localStorage:{getItem:()=>null},URLSearchParams,setTimeout,clearTimeout});
    return {changes,tabs};
}
test('today initialization preserves returnUrl reservation hash for browser and K2',()=>{
    assert.deepEqual(run('?tab=today&f=arrivals','#res-123').changes,[]);
    assert.deepEqual(run('?tab=calendar','#res-123').changes,[]);
});
test('query selects calendar and old unknown hash normalizes to today',()=>{
    assert.equal(run('?tab=calendar','').tabs[1].tabIndex,0);
    assert.deepEqual(run('','#raporlar').changes,['/Admin/Dashboard']);
});
function folds(wide) {
    const summaryListeners=[],recent={open:false,dataset:{},querySelector:()=>({addEventListener:(name,fn)=>summaryListeners.push(fn)})};
    const docListeners={},storage=[];
    const doc={body:{classList:{toggle(){},contains:()=>false}},readyState:'complete',
        getElementById:id=>id==='dashRecent'?recent:null,querySelector:()=>null,querySelectorAll:()=>[],
        addEventListener:(name,fn)=>(docListeners[name]=docListeners[name]||[]).push(fn),dispatchEvent(){}};
    vm.runInNewContext(source,{document:doc,window:{matchMedia:()=>({matches:wide,addEventListener(){}}),IvaDashboard:{}},
        localStorage:{getItem:k=>{storage.push(k);return null;},setItem:k=>storage.push(k)},CustomEvent:function(){}});
    return {recent,summaryListeners,docListeners,storage};
}
test('B3: tutar gizleme yok; depolama okunmaz, belge tıklamasında gizleme dinleyicisi kalmaz',()=>{
    const r=folds(true);
    assert.deepEqual(r.storage,[]);
    assert.equal(r.docListeners.click,undefined);
    assert.doesNotMatch(source,/pms_dash_fin_shown|finToggle|fin-shown|fin-mask|fin-real/);
});
test('B3: Son rezervasyonlar masaüstünde açık ve kapanmaz, telefonda katlı başlar ve açılabilir',()=>{
    const desk=folds(true);
    assert.equal(desk.recent.open,true);
    let prevented=false;desk.summaryListeners[0]({preventDefault:()=>prevented=true});
    assert.equal(prevented,true);
    const phone=folds(false);
    assert.equal(phone.recent.open,false);
    prevented=false;phone.summaryListeners[0]({preventDefault:()=>prevented=true});
    assert.equal(prevented,false);
});
test('B3: tek sütun sırası, korunan kimlikler, gizleme ve ikinci yeni rezervasyon düğmesi yok; filtre f sorgusu korunur',()=>{
    const view=fs.readFileSync(require.resolve('../../IVA.HotelManagement.Web/Views/Admin/Dashboard/Index.cshtml'),'utf8');
    assert.match(view,/role="button" href="\/Admin\/Dashboard\?tab=today&f=@g.Key" aria-pressed=/);
    assert.doesNotMatch(view,/class="today-filters"/);
    assert.doesNotMatch(view,/fin-real|fin-mask|finToggle|Tutarları|Günün finansı|Odalar bu gece|today-aside|today-layout|today-new/);
    const at=id=>{const i=view.indexOf('id="'+id+'"');assert.ok(i>0,id);return i;};
    assert.ok(at('dashDaily')<at('todayFinance') && at('todayFinance')<at('todayRooms') && at('todayRooms')<at('dashRecent'),'sıra');
    assert.match(view,/>Kasa<\/h2>/);
    assert.match(view,/>Oda durumu<\/h2>/);
    assert.match(view,/Bu gece: @Model.OccupiedRooms dolu · @freeRooms boş · @Model.OverdueDepartures.Count çıkışı gecikti/);
    assert.match(view,/<details class="table-card today-panel today-recent" id="dashRecent">/);
    assert.match(view,/class="today-recent-row" href="@DetailUrl\(s.Id\)"/);
    assert.match(view,/Tüm rezervasyonlar/);
    assert.match(view,/<a class="today-cash-item" id="dashCash"/);
    for(const name of ['_TodayActions','_ReservationPreview','_GroupReservationPreview']) {
        const partial=fs.readFileSync(require.resolve('../../IVA.HotelManagement.Web/Views/Admin/Dashboard/'+name+'.cshtml'),'utf8');
        assert.doesNotMatch(partial,/fin-real|fin-mask|•••|Kalan tutar gizli/,name);
    }
    const css=fs.readFileSync(require.resolve('../../IVA.HotelManagement.Web/wwwroot/css/pages/admin-dashboard.css'),'utf8');
    assert.doesNotMatch(css,/fin-real|fin-mask|fin-shown|finToggle|today-aside|today-fold/);
    // B3 bölümleri yalnız panel değişkenleriyle renklenir: yeni sabit renk yok.
    const b3=css.slice(css.indexOf('/* B2 — approved Today layout'));
    assert.doesNotMatch(b3,/#[0-9a-fA-F]{3,8}\b|rgba?\(/);
});
