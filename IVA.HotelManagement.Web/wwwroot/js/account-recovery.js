(() => {
    const input = document.getElementById('recovery-code');
    const code = new URLSearchParams(window.location.hash.slice(1)).get('code');
    if (input && !input.value && code && code.length <= 16384) input.value = code;
    // Remove the bearer fragment and any pasted query from the current history entry.
    if (window.location.hash || window.location.search)
        window.history.replaceState(null, '', window.location.pathname);
})();
