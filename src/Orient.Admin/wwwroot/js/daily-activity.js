(function () {
    'use strict';
    var el = document.getElementById('activity-data');
    if (!el) { return; }
    var d = JSON.parse(el.textContent);
    var map = OrientMap.create(document.getElementById('activityMap'));
    var drawn = OrientRoute.draw(map, d.route || { points: [], gaps: [], stops: [] }, d.events);
    document.querySelectorAll('#timeline li').forEach(function (li) {
        li.addEventListener('click', function (e) {
            if (e.target.closest('a')) { return; }
            document.querySelectorAll('#timeline li').forEach(function (x) { x.classList.remove('active'); });
            li.classList.add('active');
            var lat = parseFloat(li.getAttribute('data-lat')), lon = parseFloat(li.getAttribute('data-lon'));
            if (isNaN(lat) || isNaN(lon)) { return; }
            map.setView([lat, lon], Math.max(map.getZoom(), 16));
            var m = drawn.events[li.getAttribute('data-id')];
            if (m) { m.openPopup(); }
        });
    });
})();
