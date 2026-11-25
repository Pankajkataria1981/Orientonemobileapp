(function () {
    'use strict';
    var el = document.getElementById('locations-data');
    var mapEl = document.getElementById('locMap');
    if (!el || !mapEl) { return; }
    var items = JSON.parse(el.textContent);
    var map = OrientMap.create(mapEl);
    var g = L.featureGroup().addTo(map);
    items.forEach(function (l) {
        var color = l.active ? '#0FA3A3' : '#adb5bd';
        L.circle([l.lat, l.lon], { radius: l.radius, color: color, weight: 2, fillOpacity: .12 }).bindTooltip(OrientMap.esc(l.name)).addTo(g);
        L.circleMarker([l.lat, l.lon], { radius: 4, color: '#0B2A4A', fillOpacity: 1 }).addTo(g);
    });
    if (g.getLayers().length) { map.fitBounds(g.getBounds().pad(0.3), { maxZoom: 15 }); }
})();
