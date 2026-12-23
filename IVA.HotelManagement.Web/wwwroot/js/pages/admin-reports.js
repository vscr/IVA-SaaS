// ===== Hotel Management — Admin/Reports/Index sayfa scripti =====
// 16.11.2026 modern tasarım: grafikler panel renk değişkenlerinden boyanır, veri yoksa "veri yok" kutusu çıkar,
// yıl/oda seçimi değişince form kendiliğinden gönderilir.
// Saf yardımcılar window.AdminReports altında (node testi DOM olmadan yükler).
(function () {
    'use strict';

    function capitalize(text) {
        var s = String(text || '');
        return s ? s.charAt(0).toLocaleUpperCase('tr-TR') + s.slice(1) : s;
    }

    // Ay seçiliyse "Oca", tüm yıllarda yıl adı aynen.
    function periodLabel(name, isYearSelected) {
        return isYearSelected ? capitalize(name).slice(0, 3) : String(name || '');
    }

    function formatMoney(value) {
        return '₺' + Number(value || 0).toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    // Eksen etiketleri: ₺12 B, ₺1,2 Mn
    function formatMoneyShort(value) {
        var n = Number(value || 0);
        if (Math.abs(n) < 1000) return '₺' + n.toLocaleString('tr-TR');
        return '₺' + new Intl.NumberFormat('tr-TR', { notation: 'compact', maximumFractionDigits: 1 }).format(n);
    }

    // Grafikte gösterilecek bir değer var mı (hepsi 0 ise "veri yok").
    function hasValues(rows, keys) {
        return (rows || []).some(function (row) {
            return keys.some(function (k) { return Number(row && row[k]) !== 0 && !isNaN(Number(row && row[k])); });
        });
    }

    function financeShown(storage) {
        try { return storage.getItem('pms_dash_fin_shown') === '1'; } catch (_) { return false; }
    }
    window.AdminReports = {
        financeShown: financeShown,
        capitalize: capitalize,
        periodLabel: periodLabel,
        formatMoney: formatMoney,
        formatMoneyShort: formatMoneyShort,
        hasValues: hasValues
    };

    if (typeof document === 'undefined') return;

    document.documentElement.classList.add('rp-js');
    var report = document.querySelector('[data-report-config]');
    function applyPrivacy() {
        if (!report) return;
        var shown = false; try { shown = financeShown(window.localStorage); } catch (_) {}
        report.classList.toggle('rp-finance-shown', shown);
        report.querySelectorAll('.rp-money-value, .rp-chart-financial').forEach(function (node) { node.setAttribute('aria-hidden', String(!shown)); });
        report.querySelectorAll('.rp-money-mask').forEach(function (node) { node.setAttribute('aria-hidden', String(shown)); });
        var button = report.querySelector('[data-report-privacy]');
        if (button) { button.textContent = shown ? 'Tutarları gizle' : 'Tutarları göster'; button.setAttribute('aria-pressed', String(shown)); }
    }
    applyPrivacy();
    report?.querySelector('[data-report-privacy]')?.addEventListener('click', function () {
        try { window.localStorage.setItem('pms_dash_fin_shown', financeShown(window.localStorage) ? '0' : '1'); } catch (_) {}
        applyPrivacy();
    });
    window.addEventListener('storage', applyPrivacy);

    // ----- Dönem seçimi: değişince gönder -----
    document.querySelectorAll('[data-rp-autosubmit]').forEach(function (select) {
        select.addEventListener('change', function () {
            if (select.form) select.form.submit();
        });
    });

    if (typeof Chart === 'undefined') return;

    var cfg = {};
    try { cfg = JSON.parse(report?.dataset.reportConfig || '{}'); } catch (_) {}
    var monthlyData = cfg.monthlyData || [];
    var occupancyData = cfg.occupancyData || [];
    var sourceData = cfg.sourceData || [];
    var expenseCategoryData = cfg.expenseCategoryData || [];
    var isYearSelected = !!cfg.isYearSelected;

    var css = getComputedStyle(document.documentElement);
    function token(name, fallback) {
        var v = css.getPropertyValue(name).trim();
        return v || fallback;
    }

    var colors = {
        primary: token('--admin-primary', '#1B2A4A'),
        accent: token('--admin-accent', '#C9A96E'),
        danger: token('--admin-danger', '#c62828'),
        info: token('--admin-info', '#1d5fbf'),
        success: token('--admin-success', '#1e7a46'),
        text: token('--admin-text-light', '#566174'),
        grid: token('--admin-border', '#e3e8ef'),
        surface: token('--admin-white', '#ffffff'),
        series: [
            token('--admin-primary', '#1B2A4A'), token('--admin-accent', '#C9A96E'), token('--admin-group-1', '#2f6fd6'),
            token('--admin-group-2', '#0f8a7a'), token('--admin-group-3', '#7b4cc2'), token('--admin-group-4', '#b7791f'),
            token('--admin-group-5', '#c2417a'), token('--admin-group-6', '#2a8bb5'), token('--admin-neutral', '#566174')
        ]
    };

    Chart.defaults.font.family = token('--font-body', 'Inter, sans-serif');
    Chart.defaults.color = colors.text;

    function seriesColor(i) { return colors.series[i % colors.series.length]; }

    function showEmpty(canvas, text) {
        var box = document.createElement('div');
        box.className = 'rp-chart-empty';
        box.textContent = text || 'Bu dönemde veri yok.';
        canvas.style.display = 'none';
        canvas.parentNode.appendChild(box);
    }

    var monthlyCanvas = document.getElementById('monthlyChart');
    if (monthlyCanvas) {
        if (!hasValues(monthlyData, ['revenue', 'paidAmount', 'expense'])) {
            showEmpty(monthlyCanvas);
        } else {
            new Chart(monthlyCanvas, {
                type: 'bar',
                data: {
                    labels: monthlyData.map(function (item) { return periodLabel(item.monthName, isYearSelected); }),
                    datasets: [
                        { label: 'Gelir', data: monthlyData.map(function (i) { return i.revenue; }), backgroundColor: colors.primary, borderRadius: 4, maxBarThickness: 18, order: 2 },
                        { label: 'Tahsilat', data: monthlyData.map(function (i) { return i.paidAmount || 0; }), backgroundColor: colors.accent, borderRadius: 4, maxBarThickness: 18, order: 3 },
                        { label: 'Gider', data: monthlyData.map(function (i) { return i.expense; }), backgroundColor: colors.danger, borderRadius: 4, maxBarThickness: 18, order: 4 },
                        {
                            label: 'Tahsilat − Gider', data: monthlyData.map(function (i) { return i.net; }), type: 'line',
                            borderColor: colors.info, backgroundColor: colors.info, borderWidth: 2, pointRadius: 3, tension: 0.3, order: 1
                        }
                    ]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    interaction: { mode: 'index', intersect: false },
                    plugins: {
                        legend: { position: 'top', align: 'start', labels: { boxWidth: 10, boxHeight: 10, usePointStyle: true, font: { size: 11 } } },
                        tooltip: { callbacks: { label: function (ctx) { return ctx.dataset.label + ': ' + formatMoney(ctx.raw); } } }
                    },
                    scales: {
                        y: { beginAtZero: true, ticks: { callback: formatMoneyShort, font: { size: 10 } }, grid: { color: colors.grid }, border: { display: false } },
                        x: { ticks: { font: { size: 11 } }, grid: { display: false } }
                    }
                }
            });
        }
    }

    var occupancyCanvas = document.getElementById('occupancyChart');
    if (occupancyCanvas && occupancyData.length > 0) {
        new Chart(occupancyCanvas, {
            type: 'bar',
            data: {
                labels: occupancyData.map(function (i) { return capitalize(i.monthName).slice(0, 3); }),
                datasets: [{
                    label: 'Doluluk %',
                    data: occupancyData.map(function (i) { return i.rate; }),
                    backgroundColor: occupancyData.map(function (i) { return i.rate > 60 ? colors.primary : i.rate > 30 ? colors.accent : colors.danger; }),
                    borderRadius: 4,
                    maxBarThickness: 22
                }]
            },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                plugins: {
                    legend: { display: false },
                    tooltip: { callbacks: { label: function (ctx) { return 'Doluluk: %' + ctx.raw; } } }
                },
                scales: {
                    y: { beginAtZero: true, max: 100, ticks: { callback: function (v) { return '%' + v; }, font: { size: 10 } }, grid: { color: colors.grid }, border: { display: false } },
                    x: { ticks: { font: { size: 10 } }, grid: { display: false } }
                }
            }
        });
    }

    function doughnut(canvas, rows, labelKey, valueKey, money) {
        if (!canvas) return;
        if (!hasValues(rows, [valueKey])) { showEmpty(canvas); return; }
        new Chart(canvas, {
            type: 'doughnut',
            data: {
                labels: rows.map(function (r) { return r[labelKey]; }),
                datasets: [{
                    data: rows.map(function (r) { return r[valueKey]; }),
                    backgroundColor: rows.map(function (_, i) { return seriesColor(i); }),
                    borderWidth: 2,
                    borderColor: colors.surface
                }]
            },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                cutout: '62%',
                plugins: {
                    legend: { position: 'bottom', labels: { boxWidth: 10, boxHeight: 10, usePointStyle: true, padding: 10, font: { size: 11 } } },
                    tooltip: { callbacks: { label: function (ctx) { return ctx.label + ': ' + (money ? formatMoney(ctx.raw) : ctx.raw); } } }
                }
            }
        });
    }

    doughnut(document.getElementById('sourceChart'), sourceData, 'source', 'count', false);
    doughnut(document.getElementById('expenseCatChart'), expenseCategoryData, 'category', 'amount', true);
})();
