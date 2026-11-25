// Map picker: click to set #pickLat/#pickLon (and draw #pickRadius as a circle when present).
(function () {
    'use strict';
    var mapEl = document.getElementById('pickMap');
    if (!mapEl) { return; }
    var lat = document.getElementById('pickLat'), lon = document.getElementById('pickLon'), rad = document.getElementById('pickRadius');
    var map = OrientMap.create(mapEl);
    var marker = null, circle = null;
    function num(el) { var v = el ? parseFloat(String(el.value).replace(',', '.')) : NaN; return isNaN(v) ? null : v; }
    function draw(pan) {
        var a = num(lat), b = num(lon);
        if (a === null || b === null) { return; }
        if (!marker) {
            marker = L.marker([a, b], { draggable: true }).addTo(map);
            marker.on('dragend', function () { var p = marker.getLatLng(); set(p.lat, p.lng, false); });
        } else { marker.setLatLng([a, b]); }
        var r = num(rad);
        if (r) {
            if (!circle) { circle = L.circle([a, b], { radius: r, color: '#0FA3A3', weight: 2, fillOpacity: .12 }).addTo(map); }
            else { circle.setLatLng([a, b]); circle.setRadius(r); }
        }
        if (pan) { map.setView([a, b], Math.max(map.getZoom(), 15)); }
    }
    function set(a, b, pan) { lat.value = a.toFixed(6); lon.value = b.toFixed(6); draw(pan); }
    map.on('click', function (e) { set(e.latlng.lat, e.latlng.lng, false); });
    [lat, lon, rad].forEach(function (el) { if (el) { el.addEventListener('change', function () { draw(true); }); } });
    draw(true);
})();
