import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const read = name => fs.readFileSync(new URL(`../../src/HWCTRL/web/${name}`, import.meta.url), 'utf8');

const SOURCES = [['cpu.temp', 'Processeur'], ['gpu.temp', 'Carte graphique'], ['max.temp', 'Le plus chaud'], ['cpu.load', 'Charge CPU'], ['gpu.load', 'Charge GPU']];
const EFFECTS = [
  { id: 'static', label: 'Fixe', options: ['colors'] },
  { id: 'wave', label: 'Vague', options: ['speed', 'dir'] },
  { id: 'temperature', label: 'Température', options: ['temp'] },
  { id: 'load', label: 'Charge', options: ['load'] },
];
const fan = (id, more = {}) => ({ id, name: `Prise ${id}`, rpm: 1000, duty: 40, isGpu: false, ...more });
const setting = (more = {}) => ({ mode: 'auto', fixed: 40, min: 20, source: 'cpu.temp', points: [{ x: 30, y: 20 }, { x: 50, y: 50 }, { x: 80, y: 90 }], pump: false, seen: false, ...more });
const strip = (key, more = {}) => ({ key, name: `Bande ${key}`, type: 'Ledstrip', live: true, zones: [{ index: 0, name: 'Zone', leds: 10, min: 0, max: 0 }], ...more });

/** Ouvre une page de l'interface dans un DOM minimal ; les minuteries partent avec elapse(). */
function open(page, { fans = [], settings = {}, tick = {}, config = {}, light = {}, effect = {}, devices = [], rivals, pawnio = true } = {}) {
  const context2d = { clearRect() {}, fillRect() {} };
  const element = tag => ({
    tagName: tag, children: [], attrs: {}, events: {}, dataset: {}, style: { setProperty() {} }, scrollTop: 0, isConnected: true, clientWidth: 100,
    classList: { contains: () => false, toggle() {} },
    setAttribute(k, v) { this.attrs[k] = String(v); },
    addEventListener(k, f) { this.events[k] = f; },
    append(...nodes) { this.children.push(...nodes); },
    replaceChildren(...nodes) { this.children = nodes; },
    querySelector: () => null,
    querySelectorAll: () => [],
    getContext: () => context2d,
  });
  const byId = { main: element('main'), nav: element('nav'), alert: element('div') };
  const sent = [], timers = [];
  let receive;
  const context = vm.createContext({
    window: { chrome: { webview: { postMessage: m => sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => { receive = data => f({ data }); } } } },
    document: { getElementById: id => byId[id], createElement: element, createElementNS: (_, tag) => element(tag), body: element('body'), activeElement: null, querySelector: () => null },
    location: { hash: '#' + page },
    addEventListener() {},
    requestAnimationFrame() {},
    devicePixelRatio: 1,
    matchMedia: () => ({ matches: true }),
    performance: { now: () => 0 },
    setTimeout: f => timers.push(f),
  });
  vm.runInContext(read('ui.js'), context);
  vm.runInContext(read('app.js'), context);
  receive({ t: 'catalog', profiles: [{ id: 'quiet', label: 'Silence', hint: 'Au plus bas.' }, { id: 'custom', label: 'Perso', hint: 'Vos réglages.' }], sources: SOURCES, effects: EFFECTS });
  receive({ t: 'telemetry', available: false, ask: false });
  receive({ t: 'devices', state: 'ready', devices });
  if (rivals) receive({ t: 'rivals', list: [], busy: false, suspended: 0, error: null, ...rivals });
  receive({
    t: 'config', autostart: false, demo: false, pawnio,
    config: {
      profile: 'quiet', customFans: true, closeToTray: true, ...config,
      fans: Object.fromEntries(fans.map(f => [f.id, setting(settings[f.id])])),
      light: { on: true, brightness: 100, overrides: {}, effect: { kind: 'static', colors: ['#FF0000', '#00FF00'], speed: 50, reverse: false, source: 'cpu.temp', ...effect }, ...light },
    },
  });
  receive({ t: 'tick', cpu: { name: 'CPU', temp: 45, load: 10, power: 20, clock: 3000 }, gpu: null, board: 'Carte', ram: null, temps: [], fans, ...tick });
  sent.length = 0;

  const all = (pred, node = byId.main) => !node || typeof node !== 'object' ? []
    : [...(pred(node) ? [node] : []), ...(node.children ?? []).flatMap(c => all(pred, c))];
  const textOf = node => typeof node === 'object' && node ? node.textContent ?? (node.children ?? []).map(textOf).join(' ') : String(node ?? '');
  const control = key => all(n => n.attrs?.['data-key'] === key)[0];
  return {
    sent, control, all, receive, textOf,
    text: () => textOf(byId.main),
    alert: byId.alert,
    nav: byId.nav,
    profile: () => vm.runInContext('S.config.profile', context),
    fire: (key, event, target = {}) => control(key).events[event]({ target, preventDefault() {}, stopPropagation() {} }),
    press: (key, name, shiftKey = false) => control(key).events.keydown({ key: name, shiftKey, preventDefault() {}, stopPropagation() {} }),
    elapse: () => timers.splice(0).forEach(f => f()),
    points: () => all(n => n.attrs?.class === 'pt').map(n => n.attrs['aria-valuetext']),
  };
}

/* ---------- Ventilation ---------- */
const oneFan = (settings, more = {}, options = {}) => open('fans', { fans: [fan('f1', more)], settings: { f1: settings }, ...options });

test('fans: a header is listed when it spins, was seen spinning, or belongs to the graphics card', () => {
  const page = open('fans', {
    fans: [fan('spin'), fan('seen', { rpm: 0 }), fan('gpu', { rpm: 0, isGpu: true }), fan('idle', { rpm: 0 })],
    settings: { seen: { seen: true } },
  });

  for (const id of ['spin', 'seen', 'gpu']) assert.ok(page.control(id), id);
  assert.equal(page.control('idle'), undefined);
  assert.match(page.text(), /1 prise sans ventilateur : Prise idle/);
});

test('fans: each row shows its own readings and the clicked fan becomes the current one', () => {
  const page = open('fans', { fans: [fan('a', { rpm: 700, duty: 30 }), fan('b', { rpm: 900, duty: 60 })], settings: { b: { name: 'Façade' } } });
  const current = () => ['a', 'b'].map(id => page.control(id).attrs['aria-current'] ?? null);

  assert.match(page.textOf(page.control('a')), /Prise a 700 tr\/min, 30 %/);
  assert.match(page.textOf(page.control('b')), /Façade 900 tr\/min, 60 %/);
  assert.deepEqual(current(), ['', null]);
  page.fire('b', 'click');
  assert.deepEqual(current(), [null, '']);
  assert.equal(page.control('name').value, 'Façade');
});

test('fans: each mode shows only its own settings', () => {
  const shown = mode => {
    const page = oneFan({ mode });
    return ['Vitesse', 'Vitesse minimale', 'source', 'pt0'].filter(key => page.control(key))
      .concat(/La carte mère règle la vitesse/.test(page.text()) ? 'auto' : [], /Faites glisser/.test(page.text()) ? 'aide' : []);
  };

  assert.deepEqual(shown('auto'), ['auto']);
  assert.deepEqual(shown('fixed'), ['Vitesse', 'Vitesse minimale']);
  assert.deepEqual(shown('curve'), ['Vitesse minimale', 'source', 'pt0', 'aide']);
});

test('fans: a pump never goes below 60 %, and a graphics card cannot be declared a pump', () => {
  const pump = 'C’est une pompe de watercooling';
  const page = oneFan({ mode: 'fixed', pump: true, fixed: 30, min: 20 });

  assert.equal(page.control('Vitesse').attrs.min, '60');
  assert.equal(page.control('Vitesse').value, 60);
  assert.equal(page.control('Vitesse minimale').attrs.min, '60');
  assert.ok(page.control(pump));
  assert.equal(oneFan({}, { isGpu: true }).control(pump), undefined);
});

test('fans: raising the minimum above the fixed speed raises the speed too', () => {
  const patch = (mode, value) => {
    const page = oneFan({ mode, fixed: 40 });
    page.fire('Vitesse minimale', 'input', { value });
    page.elapse();
    return page.sent.map(m => m.patch);
  };

  assert.deepEqual(patch('fixed', '55'), [{ min: 55, fixed: 55 }]);
  assert.deepEqual(patch('fixed', '40'), [{ min: 40 }]);
  assert.deepEqual(patch('curve', '55'), [{ min: 55 }]);
});

test('fans: changing the speed switches to the custom profile, renaming or declaring a pump does not', () => {
  const after = (key, event, target) => {
    const page = oneFan({ mode: 'fixed' });
    page.fire(key, event, target);
    page.elapse();
    return [page.sent[0].patch, page.profile()];
  };

  assert.deepEqual(after('Vitesse', 'input', { value: '70' }), [{ fixed: 70 }, 'custom']);
  assert.deepEqual(after('name', 'change', { value: ' Avant ' }), [{ name: 'Avant' }, 'quiet']);
  assert.deepEqual(after('name', 'change', { value: '  ' }), [{ name: null }, 'quiet']);
  assert.deepEqual(after('C’est une pompe de watercooling', 'change', { checked: true }), [{ pump: true }, 'quiet']);
});

test('fans: a refusing fan is reported, and the test button follows the test', () => {
  assert.doesNotMatch(oneFan({}).text(), /refuse les commandes/);
  assert.match(oneFan({}, { faulty: true }).text(), /refuse les commandes/);

  const page = oneFan({});
  assert.equal(page.control('test-fan').textContent, 'Repérer ce ventilateur');
  page.receive({ t: 'tick', cpu: { name: 'CPU', temp: 45 }, gpu: null, temps: [], fans: [fan('f1', { testing: true })] });
  assert.equal(page.control('test-fan').disabled, true);
  assert.match(page.control('test-fan').textContent, /À fond/);
});

test('fans: the source list keeps a missing sensor and selects the current one', () => {
  const list = source => oneFan({ mode: 'curve', source }).control('source').children.map(o => [o.value, 'selected' in o.attrs]);

  assert.deepEqual(list('gpu.temp'), SOURCES.map(([id]) => [id, id === 'gpu.temp']));
  assert.deepEqual(list('disparue'), [...SOURCES.map(([id]) => [id, false]), ['disparue', true]]);
});

test('fans: changing the source moves only the points that fall outside its range', () => {
  const patch = (points, value) => {
    const page = oneFan({ mode: 'curve', source: 'cpu.load', points });
    page.fire('source', 'change', { value });
    page.elapse();
    return page.sent[0].patch;
  };
  const low = [{ x: 0, y: 10 }, { x: 5, y: 30 }, { x: 80, y: 90 }];

  assert.deepEqual(patch(low, 'cpu.temp'), { source: 'cpu.temp', points: [{ x: 20, y: 10 }, { x: 21, y: 30 }, { x: 80, y: 90 }] });
  assert.deepEqual(patch(low, 'gpu.load'), { source: 'gpu.load' });
});

test('curve: arrows move a point without passing its neighbours or the edges', () => {
  const moved = (points, i, key, shift) => {
    const page = oneFan({ mode: 'curve', points });
    page.press('pt' + i, key, shift);
    return page.points()[i];
  };
  const points = [{ x: 30, y: 20 }, { x: 32, y: 50 }, { x: 98, y: 98 }];

  assert.equal(moved(points, 1, 'ArrowLeft', true), '31° : 50 %');
  assert.equal(moved(points, 1, 'ArrowRight', false), '33° : 50 %');
  assert.equal(moved(points, 1, 'ArrowUp', true), '32° : 55 %');
  assert.equal(moved(points, 2, 'ArrowRight', true), '100° : 98 %');
  assert.equal(moved(points, 2, 'ArrowUp', true), '98° : 100 %');
});

test('curve: points can be added between two others, up to twelve, and removed down to two', () => {
  const after = (points, i, key) => {
    const page = oneFan({ mode: 'curve', points });
    page.press('pt' + i, key);
    return page.points();
  };
  const pair = [{ x: 30, y: 20 }, { x: 50, y: 60 }], line = n => Array.from({ length: n }, (_, i) => ({ x: 20 + i * 4, y: i }));

  assert.deepEqual(after(pair, 0, '+'), ['30° : 20 %', '40° : 40 %', '50° : 60 %']);
  assert.deepEqual(after(pair, 1, 'Insert'), ['30° : 20 %', '40° : 40 %', '50° : 60 %']);
  assert.deepEqual(after([...pair, { x: 90, y: 100 }], 1, '+'), ['30° : 20 %', '50° : 60 %', '70° : 80 %', '90° : 100 %']);
  assert.equal(after([{ x: 30, y: 20 }, { x: 31, y: 60 }], 0, '+').length, 2);
  assert.equal(after([{ x: 30, y: 20 }, { x: 32, y: 60 }], 0, '+').length, 3);
  assert.equal(after(line(11), 0, '+').length, 12);
  assert.equal(after(line(12), 0, '+').length, 12);
  assert.deepEqual(after([...pair, { x: 90, y: 100 }], 1, 'Delete'), ['30° : 20 %', '90° : 100 %']);
  assert.equal(after(pair, 0, 'Delete').length, 2);
  assert.equal(after(pair, 0, 'a').length, 2);
});

test('curve: the marker sits on the speed the fan will get', () => {
  // Le tracé va de 18 (100 %) à 300 (0 %).
  const speed = (settings, tick) => {
    const dot = oneFan({ mode: 'curve', min: 0, ...settings }, {}, { tick }).all(n => n.attrs?.class === 'dot')[0];
    return dot ? Math.round((300 - Number(dot.attrs.cy)) / 2.82) : null;
  };
  const cpu = temp => ({ cpu: { name: 'CPU', temp, load: 10 } });

  assert.equal(speed({}, cpu(25)), 20);
  assert.equal(speed({}, cpu(40)), 35);
  assert.equal(speed({}, cpu(65)), 70);
  assert.equal(speed({}, cpu(95)), 90);
  assert.equal(speed({ min: 45 }, cpu(40)), 45);
  assert.equal(speed({ pump: true }, cpu(40)), 60);
  assert.equal(speed({ source: 'gpu.temp' }, cpu(40)), null);
  assert.equal(speed({ source: 'max.temp' }, { ...cpu(40), gpu: { name: 'GPU', temp: 65 } }), 70);
  assert.equal(speed({ source: 'max.temp' }, cpu(40)), 35);
  const temps = [{ id: 's1', name: 'Eau', device: 'Carte', value: 40 }, { id: 's2', name: 'Air', device: 'Carte', value: 65 }];
  assert.equal(speed({ source: 's2' }, { temps }), 70);
});

/* ---------- Lumière ---------- */
const lightPage = (effect = {}, more = {}) => open('light', { devices: [strip('d1')], effect, ...more });

test('light: colours can be changed one by one, from one to five', () => {
  const colors = n => Array.from({ length: n }, (_, i) => `#00000${i}`);
  const buttons = n => { const p = lightPage({ colors: colors(n) }); return [!!p.control('color-add'), !!p.control('color-del')]; };
  const sentAfter = (key, event, target) => { const p = lightPage({ colors: colors(3) }); p.fire(key, event, target); p.elapse(); return p.sent[0].effect.colors; };

  assert.deepEqual([1, 2, 4, 5].map(buttons), [[true, false], [true, true], [true, true], [false, true]]);
  assert.deepEqual(sentAfter('color1', 'input', { value: '#ABCDEF' }), ['#000000', '#ABCDEF', '#000002']);
  assert.deepEqual(sentAfter('color-add', 'click'), [...colors(3), '#FFFFFF']);
  assert.deepEqual(sentAfter('color-del', 'click'), colors(2));
});

test('light: each effect shows only its own settings', () => {
  const shown = kind => { const p = lightPage({ kind }); return ['color0', 'Vitesse', 'Sens inverse', 'fx-source'].filter(key => p.control(key)); };

  assert.deepEqual(shown('static'), ['color0']);
  assert.deepEqual(shown('wave'), ['Vitesse', 'Sens inverse']);
  assert.deepEqual(shown('temperature'), ['fx-source']);
  assert.deepEqual(shown('load'), ['fx-source']);
});

test('light: choosing an effect picks a sensor of the right kind and keeps one that already fits', () => {
  const pick = (kind, source) => { const p = lightPage({ source }); p.fire(kind, 'click'); p.elapse(); const { effect } = p.sent[0]; return [effect.kind, effect.source]; };

  assert.deepEqual(pick('load', 'gpu.temp'), ['load', 'cpu.load']);
  assert.deepEqual(pick('temperature', 'gpu.load'), ['temperature', 'cpu.temp']);
  assert.deepEqual(pick('temperature', 'gpu.temp'), ['temperature', 'gpu.temp']);
  assert.deepEqual(pick('wave', 'gpu.load'), ['wave', 'gpu.load']);
});

test('light: the active effect is marked only while the light is on', () => {
  const marked = on => { const p = lightPage({ kind: 'wave' }, { light: { on } }); return EFFECTS.map(e => p.control(e.id).attrs['aria-pressed']); };

  assert.deepEqual(marked(true), ['false', 'true', 'false', 'false']);
  assert.deepEqual(marked(false), ['false', 'false', 'false', 'false']);
});

test('light: a device can leave the common effect, then follow it again', () => {
  assert.equal(lightPage().control('Appareil'), undefined);
  const page = lightPage({}, { devices: [strip('d1'), strip('d2', { type: 'Dram' })] });
  assert.equal(page.control('fx-common'), undefined);

  page.fire('Appareild2', 'click');
  assert.match(page.text(), /Suit l’effet commun/);
  page.fire('wave', 'click');
  page.elapse();
  assert.equal(page.sent[0].device, 'd2');
  assert.equal(page.control('wave').attrs['aria-pressed'], 'true');

  page.fire('Appareil', 'click');
  assert.equal(page.control('static').attrs['aria-pressed'], 'true');
  page.fire('Appareild2', 'click');
  page.fire('fx-common', 'click');
  assert.deepEqual(page.sent.at(-1), { t: 'effect', device: 'd2', effect: null });
  assert.equal(page.control('static').attrs['aria-pressed'], 'true');
});

test('light: programs that fight over the LEDs are listed, with a button only when HWCTRL can stop them', () => {
  const note = list => { const p = lightPage({}, { rivals: { list } }); return [p.text(), p.control('rivals-off')]; };
  const [one, noButton] = note([{ name: 'iCUE', fix: false }]);
  assert.match(one, /Un autre programme commande/);
  assert.doesNotMatch(one, /undefined/);
  assert.equal(noButton, undefined);

  const [two, button] = note([{ name: 'iCUE', fix: true, advice: 'à fermer' }, { name: 'Aura', fix: true }]);
  assert.match(two, /D’autres programmes commandent/);
  assert.match(two, /iCUE\s+: à fermer/);
  assert.equal(button.children[0], 'Les désactiver');
  assert.equal(note([{ name: 'iCUE', fix: true }])[1].children[0], 'Le désactiver');
});

/* ---------- Vue d'ensemble ---------- */
test('overview: shows each fan, the available readings and the missing driver', () => {
  const page = open('overview', {
    fans: [fan('a', { rpm: 1200 }), fan('b', { rpm: 0 })], settings: { b: { seen: true } },
    tick: { cpu: { name: 'CPU', temp: 45, load: 12, power: null, clock: 3600 }, gpu: { name: 'GPU', temp: 50, load: null, power: 150, clock: null } },
  });
  const details = page.all(n => n.attrs?.class === 'muted small num').map(n => n.textContent);

  assert.match(page.textOf(page.control('a')), /tr\/min/);
  assert.match(page.textOf(page.control('b')), /À l’arrêt/);
  assert.deepEqual(details, ['12 % de charge, 3,6 GHz', '150 W']);
  assert.equal(page.control('pawnio'), undefined);
  assert.ok(open('overview', { pawnio: false }).control('pawnio'));
});

test('overview: the custom profile is offered only when custom settings exist', () => {
  const disabled = customFans => { const p = open('overview', { config: { customFans } }); return ['quiet', 'custom'].map(id => !!p.control('Profil' + id).disabled); };

  assert.deepEqual(disabled(false), [false, true]);
  assert.deepEqual(disabled(true), [false, false]);
});

test('navigation marks the page being shown', () => {
  const page = open('fans');
  assert.deepEqual(page.nav.children.map(a => a.attrs['aria-current'] ?? null), [null, 'page', null, null]);
});

test('an overheating or failing machine raises an alert, a healthy one does not', () => {
  const page = open('overview');
  const tick = more => page.receive({ t: 'tick', cpu: { name: 'CPU', temp: 45 }, gpu: null, temps: [], fans: [], ...more });

  assert.equal(page.alert.hidden, true);
  tick({ critical: true });
  assert.equal(page.alert.hidden, false);
  assert.match(page.alert.textContent, /ventilateurs pilotés à fond/);
  tick({ error: 'pilote absent' });
  assert.match(page.alert.textContent, /pilote absent/);
  tick();
  assert.equal(page.alert.hidden, true);
});

/* ---------- Matériel ---------- */
test('system: ARGB headers can be resized within their limits, with a warning when the light is off', () => {
  const zone = { index: 3, name: 'ARGB 1', leds: 30, min: 1, max: 120 };
  const page = open('system', { devices: [strip('d1', { zones: [zone] })], light: { on: false } });
  for (const value of ['500', '-4', '60', 'abc']) page.fire('d13', 'change', { value });

  assert.deepEqual(page.sent.map(m => [m.t, m.device, m.zone, m.leds]), [['zone', 'd1', 3, 120], ['zone', 'd1', 3, 1], ['zone', 'd1', 3, 60], ['zone', 'd1', 3, 1]]);
  assert.ok(page.control('argb-light-on'));
  assert.equal(open('system', { devices: [strip('d1', { zones: [zone] })] }).control('argb-light-on'), undefined);
  assert.doesNotMatch(open('system', { devices: [strip('d1')] }).text(), /prises ARGB/);
});

test('system: disabled programs can be restored, and a failure is shown', () => {
  const shown = rivals => { const p = open('system', { rivals }); return [/Programmes désactivés/.test(p.text()), !!p.control('rivals-on'), /accès refusé/.test(p.text())]; };

  assert.deepEqual(shown({}), [false, false, false]);
  assert.deepEqual(shown({ suspended: 1 }), [true, true, false]);
  assert.deepEqual(shown({ error: 'accès refusé' }), [true, false, true]);
});
