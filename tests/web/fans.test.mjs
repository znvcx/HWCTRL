import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const read = name => fs.readFileSync(new URL(`../../src/HWCTRL/web/${name}`, import.meta.url), 'utf8');

/** Page Ventilation dans un DOM minimal. */
function openFansPage({ fans, fanConfigs }) {
  const makeEl = tag => ({
    tagName: tag, children: [], attrs: {}, events: {}, dataset: {}, style: {}, scrollTop: 0,
    classList: { contains: () => false, toggle() {} },
    setAttribute(k, v) { this.attrs[k] = String(v); },
    getAttribute(k) { return this.attrs[k] ?? null; },
    addEventListener(k, f) { this.events[k] = f; },
    append(...nodes) { this.children.push(...nodes); },
    replaceChildren(...nodes) { this.children = nodes; },
    querySelector: () => null,
    querySelectorAll(sel) {
      const cls = sel.startsWith('.') ? sel.slice(1) : null;
      const out = [];
      const walk = n => {
        if (!n || typeof n !== 'object') return;
        if (cls && String(n.attrs?.class ?? '').split(/\s+/).includes(cls)) out.push(n);
        for (const c of n.children ?? []) walk(c);
      };
      walk(this);
      return out;
    },
  });
  const byId = { main: makeEl('main'), nav: makeEl('nav'), alert: makeEl('div') };
  const sent = [];
  let receive;
  const context = vm.createContext({
    window: { chrome: { webview: { postMessage: m => sent.push(m), addEventListener: (_, f) => { receive = data => f({ data }); } } } },
    document: { getElementById: id => byId[id], createElement: makeEl, createElementNS: (_, tag) => makeEl(tag), body: makeEl('body'), activeElement: null },
    location: { hash: '#fans' },
    addEventListener() {},
    removeEventListener() {},
    requestAnimationFrame() {},
    matchMedia: () => ({ matches: true }),
    performance: { now: () => 0 },
    setTimeout() {},
  });
  vm.runInContext(read('ui.js'), context);
  vm.runInContext(read('app.js'), context);
  receive({ t: 'catalog', profiles: [['custom', 'Perso']], sources: [['cpu.temp', 'Processeur']], effects: [] });
  receive({ t: 'telemetry', available: false, ask: false });
  receive({ t: 'config', autostart: false, autostartLoading: false, autostartError: null, demo: false, pawnio: true, config: { profile: 'custom', customFans: true, fans: fanConfigs, light: { on: false } } });
  receive({ t: 'tick', cpu: { name: 'CPU', temp: 45, load: 10, power: 20, clock: 3000 }, gpu: null, board: 'Board', ram: null, temps: [], fans });

  const find = (node, pred) => {
    if (!node || typeof node !== 'object') return null;
    if (pred(node)) return node;
    for (const c of node.children ?? []) {
      const hit = find(c, pred);
      if (hit) return hit;
    }
    return null;
  };
  const collectText = node => {
    if (typeof node === 'string' || typeof node === 'number') return String(node);
    if (!node || typeof node !== 'object') return '';
    return (node.children ?? []).map(collectText).join(' ');
  };

  return {
    main: byId.main,
    sent,
    find: pred => find(byId.main, pred),
    text: () => collectText(byId.main),
  };
}

test('fans page omits idle header note when all fans are used', () => {
  const page = openFansPage({
    fans: [{ id: 'f1', name: 'CPU Fan', rpm: 1000, duty: 40, isGpu: false }],
    fanConfigs: { f1: { mode: 'auto', fixed: 40, min: 20, source: 'cpu.temp', points: [{ x: 30, y: 20 }, { x: 80, y: 90 }], pump: false, seen: true } },
  });

  assert.doesNotMatch(page.text(), /sans ventilateur/);
});

test('curve mode shows source selector, curve svg with 100 % grid line, and clamps point movement to next.x - 1', () => {
  const page = openFansPage({
    fans: [{ id: 'f1', name: 'CPU Fan', rpm: 1000, duty: 40, isGpu: false }],
    fanConfigs: { f1: { mode: 'curve', fixed: 40, min: 20, source: 'cpu.temp', points: [{ x: 30, y: 20 }, { x: 50, y: 50 }, { x: 52, y: 80 }], pump: false, seen: true } },
  });

  assert.ok(page.find(n => n.attrs?.['data-key'] === 'source'));
  assert.ok(page.find(n => n.tagName === 'svg' && n.attrs?.class === 'curve'));
  assert.match(page.text(), /100 %/);

  const pt1 = page.find(n => n.attrs?.['data-key'] === 'pt1');
  assert.ok(pt1);
  pt1.events.keydown({ key: 'ArrowRight', shiftKey: true, preventDefault() {} });

  const updatedPt1 = page.find(n => n.attrs?.['data-key'] === 'pt1');
  assert.equal(updatedPt1.attrs['aria-valuetext'], '51° : 50 %');
});
