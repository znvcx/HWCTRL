import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const read = name => fs.readFileSync(new URL(`../../src/HWCTRL/web/${name}`, import.meta.url), 'utf8');

/** Page demandée (Lumière par défaut) dans un DOM minimal, avec les minuteries déclenchées à la main. */
function openLightPage({ page = 'light', on = true, live = true, effect = {} } = {}) {
  const element = tag => ({
    tagName: tag, children: [], attrs: {}, events: {}, dataset: {}, style: {}, scrollTop: 0,
    classList: { contains: () => false, toggle() {} },
    setAttribute(k, v) { this.attrs[k] = String(v); },
    addEventListener(k, f) { this.events[k] = f; },
    append(...nodes) { this.children.push(...nodes); },
    replaceChildren(...nodes) { this.children = nodes; },
    querySelector: () => null,
  });
  const byId = { main: element('main'), nav: element('nav'), alert: element('div') };
  const sent = [], timers = [];
  let receive;
  const context = vm.createContext({
    window: { chrome: { webview: { postMessage: m => sent.push(m), addEventListener: (_, f) => { receive = data => f({ data }); } } } },
    document: { getElementById: id => byId[id], createElement: element, createElementNS: (_, tag) => element(tag), body: element('body'), activeElement: null },
    location: { hash: '#' + page },
    addEventListener() {},
    requestAnimationFrame() {},
    matchMedia: () => ({ matches: true }),
    performance: { now: () => 0 },
    setTimeout: f => timers.push(f),
  });
  vm.runInContext(read('ui.js'), context);
  vm.runInContext(read('app.js'), context);
  receive({ t: 'catalog', profiles: [], sources: [['cpu.temp', 'Processeur'], ['gpu.temp', 'Carte graphique'], ['cpu.load', 'Charge']],
    effects: [{ id: 'static', label: 'Fixe', options: ['colors', 'speed'] }, { id: 'temperature', label: 'Température', options: ['temp'] }] });
  receive({ t: 'telemetry', available: false, ask: false });
  receive({ t: 'devices', state: 'ready', devices: live ? [{ key: 'd', name: 'Bande', type: 'Ledstrip', live: true, zones: [] }] : [] });
  receive({ t: 'config', autostart: false, demo: false, pawnio: true, config: { light: { on, brightness: 100, effect: { kind: 'static', colors: ['#FF0000'], speed: 50, ...effect }, overrides: {} } } });

  const find = (node, key) => node?.attrs?.['data-key'] === key ? node
    : (node?.children ?? []).map(child => find(child, key)).find(Boolean);
  return {
    sent,
    control: key => find(byId.main, key),
    elapse: () => timers.splice(0).forEach(f => f()),
  };
}

test('turning the light off right after changing an effect keeps it off', () => {
  const page = openLightPage();
  page.sent.length = 0;

  page.control('Vitesse').events.input({ target: { value: '42' } });
  page.control('Allumée').events.change({ target: { checked: false } });
  page.elapse();

  // L'application rallume la lumière à chaque effet reçu : l'extinction doit arriver en dernier.
  assert.deepEqual(page.sent.map(m => m.t), ['effect', 'light']);
  assert.equal(page.sent[0].effect.speed, 42);
  assert.equal(page.sent[1].patch.on, false);
});

test('the source selector offers matching sensors and selects the current one', () => {
  const page = openLightPage({ effect: { kind: 'temperature', source: 'gpu.temp' } });

  const options = page.control('fx-source').children.map(o => [o.value, 'selected' in o.attrs]);
  assert.deepEqual(options, [['cpu.temp', false], ['gpu.temp', true]]);
});

test('the overview shows the light ribbon only when the light is on and devices exist', () => {
  const ribbon = options => openLightPage({ page: 'overview', ...options }).control('light-ribbon');

  assert.ok(ribbon({ on: true, live: true }));
  assert.equal(ribbon({ on: false, live: true }), undefined);
  assert.equal(ribbon({ on: true, live: false }), undefined);
});
