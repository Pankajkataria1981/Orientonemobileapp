// Dashboard charts (Chart.js 4, served locally). Data comes from the #dashboard-data JSON block.
(function () {
    'use strict';
    var el = document.getElementById('dashboard-data');
    if (!el || !window.Chart) { return; }
    var d = JSON.parse(el.textContent);
    var L = d.labels;
    var navy = '#0B2A4A', teal = '#0FA3A3', amber = '#f0ad4e', red = '#dc3545', grey = '#adb5bd', green = '#198754';

    function themeColor() { return getComputedStyle(document.body).getPropertyValue('--bs-body-color') || '#333'; }
    Chart.defaults.color = themeColor();
    Chart.defaults.font.family = getComputedStyle(document.body).fontFamily;

    var charts = [];
    function doughnut(id, labels, values, colors) {
        var c = document.getElementById(id);
        if (!c) { return; }
        charts.push(new Chart(c, {
            type: 'doughnut',
            data: { labels: labels, datasets: [{ data: values, backgroundColor: colors, borderWidth: 1 }] },
            options: { plugins: { legend: { position: 'bottom' } }, cutout: '62%' }
        }));
    }

    doughnut('chartAttendance', [L.present, L.missing], [d.attendance.present, d.attendance.missing], [teal, amber]);
    doughnut('chartGps', [L.fresh, L.stale, L.noFix], [d.gps.fresh, d.gps.stale, d.gps.noFix], [green, amber, red]);

    var v = document.getElementById('chartVisits');
    if (v) {
        charts.push(new Chart(v, {
            type: 'bar',
            data: {
                labels: [L.completed, L.inProgress, L.pending, L.missed],
                datasets: [{ data: [d.visits.completed, d.visits.inProgress, d.visits.pending, d.visits.missed], backgroundColor: [green, teal, grey, red] }]
            },
            options: { plugins: { legend: { display: false } }, scales: { y: { beginAtZero: true, ticks: { precision: 0 } } } }
        }));
    }

    var t = document.getElementById('chartTrend');
    if (t) {
        charts.push(new Chart(t, {
            data: {
                labels: d.trend.map(function (x) { return x.day; }),
                datasets: [
                    { type: 'bar', label: L.present, data: d.trend.map(function (x) { return x.present; }), backgroundColor: navy, yAxisID: 'y' },
                    { type: 'bar', label: L.completed, data: d.trend.map(function (x) { return x.visitsCompleted; }), backgroundColor: teal, yAxisID: 'y' },
                    { type: 'line', label: L.fuelCost, data: d.trend.map(function (x) { return x.fuelCost; }), borderColor: amber, backgroundColor: amber, yAxisID: 'y1', tension: .25 }
                ]
            },
            options: {
                
                plugins: { legend: { position: 'bottom' } },
                scales: { y: { beginAtZero: true, ticks: { precision: 0 } }, y1: { beginAtZero: true, position: 'right', grid: { drawOnChartArea: false } } }
            }
        }));
    }

    document.addEventListener('orient:theme', function () {
        Chart.defaults.color = themeColor();
        charts.forEach(function (c) { c.update(); });
    });
})();
