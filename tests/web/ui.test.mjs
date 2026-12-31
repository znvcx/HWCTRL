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
    devicePixelRatio: 1,
  };
  vm.createContext(context);
  vm.runInContext(uiSource, context);

  return {
    context,
    round: v => vm.runInContext('round', context)(v),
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

test('h sets attributes and filters falsy children', () => {
  const ui = createUiContext({ reducedMotion: true });
  const el = ui.context.h('div', { class: 'box', 'data-flag': true, 'data-zero': 0, hidden: false, title: null, lang: undefined },
    'hello', null, undefined, false, ['nested', 0]);

  assert.equal(el.getAttribute('class'), 'box');
  assert.equal(el.getAttribute('data-flag'), '');
  assert.equal(el.getAttribute('data-zero'), '0');
  for (const absent of ['hidden', 'title', 'lang']) assert.equal(el.getAttribute(absent), null);
  assert.deepEqual(el.children, ['hello', 'nested', 0]);
});

test('round formats numbers and shows a dash for nullish values', () => {
  const ui = createUiContext({ reducedMotion: true });
  assert.equal(ui.round(null), '–');
  assert.equal(ui.round(undefined), '–');
  assert.equal(ui.round(0), '0');
  assert.equal(ui.round(42.6), '43');
});

test('rotor.set hides the duty arc only when pct is 0', () => {
  const ui = createUiContext({ reducedMotion: true });
  const r = ui.context.rotor();
  const duty = r.el.children[1].children[1];

  r.set(0, 0);
  assert.equal(duty.style.opacity, 0);

  r.set(1200, 50);
  assert.equal(duty.style.opacity, 1);
});

test('tintRotors uses fallback color at peak 8 and boosts color above 8', () => {
  const ui = createUiContext({ reducedMotion: true });
  const r = ui.context.rotor();
  r.el.isConnected = true;

  ui.context.tintRotors('080000');
  assert.equal(r.el.style.getPropertyValue('--lamp'), '#7C88A8');

  ui.context.tintRotors('090000');
  assert.equal(r.el.style.getPropertyValue('--lamp'), 'rgb(120 0 0)');
});

test('paintLeds resizes canvas when either width or height differs', () => {
  const ui = createUiContext({ reducedMotion: true });
  const ctx = { clearRect() {}, fillRect() {}, fillStyle: '' };
  const canvas = { width: 100, height: 0, clientWidth: 100, getContext: () => ctx };

  ui.context.paintLeds(canvas, 'ff0000');
  assert.equal(canvas.width, 100);
  assert.equal(canvas.height, 12);

  canvas.clientWidth = 200;
  ui.context.paintLeds(canvas, 'ff0000');
  assert.equal(canvas.width, 200);
  assert.equal(canvas.height, 12);
});
