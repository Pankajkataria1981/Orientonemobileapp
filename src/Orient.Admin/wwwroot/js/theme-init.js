// Applies the saved dark/light theme before first paint (external file: the CSP forbids inline scripts).
(function () {
    try {
        var t = localStorage.getItem('orient-theme');
        if (!t) { t = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'; }
        document.documentElement.setAttribute('data-bs-theme', t);
    } catch (e) { /* storage unavailable */ }
})();
