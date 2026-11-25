(function () {
    'use strict';
    var el = document.getElementById('route-data');
    if (!el) { return; }
    var d = JSON.parse(el.textContent);
    var map = OrientMap.create(document.getElementById('routeMap'));
    var drawn = OrientRoute.draw(map, d.route, d.events);
    OrientRoute.playback(map, drawn.points, {
        root: document.getElementById('playback'), play: document.getElementById('pbPlay'), slider: document.getElementById('pbSlider'),
        speed: document.getElementById('pbSpeed'), label: document.getElementById('pbLabel')
    });
})();
