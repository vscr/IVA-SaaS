// Oda Çevirileri — /Admin/RoomTranslation
// 16.11.2026 kullanışlı tasarım: tek oda düzenleyicisi (solda Türkçe kaynak, sağda çeviri), dil sekmeleri,
// "EN 3/4" tamamlanma rozetleri, arama + "yalnızca eksik çeviriler", oda başına Kaydet / Vazgeç,
// kaydedilmemiş değişiklikte çıkış uyarısı ve Ctrl+S.
//
// ⚠️ Oda/dil değiştirme ve filtre yalnızca GÖRÜNÜMÜ etkiler — hiçbir alan DOM'dan çıkarılmaz; başka odada
// yazılmış ama kaydedilmemiş metin yerinde kalır. Kayıt ucu değişmedi: /Admin/RoomTranslation/Save, dil başına
// bir istek, dört alanın tamamı gönderilir (boş alan sunucuda boş kaydedilir).
// Saf yardımcılar window.RoomTranslations altında (node testi DOM olmadan yükler).
(function () {
    'use strict';

    // fields: [{ counted: bool, value: string }]
    function progress(fields) {
        var counted = (fields || []).filter(function (f) { return f.counted; });
        return {
            done: counted.filter(function (f) { return String(f.value || '').trim() !== ''; }).length,
            total: counted.length
        };
    }

    function level(p) {
        if (p.done >= p.total) return 'full';
        return p.done === 0 ? 'empty' : 'partial';
    }

    function payload(roomId, langCode, values) {
        return {
            roomId: Number(roomId),
            langCode: langCode,
            name: values.name || '',
            description: values.desc || '',
            bedLayout: values.bed || '',
            viewDescription: values.view || ''
        };
    }

    function statusText(dirtyLangs) {
        if (!dirtyLangs || dirtyLangs.length === 0) return 'Değişiklik yok.';
        return 'Kaydedilmemiş değişiklik: ' + dirtyLangs.map(function (c) { return String(c).toUpperCase(); }).join(', ');
    }

    // item: { search: string, missing: bool }
    function matches(item, term, missingOnly) {
        var t = String(term || '').trim().toLowerCase();
        if (t && String(item.search || '').indexOf(t) === -1) return false;
        return !missingOnly || !!item.missing;
    }

    window.RoomTranslations = {
        progress: progress,
        level: level,
        payload: payload,
        statusText: statusText,
        matches: matches
    };

    if (typeof document === 'undefined') return;

    document.addEventListener('DOMContentLoaded', function () {
        var app = document.querySelector('[data-rt-app]');
        if (!app) return;
        document.documentElement.classList.add('rt-js');

        var canEdit = app.dataset.canEdit === '1';
        var languages = (app.dataset.languages || '').split(',').filter(Boolean);
        var token = document.querySelector('input[name="__RequestVerificationToken"]')?.value;
        var editors = Array.prototype.slice.call(app.querySelectorAll('[data-editor]'));
        var roomIds = editors.map(function (e) { return e.dataset.editor; });
        var listItems = Array.prototype.slice.call(app.querySelectorAll('[data-room-item]'));
        var select = document.getElementById('rtRoomSelect');
        var search = document.getElementById('rtSearch');
        var onlyMissing = document.getElementById('rtOnlyMissing');
        var emptyBox = document.getElementById('rtEmpty');
        var currentRoom = null;
        var currentLang = languages[0] || null;
        var saving = false;

        function editorOf(roomId) { return app.querySelector('[data-editor="' + roomId + '"]'); }
        function inputsOf(roomId, lang) {
            var sel = '.rt-input[data-room="' + roomId + '"]' + (lang ? '[data-lang="' + lang + '"]' : '');
            return Array.prototype.slice.call(app.querySelectorAll(sel));
        }
        function isDirty(input) { return input.value !== (input.dataset.original || ''); }
        function dirtyLangs(roomId) {
            return languages.filter(function (lang) { return inputsOf(roomId, lang).some(isDirty); });
        }
        function anyDirty() { return roomIds.some(function (id) { return dirtyLangs(id).length > 0; }); }
        function progressOf(roomId, lang, useOriginal) {
            return progress(inputsOf(roomId, lang).map(function (i) {
                return { counted: i.dataset.counted === '1', value: useOriginal ? i.dataset.original : i.value };
            }));
        }

        function paintChip(chip, p, withCode) {
            if (!chip) return;
            chip.classList.remove('is-full', 'is-partial', 'is-empty');
            chip.classList.add('is-' + level(p));
            var b = chip.querySelector('b');
            if (b) b.textContent = p.done + '/' + p.total;
            else chip.textContent = (withCode ? withCode + ' ' : '') + p.done + '/' + p.total;
        }

        // Rozetler canlı (yazılan değer), "eksik" filtresi ve "oda hazır" sayısı kayıtlı değere göre.
        function refreshRoom(roomId) {
            var editor = editorOf(roomId);
            var dirty = dirtyLangs(roomId);
            languages.forEach(function (lang) {
                var live = progressOf(roomId, lang, false);
                paintChip(app.querySelector('[data-chip-room="' + roomId + '"][data-chip-lang="' + lang + '"]'), live);
                paintChip(editor && editor.querySelector('[data-tab-chip="' + lang + '"]'), live);
                var dot = editor && editor.querySelector('[data-lang-dirty="' + lang + '"]');
                if (dot) dot.hidden = dirty.indexOf(lang) === -1;
            });
            inputsOf(roomId).forEach(function (i) { i.classList.toggle('is-dirty', isDirty(i)); });

            var li = app.querySelector('[data-room-item="' + roomId + '"]');
            if (li) {
                var roomDot = li.querySelector('[data-room-dirty]');
                if (roomDot) roomDot.hidden = dirty.length === 0;
                li.dataset.missing = languages.some(function (lang) { return level(progressOf(roomId, lang, true)) !== 'full'; }) ? '1' : '0';
            }
            var option = select && select.querySelector('option[value="' + roomId + '"]');
            if (option) {
                if (!option.dataset.base) option.dataset.base = option.textContent;
                option.textContent = option.dataset.base + (dirty.length ? ' ●' : '');
            }

            var bar = editor && editor.querySelector('[data-savebar]');
            if (bar) {
                var status = bar.querySelector('[data-save-status]');
                bar.classList.toggle('is-dirty', dirty.length > 0);
                if (status && !status.dataset.sticky) {
                    status.textContent = statusText(dirty);
                    status.classList.remove('is-ok', 'is-error');
                }
                bar.querySelector('[data-save]').disabled = saving || dirty.length === 0;
                bar.querySelector('[data-revert]').disabled = saving || dirty.length === 0;
            }
        }

        function refreshSummary() {
            languages.forEach(function (lang) {
                var ready = roomIds.filter(function (id) { return level(progressOf(id, lang, true)) === 'full'; }).length;
                var item = app.querySelector('[data-summary-lang="' + lang + '"]');
                if (!item) return;
                item.querySelector('[data-summary-count]').textContent = ready;
                item.classList.toggle('is-full', ready === roomIds.length);
            });
        }

        // ===== SEÇİM =====
        function showLang(lang) {
            if (!lang) return;
            currentLang = lang;
            var editor = editorOf(currentRoom);
            if (!editor) return;
            editor.querySelectorAll('[data-lang-tab]').forEach(function (tab) {
                var on = tab.dataset.langTab === lang;
                tab.classList.toggle('is-active', on);
                tab.setAttribute('aria-selected', on ? 'true' : 'false');
            });
            editor.querySelectorAll('[data-pane]').forEach(function (pane) {
                pane.classList.toggle('is-active', pane.dataset.pane === lang);
            });
        }

        function showRoom(roomId, focus) {
            if (roomIds.indexOf(String(roomId)) === -1) return;
            currentRoom = String(roomId);
            editors.forEach(function (e) { e.classList.toggle('is-active', e.dataset.editor === currentRoom); });
            listItems.forEach(function (li) {
                var on = li.dataset.roomItem === currentRoom;
                li.classList.toggle('is-active', on);
                var btn = li.querySelector('button');
                if (btn) btn.setAttribute('aria-current', on ? 'true' : 'false');
            });
            if (select) select.value = currentRoom;
            showLang(currentLang);
            try { history.replaceState(null, '', '#oda-' + currentRoom); } catch (e) { /* önizleme */ }
            if (focus) {
                var first = editorOf(currentRoom).querySelector('[data-pane].is-active .rt-input');
                if (first) first.focus({ preventScroll: true });
            }
        }

        app.addEventListener('click', function (e) {
            var open = e.target.closest('[data-room-open]');
            if (open) { showRoom(open.dataset.roomOpen); return; }
            var tab = e.target.closest('[data-lang-tab]');
            if (tab) { showLang(tab.dataset.langTab); return; }
            var step = e.target.closest('[data-room-step]');
            if (step) {
                var visible = listItems.filter(function (li) { return !li.classList.contains('is-hidden'); })
                    .map(function (li) { return li.dataset.roomItem; });
                if (visible.length === 0) visible = roomIds;
                var at = visible.indexOf(currentRoom);
                var next = visible[(at + Number(step.dataset.roomStep) + visible.length) % visible.length];
                showRoom(next);
                return;
            }
            var copy = e.target.closest('[data-copy-to]');
            if (copy) {
                var target = document.getElementById(copy.dataset.copyTo);
                var source = app.querySelector('[data-source-for="' + copy.dataset.copyTo + '"]');
                if (target && source && !target.readOnly) {
                    target.value = source.textContent.trim().slice(0, Number(target.maxLength) > 0 ? target.maxLength : undefined);
                    target.dispatchEvent(new Event('input', { bubbles: true }));
                    target.focus();
                }
                return;
            }
            if (e.target.closest('[data-save]')) { saveRoom(currentRoom); return; }
            if (e.target.closest('[data-revert]')) {
                inputsOf(currentRoom).forEach(function (i) { i.value = i.dataset.original || ''; });
                refreshRoom(currentRoom);
            }
        });

        if (select) select.addEventListener('change', function () { showRoom(select.value); });

        app.addEventListener('input', function (e) {
            var input = e.target.closest('.rt-input');
            if (!input) return;
            var status = editorOf(input.dataset.room)?.querySelector('[data-save-status]');
            if (status) delete status.dataset.sticky;
            refreshRoom(input.dataset.room);
        });

        // ===== KAYDET =====
        function setStatus(roomId, text, kind) {
            var status = editorOf(roomId)?.querySelector('[data-save-status]');
            if (!status) return;
            status.textContent = text;
            status.classList.remove('is-ok', 'is-error');
            if (kind) status.classList.add(kind);
            status.dataset.sticky = '1';
        }

        function postLang(roomId, lang) {
            var values = {};
            inputsOf(roomId, lang).forEach(function (i) { values[i.dataset.field] = i.value; });
            return fetch('/Admin/RoomTranslation/Save', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token },
                body: JSON.stringify(payload(roomId, lang, values))
            })
                .then(function (r) {
                    if (!r.ok) throw new Error(r.status === 403 ? 'Bu işlem için yetkiniz yok.' : 'Sunucu hatası (' + r.status + ').');
                    return r.json();
                })
                .then(function (data) {
                    if (!data || !data.success) throw new Error((data && data.error) || 'Bilinmeyen hata.');
                    inputsOf(roomId, lang).forEach(function (i) {
                        if (i.value === values[i.dataset.field]) i.dataset.original = i.value;
                    });
                });
        }

        function saveRoom(roomId) {
            if (!canEdit || saving || !roomId) return;
            var langs = dirtyLangs(roomId);
            if (langs.length === 0) return;
            saving = true;
            setStatus(roomId, 'Kaydediliyor…');
            refreshRoom(roomId);
            var failures = [];
            langs.reduce(function (chain, lang) {
                return chain.then(function () {
                    return postLang(roomId, lang).catch(function (err) {
                        failures.push(lang.toUpperCase() + ': ' + (err && err.message ? err.message : 'bağlantı hatası.'));
                    });
                });
            }, Promise.resolve()).then(function () {
                saving = false;
                if (failures.length) {
                    setStatus(roomId, 'Kaydedilemedi — ' + failures.join(' '), 'is-error');
                    if (window.PanelDialog) PanelDialog.toast('Kaydedilemedi: ' + failures.join(' '), { type: 'danger' });
                } else {
                    setStatus(roomId, 'Kaydedildi.', 'is-ok');
                }
                refreshRoom(roomId);
                refreshSummary();
                applyFilters();
            });
        }

        document.addEventListener('keydown', function (e) {
            if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S')) {
                e.preventDefault();
                saveRoom(currentRoom);
            }
        });

        window.addEventListener('beforeunload', function (e) {
            if (!anyDirty()) return;
            e.preventDefault();
            e.returnValue = '';
        });

        // ===== FİLTRELER =====
        function applyFilters() {
            var term = search ? search.value : '';
            var missingOnly = !!(onlyMissing && onlyMissing.checked);
            var shown = 0;
            listItems.forEach(function (li) {
                var ok = matches({ search: li.dataset.search, missing: li.dataset.missing === '1' }, term, missingOnly);
                li.classList.toggle('is-hidden', !ok);
                var option = select && select.querySelector('option[value="' + li.dataset.roomItem + '"]');
                if (option) option.hidden = !ok && li.dataset.roomItem !== currentRoom;
                if (ok) shown++;
            });
            if (emptyBox) emptyBox.hidden = shown !== 0;
        }

        if (search) search.addEventListener('input', applyFilters);
        if (onlyMissing) onlyMissing.addEventListener('change', function () {
            applyFilters();
            // Eksik filtresi açılınca seçili oda tamamsa ilk eksik odaya geç.
            var active = app.querySelector('[data-room-item="' + currentRoom + '"]');
            if (onlyMissing.checked && active && active.classList.contains('is-hidden')) {
                var first = listItems.find(function (li) { return !li.classList.contains('is-hidden'); });
                if (first) showRoom(first.dataset.roomItem);
            }
        });

        var fromHash = (location.hash.match(/^#oda-(\d+)$/) || [])[1];
        showRoom(fromHash && roomIds.indexOf(fromHash) !== -1 ? fromHash : roomIds[0]);
        roomIds.forEach(refreshRoom);
        applyFilters();
    });
})();
