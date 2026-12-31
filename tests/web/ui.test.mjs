import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const uiSource = fs.readFileSync(path.resolve(__dirname, '../../src/HWCTRL/web/ui.js'), 'utf8');

function createUiContext({ reducedMotion }) {
  let rafCallback = null;
  let now = 0;

  function makeElement(tag) {
    const props = new Map();
    const attrs = new Map();
    return {
      tagName: tag,
      isConnected: false,
      children: [],
      style: {
        setProperty(k, v) { props.set(k, v); },
        getPropertyValue(k) { return props.get(k) ?? ''; },
      },
      setAttribute(k, v) { attrs.set(k, String(v)); },
      getAttribute(k) { return attrs.get(k) ?? null; },
      addEventListener() {},
      append(...nodes) { this.children.push(...nodes); },
    };
  }

  const context = {
    window: {},
    document: {
      createElementNS: (_ns, tag) => makeElement(tag),
      createElement: tag => makeElement(tag),
    },
    matchMedia: () => ({ matches: reducedMotion }),
    performance: { now: () => now },
    requestAnimationFrame: cb => { rafCallback = cb; return 1; },
    Math,
    Set,
    Object,
    String,
    Number,
  };
  vm.createContext(context);
  vm.runInContext(uiSource, context);

  return {
    context,
    getRotorCount: () => vm.runInContext('rotors.size', context),
    stepFrame: ms => {
      now += ms;
      assert.ok(rafCallback, 'requestAnimationFrame callback should be registered');
      const cb = rafCallback;
      rafCallback = null;
      cb(now);
    },
  };
}

test('tintRotors purges detached rotors when prefers-reduced-motion is active', () => {
  const ui = createUiContext({ reducedMotion: true });
  const batch = [];

  for (let render = 0; render < 5; render++) {
    for (const r of batch) r.el.isConnected = false;
    batch.length = 0;
    for (let i = 0; i < 4; i++) {
      const r = ui.context.rotor();
      r.el.isConnected = true;
      batch.push(r);
    }
  }

  ui.context.tintRotors('ff000000ff000000ffff00ff');

  assert.equal(ui.getRotorCount(), 4);
  for (const r of batch) {
    assert.notEqual(r.el.style.getPropertyValue('--lamp'), '');
  }
});

test('turn purges detached rotors without animating when prefers-reduced-motion is active', () => {
  const ui = createUiContext({ reducedMotion: true });
  const detached = ui.context.rotor();
  detached.el.isConnected = false;
  const connected = ui.context.rotor();
  connected.el.isConnected = true;
  connected.set(1200, 50);

  ui.stepFrame(50);

  assert.equal(ui.getRotorCount(), 1);
  assert.equal(connected.spin.style.transform, undefined);
});

test('turn purges detached rotors and animates connected rotors when motion is allowed', () => {
  const ui = createUiContext({ reducedMotion: false });
  const detached = ui.context.rotor();
  detached.el.isConnected = false;
  const connected = ui.context.rotor();
  connected.el.isConnected = true;
  connected.set(1200, 50);

  ui.stepFrame(50);

  assert.equal(ui.getRotorCount(), 1);
  assert.match(connected.spin.style.transform, /^rotate\(/);
});
