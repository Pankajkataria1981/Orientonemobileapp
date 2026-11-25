// OrientOne Admin — portal-wide behaviour (no inline handlers: CSP script-src 'self').
(function () {
    'use strict';

    // Theme toggle
    document.querySelectorAll('[data-theme-toggle]').forEach(function (btn) {
        btn.addEventListener('click', function () {
            var html = document.documentElement;
            var next = html.getAttribute('data-bs-theme') === 'dark' ? 'light' : 'dark';
            html.setAttribute('data-bs-theme', next);
            try { localStorage.setItem('orient-theme', next); } catch (e) { }
            document.dispatchEvent(new CustomEvent('orient:theme', { detail: next }));
        });
    });

    // Sidebar (mobile)
    document.querySelectorAll('[data-toggle-sidebar]').forEach(function (el) {
        el.addEventListener('click', function () { document.body.classList.toggle('sidebar-open'); });
    });

    // Confirmation for dangerous forms/buttons: <form data-confirm="..."> or <button data-confirm="...">
    document.addEventListener('submit', function (e) {
        var form = e.target;
        var submitter = e.submitter;
        var msg = (submitter && submitter.getAttribute('data-confirm')) || form.getAttribute('data-confirm');
        if (msg && !window.confirm(msg)) { e.preventDefault(); }
    }, true);

    // Auto-submit selects: <select data-autosubmit>
    document.querySelectorAll('select[data-autosubmit]').forEach(function (s) {
        s.addEventListener('change', function () { if (s.form) { s.form.submit(); } });
    });

    // Copy-to-clipboard buttons: <button data-copy="#id">
    document.querySelectorAll('[data-copy]').forEach(function (b) {
        b.addEventListener('click', function () {
            var target = document.querySelector(b.getAttribute('data-copy'));
            if (!target) { return; }
            var text = target.value || target.textContent;
            if (navigator.clipboard) { navigator.clipboard.writeText(text.trim()); }
            b.innerHTML = '<i class="bi bi-clipboard-check"></i>';
        });
    });

    // Relative "x min ago" labels: <span data-ago-utc="2024-01-01T00:00:00Z">
    function ago(iso) {
        if (!iso) { return '—'; }
        var s = Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 1000));
        if (s < 60) { return s + ' s ago'; }
        var m = Math.round(s / 60);
        if (m < 60) { return m + ' min ago'; }
        var h = Math.floor(m / 60);
        if (h < 48) { return h + ' h ' + (m % 60) + ' min ago'; }
        return Math.floor(h / 24) + ' days ago';
    }
    window.OrientAgo = ago;
    function refreshAgo() {
        document.querySelectorAll('[data-ago-utc]').forEach(function (el) { el.textContent = ago(el.getAttribute('data-ago-utc')); });
    }
    refreshAgo();
    setInterval(refreshAgo, 30000);

    // Image preview modal for evidence thumbnails: <a data-evidence-preview href="...">
    document.addEventListener('click', function (e) {
        var a = e.target.closest('a[data-evidence-preview]');
        if (!a) { return; }
        var modalEl = document.getElementById('evidenceModal');
        if (!modalEl || !window.bootstrap) { return; }
        e.preventDefault();
        modalEl.querySelector('img').src = a.getAttribute('href');
        modalEl.querySelector('.modal-title').textContent = a.getAttribute('data-title') || '';
        bootstrap.Modal.getOrCreateInstance(modalEl).show();
    });
})();
