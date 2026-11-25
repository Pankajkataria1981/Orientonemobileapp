// Shared Leaflet helpers. Tile server, attribution and zoom come from appsettings (Map:*) via data-* attributes.
(function () {
    'use strict';
    function esc(s) {
        if (s === null || s === undefined) { return ''; }
        return String(s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; });
    }
    var statusColors = { 1: '#198754', 2: '#0FA3A3', 3: '#f0ad4e', 4: '#6c757d', 5: '#dc3545', 6: '#adb5bd' };

    function fmtLocal(iso) {
        if (!iso) { return '—'; }
        var d = new Date(iso);
        return d.toLocaleString(undefined, { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' });
    }

    window.OrientMap = {
        esc: esc,
        statusColors: statusColors,
        fmtLocal: fmtLocal,
        create: function (el, opts) {
            var o = el.dataset;
            var map = L.map(el, Object.assign({ preferCanvas: false, zoomControl: true }, opts || {}))
                .setView([parseFloat(o.lat || '28.6139'), parseFloat(o.lon || '77.209')], parseInt(o.zoom || '11', 10));
            L.tileLayer(o.tileUrl, { maxZoom: parseInt(o.maxZoom || '19', 10), attribution: o.attribution || '' }).addTo(map);
            L.control.scale({ imperial: false }).addTo(map);
            return map;
        },
        initials: function (name) {
            return (name || '?').split(/\s+/).filter(Boolean).slice(0, 2).map(function (p) { return p[0].toUpperCase(); }).join('');
        },
        employeeIcon: function (m) {
            var color = statusColors[m.status] || '#6c757d';
            var faded = (m.status === 3 || m.status === 4 || m.status === 6) ? 'opacity:.6;border-style:dashed;' : '';
            return L.divIcon({
                className: '',
                html: '<div class="emp-marker" style="background:' + color + ';' + faded + '">' + esc(window.OrientMap.initials(m.name)) + '</div>',
                iconSize: [28, 28], iconAnchor: [14, 14], popupAnchor: [0, -14]
            });
        },
        eventIcon: function (color, icon) {
            return L.divIcon({
                className: '',
                html: '<div class="event-marker" style="background:' + color + '"><i class="bi ' + icon + '"></i></div>',
                iconSize: [26, 26], iconAnchor: [13, 13], popupAnchor: [0, -13]
            });
        }
    };
})();
