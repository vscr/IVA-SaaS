document.querySelectorAll('form[data-max-upload-bytes]').forEach(function (form) {
    var inputs = Array.from(form.querySelectorAll('input[type="file"]'));
    function validate() {
        var total = inputs.reduce(function (sum, input) {
            return sum + Array.from(input.files || []).reduce(function (size, file) { return size + file.size; }, 0);
        }, 0);
        var valid = total <= Number(form.dataset.maxUploadBytes);
        inputs.forEach(function (input) {
            input.setCustomValidity(valid ? '' : 'Seçilen dosyaların toplamı 80 MB sınırını aşıyor. Daha az dosya seçerek ayrı gruplar halinde yükleyin.');
        });
        return valid;
    }
    inputs.forEach(function (input) { input.addEventListener('change', validate); });
    form.addEventListener('submit', function (event) {
        if (!validate()) { event.preventDefault(); form.reportValidity(); }
    });
});
