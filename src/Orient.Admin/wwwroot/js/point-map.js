// Small detail map: one or more captured positions (with accuracy circles) plus an optional geofence / planned location.
(function () {
    'use strict';
    var el = document.getElementById('point-map-data');
    var mapEl = document.querySelector('[data-point-map], #attMap, #visitMap, #fuelMap');
    if (!el || !mapEl) { return; }
    var d = JSON.parse(el.textContent);
    var map = OrientMap.create(mapEl);
    var g = L.featureGroup().addTo(map);
    if (d.fence) {
        L.circle([d.fence.lat, d.fence.lon], { radius: d.fence.radius || 50, color: '#0B2A4A', weight: 2, dashArray: '5 5', fillOpacity: .06 })
            .bindTooltip(OrientMap.esc(d.fence.label || 'Geofence')).addTo(g);
        L.marker([d.fence.lat, d.fence.lon], { icon: OrientMap.eventIcon('#0B2A4A', 'bi-building') }).bindPopup(OrientMap.esc(d.fence.label || '')).addTo(g);
    }
    (d.points || []).forEach(function (p) {
        if (p.acc) { L.circle([p.lat, p.lon], { radius: p.acc, color: p.color, weight: 1, fillOpacity: .12 }).addTo(g); }
        L.marker([p.lat, p.lon], { icon: OrientMap.eventIcon(p.color, p.icon) })
            .bindPopup('<strong>' + OrientMap.esc(p.label) + '</strong>' + (p.acc ? '<br>± ' + Math.round(p.acc) + ' m' : '')).addTo(g);
    });
    if (g.getLayers().length) { map.fitBounds(g.getBounds().pad(0.4), { maxZoom: 17 }); }
    else { mapEl.insertAdjacentHTML('afterend', '<div class="small text-body-secondary mt-1">No location was captured for this record.</div>'); }
})();
