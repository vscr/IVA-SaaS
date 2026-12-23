"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const source = fs.readFileSync(path.join(__dirname, "../../IVA.HotelManagement.Web/wwwroot/js/keep-place.js"), "utf8");
const prefix = "iva:keep-place:";
function storage() { const values = new Map();return { values,getItem:k=>values.get(k)||null,setItem:(k,v)=>values.set(k,v),removeItem:k=>values.delete(k) }; }
function node(id,tag="DIV",open=false) {
    const classes=new Set(tag==="DIV"?["collapse"]:[]);
    if(open && tag==="DIV")classes.add("show");
    return { id,tagName:tag,open:tag==="DETAILS"&&open,parentElement:null,offsetTop:600,attributes:{},
        classList:{contains:k=>classes.has(k),add:k=>classes.add(k),remove:k=>classes.delete(k),
            toggle(k,on){if(on===undefined)on=!classes.has(k);on?classes.add(k):classes.delete(k);return on;}},
        matches(selector){return selector.includes("details")&&this.tagName==="DETAILS" || selector.includes(".collapse")&&classes.has("collapse");},
        getAttribute(k){return this.attributes[k]||null;},setAttribute(k,v){this.attributes[k]=v;}
    };
}
function page({ store=storage(), pathname="/Admin/Test", search="", hash="", time=1000000, nodes=[], y=0, legacyClearsHash=false, bars=[], innerHeight }={}) {
    const events={}, winEvents={}, frames=[], body=node("","BODY");
    const on=(bag,name,fn)=>(bag[name]??=[]).push(fn);
    const window={scrollX:0,scrollY:y,innerHeight,addEventListener:(name,fn)=>on(winEvents,name,fn),
        getComputedStyle:n=>({overflowY:n.overflowY||"visible",position:n.position||"static"}),requestAnimationFrame:fn=>frames.push(fn),scrollTo(pos){this.scrollX=pos.left;this.scrollY=pos.top;}};
    nodes.forEach(n=>{if(!n.parentElement)n.parentElement=body;n.scrollIntoView=()=>{window.scrollY=n.offsetTop;};
        if(n.height!==undefined)n.getBoundingClientRect=()=>({top:n.offsetTop-window.scrollY,height:n.height});});
    const document={readyState:legacyClearsHash?"loading":"complete",body,getElementById:id=>nodes.find(n=>n.id===id)||null,
        querySelectorAll:selector=>selector.startsWith(".admin-topbar")?bars:selector.startsWith("[data-bs-target]")?nodes.filter(n=>n.attributes["data-bs-target"]):nodes.filter(n=>n.id&&(selector==="[id]"||n.matches(selector))),
        addEventListener:(name,fn)=>on(events,name,fn)};
    const context={window,document,location:{pathname,search,hash},sessionStorage:store,
        history:{replaceState(state,title,url){context.location.hash=url.includes("#")?url.slice(url.indexOf("#")):"";}},
        Date:class extends Date{static now(){return time;}},setTimeout:fn=>{fn();return 1;},clearTimeout:()=>{}};
    const emit=(bag,name,event={})=>(bag[name]||[]).forEach(fn=>fn(event));
    vm.runInNewContext(source,context);
    if(legacyClearsHash){context.location.hash="";document.readyState="complete";emit(events,"DOMContentLoaded");}
    const flush=()=>{while(frames.length)frames.shift()();};flush();
    return {store,window,document,location:context.location,emit:(name,event)=>emit(events,name,event),win:(name,event)=>emit(winEvents,name,event),flush,nodes,body};
}
function saved(store,path,value) {store.setItem(prefix+path,JSON.stringify({at:1000000,x:0,y:420,sections:{},...value}));}
test("collapse ve details açılışları ile kaydırma aynı yol için geri gelir",()=>{
    const store=storage();const a=node("a"),b=node("b","DETAILS");const first=page({store,nodes:[a,b]});
    a.classList.add("show");b.open=true;first.window.scrollY=730;first.emit("toggle",{target:b});first.win("pagehide");
    const nextA=node("a"),nextB=node("b","DETAILS");const next=page({store,nodes:[nextA,nextB]});
    assert.equal(nextA.classList.contains("show"),true);assert.equal(nextB.open,true);assert.equal(next.window.scrollY,730);
    assert.equal(store.values.size,1);assert.ok(store.getItem(prefix+"/Admin/Test"));
});
test("30 dakikadan eski kayıt silinir ve uygulanmaz",()=>{
    const store=storage();saved(store,"/Admin/Test",{at:0,sections:{a:true}});
    const a=node("a");const p=page({store,nodes:[a],time:2000000});
    assert.equal(a.classList.contains("show"),false);assert.equal(p.window.scrollY,0);assert.equal(store.getItem(prefix+"/Admin/Test"),null);
});
test("hash kaydırmaya ve POST bölümüne üstün gelir; kapalı üst bölüm açılır",()=>{
    const store=storage();saved(store,"/Admin/Test",{});store.setItem(prefix+"submitted",JSON.stringify({at:1000000,path:"/Admin/Test",id:"other"}));
    const parent=node("parent","DETAILS"),target=node("hash-target","SPAN"),other=node("other","SECTION");
    target.parentElement=parent;target.offsetTop=950;other.offsetTop=100;
    const p=page({store,hash:"#hash-target",nodes:[parent,target,other]});
    assert.equal(parent.open,true);assert.equal(p.window.scrollY,950);assert.equal(store.getItem(prefix+"submitted"),null);
});
test("sunucunun show veya open açtığı bölüm kapatılmaz",()=>{
    const store=storage();saved(store,"/Admin/Test",{sections:{a:false,b:false}});
    const a=node("a","DIV",true),b=node("b","DETAILS",true);page({store,nodes:[a,b]});
    assert.equal(a.classList.contains("show"),true);assert.equal(b.open,true);
});
test("depolama okuma/yazma hataları sayfayı bozmaz",()=>{
    const store={getItem(){throw Error("disabled");},setItem(){throw Error("quota");},removeItem(){throw Error("disabled");}};
    assert.doesNotThrow(()=>{const p=page({store,nodes:[node("a")]});p.win("pagehide");p.win("scroll");});
});
test("POST sonrası aynı yol en yakın bölüme döner; farklı yol kendi kaydırmasına döner",()=>{
    const store=storage();const section=node("settings","SECTION"),form=node("","FORM"),button=node("","BUTTON");
    form.method="post";form.parentElement=section;button.parentElement=form;
    const first=page({store,nodes:[section,form,button],y:100});first.emit("submit",{target:form,submitter:button});
    const nextSection=node("settings","SECTION");nextSection.offsetTop=800;
    const next=page({store,nodes:[nextSection]});assert.equal(next.window.scrollY,800);
    first.emit("submit",{target:form,submitter:button});saved(store,"/Admin/Other",{y:250});
    const other=page({store,pathname:"/Admin/Other"});assert.equal(other.window.scrollY,250);assert.equal(store.getItem(prefix+"submitted"),null);
});
test("kısmi kayıt sonrası yeni details açık kalır ve kaydedilen bölüme kayar",()=>{
    const store=storage(), section=node("section","SECTION"),details=node("details","DETAILS",true),form=node("","FORM");
    form.method="post";form.parentElement=details;details.parentElement=section;
    const p=page({store,nodes:[section,details,form]});p.emit("submit",{target:form});details.open=false;
    p.emit("partial:updated");p.flush();assert.equal(details.open,true);assert.equal(p.window.scrollY,details.offsetTop);
});
test("bozuk kayıt ve bulunmayan hash güvenli; form alanları kaydedilmez",()=>{
    const store=storage();store.setItem(prefix+"/Admin/Test","broken");const p=page({store,hash:"#missing",nodes:[node("a")]});
    p.win("pagehide");const value=JSON.parse(store.getItem(prefix+"/Admin/Test"));assert.deepEqual(Object.keys(value).sort(),["at","scrollers","sections","x","y"]);
});


test("Dashboard iç kaydırması sorgu değişse de aynı yolda geri gelir",()=>{
    const store=storage(),pane=node("pane-today","SECTION");
    Object.assign(pane,{clientHeight:400,scrollHeight:1400,scrollTop:380,scrollLeft:0,overflowY:"auto"});
    const first=page({store,pathname:"/Admin/Dashboard",search:"?tab=today&f=arrivals",nodes:[pane]});
    first.emit("scroll",{target:pane});first.win("pagehide");
    const nextPane=node("pane-today","SECTION");
    Object.assign(nextPane,{clientHeight:400,scrollHeight:1400,scrollTop:0,scrollLeft:0,overflowY:"auto"});
    page({store,pathname:"/Admin/Dashboard",search:"?tab=today&f=inhouse",nodes:[nextPane]});
    assert.equal(nextPane.scrollTop,380);
    assert.deepEqual([...store.values.keys()],[prefix+"/Admin/Dashboard"]);
});
test("B1 rezervasyon hash'i iç kaydırmaya ve POST hedefine önceliklidir",()=>{
    const store=storage();saved(store,"/Admin/Dashboard",{scrollers:{"pane-today":{x:0,y:900}}});
    store.setItem(prefix+"submitted",JSON.stringify({at:1000000,path:"/Admin/Dashboard",id:"finance"}));
    const pane=node("pane-today","SECTION"),res=node("res-123","LI"),finance=node("finance","DETAILS");
    Object.assign(pane,{clientHeight:400,scrollHeight:1400,scrollTop:0,scrollLeft:0,overflowY:"auto"});
    res.parentElement=pane;res.offsetTop=550;
    const p=page({store,pathname:"/Admin/Dashboard",hash:"#res-123",nodes:[pane,res,finance]});
    assert.equal(pane.scrollTop,0);assert.equal(p.window.scrollY,550);assert.equal(finance.open,false);
});
test("sayfa içi yeni hash kapalı üst bölümü açar ve kullanıcı hareketinden sonra da hedefe gider",()=>{
    const parent=node("terms","DETAILS"),res=node("res-7","LI");res.parentElement=parent;
    const p=page({nodes:[parent,res]});p.win("pointerdown");p.location.hash="#res-7";p.win("hashchange");p.flush();
    assert.equal(parent.open,true);assert.equal(p.window.scrollY,res.offsetTop);
});


test("erken alınan hash eski Dashboard sekme betiği adresi temizlese de korunur",()=>{
    const store=storage();saved(store,"/Admin/Dashboard",{y:20});
    const target=node("dashRecent","DETAILS");target.offsetTop=800;
    const p=page({store,pathname:"/Admin/Dashboard",hash:"#dashRecent",nodes:[target],legacyClearsHash:true});
    assert.equal(p.location.hash,"#dashRecent");assert.equal(target.open,true);assert.equal(p.window.scrollY,800);
});

test("POST formu yapışkan üst çubuğun altında görünür kalır",()=>{
    const store=storage();store.setItem(prefix+"submitted",JSON.stringify({at:1000000,path:"/Admin/Test",id:"payment"}));
    const target=node("payment","FORM");
    target.getBoundingClientRect=()=>({top:0});
    const bar={position:"sticky",getBoundingClientRect:()=>({height:64,top:0,bottom:64})};
    const p=page({store,nodes:[target],bars:[bar]});
    assert.equal(p.window.scrollY,528);
});

function postForm(parent) {
    const form=node("","FORM"),button=node("","BUTTON");form.method="post";form.parentElement=parent;button.parentElement=form;return {form,button};
}
test("kimliksiz form sayfa kabına (#adminContent) çapalanmaz; POST sonrası kaydırma yeri geri gelir",()=>{
    const store=storage(),shell=node("adminContent","MAIN");shell.offsetTop=0;const {form,button}=postForm(shell);
    const first=page({store,nodes:[shell,form,button],y:640,innerHeight:900});first.emit("submit",{target:form,submitter:button});
    assert.equal(store.getItem(prefix+"submitted"),null);
    const next=page({store,nodes:[node("adminContent","MAIN")],innerHeight:900});
    assert.equal(next.window.scrollY,640);
});
test("platform #main kabı ve eski kayıttaki kap çapası da kaydırma yerine döner",()=>{
    const store=storage(),shell=node("main","MAIN");shell.offsetTop=0;const {form,button}=postForm(shell);
    const first=page({store,pathname:"/Platform/Releases",nodes:[shell,form,button],y:510});first.emit("submit",{target:form,submitter:button});
    assert.equal(store.getItem(prefix+"submitted"),null);
    store.setItem(prefix+"submitted",JSON.stringify({at:1000000,path:"/Platform/Releases",id:"main"}));
    const nextShell=node("main","MAIN");nextShell.offsetTop=0;
    const next=page({store,pathname:"/Platform/Releases",nodes:[nextShell]});
    assert.equal(next.window.scrollY,510);assert.equal(store.getItem(prefix+"submitted"),null);
});
test("ekrandan yüksek kimlikli ata çapa olmaz; kaydırma yeri korunur",()=>{
    const store=storage(),big=node("staff","SECTION");Object.assign(big,{offsetTop:200,height:2400});const {form,button}=postForm(big);
    const first=page({store,nodes:[big,form,button],y:1300,innerHeight:900});first.emit("submit",{target:form,submitter:button});
    assert.equal(store.getItem(prefix+"submitted"),null);
    const nextBig=node("staff","SECTION");Object.assign(nextBig,{offsetTop:200,height:2400});
    const next=page({store,nodes:[nextBig],innerHeight:900});assert.equal(next.window.scrollY,1300);
});
test("normal kimlikli ata çapadır ve ekrandaki yerinde (aynı üst uzaklık) geri gelir",()=>{
    const store=storage(),card=node("type-card","SECTION");Object.assign(card,{offsetTop:800,height:300});const {form,button}=postForm(card);
    const first=page({store,nodes:[card,form,button],y:600,innerHeight:900});first.emit("submit",{target:form,submitter:button});
    const record=JSON.parse(store.getItem(prefix+"submitted"));assert.equal(record.id,"type-card");assert.equal(record.top,200);
    const nextCard=node("type-card","SECTION");Object.assign(nextCard,{offsetTop:1000,height:300});
    const next=page({store,nodes:[nextCard],innerHeight:900});
    assert.equal(next.window.scrollY,800);assert.equal(nextCard.offsetTop-next.window.scrollY,200);
});
test("kısmi kayıtta sayfa kabı çapası kaydırmayı değiştirmez",()=>{
    const store=storage(),shell=node("adminContent","MAIN");shell.offsetTop=0;const {form}=postForm(shell);
    const p=page({store,nodes:[shell,form],y:700,innerHeight:900});p.emit("submit",{target:form});
    store.setItem(prefix+"submitted",JSON.stringify({at:1000000,path:"/Admin/Test",id:"adminContent"}));
    p.emit("partial:updated");p.flush();assert.equal(p.window.scrollY,700);assert.equal(store.getItem(prefix+"submitted"),null);
});
