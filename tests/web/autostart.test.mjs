import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const read = name => fs.readFileSync(new URL(`../../src/HWCTRL/web/${name}`, import.meta.url), 'utf8');

/** Page Matériel dans un DOM minimal : assez pour retrouver l'interrupteur et cliquer dessus. */
function openSystemPage() {
  const element = tag => ({
    tagName: tag, children: [], attrs: {}, events: {}, dataset: {}, scrollTop: 0,
    classList: { contains: () => false, toggle() {} },
    setAttribute(k, v) { this.attrs[k] = String(v); },
    addEventListener(k, f) { this.events[k] = f; },
    append(...nodes) { this.children.push(...nodes); },
    replaceChildren(...nodes) { this.children = nodes; },
    querySelector: () => null,
  });
  const byId = { main: element('main'), nav: element('nav'), alert: element('div') };
  const sent = [];
  let receive;
  const context = vm.createContext({
    window: { chrome: { webview: { postMessage: m => sent.push(m), addEventListener: (_, f) => { receive = data => f({ data }); } } } },
    document: { getElementById: id => byId[id], createElement: element, createElementNS: (_, tag) => element(tag), body: element('body'), activeElement: null },
    location: { hash: '#system' },
    addEventListener() {},
    requestAnimationFrame() {},
    matchMedia: () => ({ matches: true }),
    performance: { now: () => 0 },
    setTimeout() {},
  });
  vm.runInContext(read('ui.js'), context);
  vm.runInContext(read('app.js'), context);
  receive({ t: 'telemetry', available: false, ask: false });

  const find = node => node?.attrs?.['data-key'] === 'Démarrer avec Windows' ? node
    : (node?.children ?? []).map(find).find(Boolean);
  const config = { light: { on: false }, closeToTray: true };
  return {
    sent,
    receive: state => receive({ t: 'config', config, autostartError: null, demo: false, pawnio: true, ...state }),
    receiveTick: tick => receive({ t: 'tick', ...tick }),
    main: byId.main,
    toggle: () => find(byId.main),
  };
}

for (const enabled of [true, false]) {
  test(`the autostart switch stays inactive until the first answer (${enabled ? 'enabled' : 'disabled'})`, () => {
    const page = openSystemPage();

    page.receive({ autostart: false, autostartLoading: true });
    assert.equal(page.toggle().disabled, true);

    page.receive({ autostart: enabled, autostartLoading: false });
    const input = page.toggle();
    assert.notEqual(input.disabled, true);
    assert.equal(input.checked === true, enabled);

    input.events.change({ target: { checked: !enabled } });
    const last = page.sent.at(-1);
    assert.equal(last.t, 'autostart');
    assert.equal(last.on, !enabled);
  });
}

test('system page renders components without crashing when ram is absent', () => {
  const page = openSystemPage();
  page.receive({ autostart: false, autostartLoading: false });
  page.receiveTick({ cpu: { name: 'Test CPU', temp: 40, load: 10, power: 20, clock: 3000 }, gpu: null, board: 'Test Board', ram: null, temps: [], fans: [] });

  const text = JSON.stringify(page.main.children);
  assert.match(text, /Test CPU/);
  assert.match(text, /Test Board/);
  assert.doesNotMatch(text, /Mémoire/);
});
