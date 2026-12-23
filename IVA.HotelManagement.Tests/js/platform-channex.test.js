"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const source = fs.readFileSync(path.join(__dirname, "../../IVA.HotelManagement.Web/wwwroot/js/platform-channex.js"), "utf8");
function element() {
    return { dataset: {}, listeners: {}, hidden: false, disabled: false, required: false, checked: false, value: "", children: [],
        addEventListener(name, fn) { this.listeners[name] = fn; },
        replaceChildren() { this.children = []; }, append(item) { this.children.push(item); },
        get childElementCount() { return this.children.length; } };
}
function page(response) {
    const items = Object.fromEntries(["channexForm","Environment","environmentConfirm","channexProperties","channexTest","PropertyId"].map(id => [id,element()]));
    const confirm = element(); items.environmentConfirm.querySelector = () => confirm;
    items.Environment.dataset.saved = "Staging"; items.Environment.value = "Staging";
    items.channexForm.dataset.testUrl = "/Platform/synthetic/Channex/Test";
    const notices = [], events = {};
    const document = { getElementById: id => items[id], createElement: element, addEventListener: (event,fn) => events[event] = fn };
    const context = { document, setTimeout: fn => fn(), FormData: class {constructor(form) {this.form=form;}}, window: {Toast: {show: n => notices.push(n)}},
        fetch: response || (async () => ({ok: true,json:async()=>({message:"Tamam",properties:[{id:"synthetic-property",title:"Sentetik otel"}]})})) };
    vm.runInNewContext(source,context);
    return {items,confirm,notices,events};
}
test("ortam değişiminde onay gerekir; kayıtlı ortamda gerekmez", () => {
    const p=page(); assert.equal(p.confirm.required,false);
    p.items.Environment.value="Production";p.items.Environment.listeners.change();
    assert.equal(p.confirm.required,true);assert.equal(p.items.environmentConfirm.hidden,false);
    p.confirm.checked=true;p.items.Environment.value="Staging";p.items.Environment.listeners.change();
    assert.equal(p.confirm.checked,false);assert.equal(p.confirm.required,false);
});
test("test sonucu otel seçer; anahtar forma geri yazılmaz", async () => {
    const p=page();await p.items.channexTest.listeners.click();
    assert.equal(p.notices[0].text,"Tamam");assert.equal(p.items.channexProperties.children.length,1);
    p.items.channexProperties.children[0].listeners.click();
    assert.equal(p.items.PropertyId.value,"synthetic-property");assert.equal(p.items.channexTest.disabled,false);
});
test("ağ hatası güvenli bildirim verir, düğme yeniden açılır", async () => {
    const p=page(async()=>{throw Error("secret must not leak");});await p.items.channexTest.listeners.click();
    assert.equal(p.notices[0].type,"error");assert.doesNotMatch(p.notices[0].text,/secret/);assert.equal(p.items.channexTest.disabled,false);
});
test("kısmi güncellemede yeni form bağlanır; aynı forma ikinci dinleyici kurulmaz", () => {
    const p=page();const first=p.items.channexTest.listeners.click;p.events["partial:updated"]();assert.equal(p.items.channexTest.listeners.click,first);
    p.items.channexForm=element();p.items.channexForm.dataset.testUrl="/new-test";p.events["partial:updated"]();
    assert.notEqual(p.items.channexTest.listeners.click,first);
});

test("destek araçlarında işlem onayı iptal edilince gönderilmez; diğer formlara dokunmaz", () => {
    const p=page();let prevented=false, asked=0;
    // The script reads the live window; supply confirmation through a second small context.
    const document={getElementById:()=>null,addEventListener:(name,fn)=>p.events[name]=fn};
    const window={confirm:()=>{asked++;return false;}};
    vm.runInNewContext(source,{document,window,setTimeout: fn => fn()});
    const button={disabled:false};
    const form={closest:()=>true,getAttribute:()=>"Silinsin mi?",querySelectorAll:()=>[button]};
    p.events.submit({target:form,preventDefault:()=>prevented=true});
    assert.equal(prevented,true);assert.equal(asked,1);
    p.events.submit({target:{closest:()=>false},preventDefault:()=>assert.fail()});
    p.events.submit({defaultPrevented:true,target:form,preventDefault:()=>assert.fail()});
    assert.equal(asked,1);
    window.confirm=()=>true;prevented=false;
    p.events.submit({target:form,preventDefault:()=>prevented=true});
    assert.equal(prevented,false);assert.equal(button.disabled,true);
});

test("kısmi değişimden sonra yeni destek formunun düğmesi kilitlenir; iptal edilen form kilitlenmez", () => {
    const p=page();
    for(let n=0;n<2;n++){
        const button={disabled:false},form={closest:()=>true,getAttribute:()=>null,querySelectorAll:()=>[button]};
        p.events.submit({target:form});
        assert.equal(button.disabled,true);
        button.disabled=false;p.events.submit({target:form,defaultPrevented:true});
        assert.equal(button.disabled,false);
    }
});
