// Exercise the real weather view and Web Audio graph through Chromium's local pipe.
const assert = require('node:assert/strict');
const path = require('node:path');
const { test } = require('node:test');
const { build } = require('esbuild');
const { chromium } = require('playwright');

test('switching off lightning cuts active thunder while rain and the room clock continue', async () => {
  const bundle = await build({
    entryPoints: [path.join(process.env.VR_COMMAND_CONSOLE_ROOT ||
      path.resolve(__dirname, '../../src/VrCommand.Api/wwwroot/console'), 'environment-view.js')],
    bundle: true, write: false, format: 'esm',
  });
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage();
    const result = await page.evaluate(async url => {
      const { EnvironmentView } = await import(url);
      const canvas = document.createElement('canvas');
      const view = new EnvironmentView({ add() {} }, { setClearColor() {} },
        { position: { set() {} }, color: { setRGB() {} } }, {}, canvas);
      view.load({ environmentVersion: 1, roomIds: [1, 2, 3, 4, 5] });
      const context = new OfflineAudioContext(1, 48000, 48000);
      const audio = view.audio;
      audio.context = context;
      audio.gain = context.createGain();
      audio.gain.connect(context.destination);
      // Separate fixed amplitudes let the rendered samples distinguish rain from thunder.
      audio.buffers = [.2, .4].map(level => {
        const buffer = context.createBuffer(1, 48000, 48000);
        buffer.getChannelData(0).fill(level);
        return buffer;
      });
      audio.enabled = true;
      audio.status('on');
      function show(tick, lightning, phase = 'Running') {
        view.show({ tick, phase, night: true }, { weather: 'Storm', lightning });
      }
      for (let tick = 140; tick <= 180; tick++) show(tick, true);
      const rain = audio.rain;
      const stops = [.125, .25, .375, .5].map(time => context.suspend(time));
      const rendered = context.startRendering();
      await stops[0];
      show(181, false);
      const continuedRain = rain === audio.rain;
      await context.resume();
      await stops[1];
      show(182, true);
      await context.resume();
      await stops[2];
      show(182, true, 'Paused');
      await context.resume();
      await stops[3];
      for (let tick = 183; tick <= 320; tick++) show(tick, true);
      await context.resume();
      const samples = (await rendered).getChannelData(0);
      return { continuedRain, count: canvas.dataset.thunderCount, drops: canvas.dataset.rainCount,
        levels: [.06, .18, .31, .44, .56].map(time => samples[Math.round(time * 48000)]) };
    }, 'data:text/javascript;base64,' + Buffer.from(bundle.outputFiles[0].contents).toString('base64'));
    assert.equal(result.continuedRain, true);
    assert.equal(result.count, '2');
    assert.equal(result.drops, '640');
    const expected = [.47, .07, .07, 0, .47];
    result.levels.forEach((value, i) => assert.ok(Math.abs(value - expected[i]) < .0001,
      `Audio window ${i} rendered ${value}, expected ${expected[i]}`));
  } finally { await browser.close(); }
});
