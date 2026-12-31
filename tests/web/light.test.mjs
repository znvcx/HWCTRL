import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const read = name => fs.readFileSync(new URL(`../../src/HWCTRL/web/${name}`, import.meta.url), 'utf8');

/** Page Lumière dans un DOM minimal, avec les minuteries déclenchées à la main. */
function openLightPage() {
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
    location: { hash: '#light' },
    addEventListener() {},
    requestAnimationFrame() {},
    matchMedia: () => ({ matches: true }),
    performance: { now: () => 0 },
    setTimeout: f => timers.push(f),
  });
  vm.runInContext(read('ui.js'), context);
  vm.runInContext(read('app.js'), context);
  receive({ t: 'catalog', profiles: [], sources: [], effects: [{ id: 'static', label: 'Fixe', options: ['colors', 'speed'] }] });
  receive({ t: 'telemetry', available: false, ask: false });
  receive({ t: 'devices', state: 'ready', devices: [{ key: 'd', name: 'Bande', type: 'Ledstrip', live: true, zones: [] }] });
  receive({ t: 'config', autostart: false, demo: false, pawnio: true, config: { light: { on: true, brightness: 100, effect: { kind: 'static', colors: ['#FF0000'], speed: 50 }, overrides: {} } } });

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
