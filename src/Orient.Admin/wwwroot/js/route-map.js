// Route rendering shared by Route History and Daily Activity.
// Lines are drawn per segment only (never across a GPS gap); gaps are dashed grey with their duration.
(function () {
    'use strict';
    var M = window.OrientMap, esc = M.esc;
    var eventStyle = {
        'attendance-in': ['#198754', 'bi-person-check'], 'attendance-out': ['#6f42c1', 'bi-person-dash'],
        'visit-in': ['#0d6efd', 'bi-geo-alt-fill'], 'visit-out': ['#0aa2c0', 'bi-geo-alt'], 'fuel': ['#fd7e14', 'bi-fuel-pump']
    };

    function draw(map, route, events) {
        var group = L.featureGroup().addTo(map);
        var pts = route.points || [];
        var segs = {};
        pts.forEach(function (p) { (segs[p.seg] = segs[p.seg] || []).push(p); });
        var segKeys = Object.keys(segs).map(Number).sort(function (a, b) { return a - b; });

        segKeys.forEach(function (k, idx) {
            var s = segs[k];
            var latlngs = s.map(function (p) { return [p.lat, p.lon]; });
            if (latlngs.length > 1) {
                var line = L.polyline(latlngs, { color: '#0B2A4A', weight: 4, opacity: .85 }).addTo(group);
                if (L.polylineDecorator) {
                    L.polylineDecorator(line, {
                        patterns: [{ offset: 25, repeat: 120, symbol: L.Symbol.arrowHead({ pixelSize: 9, polygon: false, pathOptions: { stroke: true, color: '#0FA3A3', weight: 2 } }) }]
                    }).addTo(group);
                }
            }
            if (idx < segKeys.length - 1) {
                var next = segs[segKeys[idx + 1]][0], last = s[s.length - 1];
                var minutes = Math.round((new Date(next.t) - new Date(last.t)) / 60000);
                var gap = (route.gaps || []).find(function (g) { return Math.abs(new Date(g.fromUtc) - new Date(last.t)) < 1000; });
                L.polyline([[last.lat, last.lon], [next.lat, next.lon]], { color: '#6c757d', weight: 3, dashArray: '6 8', opacity: .9 })
                    .bindTooltip('No GPS for ' + minutes + ' min' + (gap && gap.reason ? ' (' + esc(gap.reason) + ')' : ''), { permanent: true, direction: 'center', className: 'gap-label' })
                    .addTo(group);
            }
        });

        pts.forEach(function (p) {
            var c = L.circleMarker([p.lat, p.lon], { radius: 3, color: p.mock ? '#dc3545' : '#0FA3A3', weight: 1, fillOpacity: .9 }).addTo(group);
            c.bindPopup('<div class="small"><strong>' + esc(M.fmtLocal(p.t)) + '</strong><br>Accuracy: ' + (p.acc != null ? Math.round(p.acc) + ' m' : '—') +
                '<br>Speed: ' + (p.spd != null ? p.spd + ' km/h' : '—') + '<br>Battery: ' + (p.bat != null ? p.bat + '%' : '—') +
                (p.mock ? '<br><span class="text-danger">Mock-location signal</span>' : '') + '</div>');
            var acc = null;
            c.on('popupopen', function () { if (p.acc) { acc = L.circle([p.lat, p.lon], { radius: p.acc, color: '#0FA3A3', weight: 1, fillOpacity: .1 }).addTo(map); } });
            c.on('popupclose', function () { if (acc) { map.removeLayer(acc); acc = null; } });
        });

        if (pts.length) {
            L.marker([pts[0].lat, pts[0].lon], { icon: M.eventIcon('#198754', 'bi-flag-fill'), zIndexOffset: 500 })
                .bindPopup('<strong>Start</strong><br>' + esc(M.fmtLocal(pts[0].t))).addTo(group);
            var e = pts[pts.length - 1];
            L.marker([e.lat, e.lon], { icon: M.eventIcon('#dc3545', 'bi-flag-fill'), zIndexOffset: 500 })
                .bindPopup('<strong>End (last fix in window)</strong><br>' + esc(M.fmtLocal(e.t))).addTo(group);
        }

        (route.stops || []).forEach(function (s) {
            L.marker([s.lat, s.lon], { icon: M.eventIcon('#f0ad4e', 'bi-pause-fill') })
                .bindPopup('<strong>Stop · ' + s.minutes + ' min</strong><br>' + esc(M.fmtLocal(s.fromUtc)) + ' → ' + esc(M.fmtLocal(s.toUtc))).addTo(group);
        });

        var eventLayers = {};
        (events || []).forEach(function (ev, i) {
            if (ev.lat == null || ev.lon == null) { return; }
            var st = eventStyle[ev.kind] || ['#333', 'bi-dot'];
            var m = L.marker([ev.lat, ev.lon], { icon: M.eventIcon(st[0], st[1]), zIndexOffset: 800 })
                .bindPopup('<div class="small"><strong>' + esc(ev.title) + '</strong><br>' + esc(M.fmtLocal(ev.t)) +
                    (ev.acc != null ? '<br>Accuracy: ' + Math.round(ev.acc) + ' m' : '') +
                    (ev.status ? '<br>Status: ' + esc(ev.status) : '') + (ev.url ? '<br><a href="' + ev.url + '">Open details</a>' : '') + '</div>')
                .addTo(group);
            eventLayers[ev.key || i] = m;
        });

        if (group.getLayers().length) { map.fitBounds(group.getBounds().pad(0.15), { maxZoom: 16 }); }
        return { group: group, events: eventLayers, points: pts };
    }

    // Time-based playback: the marker moves along segments only; during gaps it stays at the last fix and is greyed.
    function playback(map, pts, ui) {
        if (!pts.length) { ui.root.classList.add('d-none'); return; }
        var t0 = new Date(pts[0].t).getTime(), t1 = new Date(pts[pts.length - 1].t).getTime();
        var cur = t0, playing = false, timer = null;
        var marker = L.circleMarker([pts[0].lat, pts[0].lon], { radius: 9, color: '#fff', weight: 3, fillColor: '#dc3545', fillOpacity: 1 }).addTo(map);
        ui.slider.min = 0; ui.slider.max = Math.max(1, Math.round((t1 - t0) / 1000)); ui.slider.value = 0;

        function position(t) {
            var i = 0;
            while (i < pts.length - 1 && new Date(pts[i + 1].t).getTime() <= t) { i++; }
            var a = pts[i], b = pts[i + 1];
            if (b && a.seg === b.seg) {
                var ta = new Date(a.t).getTime(), tb = new Date(b.t).getTime();
                var f = tb > ta ? Math.min(1, Math.max(0, (t - ta) / (tb - ta))) : 0;
                return { lat: a.lat + (b.lat - a.lat) * f, lon: a.lon + (b.lon - a.lon) * f, inGap: false };
            }
            return { lat: a.lat, lon: a.lon, inGap: !!b };
        }
        function render() {
            var p = position(cur);
            marker.setLatLng([p.lat, p.lon]);
            marker.setStyle({ fillColor: p.inGap ? '#6c757d' : '#dc3545' });
            ui.label.textContent = M.fmtLocal(new Date(cur).toISOString()) + (p.inGap ? ' · no GPS (gap)' : '');
            ui.slider.value = Math.round((cur - t0) / 1000);
        }
        function step() {
            cur += parseInt(ui.speed.value, 10) * 200;   // 200 ms tick × speed factor
            if (cur >= t1) { cur = t1; stop(); }
            render();
        }
        function play() { if (playing) { return; } if (cur >= t1) { cur = t0; } playing = true; ui.play.innerHTML = '<i class="bi bi-pause-fill"></i>'; timer = setInterval(step, 200); }
        function stop() { playing = false; ui.play.innerHTML = '<i class="bi bi-play-fill"></i>'; clearInterval(timer); }
        ui.play.addEventListener('click', function () { if (playing) { stop(); } else { play(); } });
        ui.slider.addEventListener('input', function () { cur = t0 + parseInt(ui.slider.value, 10) * 1000; render(); });
        render();
    }

    window.OrientRoute = { draw: draw, playback: playback };
})();
