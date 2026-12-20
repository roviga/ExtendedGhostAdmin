// ReiseMapGenerator: Vorschau-Karte im Admin (Leaflet + OpenStreetMap).
// Leaflet 1.9.4 liegt in der App (wwwroot/lib/leaflet, Prüfsummen gegen das Original geprüft) – kein CDN nötig,
// damit Sicherheitsregeln oder Werbeblocker die Karte nicht halb laden (ohne leaflet.css liegen die Kacheln quer über der Seite).
const LEAFLET_CSS = new URL('lib/leaflet/leaflet.css', document.baseURI).href;
const LEAFLET_JS = new URL('lib/leaflet/leaflet.js', document.baseURI).href;

const COLORS = { confirmed: '#198754', suggestion: '#fd7e14', other: '#6c757d', picked: '#0d6efd' };

let loading = null;
const maps = {};

function loadFile(create) {
    return new Promise((resolve, reject) => {
        const element = create();
        element.onload = () => resolve();
        element.onerror = () => reject(new Error(`${element.href || element.src} konnte nicht geladen werden`));
        document.head.appendChild(element);
    });
}

// Erst wenn Skript UND Stylesheet da sind, wird eine Karte gebaut
function loadLeaflet() {
    if (loading) return loading;
    const cssReady = [...document.styleSheets].some(s => s.href === LEAFLET_CSS)
        ? Promise.resolve()
        : loadFile(() => Object.assign(document.createElement('link'), { rel: 'stylesheet', href: LEAFLET_CSS }));
    const jsReady = window.L
        ? Promise.resolve()
        : loadFile(() => Object.assign(document.createElement('script'), { src: LEAFLET_JS }));
    loading = Promise.all([cssReady, jsReady]).catch(error => { loading = null; throw error; });
    return loading;
}

// points: [{ id, lat, lng, label, kind: 'confirmed' | 'suggestion' | 'other' | 'picked', selected, draggable }]
// id 0 = der noch nicht gespeicherte neue Ort; fit = Kartenausschnitt an die Punkte anpassen
export async function render(elementId, points, dotnetRef, fit) {
    await loadLeaflet();
    const element = document.getElementById(elementId);
    if (!element) return;

    let entry = maps[elementId];
    if (!entry || entry.element !== element) {
        if (entry) entry.map.remove();
        const map = L.map(element).setView([30, 10], 2);
        L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
            maxZoom: 19,
            // OpenStreetMap verlangt die Absenderseite (Referer) – unabhängig von der Richtlinie der Seite immer mitschicken
            referrerPolicy: 'strict-origin-when-cross-origin',
            attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>-Mitwirkende'
        }).addTo(map);
        const layer = L.layerGroup().addTo(map);
        map.on('click', e => entry.dotnetRef?.invokeMethodAsync('OnMapClick', e.latlng.lat, e.latlng.lng));
        entry = maps[elementId] = { map, layer, element, dotnetRef };
    }
    entry.dotnetRef = dotnetRef;
    entry.layer.clearLayers();

    const focus = [];
    for (const p of points) {
        const small = p.kind === 'other';
        const size = p.selected ? 24 : small ? 12 : 18;
        // Farbiger Punkt als Marker-Symbol – im Gegensatz zu circleMarker lässt sich ein Marker verschieben
        const dot = document.createElement('span');
        dot.className = 'reisemap-marker' + (p.selected ? ' is-selected' : '');
        dot.style.cssText = `display:block;width:${size}px;height:${size}px;border-radius:50%;box-sizing:border-box;` +
            `background:${COLORS[p.kind] || COLORS.other};opacity:${small ? 0.75 : 1};` +
            `border:${p.selected ? '4px solid #0d6efd' : '2px solid #fff'};box-shadow:0 1px 4px rgba(0,0,0,.45);cursor:pointer;`;
        const marker = L.marker([p.lat, p.lng], {
            icon: L.divIcon({ html: dot, className: '', iconSize: [size, size], iconAnchor: [size / 2, size / 2] }),
            draggable: !!p.draggable,
            zIndexOffset: p.selected ? 1000 : small ? -100 : 0,
            keyboard: false
        }).addTo(entry.layer);

        // Text nur als textContent – keine HTML-Auswertung der Ortsnamen
        const tip = document.createElement('span');
        tip.textContent = p.label;
        marker.bindTooltip(tip, { direction: 'top', offset: [0, -size / 2] });

        // Anklicken wählt den Ort zum Bearbeiten, Ziehen verschiebt ihn (gespeichert wird erst in der Oberfläche)
        marker.on('click', () => entry.dotnetRef?.invokeMethodAsync('OnMarkerClick', p.id));
        marker.on('dragend', e => {
            const pos = e.target.getLatLng();
            entry.dotnetRef?.invokeMethodAsync('OnMarkerMoved', p.id, pos.lat, pos.lng);
        });
        if (!small) focus.push([p.lat, p.lng]);
    }

    // Nur beim Laden bzw. beim Wechsel des Beitrags neu ausrichten – nicht beim Anklicken oder Verschieben
    if (fit) {
        const bounds = focus.length > 0 ? focus : points.map(p => [p.lat, p.lng]);
        if (bounds.length === 1) entry.map.setView(bounds[0], 11);
        else if (bounds.length > 1) entry.map.fitBounds(bounds, { padding: [30, 30], maxZoom: 13 });
    }

    // Der gewählte Marker (Klick in der Liste oder Karte, Koordinaten geändert) wird immer in die Mitte geholt
    const selected = points.find(p => p.selected);
    if (selected) entry.map.setView([selected.lat, selected.lng], Math.max(entry.map.getZoom(), 11));

    setTimeout(() => entry.map.invalidateSize(), 50);
}

export function dispose(elementId) {
    const entry = maps[elementId];
    if (entry) {
        entry.map.remove();
        delete maps[elementId];
    }
}
