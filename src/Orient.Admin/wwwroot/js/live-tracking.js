// Live employee map: Leaflet + markercluster, SignalR push (/hubs/tracking) with JSON polling fallback.
(function () {
    'use strict';
    var M = window.OrientMap, esc = M.esc;
    var cfg = JSON.parse(document.getElementById('live-data').textContent);
    var map = M.create(document.getElementById('liveMap'));
    var cluster = L.markerClusterGroup({ showCoverageOnHover: false, maxClusterRadius: 45 });
    map.addLayer(cluster);

    var data = {};      // employeeId -> marker dto
    var layers = {};    // employeeId -> L.marker
    var accuracyCircle = null;
    var fitted = false;
    var statusNames = { 1: 'Tracking Active', 2: 'Location Fresh', 3: 'Location Stale', 4: 'Offline', 5: 'GPS Unavailable', 6: 'Duty Ended' };

    var $search = document.getElementById('liveSearch'), $dept = document.getElementById('liveDept'),
        $status = document.getElementById('liveStatus'), $onDuty = document.getElementById('liveOnDutyOnly'),
        $list = document.getElementById('liveList'), $counts = document.getElementById('liveCounts'),
        $state = document.getElementById('connState'), $last = document.getElementById('lastUpdate');

    function visible(m) {
        var q = ($search.value || '').trim().toLowerCase();
        if (q && (m.name + ' ' + m.code).toLowerCase().indexOf(q) < 0) { return false; }
        if ($dept.value && String(m.departmentId) !== $dept.value) { return false; }
        if ($status.value && String(m.status) !== $status.value) { return false; }
        if ($onDuty.checked && !m.onDuty) { return false; }
        return true;
    }

    function popupHtml(m) {
        var lastFix = m.lastFixUtc ? M.fmtLocal(m.lastFixUtc) + ' (' + window.OrientAgo(m.lastFixUtc) + ')' : 'No GPS fix received';
        var html = '<div class="small">' +
            '<div class="fw-semibold">' + esc(m.name) + ' <span class="text-body-secondary">(' + esc(m.code) + ')</span></div>' +
            '<div>' + esc(m.department || '—') + (m.designation ? ' · ' + esc(m.designation) : '') + '</div>' +
            '<div class="mt-1"><span class="live-dot status-' + m.status + '"></span><strong>' + esc(statusNames[m.status] || m.statusName) + '</strong>' +
            (m.onDuty ? ' · on duty' : ' · not on duty') + '</div>' +
            '<table class="table table-sm mb-1 mt-1"><tbody>' +
            '<tr><th>Last GPS</th><td>' + esc(lastFix) + '</td></tr>' +
            '<tr><th>Accuracy</th><td>' + (m.accuracy != null ? Math.round(m.accuracy) + ' m' : '—') + '</td></tr>' +
            '<tr><th>Speed</th><td>' + (m.speedKmh != null ? m.speedKmh + ' km/h' : '—') + '</td></tr>' +
            '<tr><th>Battery</th><td>' + (m.battery != null ? m.battery + '%' + (m.charging ? ' (charging)' : '') : '—') + '</td></tr>' +
            '<tr><th>Last contact</th><td>' + (m.lastContactUtc ? esc(window.OrientAgo(m.lastContactUtc)) : '—') + '</td></tr>' +
            '<tr><th>Last sync</th><td>' + (m.lastSyncUtc ? esc(window.OrientAgo(m.lastSyncUtc)) : '—') + '</td></tr>' +
            (m.lastEvent ? '<tr><th>Last event</th><td>' + esc(m.lastEvent) + '</td></tr>' : '') +
            '</tbody></table>' +
            (m.mock ? '<div class="text-danger"><i class="bi bi-exclamation-triangle"></i> Mock-location signal on last fix (flag for review)</div>' : '') +
            (cfg.canRoute ? '<a href="' + cfg.routeUrl + '?employeeId=' + m.employeeId + '">Route history</a>' : '') +
            '</div>';
        return html;
    }

    function upsert(m) {
        data[m.employeeId] = m;
        var layer = layers[m.employeeId];
        var hasPos = m.lat != null && m.lon != null;
        if (!hasPos || !visible(m)) {
            if (layer) { cluster.removeLayer(layer); delete layers[m.employeeId]; }
            return;
        }
        if (!layer) {
            layer = L.marker([m.lat, m.lon], { icon: M.employeeIcon(m), title: m.name });
            layer.bindPopup(function () { return popupHtml(data[m.employeeId]); }, { maxWidth: 320 });
            layer.on('popupopen', function () {
                var d = data[m.employeeId];
                if (accuracyCircle) { map.removeLayer(accuracyCircle); }
                if (d.accuracy) { accuracyCircle = L.circle([d.lat, d.lon], { radius: d.accuracy, color: '#0FA3A3', weight: 1, fillOpacity: .12 }).addTo(map); }
            });
            layer.on('popupclose', function () { if (accuracyCircle) { map.removeLayer(accuracyCircle); accuracyCircle = null; } });
            layers[m.employeeId] = layer;
            cluster.addLayer(layer);
        } else {
            layer.setLatLng([m.lat, m.lon]);
            layer.setIcon(M.employeeIcon(m));
            if (layer.isPopupOpen()) { layer.setPopupContent(popupHtml(m)); }
        }
    }

    function renderList() {
        var items = Object.keys(data).map(function (k) { return data[k]; }).filter(visible)
            .sort(function (a, b) { return a.status - b.status || a.name.localeCompare(b.name); });
        var counts = {};
        Object.keys(data).forEach(function (k) { var s = data[k].status; counts[s] = (counts[s] || 0) + 1; });
        $counts.innerHTML = Object.keys(statusNames).map(function (s) {
            return '<span><span class="live-dot status-' + s + '"></span>' + (counts[s] || 0) + '</span>';
        }).join('');
        if (!items.length) { $list.innerHTML = '<div class="list-group-item small text-body-secondary">No employees match the filters.</div>'; return; }
        $list.innerHTML = items.map(function (m) {
            return '<button type="button" class="list-group-item list-group-item-action py-2" data-emp="' + m.employeeId + '">' +
                '<div class="d-flex justify-content-between"><span><span class="live-dot status-' + m.status + '"></span>' + esc(m.name) + '</span>' +
                '<small class="text-body-secondary">' + esc(m.code) + '</small></div>' +
                '<div class="small text-body-secondary">' + esc(statusNames[m.status]) + ' · ' +
                (m.lastFixUtc ? 'last seen ' + esc(window.OrientAgo(m.lastFixUtc)) : 'no GPS fix') +
                (m.battery != null ? ' · ' + m.battery + '%' : '') + '</div></button>';
        }).join('');
    }

    $list.addEventListener('click', function (e) {
        var b = e.target.closest('[data-emp]');
        if (!b) { return; }
        var id = b.getAttribute('data-emp'), layer = layers[id];
        if (layer) { cluster.zoomToShowLayer(layer, function () { layer.openPopup(); }); }
        else { alert('No GPS position available for this employee.'); }
    });

    function applyAll(items, replace) {
        if (replace) {
            var keep = {};
            items.forEach(function (m) { keep[m.employeeId] = true; });
            Object.keys(data).forEach(function (id) { if (!keep[id]) { remove(id); } });
        }
        items.forEach(upsert);
        renderList();
        $last.textContent = new Date().toLocaleTimeString();
        if (!fitted) {
            var ls = Object.keys(layers).map(function (k) { return layers[k].getLatLng(); });
            if (ls.length) { map.fitBounds(L.latLngBounds(ls).pad(0.2), { maxZoom: 14 }); fitted = true; }
        }
    }
    function remove(id) {
        if (layers[id]) { cluster.removeLayer(layers[id]); delete layers[id]; }
        delete data[id];
    }
    function refilter() { Object.keys(data).forEach(function (k) { upsert(data[k]); }); renderList(); }
    [$search, $dept, $status, $onDuty].forEach(function (el) { el.addEventListener('input', refilter); el.addEventListener('change', refilter); });

    applyAll(cfg.markers, true);

    // ---- realtime: SignalR first, polling fallback
    var pollTimer = null;
    function startPolling() {
        if (pollTimer) { return; }
        $state.className = 'badge text-bg-warning'; $state.textContent = 'Polling (' + cfg.pollSeconds + ' s)';
        var tick = function () {
            fetch(cfg.dataUrl, { headers: { 'Accept': 'application/json' }, credentials: 'same-origin' })
                .then(function (r) { if (r.status === 401) { location.reload(); } return r.json(); })
                .then(function (j) { applyAll(j.items, true); })
                .catch(function () { $state.className = 'badge text-bg-danger'; $state.textContent = 'Disconnected'; });
        };
        pollTimer = setInterval(tick, cfg.pollSeconds * 1000);
    }
    function stopPolling() { if (pollTimer) { clearInterval(pollTimer); pollTimer = null; } }

    if (window.signalR) {
        var conn = new signalR.HubConnectionBuilder().withUrl(cfg.hubUrl).withAutomaticReconnect([0, 2000, 5000, 10000, 30000]).build();
        conn.on('locations', function (items) { applyAll(items, false); });
        conn.on('removed', function (ids) { ids.forEach(function (id) { remove(String(id)); }); renderList(); });
        conn.onreconnecting(function () { $state.className = 'badge text-bg-warning'; $state.textContent = 'Reconnecting…'; });
        conn.onreconnected(function () { stopPolling(); $state.className = 'badge text-bg-success'; $state.textContent = 'Live (SignalR)'; });
        conn.onclose(function () { startPolling(); });
        conn.start().then(function () {
            $state.className = 'badge text-bg-success'; $state.textContent = 'Live (SignalR)';
        }).catch(function () { startPolling(); });
    } else { startPolling(); }

    // Re-render relative ages every 30 s even when nothing changes.
    setInterval(renderList, 30000);
})();
