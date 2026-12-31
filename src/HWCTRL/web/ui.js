'use strict';
// Petites briques d'interface, sans dépendance.
const SVG = 'http://www.w3.org/2000/svg';
const svgTags = new Set(['svg', 'path', 'circle', 'line', 'text', 'use', 'g', 'rect']);

function h(tag, props = {}, ...children) {
  const el = svgTags.has(tag) ? document.createElementNS(SVG, tag) : document.createElement(tag);
  for (const [k, v] of Object.entries(props)) {
    if (v === null || v === undefined || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'value' || k === 'checked' || k === 'disabled') el[k] = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  el.append(...children.flat().filter(c => c !== null && c !== undefined && c !== false));
  return el;
}

const send = m => window.chrome?.webview?.postMessage(m);
const round = v => v === null || v === undefined ? '–' : Math.round(v).toLocaleString('fr-FR');

const segmented = (label, options, value, pick) => h('div', { class: 'seg', role: 'group', 'aria-label': label },
  options.map(([id, name, disabled]) => h('button', { 'aria-pressed': String(id === value), 'data-key': label + id, disabled, onclick: () => pick(id) }, name)));

function slider(label, value, min, max, unit, change) {
  const out = h('output', { class: 'num' }, round(value) + unit);
  return h('label', { class: 'field' }, label,
    h('input', { type: 'range', min, max, step: 1, value, 'data-key': label, oninput: e => { out.textContent = e.target.value + unit; change(+e.target.value); } }), out);
}

const toggle = (label, hint, checked, change, disabled) => h('label', { class: 'option' },
  h('input', { type: 'checkbox', role: 'switch', class: 'switch', checked, disabled, 'data-key': label, onchange: e => change(e.target.checked) }),
  h('span', {}, label, hint && h('div', { class: 'muted small' }, hint)));

// Rotors : l'angle avance selon le régime réel, ralenti pour rester lisible.
const rotors = new Set();
const still = matchMedia('(prefers-reduced-motion: reduce)');
function rotor() {
  const spin = h('svg', { class: 'spin', viewBox: '-50 -50 100 100' }, h('use', { href: '#blades', x: -50, y: -50, width: 100, height: 100 }));
  const length = 2 * Math.PI * 47;
  const duty = h('circle', { class: 'duty', r: 47, 'stroke-dasharray': length, 'stroke-dashoffset': length, transform: 'rotate(-90)' });
  const el = h('span', { class: 'rotor', 'aria-hidden': 'true' }, spin,
    h('svg', { viewBox: '-50 -50 100 100' }, h('circle', { class: 'track', r: 47 }), duty, h('circle', { class: 'hub', r: 9 })));
  const r = { el, spin, rpm: 0, shown: 0, angle: 0, set(rpm, pct) { r.rpm = rpm ?? 0; duty.setAttribute('stroke-dashoffset', length * (1 - (pct ?? 0) / 100)); duty.style.opacity = pct > 0 ? 1 : 0; } };
  rotors.add(r);
  return r;
}
// Chaque rotor prend la couleur d'une LED réelle, réparties le long de tout l'éclairage.
function tintRotors(hex) {
  const list = [];
  for (const r of rotors) {
    if (!r.el.isConnected) { rotors.delete(r); continue; }
    list.push(r);
  }
  const n = hex.length / 6;
  list.forEach((r, i) => {
    const o = Math.floor((i + 0.5) / list.length * n) * 6, v = n ? parseInt(hex.slice(o, o + 6), 16) : 0;
    const c = [v >> 16, v >> 8 & 255, v & 255], peak = Math.max(...c);
    // Teinte conservée, luminosité remontée : un rotor reste visible même quand sa LED est presque éteinte.
    r.el.style.setProperty('--lamp', peak > 8 ? `rgb(${c.map(x => Math.round(x * Math.max(1, 120 / peak))).join(' ')})` : '#7C88A8');
  });
}
let before = performance.now();
(function turn(now) {
  const dt = Math.min(0.1, (now - before) / 1000); before = now;
  const animate = !still.matches;
  for (const r of rotors) {
    if (!r.el.isConnected) { rotors.delete(r); continue; }
    if (!animate) continue;
    r.shown += (r.rpm - r.shown) * Math.min(1, dt * 2);
    r.angle = (r.angle + r.shown * 0.16 * dt) % 360;
    r.spin.style.transform = `rotate(${r.angle}deg)`;
  }
  requestAnimationFrame(turn);
})(before);

// LED : une couleur hexadécimale de 6 caractères par LED.
const pixels = hex => { const a = []; for (let i = 0; i < hex.length; i += 6) a.push('#' + hex.slice(i, i + 6)); return a; };
function paintSmooth(canvas, hex) {
  const p = pixels(hex); if (!p.length) return;
  if (canvas.width !== p.length) { canvas.width = p.length; canvas.height = 1; }
  const c = canvas.getContext('2d');
  p.forEach((x, i) => { c.fillStyle = x; c.fillRect(i, 0, 1, 1); });
}
function paintLeds(canvas, hex) {
  const p = pixels(hex), w = Math.round(canvas.clientWidth * devicePixelRatio), t = Math.round(12 * devicePixelRatio);
  if (canvas.width !== w || canvas.height !== t) { canvas.width = w; canvas.height = t; }
  const c = canvas.getContext('2d'); c.clearRect(0, 0, w, t);
  const step = Math.min(w / p.length, 34 * devicePixelRatio), gap = step > 6 ? 2 * devicePixelRatio : step > 3 ? 1 : 0;
  p.forEach((x, i) => { c.fillStyle = x; c.fillRect(i * step, 0, step - gap, t); });
}
