(function (root, factory) {
    'use strict';
    if (typeof module === 'object' && module.exports) module.exports = factory();
    else root.MoneyFormat = factory();
})(typeof window !== 'undefined' ? window : globalThis, function () {
    'use strict';
    function display(value) {
        var amount = Number(value) || 0;
        return amount.toLocaleString('tr-TR', {
            minimumFractionDigits: Number.isInteger(amount) ? 0 : 2,
            maximumFractionDigits: 2
        });
    }
    return { display: display };
});
