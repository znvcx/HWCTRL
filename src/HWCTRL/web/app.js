'use strict';
const PAGES = { overview: 'Vue d’ensemble', fans: 'Ventilation', light: 'Lumière', system: 'Matériel' };
let PROFILES = [], PROFILE_HINTS = {}, SOURCES = [], EFFECTS = {};
const TYPES = { Motherboard: 'Carte mère', Dram: 'Mémoire', Gpu: 'Carte graphique', Cooler: 'Refroidissement', Ledstrip: 'Bande LED', Keyboard: 'Clavier', Mouse: 'Souris', Mousemat: 'Tapis', Headset: 'Casque' };

const S = { config: null, autostart: false, autostartLoading: false, autostartError: null, demo: false, pawnio: true, tick: null, devices: [], state: 'starting', leds: {}, page: 'overview', fan: null, target: '', history: [], rivals: { list: [], busy: false, suspended: 0, error: null }, telemetry: null };
let live = [], onLeds = null, dragging = false, stale = false;
const main = document.getElementById('main');
const hasFocus = () => !!main.querySelector('input:focus, select:focus');
main.addEventListener('focusout', () => setTimeout(() => { if (stale && !dragging && !hasFocus()) render(); }, 0));
const clampPoints = (points, x0, x1) => {
  const out = points.map(p => ({ ...p }));
  for (let i = 0; i < out.length; i++) out[i].x = Math.min(x1 - (out.length - 1 - i), Math.max(i ? out[i - 1].x + 1 : x0, out[i].x));
  return out;
};

/* ---------- Données ---------- */
const resolve = src => {
  const t = S.tick; if (!t) return null;
  const pick = k => t[k.slice(0, 3)]?.[k.slice(4)] ?? null;
  if (src.startsWith('max.')) { const v = ['cpu', 'gpu'].map(c => pick(c + src.slice(3))).filter(x => x !== null); return v.length ? Math.max(...v) : null; }
  return SOURCES.some(s => s[0] === src) ? pick(src) : t.temps.find(x => x.id === src)?.value ?? null;
};
const fanName = f => S.config.fans[f.id]?.name || f.name;
const isUsed = f => f.isGpu || f.rpm > 0 || S.config.fans[f.id]?.seen;
const usedFans = () => (S.tick?.fans ?? []).filter(isUsed);

const queue = new Map(); // Regroupe les envois pendant qu'on fait glisser un curseur.
function later(key, message) {
  if (!queue.has(key)) setTimeout(() => { const m = queue.get(key); if (!m) return; queue.delete(key); send(m()); }, 60);
  queue.set(key, message);
}
function flushQueue(prefix) {
  for (const [key, m] of [...queue]) {
    if (!key.startsWith(prefix)) continue;
    queue.delete(key);
    send(m());
  }
}
function patchFan(id, patch, redraw) {
  Object.assign(S.config.fans[id], patch);
  if (Object.keys(patch).some(k => k !== 'name' && k !== 'pump')) S.config.profile = 'custom';
  const merged = { ...(queue.get('fan' + id)?.().patch), ...patch };
  later('fan' + id, () => ({ t: 'fan', id, patch: merged }));
  if (redraw) render();
}

const pawnioBanner = () => h('div', { class: 'note row between' },
  h('span', {}, 'Il manque le pilote PawnIO. Sans lui, les ventilateurs de la carte mère, la température du processeur et la mémoire RGB restent inaccessibles. Installez-le, puis quittez HWCTRL par l’icône près de l’horloge (Quitter) et relancez-le.'),
  h('button', { class: 'btn', 'data-key': 'pawnio', onclick: () => send({ t: 'pawnio' }) }, 'Ouvrir pawnio.eu'));

/* ---------- Vue d'ensemble ---------- */
function overview() {
  const cpu = readout('cpu', 'Processeur'), gpu = readout('gpu', 'Carte graphique'), chart = history();
  const strip = h('canvas'), glow = h('canvas'), shape = usedFans();
  const items = shape.map(f => {
    const r = rotor(), rpm = h('span', { class: 'num' });
    live.push(() => { const n = S.tick.fans.find(x => x.id === f.id); if (n) { r.set(n.rpm, n.duty); rpm.textContent = n.rpm > 0 ? round(n.rpm) + ' tr/min' : 'À l’arrêt'; } });
    return h('button', { class: 'rotor-item', 'data-key': f.id, onclick: () => { S.fan = f.id; location.hash = 'fans'; } }, r.el, h('div', {}, fanName(f)), h('div', { class: 'muted small' }, rpm));
  });
  onLeds = () => { const hex = Object.values(S.leds).flat().join(''); paintSmooth(strip, hex); paintSmooth(glow, hex); };
  const profile = S.config.profile;
  return [
    !S.pawnio && pawnioBanner(),
    h('section', { class: 'climate', 'aria-label': 'Températures' }, chart, h('div', { class: 'readouts' }, cpu, gpu)),
    h('section', { class: 'row' }, segmented('Profil', PROFILES.map(([a, b]) => [a, b, a === 'custom' && !S.config.customFans]), profile, name => { flushQueue('fan'); S.config.profile = name; send({ t: 'profile', name }); render(); }), h('p', { class: 'muted' }, PROFILE_HINTS[profile])),
    items.length ? h('section', { class: 'rotors', 'aria-label': 'Ventilateurs' }, items) : h('p', { class: 'muted' }, S.tick ? 'Aucun ventilateur pilotable détecté.' : 'Détection du matériel…'),
    S.config.light.on && S.devices.length > 0 && h('button', { class: 'ribbon', 'data-key': 'light-ribbon', 'aria-label': 'Ouvrir les réglages de lumière', onclick: () => location.hash = 'light' }, strip, glow),
  ];
}

function readout(kind, fallback) {
  const big = h('div', { class: 'big' }), name = h('span'), detail = h('div', { class: 'muted small num' });
  live.push(() => {
    const c = S.tick[kind];
    name.textContent = c ? c.name.replace(/^\d+th Gen |\((R|TM)\)|Intel Core |AMD (?=Radeon|Ryzen)|NVIDIA (?=GeForce)/g, '') : fallback;
    big.replaceChildren(round(c?.temp), h('small', {}, ' °C'));
    detail.textContent = c ? [c.load !== null && round(c.load) + ' % de charge', c.power !== null && round(c.power) + ' W', c.clock !== null && (c.clock / 1000).toFixed(1).replace('.', ',') + ' GHz'].filter(Boolean).join(', ') : 'Non détecté';
  });
  return h('div', { class: 'readout' }, h('div', { class: 'name' }, h('span', { class: 'key', style: `background:var(--${kind})` }), name), big, detail);
}

const SPAN = 300;
function history() {
  const W = 800, H = 290, L = 40, R = 14, T = 16, B = 28;
  const svg = h('svg', { viewBox: `0 0 ${W} ${H}`, preserveAspectRatio: 'none', role: 'img', 'aria-label': 'Températures CPU et GPU sur les cinq dernières minutes' });
  const tip = h('div', { class: 'tip', hidden: true });
  const box = h('div', { class: 'chart' }, svg, tip);
  let at = null;
  const draw = () => {
    const w = box.clientWidth || W, now = Date.now() / 1000;
    // La fenêtre s'élargit minute par minute, pour ne pas ouvrir sur un graphique vide.
    const minutes = Math.min(5, Math.max(1, Math.ceil((now - (S.history[0]?.t ?? now)) / 60))), span = minutes * 60;
    svg.setAttribute('viewBox', `0 0 ${w} ${H}`);
    const values = S.history.flatMap(p => [p.cpu, p.gpu]).filter(v => v !== null);
    const lo = Math.min(30, Math.floor(Math.min(...values, 30) / 10) * 10), hi = Math.max(80, Math.ceil(Math.max(...values, 0) / 10) * 10);
    const x = t => L + (w - L - R) * (1 - (now - t) / span), y = v => T + (H - T - B) * (1 - (v - lo) / (hi - lo));
    const parts = [];
    for (let v = lo; v <= hi; v += lo + 60 < hi ? 20 : 10) parts.push(h('line', { class: 'grid', x1: L, x2: w - R, y1: y(v), y2: y(v) }), h('text', { x: L - 8, y: y(v) + 4, 'text-anchor': 'end' }, v + '°'));
    parts.push(h('text', { x: L, y: H - 8 }, `il y a ${minutes} min`), h('text', { x: w - R, y: H - 8, 'text-anchor': 'end' }, 'maintenant'));
    for (const k of ['gpu', 'cpu']) {
      let d = '', pen = 'M', prevT = -Infinity;
      for (const p of S.history) {
        if (p[k] === null || p.t < now - span) { pen = 'M'; prevT = -Infinity; continue; }
        if (p.t - prevT > 5) pen = 'M';
        d += `${pen}${x(p.t).toFixed(1)} ${y(p[k]).toFixed(1)}`;
        pen = 'L'; prevT = p.t;
      }
      parts.push(h('path', { d, fill: 'none', stroke: `var(--${k})`, 'stroke-width': 2, 'stroke-linejoin': 'round' }));
    }
    const near = at === null || !S.history.length ? null : S.history.reduce((a, p) => Math.abs(x(p.t) - at) < Math.abs(x(a.t) - at) ? p : a, S.history[0]);
    tip.hidden = !near;
    if (near) {
      const px = Math.max(L, x(near.t));
      parts.push(h('line', { x1: px, x2: px, y1: T, y2: H - B, stroke: 'var(--muted)' }));
      for (const k of ['cpu', 'gpu']) if (near[k] !== null) parts.push(h('circle', { cx: px, cy: y(near[k]), r: 4, fill: `var(--${k})`, stroke: 'var(--surface)', 'stroke-width': 2 }));
      tip.textContent = `${new Date(near.t * 1000).toLocaleTimeString('fr-FR')} : CPU ${round(near.cpu)} °C, GPU ${round(near.gpu)} °C`;
      tip.style.top = '10px'; tip.style.left = Math.min(Math.max(px - 110, L), w - 270) + 'px';
    }
    svg.replaceChildren(...parts);
  };
  box.addEventListener('pointermove', e => { at = e.clientX - box.getBoundingClientRect().left; draw(); });
  box.addEventListener('pointerleave', () => { at = null; draw(); });
  live.push(draw);
  return box;
}

/* ---------- Ventilation ---------- */
function fans() {
  const list = usedFans(), idle = (S.tick?.fans ?? []).filter(f => !isUsed(f));
  if (!list.length) return [h('h1', {}, 'Ventilation'), h('p', { class: 'muted' }, S.tick ? 'Aucun ventilateur pilotable détecté sur ce PC.' : 'Détection du matériel…')];
  const f = list.find(x => x.id === S.fan) ?? list[0]; S.fan = f.id;
  return [h('div', { class: 'split' },
    h('div', {}, h('div', { class: 'list' }, list.map(x => {
      const r = rotor(), info = h('span', { class: 'muted small num' });
      live.push(() => { const n = S.tick.fans.find(y => y.id === x.id); if (n) { r.set(n.rpm, n.duty); info.textContent = `${round(n.rpm)} tr/min, ${round(n.duty)} %`; } });
      return h('button', { 'aria-current': x.id === f.id, 'data-key': x.id, onclick: () => { S.fan = x.id; render(); } }, r.el, h('span', {}, fanName(x)), info);
    })), idle.length > 0 && h('p', { class: 'muted small', style: 'padding:14px 10px' }, `${idle.length} prise${idle.length > 1 ? 's' : ''} sans ventilateur : ${idle.map(x => x.name).join(', ')}`)),
    editor(f))];
}

function editor(f) {
  const c = S.config.fans[f.id]; if (!c) return h('div');
  const test = h('button', { class: 'btn', 'data-key': 'test-fan', onclick: () => { test.disabled = true; send({ t: 'test', id: f.id }); } });
  live.push(() => { const n = S.tick.fans.find(x => x.id === f.id); test.disabled = !!n?.testing; test.textContent = n?.testing ? 'À fond pendant 6 s…' : 'Repérer ce ventilateur'; });
  const temps = (S.tick?.temps ?? []).map(t => [t.id, `${t.name} (${t.device})`]);
  if (![...SOURCES, ...temps].some(s => s[0] === c.source)) temps.push([c.source, 'Sonde absente de ce PC']);
  const source = h('label', { class: 'field' }, 'Réagit à', h('select', { 'data-key': 'source', onchange: e => {
    const src = e.target.value, x0 = src.endsWith('.load') ? 0 : 20;
    const pts = clampPoints(c.points, x0, 100);
    const changed = pts.some((p, i) => p.x !== c.points[i].x);
    patchFan(f.id, changed ? { source: src, points: pts } : { source: src }, true);
  } },
    [...SOURCES, ...temps].map(([v, n]) => h('option', { value: v, selected: v === c.source }, n))));
  const floor = c.pump ? 60 : 0;
  return h('div', { class: 'stack' },
    h('div', { class: 'row between', style: 'flex-wrap:nowrap' }, h('input', { class: 'text', value: fanName(f), maxlength: 40, 'aria-label': 'Nom du ventilateur', 'data-key': 'name', onchange: e => patchFan(f.id, { name: e.target.value.trim() || null }, true) }), test),
    f.faulty && h('p', { class: 'note' }, 'Ce ventilateur refuse les commandes. Il reste géré par son pilote jusqu’au prochain démarrage de HWCTRL.'),
    segmented('Mode', [['auto', 'Auto'], ['fixed', 'Vitesse fixe'], ['curve', 'Courbe']], c.mode, mode => patchFan(f.id, { mode }, true)),
    c.mode === 'auto' && h('p', { class: 'muted' }, f.isGpu ? 'Le pilote graphique règle la vitesse et arrête les ventilateurs au repos.' : 'La carte mère règle la vitesse, selon les réglages du BIOS.'),
    c.mode === 'fixed' && slider('Vitesse', Math.max(floor, c.fixed), Math.max(floor, c.min), 100, ' %', fixed => patchFan(f.id, { fixed })),
    c.mode === 'curve' && source, c.mode === 'curve' && curve(f, c),
    c.mode === 'curve' && h('p', { class: 'muted small' }, 'Faites glisser les points. Double-clic pour en ajouter ou en retirer un. Au clavier : flèches pour déplacer (Maj : de 5 en 5), + pour ajouter, Suppr pour retirer.'),
    c.mode !== 'auto' && slider('Vitesse minimale', Math.max(floor, c.min), floor, 100, ' %', min => {
      const clamped = Math.max(floor, min);
      const raise = c.mode === 'fixed' && clamped > c.fixed;
      patchFan(f.id, raise ? { min: clamped, fixed: clamped } : { min: clamped });
      if (c.mode === 'fixed') {
        const speedInput = main.querySelector('input[data-key="Vitesse"]');
        if (speedInput) {
          speedInput.min = String(clamped);
          if (raise) {
            speedInput.value = String(clamped);
            const out = speedInput.nextElementSibling;
            if (out) out.textContent = round(clamped) + ' %';
          }
        }
      }
    }),
    !f.isGpu && toggle('C’est une pompe de watercooling', 'Les profils n’y touchent pas et elle ne descend jamais sous 60 %.', c.pump, pump => patchFan(f.id, { pump }, true)));
}

function curve(f, c) {
  const load = c.source.endsWith('.load'), x0 = load ? 0 : 20, x1 = 100, unit = load ? ' %' : '°';
  const W = 760, H = 330, L = 46, R = 18, T = 18, B = 30;
  const X = v => L + (W - L - R) * (v - x0) / (x1 - x0), Y = v => T + (H - T - B) * (1 - v / 100);
  const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
  const svg = h('svg', { class: 'curve', viewBox: `0 0 ${W} ${H}` });
  let pts = clampPoints(c.points, x0, x1);
  const save = () => patchFan(f.id, { points: pts.map(p => ({ ...p })) });
  const at = e => { const p = new DOMPoint(e.clientX, e.clientY).matrixTransform(svg.getScreenCTM().inverse()); return { x: Math.round(clamp(x0 + (p.x - L) / (W - L - R) * (x1 - x0), x0, x1)), y: Math.round(clamp((1 - (p.y - T) / (H - T - B)) * 100, 0, 100)) }; };
  const move = (i, x, y) => { pts[i] = { x: clamp(x, i ? pts[i - 1].x + 1 : x0, i < pts.length - 1 ? pts[i + 1].x - 1 : x1), y: clamp(y, 0, 100) }; draw(); save(); };
  const value = v => { if (v <= pts[0].x) return pts[0].y; for (let i = 1; i < pts.length; i++) if (v <= pts[i].x) { const a = pts[i - 1], b = pts[i]; return a.y + (b.y - a.y) * (v - a.x) / (b.x - a.x || 1); } return pts.at(-1).y; };
  const now = h('g');
  live.push(() => {
    const v = resolve(c.source); if (v === null) return now.replaceChildren();
    const x = clamp(v, x0, x1), y = Math.max(value(v), c.pump ? 60 : 0, S.config.fans[f.id].min), right = X(x) > W - 90;
    now.replaceChildren(h('line', { class: 'now', x1: X(x), x2: X(x), y1: T, y2: H - B }), h('circle', { class: 'dot', cx: X(x), cy: Y(y), r: 6 }),
      h('text', { x: X(x) + (right ? -10 : 10), y: H - B - 10, 'text-anchor': right ? 'end' : 'start', style: 'fill:var(--text)' }, round(v) + unit));
  });
  function draw() {
    const focus = [...svg.querySelectorAll('.pt')].indexOf(document.activeElement);
    const parts = [];
    for (let v = 0; v <= 100; v += 25) parts.push(h('line', { class: 'grid', x1: L, x2: W - R, y1: Y(v), y2: Y(v) }), h('text', { x: L - 8, y: Y(v) + 4, 'text-anchor': 'end' }, v + ' %'));
    for (let v = x0; v <= x1; v += 20) parts.push(h('text', { x: X(v), y: H - 9, 'text-anchor': 'middle' }, v + unit));
    const d = `M${X(x0)} ${Y(pts[0].y)}` + pts.map(p => `L${X(clamp(p.x, x0, x1))} ${Y(p.y)}`).join('') + `L${X(x1)} ${Y(pts.at(-1).y)}`;
    parts.push(h('path', { class: 'area', d: d + `L${X(x1)} ${Y(0)}L${X(x0)} ${Y(0)}Z` }), h('path', { class: 'line', d }), now);
    pts.forEach((p, i) => {
      const grab = e => {
        e.preventDefault();
        dragging = true;
        e.target.focus?.();
        const m = ev => { const q = at(ev); move(i, q.x, q.y); };
        const up = () => {
          removeEventListener('pointermove', m);
          removeEventListener('pointerup', up);
          removeEventListener('pointercancel', up);
          dragging = false;
          if (stale) render();
        };
        addEventListener('pointermove', m);
        addEventListener('pointerup', up);
        addEventListener('pointercancel', up);
      };
      const remove = e => { e.stopPropagation(); if (pts.length > 2) { pts.splice(i, 1); draw(); save(); } };
      // Ajoute au milieu du segment qui suit ce point (qui le précède, pour le dernier).
      const add = () => {
        const j = Math.min(i, pts.length - 2), a = pts[j], b = pts[j + 1];
        if (pts.length >= 12 || b.x - a.x < 2) return;
        pts.splice(j + 1, 0, { x: Math.round((a.x + b.x) / 2), y: Math.round((a.y + b.y) / 2) }); draw(); save();
      };
      const key = e => { const s = e.shiftKey ? 5 : 1, k = { ArrowLeft: [-s, 0], ArrowRight: [s, 0], ArrowUp: [0, s], ArrowDown: [0, -s] }[e.key]; if (k) { e.preventDefault(); move(i, p.x + k[0], p.y + k[1]); } else if (e.key === 'Delete') remove(e); else if (e.key === '+' || e.key === 'Insert') { e.preventDefault(); add(); } };
      const pos = { cx: X(clamp(p.x, x0, x1)), cy: Y(p.y) };
      parts.push(h('circle', { class: 'hit', ...pos, r: 18, onpointerdown: grab, ondblclick: remove }),
        h('circle', { class: 'pt', ...pos, r: 7, tabindex: 0, role: 'slider', 'data-key': 'pt' + i,'aria-label': `Point ${i + 1}`, 'aria-valuenow': p.y, 'aria-valuetext': `${p.x}${unit} : ${p.y} %`, onpointerdown: grab, ondblclick: remove, onkeydown: key }));
    });
    svg.replaceChildren(...parts);
    if (focus >= 0) svg.querySelectorAll('.pt')[Math.min(focus, pts.length - 1)]?.focus();
  }
  svg.addEventListener('dblclick', e => { if (pts.length >= 12) return; const p = at(e); if (pts.some(q => Math.abs(q.x - p.x) < 2)) return; pts.push(p); pts.sort((a, b) => a.x - b.x); draw(); save(); });
  draw();
  return svg;
}

/* ---------- Lumière ---------- */
function rivalsNote() {
  const r = S.rivals, fix = r.list.filter(x => x.fix);
  if (r.busy) return h('p', { class: 'note' }, 'Changement en cours, puis nouvelle recherche des appareils…');
  if (!r.list.length) return r.error ? h('p', { class: 'note' }, r.error) : null;
  const box = h('div', { class: 'note row between' },
    h('div', { class: 'grow' }, h('strong', {}, r.list.length > 1 ? 'D’autres programmes commandent ces LED' : 'Un autre programme commande ces LED'),
      h('ul', {}, r.list.map(x => h('li', {}, x.name, x.advice && ` : ${x.advice}`))),
      h('p', { class: 'muted small' }, 'Ils effacent les couleurs choisies ici, surtout sur la mémoire. Vous pourrez les réactiver depuis la page Matériel.')),
    fix.length > 0 && h('button', { class: 'btn', 'data-key': 'rivals-off', onclick: () => send({ t: 'rivals', on: false }) }, fix.length > 1 ? 'Les désactiver' : 'Le désactiver'));
  return r.error ? h('div', { class: 'stack' }, h('p', { class: 'note' }, r.error), box) : box;
}

function light() {
  const l = S.config.light, driven = S.devices.filter(d => d.live);
  const head = h('div', { class: 'row between' }, h('h1', {}, 'Lumière'), toggle('Allumée', null, l.on, on => { flushQueue('fx'); l.on = on; send({ t: 'light', patch: { on } }); render(); }));
  if (S.state === 'missing') return [head, h('p', { class: 'note' }, 'Le moteur RGB est absent du dossier du programme (engine\\OpenRGB). Récupérez l’archive complète de HWCTRL.')];
  if (S.state === 'failed') return [head, rivalsNote(), h('div', { class: 'note row between' }, 'Le moteur RGB s’est arrêté plusieurs fois de suite.', h('button', { class: 'btn', 'data-key': 'rescan', onclick: () => send({ t: 'rescan' }) }, 'Relancer'))];
  if (!driven.length) return [head, rivalsNote(), S.state === 'starting' ? h('p', { class: 'muted' }, 'Recherche des appareils lumineux…') : h('div', { class: 'row' }, h('p', { class: 'muted' }, 'Aucun appareil RGB compatible détecté.'), h('button', { class: 'btn', 'data-key': 'rescan', onclick: () => send({ t: 'rescan' }) }, 'Chercher à nouveau'))];

  if (!driven.some(d => d.key === S.target)) S.target = '';
  const own = l.overrides[S.target];
  let fx = S.target && own ? own : l.effect;
  const uses = EFFECTS[fx.kind];
  const apply = (patch, redraw) => {
    fx = { ...fx, ...patch };
    if (S.target) l.overrides[S.target] = fx; else l.effect = fx;
    l.on = true;
    const device = S.target; later('fx' + device, () => ({ t: 'effect', device, effect: fx }));
    if (redraw) render();
  };
  const stage = driven.flatMap(d => d.zones.filter(z => z.leds > 0).map(z => ({ d, z, i: d.zones.indexOf(z), canvas: h('canvas') })));
  const tiles = Object.entries(EFFECTS).map(([kind, [name]]) => ({ kind, name, canvas: h('canvas') }));
  onLeds = () => { for (const s of stage) paintLeds(s.canvas, S.leds[s.d.key]?.[s.i] ?? ''); if (S.previews) for (const t of tiles) paintSmooth(t.canvas, S.previews[t.kind]); };
  const colors = h('div', { class: 'swatches' }, fx.colors.map((c, i) => h('input', { type: 'color', value: c, 'aria-label': `Couleur ${i + 1}`, 'data-key': 'color' + i, oninput: e => apply({ colors: fx.colors.map((x, j) => j === i ? e.target.value : x) }) })),
    fx.colors.length < 5 && h('button', { class: 'btn', 'data-key': 'color-add', 'aria-label': 'Ajouter une couleur', onclick: () => {
      const next = [...fx.colors, '#FFFFFF'];
      apply({ colors: next }, true);
      if (next.length >= 5) document.querySelector('[data-key="color-del"]')?.focus({ preventScroll: true });
    } }, 'Ajouter'),
    fx.colors.length > 1 && h('button', { class: 'btn', 'data-key': 'color-del', 'aria-label': 'Retirer la dernière couleur', onclick: () => {
      const next = fx.colors.slice(0, -1);
      apply({ colors: next }, true);
      if (next.length <= 1) document.querySelector('[data-key="color0"]')?.focus({ preventScroll: true });
    } }, 'Retirer'));
  const follow = kind => h('label', { class: 'field' }, 'Suit', h('select', { 'data-key': 'fx-source', onchange: e => apply({ source: e.target.value }, true) },
    SOURCES.filter(s => s[0].endsWith(kind)).map(([v, n]) => h('option', { value: v, selected: v === fx.source }, n))));
  return [head, rivalsNote(),
    h('section', { class: 'stage', 'aria-label': 'Aperçu en direct' }, stage.map(s => h('div', {}, h('span', { class: 'small' }, s.d.zones.length > 1 ? s.z.name : s.d.name), s.canvas,
      h('button', { class: 'btn', 'data-key': `identify-${s.d.key}-${s.z.index}`, disabled: !l.on, title: l.on ? 'Fait clignoter cette partie en blanc pendant 6 secondes' : 'Allumez la lumière pour repérer les zones', 'aria-label': `Repérer ${s.d.zones.length > 1 ? s.z.name : s.d.name}`, onclick: () => send({ t: 'identify', device: s.d.key, zone: s.z.index }) }, 'Repérer')))),
    driven.length > 1 && h('div', { class: 'row' }, segmented('Appareil', [['', 'Tous les appareils'], ...driven.map(d => [d.key, TYPES[d.type] ?? d.name])], S.target, k => { S.target = k; render(); }),
      S.target && (own ? h('button', { class: 'btn', 'data-key': 'fx-common', onclick: () => { queue.delete('fx' + S.target); delete l.overrides[S.target]; send({ t: 'effect', device: S.target, effect: null }); render(); } }, 'Suivre l’effet commun') : h('span', { class: 'muted small' }, 'Suit l’effet commun. Choisissez-en un autre pour l’en détacher.'))),
    h('section', { class: 'effects', 'aria-label': 'Effets' }, tiles.map(t => h('button', { class: 'effect', 'aria-pressed': String(l.on && fx.kind === t.kind), 'data-key': t.kind, onclick: () => {
      const want = t.kind === 'temperature' ? '.temp' : t.kind === 'load' ? '.load' : null;
      apply({ kind: t.kind, ...(want && !fx.source.endsWith(want) ? { source: 'cpu' + want } : {}) }, true);
    } }, t.canvas, t.name))),
    h('section', {},
      uses.includes('colors') && h('div', { class: 'field' }, 'Couleurs', colors),
      uses.includes('temp') && follow('.temp'), uses.includes('load') && follow('.load'),
      uses.includes('speed') && slider('Vitesse', fx.speed, 0, 100, ' %', speed => apply({ speed })),
      slider('Luminosité', l.brightness, 0, 100, ' %', b => { l.brightness = b; later('bright', () => ({ t: 'light', patch: { brightness: b } })); }),
      uses.includes('dir') && h('div', { style: 'margin-top:10px' }, toggle('Sens inverse', null, fx.reverse, reverse => apply({ reverse })))),
  ];
}

/* ---------- Matériel ---------- */
function system() {
  const t = S.tick, parts = [['Processeur', t?.cpu?.name], ['Carte graphique', t?.gpu?.name], ['Carte mère', t?.board], ['Mémoire', t?.ram && `${Math.round(t.ram.totalGb)} Go`]].filter(p => p[1]);
  const temps = h('tbody', {}, !t && h('tr', {}, h('td', { colspan: 3, class: 'muted' }, 'Détection du matériel…'))), headers = S.devices.filter(d => d.live).flatMap(d => d.zones.filter(z => z.max > z.min).map(z => [d, z]));
  const noDevice = { starting: 'Recherche des appareils lumineux…', missing: 'Le moteur RGB est absent du dossier du programme (engine\\OpenRGB).', failed: 'Le moteur RGB a échoué à plusieurs reprises.' }[S.state] ?? 'Aucun appareil RGB compatible détecté.';
  live.push(() => temps.replaceChildren(...(S.tick.temps.length
    ? S.tick.temps.map(x => h('tr', {}, h('td', {}, x.name), h('td', { class: 'muted' }, x.device), h('td', { class: 'num' }, round(x.value) + ' °C')))
    : [h('tr', {}, h('td', { colspan: 3, class: 'muted' }, 'Aucune sonde de température compatible détectée.'))])));
  return [h('h1', {}, 'Matériel'),
    !S.pawnio && pawnioBanner(),
    h('div', { class: 'cols' },
      h('section', { class: 'stack' }, h('h2', {}, 'Composants'), parts.length ? h('table', {}, h('tbody', {}, parts.map(([k, v]) => h('tr', {}, h('td', { class: 'muted' }, k), h('td', {}, v))))) : h('p', { class: 'muted' }, t ? 'Aucun composant détecté.' : 'Détection du matériel…')),
      h('section', { class: 'stack' }, h('div', { class: 'row between' }, h('h2', {}, 'Appareils lumineux'), h('button', { class: 'btn', 'data-key': 'rescan', disabled: S.state === 'starting', onclick: () => send({ t: 'rescan' }) }, S.state === 'starting' ? 'Recherche…' : 'Chercher à nouveau')),
        S.devices.length ? h('table', {}, h('tbody', {}, S.devices.map(d => h('tr', {}, h('td', {}, d.name), h('td', { class: 'muted' }, d.live ? `${d.zones.reduce((a, z) => a + z.leds, 0)} LED` : 'Non pilotable en direct'))))) : h('p', { class: 'muted' }, noDevice)),
      headers.length > 0 && h('section', { class: 'stack' }, h('h2', {}, 'Longueur des prises ARGB'), h('p', { class: 'muted small' }, 'La carte mère ne sait pas combien de LED y sont branchées. Augmentez jusqu’à ce que la dernière s’allume.'),
        !S.config.light.on && h('div', { class: 'note row between' },
          h('span', {}, 'La lumière est éteinte : rien ne s’allumera pendant le réglage.'),
          h('button', { class: 'btn', 'data-key': 'argb-light-on', onclick: () => { S.config.light.on = true; send({ t: 'light', patch: { on: true } }); render(); } }, 'Allumer la lumière')),
        h('table', {}, h('tbody', {}, headers.map(([d, z]) => h('tr', {}, h('td', {}, z.name), h('td', {}, h('input', { class: 'count num', type: 'number', min: z.min, max: z.max, value: z.leds, 'aria-label': `Nombre de LED, ${z.name}`, 'data-key': d.key + z.index, onchange: e => send({ t: 'zone', device: d.key, zone: z.index, leds: Math.min(z.max, Math.max(z.min, Math.round(+e.target.value) || 0)) }) }))))))),
      (S.rivals.suspended > 0 || S.rivals.error) && h('section', { class: 'stack' }, h('h2', {}, 'Programmes désactivés'),
        S.rivals.suspended > 0 && h('p', { class: 'muted small' }, 'HWCTRL a désactivé d’autres programmes d’éclairage pour garder la main sur les LED.'),
        S.rivals.error && h('p', { class: 'note' }, S.rivals.error),
        S.rivals.suspended > 0 && h('button', { class: 'btn', 'data-key': 'rivals-on', disabled: S.rivals.busy, onclick: () => send({ t: 'rivals', on: true }) }, 'Les réactiver')),
      h('section', { class: 'stack' }, h('h2', {}, 'Programme'),
        toggle('Démarrer avec Windows', S.demo ? 'Désactivé en mode démonstration.' : 'S’ouvre discrètement dans la zone de notification.', S.autostart, on => send({ t: 'autostart', on }), S.demo || S.autostartLoading),
        S.autostartError && h('p', { class: 'note' }, S.autostartError),
        toggle('Continuer en arrière-plan à la fermeture', 'Sinon, fermer la fenêtre rend les ventilateurs au BIOS.', S.config.closeToTray, on => send({ t: 'closeToTray', on }))),
      participation()),
    h('section', { class: 'stack' }, h('h2', {}, 'Températures'), h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, 'Sonde'), h('th', {}, 'Composant'), h('th', {}, 'Valeur'))), temps)),
  ];
}

/* ---------- Participation ---------- */
const participate = on => send({ t: 'participate', on });
const facts = () => h('dl', { class: 'facts' },
  h('div', {}, h('dt', {}, 'Logiciel'), h('dd', {}, 'HWCTRL ' + S.telemetry.version)),
  h('div', {}, h('dt', {}, 'Numéro de l’installation'), h('dd', {}, 'tiré au hasard, pour ne pas vous compter deux fois')));
const privacy = () => h('p', { class: 'muted small' }, 'Comme pour toute connexion, ping.zrx.one voit passer votre adresse IP. Elle n’est pas enregistrée avec ces chiffres. Les totaux sont publics : ',
  h('button', { class: 'link', 'data-key': 'figures', onclick: () => send({ t: 'figures' }) }, 'les voir'), '.');

/** La question du premier lancement, seule à l'écran. */
function question() {
  const answer = on => e => { for (const b of e.target.parentElement.children) b.disabled = true; participate(on); };
  return [h('section', { class: 'question stack' },
    h('h1', { tabindex: -1 }, 'Voulez-vous être compté parmi les utilisateurs ?'),
    h('p', {}, 'HWCTRL est un logiciel libre : personne ne sait combien de gens s’en servent. Avec votre accord, il envoie ceci à ping.zrx.one, une fois par semaine au plus :'),
    facts(),
    h('p', {}, h('strong', {}, 'Ça ne révèle pas grand-chose.'), ' Ni votre nom, ni vos composants, ni vos températures.'),
    h('p', {}, h('strong', {}, 'C’est utile à la communauté.'), ' On voit que le projet sert vraiment, et quelles versions sont encore installées.'),
    h('p', {}, h('strong', {}, 'Vous pouvez arrêter à tout moment'), ' dans la page Matériel. Votre installation est alors retirée des chiffres.'),
    S.telemetry.error && h('p', { class: 'note' }, S.telemetry.error),
    h('div', { class: 'row' },
      h('button', { class: 'btn main', 'data-key': 'yes', onclick: answer(true) }, 'Oui, participer'),
      h('button', { class: 'btn', 'data-key': 'no', onclick: answer(false) }, 'Non merci'),
      S.telemetry.error && h('button', { class: 'btn', 'data-key': 'dismiss-question', onclick: () => send({ t: 'participateDismiss' }) }, 'Continuer pour cette session')),
    privacy())];
}

function participation() {
  const s = S.telemetry; if (!s?.available) return null;
  const last = s.lastSentAt ? `Dernier envoi le ${new Date(s.lastSentAt).toLocaleDateString('fr-FR', { dateStyle: 'long' })}.` : 'Le premier envoi n’est pas encore passé.';
  return h('section', { class: 'stack' }, h('h2', {}, 'Participation'),
    toggle('Être compté parmi les utilisateurs', s.enabled ? last : 'Rien n’est envoyé.', s.enabled, participate),
    h('p', { class: 'muted small' }, 'Une fois par semaine au plus, HWCTRL envoie son nom, sa version et un numéro tiré au hasard. Rien sur vous ni sur votre PC.'), privacy());
}

/* ---------- Affichage ---------- */
const VIEWS = { overview, fans, light, system };
let lastAskError = null;
function render() {
  if (!S.config || !S.telemetry) return;
  if (dragging) { stale = true; return; }
  stale = false;
  const focus = document.activeElement?.dataset?.key, scroll = main.scrollTop;
  live = []; onLeds = null;
  const ask = S.telemetry.ask, entering = ask && !document.body.classList.contains('asking');
  const askError = S.telemetry.error ?? null;
  document.body.classList.toggle('asking', ask);
  if (ask) {
    if (!entering && askError === lastAskError) return; // déjà à l'écran : les mesures qui arrivent ne la redessinent pas
    lastAskError = askError;
    main.replaceChildren(...question());
    return main.querySelector('h1').focus();
  }
  lastAskError = null;
  document.getElementById('nav').replaceChildren(...Object.entries(PAGES).map(([id, name]) => h('a', { href: '#' + id, 'data-key': 'nav-' + id, 'aria-current': id === S.page && 'page' }, name)));
  main.replaceChildren(...VIEWS[S.page]().filter(Boolean));
  main.scrollTop = scroll;
  if (focus) document.querySelector(`[data-key="${CSS.escape(focus)}"]`)?.focus({ preventScroll: true });
  if (S.tick) live.forEach(f => f());
  onLeds?.();
  tint(); // les rotors viennent d'être recréés, et des couleurs inchangées ne sont pas renvoyées
}
const tint = () => tintRotors(S.config?.light.on ? Object.values(S.leds).flat().join('') : '');

let shape = '';
function receive(m) {
  if (m.t === 'catalog') {
    PROFILES = m.profiles.map(p => [p.id, p.label]);
    PROFILE_HINTS = Object.fromEntries(m.profiles.map(p => [p.id, p.hint]));
    SOURCES = m.sources;
    EFFECTS = Object.fromEntries(m.effects.map(e => [e.id, [e.label, ...e.options]]));
    render();
  } else if (m.t === 'config') {
    // Une modification locale est encore en route : sa confirmation suivra.
    if (queue.size) return;
    const same = S.config && JSON.stringify([S.config, S.autostart, S.autostartLoading, S.autostartError, S.demo, S.pawnio]) === JSON.stringify([m.config, m.autostart, !!m.autostartLoading, m.autostartError ?? null, !!m.demo, m.pawnio]);
    Object.assign(S, { config: m.config, autostart: m.autostart, autostartLoading: !!m.autostartLoading, autostartError: m.autostartError ?? null, demo: !!m.demo, pawnio: m.pawnio });
    if (!same && !main.querySelector('input[type=range]:active, input[type=color]:focus')) render();
  } else if (m.t === 'telemetry') { S.telemetry = m; render(); }
  else if (m.t === 'rivals') { S.rivals = m; if (!hasFocus()) render(); else stale = true; }
  else if (m.t === 'devices') { S.devices = m.devices; S.state = m.state; if (!hasFocus()) render(); else stale = true; }
  else if (m.t === 'tick') {
    S.tick = m;
    const now = Date.now() / 1000;
    // En cas d'erreur de lecture, les mesures reçues sont les anciennes : la courbe s'interrompt.
    if (m.cpu || m.gpu) S.history.push({ t: now, cpu: m.error ? null : m.cpu?.temp ?? null, gpu: m.error ? null : m.gpu?.temp ?? null });
    while (S.history.length && S.history[0].t < now - SPAN - 5) S.history.shift();
    const next = JSON.stringify([!!m.cpu, m.temps.length, m.fans.map(f => [f.id, f.faulty, S.config && isUsed(f)])]);
    if (next !== shape && !main.querySelector('input:focus, select:focus')) { shape = next; render(); } else live.forEach(f => f());
    const alert = document.getElementById('alert'), text = m.critical ? 'Température critique : ventilateurs pilotés à fond.' : m.error ? 'Lecture du matériel impossible : ' + m.error : '';
    alert.hidden = !text; if (alert.textContent !== text) alert.textContent = text;
  } else if (m.t === 'leds') {
    S.leds = m.devices;
    if (m.previews) S.previews = m.previews;
    tint();
    onLeds?.();
  }
}

function route() { const p = location.hash.slice(1); S.page = VIEWS[p] ? p : 'overview'; send({ t: 'page', page: S.page }); main.scrollTop = 0; render(); }
addEventListener('hashchange', route);
addEventListener('resize', () => onLeds?.()); // les LED sont dessinées à la largeur du canvas
window.chrome?.webview?.addEventListener('message', e => receive(e.data));
route();
send({ t: 'ready' });
