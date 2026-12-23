// Tema kontrast hesabı (wwwroot/js/theme-contrast.js), C# ThemeContrast ile aynı sonucu verir.
// Çalıştırma (depo kökünden, xUnit takımından ayrı): node --test IVA.HotelManagement.Tests/js/theme-contrast.test.js
// dotnet test bu dosyayı çalıştırmaz; ThemeCatalogTests aynı örnek tablosunu C# tarafında denetler.
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const contrast = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'theme-contrast.js'));
const samples = require(path.join(__dirname, 'theme-contrast-samples.json'));

test('ortak örnek tablosu C# ile birebir', () => {
    assert.ok(samples.length >= 60);
    for (const s of samples) {
        assert.equal(Math.round(contrast.ratio(s.fg, s.bg) * 10000) / 10000, s.ratio, `${s.fg} / ${s.bg}`);
        assert.equal(contrast.inkFor(s.bg), s.inkOnBg, s.bg);
    }
});

test('sabitler ve uç değerler', () => {
    assert.equal(contrast.WHITE, '#FFFFFF');
    assert.equal(contrast.INK, '#141414');
    assert.equal(contrast.MINIMUM, 4.5);
    assert.equal(Math.round(contrast.ratio('#000000', '#FFFFFF') * 10000) / 10000, 21);
    assert.equal(contrast.ratio('#abc', '#AABBCC'), 1);
    assert.ok(Number.isNaN(contrast.luminance('red')));
    assert.equal(contrast.inkFor('#000000'), '#FFFFFF');
    assert.equal(contrast.inkFor('#D4956A'), '#141414');
});
