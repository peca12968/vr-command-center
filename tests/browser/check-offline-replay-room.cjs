// Exercise the actual single-file player without a web server.
const assert = require('node:assert/strict');
const { pathToFileURL } = require('node:url');
const { resolve } = require('node:path');
const { mkdtemp, readFile, rm, writeFile } = require('node:fs/promises');
const { tmpdir } = require('node:os');
const { chromium } = require('playwright');

function fixture() {
  const zero = { x: 0, y: 0, z: 0 }, rotation = { ...zero, w: 1 };
  const players = [1, 5].map(roomId => {
    const head = { x: (roomId - 3) * 14, y: 1.6, z: 0 };
    return { roomId, id: `00000000-0000-0000-0000-00000000000${roomId}`, head,
      forward: { ...zero, z: 1 }, muzzle: head, health: 100, rig: { kind: 'None', left: head, right: head,
        headRotation: rotation, leftRotation: rotation, rightRotation: rotation } };
  });
  // Room 1's event occurs after its player has left the clip's visible roster.
  const packets = [[], [players[1]], [players[0], players[1]]].map((owners, index) => ({
    sequence: 10 + index, elapsedMilliseconds: 500 + index * 200, weather: 'Clear', lightning: false,
    frame: { tick: 10 + index, phase: 'Running', visibility: 'Clear', night: false,
      players: index ? players.slice(1) : players, enemies: [] },
    events: owners.map(player => ({ playerId: player.id, kind: 'ShotHit', hasRay: false })),
  }));
  return { playerReplayVersion: 1, missionName: '五房驗證', clipName: '跨房事件', startFrame: 10, endFrame: 12,
    header: { schemaVersion: 1, environmentVersion: 1, rulesVersion: '0.8.0', origin: 'Simulation',
      sessionId: players[0].id, streamId: players[1].id, roomIds: [1, 2, 3, 4, 5], props: [] }, packets };
}

async function checkSparsePlayback(browser, url) {
  const page = await browser.newPage();
  try {
    await page.clock.install({ time: new Date('2026-01-01T00:00:00Z') });
    await page.clock.pauseAt(new Date('2026-01-01T00:00:01Z'));
    await page.goto(url);
    const clip = fixture();
    clip.header.missionClockVersion = 1;
    clip.header.missionDurationSeconds = 60;
    clip.packets.forEach((packet, i) => {
      packet.elapsedMilliseconds = [5000, 8000, 10000][i];
      packet.frame.tick = 20 * i;
    });
    const control = name => page.locator('#player-replay-' + name);
    const toggle = () => control('play').evaluate(button => button.click());
    await control('file').setInputFiles({ name: 'sparse.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(clip)) });
    await control('message').filter({ hasText: '已載入 3 格' }).waitFor();
    await control('seconds').fill('0.75');
    await control('seek').evaluate(form => form.requestSubmit());
    await toggle();
    await page.clock.fastForward(1250);
    assert.equal(await control('time').innerText(), '片段 2.00 / 5.00 秒', 'Playback time must advance between recorded frames');
    assert.match(await control('frame').innerText(), /第 10 格/);
    assert.match(await control('clock').innerText(), /活動時間 00:00/);
    await toggle();
    await page.clock.fastForward(2500);
    assert.equal(await control('time').innerText(), '片段 2.00 / 5.00 秒');
    await control('speed').selectOption('2');
    await toggle();
    await page.clock.fastForward(625);
    assert.equal(await control('time').innerText(), '片段 3.25 / 5.00 秒');
    assert.match(await control('frame').innerText(), /第 11 格/);
    assert.match(await control('clock').innerText(), /活動時間 00:01/);
    // Account for the time before a speed change and before pause, even without an animation frame.
    await page.clock.runFor(5);
    await control('speed').selectOption('.5');
    await page.clock.runFor(4);
    await toggle();
    assert.equal(await control('time').innerText(), '片段 3.262 / 5.00 秒');
    await page.getByText('觀看書籤', { exact: true }).click();
    const downloading = page.waitForEvent('download');
    await control('save-bookmark').click();
    const mark = await readFile(await (await downloading).path());
    await control('back').click();
    await control('bookmark-file').setInputFiles({ name: 'paused.json', mimeType: 'application/json', buffer: mark });
    await control('bookmark-status').filter({ hasText: '已回到書籤的第 11 格' }).waitFor();
    assert.equal(await control('time').innerText(), '片段 3.262 / 5.00 秒');
    await toggle();
    await page.clock.fastForward(3400);
    assert.equal(await control('time').innerText(), '片段 4.962 / 5.00 秒');
    assert.match(await control('frame').innerText(), /第 11 格/);
    await page.clock.fastForward(80);
    assert.equal(await control('play').innerText(), '播放');
    assert.equal(await control('time').innerText(), '片段 5.00 / 5.00 秒');
    assert.match(await control('frame').innerText(), /第 12 格/);
    console.log('PASS: sparse replay time, frozen recorded clock, playback-rate changes, pause and exact ending');
  } finally { await page.close(); }
}

async function checkBookmarks(browser, url) {
  const clip = fixture(), player = clip.packets[0].frame.players[1];
  const directory = await mkdtemp(resolve(tmpdir(), 'vr-bookmark-'));
  const path = resolve(directory, 'saved.json');
  const network = [], errors = [];
  let page;
  const field = name => page.locator('#player-replay-' + name);
  const camera = () => page.locator('#replay-canvas').getAttribute('data-camera');
  const jsonFile = value => ({ name: 'test.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(value)) });
  async function open() {
    page = await browser.newPage({ offline: true });
    page.on('request', r => { if (/^https?:/.test(r.url())) network.push(r.url()); });
    page.on('pageerror', e => errors.push(e.message));
    await page.goto(url);
    await field('file').setInputFiles(jsonFile(clip));
    await field('message').filter({ hasText: '已載入 3 格' }).waitFor();
    await page.getByText('觀看書籤', { exact: true }).click();
  }
  async function save() {
    const download = page.waitForEvent('download');
    await field('save-bookmark').click();
    await (await download).saveAs(path);
  }
  async function restore(input, expected) {
    await field('bookmark-file').setInputFiles(input);
    await field('bookmark-status').filter({ hasText: expected }).waitFor();
  }
  try {
    await open();
    await field('room').selectOption('5');
    await field('seconds').fill('0.325');
    await field('seek').locator('button').click();
    await page.locator('#replay-canvas').press('ArrowRight');
    const freeView = await camera();
    await save();
    const saved = JSON.parse(await readFile(path, 'utf8'));
    assert.equal(saved.frame, 11);
    assert.equal(saved.elapsedMilliseconds, clip.packets[0].elapsedMilliseconds + 325);
    await page.close();
    await open();
    assert.notEqual(await camera(), freeView);
    await restore(path, '已回到書籤的第 11 格');
    assert.equal(await camera(), freeView);
    assert.equal(await field('room').inputValue(), '5');
    assert.match(await field('time').innerText(), /片段 0\.325 /);
    for (const [change, text] of [
      [{ streamId: clip.header.sessionId }, '相同錄製'], [{ scopeRoom: 5 }, '房間範圍'],
      [{ frame: 13 }, '第 10–12 格'], [{ player: clip.packets[0].frame.players[0].id }, '跟隨玩家'],
      [{ camera: { ...saved.camera, radius: -1 } }, '鏡頭資料無效'],
      [{ elapsedMilliseconds: null }, '書籤時間'],
      [{ elapsedMilliseconds: clip.packets[2].elapsedMilliseconds }, '書籤時間']
    ]) {
      await restore(jsonFile({ ...saved, ...change }), text);
      assert.equal(await camera(), freeView);
      assert.match(await field('frame').innerText(), /第 11 格/);
      assert.match(await field('time').innerText(), /片段 0\.325 /);
      assert.equal(await field('room').inputValue(), '5');
    }
    const { elapsedMilliseconds, ...legacy } = saved;
    await restore(jsonFile(legacy), '已回到書籤的第 11 格');
    await page.waitForFunction(() => document.querySelector('#player-replay-time').textContent.includes('片段 0.20 '));
    await field('follow').selectOption(player.id);
    await save();
    const followedView = await camera();
    await page.close();
    await open();
    await restore(path, '已回到書籤的第 11 格');
    assert.match(await field('frame').innerText(), /第 11 格/);
    assert.equal(await field('follow').inputValue(), player.id);
    assert.equal(await camera(), followedView);
    assert.equal(await field('play').innerText(), '播放');
    const tail = { ...clip, startFrame: 11, packets: clip.packets.slice(1) };
    await field('file').setInputFiles(jsonFile(tail));
    await field('message').filter({ hasText: '已載入 2 格' }).waitFor();
    await restore(jsonFile(saved), '已回到書籤的第 11 格');
    assert.match(await field('time').innerText(), /片段 0\.125 /);
    // Two manually selected frames can legitimately begin at the same millisecond.
    const sameTime = structuredClone(clip);
    sameTime.packets[1].elapsedMilliseconds = sameTime.packets[0].elapsedMilliseconds;
    await field('file').setInputFiles(jsonFile(sameTime));
    await field('message').filter({ hasText: '已載入 3 格' }).waitFor();
    await restore(jsonFile({ ...saved, frame: 10, elapsedMilliseconds: sameTime.packets[0].elapsedMilliseconds }), '已回到書籤的第 10 格');
    assert.match(await field('time').innerText(), /片段 0\.00 /);
    await restore(jsonFile({ ...saved, frame: 12, elapsedMilliseconds: clip.packets[2].elapsedMilliseconds + 1 }), '書籤時間');
    assert.match(await field('frame').innerText(), /第 10 格/);
    assert.deepEqual(errors, []);
    assert.deepEqual(network, []);
    console.log('PASS: bookmark restores its recorded millisecond, room, free camera and player follow; legacy marks seek to frame start and invalid marks preserve view');
  } finally {
    await page?.close();
    await rm(directory, { recursive: true, force: true });
  }
}

async function checkVolumeContinuity(browser, templatePath) {
  const page = await browser.newPage();
  const directory = await mkdtemp(resolve(tmpdir(), 'vr-replay-volume-'));
  try {
    const template = await readFile(templatePath, 'utf8');
    const first = fixture(), player = first.packets[0].frame.players[1];
    const other = { ...player, id: '00000000-0000-0000-0000-000000000099' };
    const volume = (start, packets, clipStart = 10) => {
      const part = { ...first, startFrame: start, endFrame: start + packets.length - 1, packets };
      const marker = `<span hidden id="replay-volume" data-volume="${first.header.sessionId}:${start}:${part.endFrame}:21"></span>`;
      const origin = clipStart === null ? '' : `<span hidden id="replay-clip-start">${clipStart}</span>`;
      return template.replace('<!--player-replay-data-->', () => marker + origin +
        '<script type="application/json" data-player-replay-part>' + JSON.stringify(part) + '</script>');
    };
    const path = resolve(directory, 'first.html');
    const suspended = p => ({ ...p, suspended: true, frame: { ...p.frame, phase: 'Paused' } });
    const storm = p => ({ ...p, weather: 'Storm', lightning: true, frame: { ...p.frame, night: true, visibility: 'Storm' } });
    const firstPackets = [storm(first.packets[0]), first.packets[1], suspended(first.packets[2])];
    await writeFile(path, volume(10, firstPackets));
    const packet = (sequence, elapsedMilliseconds, tick, players) => ({ ...first.packets[0], sequence, elapsedMilliseconds,
      frame: { ...first.packets[0].frame, tick, players }, events: [] });
    const nextPackets = [packet(13, 900, 12, [other]), packet(14, 1100, 13, [other, player]), suspended(packet(15, 1300, 14, [player]))].map(storm);
    const field = name => page.locator('#player-replay-' + name);
    const camera = () => page.locator('#replay-canvas').getAttribute('data-camera');
    const choose = async (start, packets, input = 'volume-file', clipStart = 10) => {
      await field(input).setInputFiles({ name: 'renamed.html', mimeType: 'text/html', buffer: Buffer.from(volume(start, packets, clipStart)) });
      await page.waitForFunction(() => !document.querySelector('#player-replay-message').textContent.includes('正在讀取'));
    };
    await page.goto(pathToFileURL(path).href);
    await field('room').selectOption('5');
    await field('follow').selectOption(player.id);
    assert.ok(await field('previous').isHidden(), 'The saved clip begins at frame 10');
    const initialCamera = await camera();
    // The viewer is on frame 10. Both checks must compare against the last frame (12).
    for (const change of [{ elapsedMilliseconds: 899 }, { frame: { ...nextPackets[0].frame, tick: 11 } }]) {
      await choose(13, [{ ...nextPackets[0], ...change }, ...nextPackets.slice(1)]);
      assert.match(await field('message').innerText(), /早於本冊末格/);
      assert.match(await field('frame').innerText(), /第 10 格/);
      assert.equal(await camera(), initialCamera);
      assert.equal(await field('follow').inputValue(), player.id);
    }
    await choose(13, nextPackets);
    assert.match(await field('frame').innerText(), /第 13 格/);
    assert.match(await field('phase').locator('option[value="0"]').innerText(), /第 13 格 · 換冊時變更 · 執行中/);
    assert.equal(await camera(), initialCamera);
    assert.ok(await field('environment-field').isVisible(), 'Show the storm that starts on the first frame of the next volume');
    assert.match(await field('environment').locator('option[value="0"]').innerText(), /第 13 格.*暴風雨.*夜晚.*雷電開啟/);
    assert.match(await field('transition').locator('option[value="0"]').innerText(), /遊戲來源恢復/);
    await field('next').click();
    await field('environment').selectOption('0');
    assert.match(await field('frame').innerText(), /第 13 格/);
    assert.equal(await field('room').inputValue(), '5');
    assert.equal(await field('follow').inputValue(), player.id);
    await field('follow-next').click();
    assert.match(await field('frame').innerText(), /第 14 格/);
    assert.equal(await field('follow-status').innerText(), '');
    await choose(13, nextPackets, 'previous-file');
    assert.match(await field('message').innerText(), /本冊前一格/);
    await choose(10, [firstPackets[0], firstPackets[1], { ...firstPackets[2], elapsedMilliseconds: 901 }], 'previous-file');
    assert.match(await field('message').innerText(), /晚於本冊首格/);
    assert.match(await field('frame').innerText(), /第 14 格/);
    await choose(10, firstPackets, 'previous-file', 9);
    assert.match(await field('message').innerText(), /本冊前一格/);
    await choose(10, firstPackets, 'previous-file', null);
    assert.match(await field('frame').innerText(), /第 12 格/);
    assert.match(await field('phase').locator('option[value="0"]').innerText(), /第 10 格 · 本段首格 · 執行中/);
    assert.match(await field('phase').locator('option[value="2"]').innerText(), /第 12 格 · 遊戲來源暫停/);
    assert.equal(await field('room').inputValue(), '5');
    assert.equal(await field('follow').inputValue(), player.id);
    assert.ok(await field('previous').isHidden(), 'Retain the known clip start when reading an older volume');
    await choose(13, nextPackets);
    await field('follow-next').click();
    const followingCamera = await camera();
    await choose(16, [16, 17, 18].map(n => suspended(storm(packet(n, n * 100, n, [other])))));
    assert.ok(await field('environment-field').isHidden());
    assert.ok(await field('transition-field').isHidden(), 'Continuing the same source pause must not report a second pause');
    assert.match(await field('frame').innerText(), /第 16 格/);
    assert.equal(await field('follow').inputValue(), '');
    assert.match(await field('follow-status').innerText(), /沒有在本冊出現/);
    assert.equal(await camera(), followingCamera);
    await page.locator('#replay-canvas').press('ArrowRight');
    const freeCamera = await camera();
    assert.notEqual(freeCamera, followingCamera);
    await choose(19, [19, 20, 21].map(n => packet(n, n * 100, n, [other])));
    assert.match(await field('frame').innerText(), /第 19 格/);
    assert.equal(await camera(), freeCamera);
    assert.equal(await field('volume-label').innerText(), '已到最後一冊。');
    assert.ok(await field('previous').isVisible());
    console.log('PASS: four consecutive volumes preserve the camera and follow the original player across a gap');
  } finally {
    await page.close();
    await rm(directory, { recursive: true, force: true });
  }
}

async function checkTransferResult(browser, html, reports) {
  const { matchesDebriefCsv } = await import('../../src/VrCommand.Api/wwwroot/console/report-csv.js');
  const room = JSON.parse(await readFile(resolve(reports, 'room-5-seats.json'), 'utf8'));
  const [seat] = room.players;
  assert.equal(room.players.length, 1);
  const { playerId, name, score } = seat;
  assert.ok(matchesDebriefCsv(await readFile(resolve(reports, 'player.csv')), { room, playerId, name, score,
    throughSequence: room.throughSequence, throughCombatSequence: room.finalStreamSequence }));
  const page = await browser.newPage({ offline: true });
  const url = pathToFileURL(resolve(html)).href;
  const errors = [];
  page.on('request', r => { if (r.url() !== url) errors.push(r.url()); });
  page.on('pageerror', e => errors.push(e.message));
  const field = name => page.locator('#player-replay-' + name);
  await page.goto(url);
  await field('message').filter({ hasText: '已載入 5 格' }).waitFor();
  const data = (await readFile(html, 'utf8')).match(/<script type="application\/json" data-player-replay-part>([^<]+)<\/script>/);
  assert.ok(data);
  const clip = JSON.parse(data[1]);
  assert.equal(clip.header.sessionId, room.sessionId);
  assert.equal(clip.header.streamId, room.streamId);
  await field('room').selectOption('5');
  await field('follow').selectOption(playerId);
  assert.ok(await field('player-state').isHidden());
  await field('follow-next').click();
  assert.match(await field('frame').innerText(), /第 3 格/);
  assert.equal(await field('player-state').innerText(), '房間 5 · 血量 100／100 · 彈匣 30 · 備彈 90');
  await field('event-next').click();
  assert.match(await field('frame').innerText(), /第 4 格/);
  assert.equal(await field('player-state').innerText(), `房間 5 · 血量 ${score.health}／100 · 彈匣 30 · 備彈 90`);
  assert.equal(100 - score.health, score.damageTaken);
  await field('room').selectOption('1');
  await field('follow').selectOption(playerId);
  assert.ok(await field('player-state').isHidden());
  await field('follow-back').click();
  assert.equal(await field('player-state').innerText(), '房間 1 · 血量 100／100 · 彈匣 30 · 備彈 90');
  assert.deepEqual(errors, []);
  console.log('PASS: sealed personal CSV, room seat receipt, and offline HTML agree on the transferred player and their health.');
}

async function checkOfflineWeatherAudio(browser, url) {
  const page = await browser.newPage();
  const requests = [];
  page.on('request', r => { if (/^https?:/.test(r.url())) requests.push(r.url()); });
  try {
    // Observe the sources used by the actual Web Audio graph without replacing the decoder or audio nodes.
    await page.addInitScript(() => {
      window.weatherVoices = [];
      const start = AudioBufferSourceNode.prototype.start;
      AudioBufferSourceNode.prototype.start = function (...args) {
        const voice = { loop: this.loop, duration: this.buffer.duration,
          hasSignal: this.buffer.getChannelData(0).some(sample => Math.abs(sample) > .001), stopped: false };
        window.weatherVoices.push(voice);
        const stop = this.stop.bind(this);
        this.stop = (...times) => { voice.stopped = true; return stop(...times); };
        return start.apply(this, args);
      };
    });
    await page.clock.install({ time: new Date('2026-01-01T00:00:00Z') });
    await page.clock.pauseAt(new Date('2026-01-01T00:00:01Z'));
    await page.goto(url);
    const clip = fixture(), first = clip.packets[0];
    clip.packets = [140, 150, 160, 170, 180, 181, 182].map((tick, i) => ({
      ...first, sequence: 10 + i, elapsedMilliseconds: 1000 + 500 * i, weather: 'Storm', lightning: i < 5,
      frame: { ...first.frame, tick, night: true, visibility: 'Storm' }
    }));
    clip.endFrame = clip.packets.at(-1).sequence;
    const control = name => page.locator('#player-replay-' + name);
    const open = () => control('file').setInputFiles({ name: 'weather.json', mimeType: 'application/json',
      buffer: Buffer.from(JSON.stringify(clip)) });
    await open();
    await control('view').waitFor();
    assert.equal(await control('sound').getAttribute('aria-pressed'), 'false');
    await control('sound').click();
    await control('sound').filter({ hasText: '音效：開啟' }).waitFor();
    assert.equal(await page.evaluate(() => window.weatherVoices.length), 0);
    await control('room').selectOption('5');
    await control('play').evaluate(b => b.click());
    const voices = () => page.evaluate(() => window.weatherVoices);
    assert.deepEqual(await voices(), [{ loop: true, duration: 4, hasSignal: true, stopped: false }]);
    for (let i = 0; i < 4; i++) await page.clock.fastForward(510);
    assert.equal(await control('room').inputValue(), '5');
    assert.match(await control('weather').innerText(), /暴風雨.*夜晚.*雷電開啟/);
    assert.deepEqual((await voices())[1], { loop: false, duration: 4, hasSignal: true, stopped: false });
    await page.clock.fastForward(510);
    assert.deepEqual((await voices()).map(v => v.stopped), [false, true]);
    await control('play').evaluate(b => b.click());
    assert.deepEqual((await voices()).map(v => v.stopped), [true, true]);
    clip.header.environmentVersion = 0;
    Object.assign(clip.header, { combatAudioVersion: 1, enemyFireVersion: 1, playerFireVersion: 1 });
    clip.packets = clip.packets.map((p, i) => ({ ...p, frame: { ...p.frame,
      players: first.frame.players.map((actor, j) => {
        const position = { x: j ? 28 : 19, y: 1.6, z: 0 };
        return { ...actor, roomId: j ? 5 : 4, head: position, fireSequence: i ? 1 : 0,
          fireTickPlusOne: i ? 151 : 0, fireOrigin: position, fireDirection: actor.forward, hasFireState: true };
      }),
    } }));
    await open();
    await control('sound').filter({ hasText: '音效：關閉' }).waitFor();
    await control('room').selectOption('5');
    await control('sound').click();
    await control('sound').filter({ hasText: '音效：開啟' }).waitFor();
    await page.getByText('觀看書籤', { exact: true }).click();
    const bookmarkDownload = page.waitForEvent('download');
    await control('save-bookmark').click();
    const bookmark = await bookmarkDownload;
    await control('room').selectOption('4');
    await control('bookmark-file').setInputFiles({ name: 'room5.json', mimeType: 'application/json',
      buffer: await readFile(await bookmark.path()) });
    await control('bookmark-status').filter({ hasText: '已回到書籤的第 10 格' }).waitFor();
    assert.equal(await control('room').inputValue(), '5');
    await control('play').evaluate(b => b.click());
    await page.clock.fastForward(510);
    const observation = await page.locator('#replay-canvas').evaluate(c => ({
      count: c.dataset.combatAudioCount, last: JSON.parse(c.dataset.combatAudioLast || 'null')
    }));
    assert.equal(observation.count, '1');
    assert.equal(observation.last.id, first.frame.players[1].id);
    assert.ok((await voices()).at(-1).hasSignal);
    clip.header.combatAudioVersion = 0;
    await open();
    await control('view').waitFor();
    await control('sound').waitFor({ state: 'hidden' });
    assert.deepEqual(requests, []);
    console.log('PASS: file-only player decodes recorded audio, follows lightning, stops on pause and limits actor sounds to the selected room');
  } finally { await page.close(); }
}

async function main() {
  const browser = await chromium.launch({ headless: true, args: ['--use-angle=swiftshader', '--enable-unsafe-swiftshader'] });
  try {
    if (process.argv[2] === '--transfer-result') {
      await checkTransferResult(browser, process.argv[3], process.argv[4]);
      return;
    }
    await checkOfflineWeatherAudio(browser, pathToFileURL(resolve(process.argv[2])).href);
    await checkBookmarks(browser, pathToFileURL(resolve(process.argv[2])).href);
    await checkVolumeContinuity(browser, resolve(process.argv[2]));
    await checkSparsePlayback(browser, pathToFileURL(resolve(process.argv[2])).href);
    const page = await browser.newPage();
    const errors = [], network = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => { if (/^https?:/.test(request.url())) network.push(request.url()); });
    await page.goto(pathToFileURL(resolve(process.argv[2])).href);
    const control = name => page.locator('#player-replay-' + name);
    const clip = fixture();
    const transfer = fixture();
    transfer.clipName = '開場前跨房';
    const [traveller, peer] = transfer.packets[0].frame.players;
    const arrived = { ...peer, id: traveller.id, health: 80, magazine: 0, reserve: 12 };
    transfer.packets[0].frame.phase = transfer.packets[1].frame.phase = 'Preparing';
    transfer.packets[1].events = [];
    transfer.packets[2].frame.players = [peer, arrived];
    transfer.packets[2].events = [{ playerId: traveller.id, kind: 'PlayerDamaged', hasRay: false }];
    await control('file').setInputFiles({ name: 'transfer.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(transfer)) });
    await control('title').filter({ hasText: transfer.clipName }).waitFor();
    const travellerOption = control('follow').locator('option', { hasText: '房間 1 · 玩家 1' });
    assert.deepEqual(await travellerOption.allTextContents(), ['房間 1 · 玩家 1／房間 5 · 玩家 2']);
    assert.equal(await control('follow').locator('option').count(), 3);
    await control('room').selectOption('5');
    await control('follow').selectOption(traveller.id);
    assert.ok(await control('player-state').isHidden());
    await control('follow-next').click();
    assert.match(await control('frame').innerText(), /第 12 格/);
    assert.equal(await control('follow-status').innerText(), '');
    assert.equal(await control('player-state').innerText(), '房間 5 · 血量 80／100 · 彈匣 0 · 備彈 12');
    assert.equal(await control('event-count').innerText(), '1 個事件畫格');
    await control('room').selectOption('1');
    await control('follow').selectOption(traveller.id);
    await control('follow-back').click();
    assert.match(await control('frame').innerText(), /第 10 格/);
    assert.equal(await control('player-state').innerText(), '房間 1 · 血量 100／100');
    await control('next').click();
    assert.ok(await control('player-state').isHidden());
    await control('follow').selectOption('');
    assert.equal(await control('player-state').textContent(), '');
    assert.match(await control('event-count').innerText(), /沒有符合/);
    console.log('PASS: one venue follow option per player, destination and origin appearances, frame-local events after transfer');
    const load = async () => {
      await control('file').setInputFiles({ name: 'clip.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(clip)) });
      await control('message').filter({ hasText: '已載入 3 格' }).waitFor();
    };
    await load();
    await require('./camera-pointer-drag.cjs')(page, page.locator('#replay-canvas'));
    assert.ok(await control('activity-seek').isHidden(), 'Legacy recordings have no mission clock');
    const activityClip = structuredClone(clip);
    Object.assign(activityClip.header, { missionClockVersion: 1, missionDurationSeconds: 60 });
    activityClip.endFrame = 13;
    activityClip.packets.push(structuredClone(activityClip.packets.at(-1)));
    activityClip.packets.forEach((packet, i) => {
      packet.sequence = 10 + i;
      packet.elapsedMilliseconds = 1000 + 500 * i;
      packet.frame.tick = [100, 101, 101, 110][i];
      if (i === 2) packet.frame.phase = 'Paused';
    });
    await control('file').setInputFiles({ name: 'activity.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(activityClip)) });
    await control('activity-seek').waitFor();
    const activity = control('activity-seconds');
    assert.equal(await activity.getAttribute('min'), '5');
    assert.equal(await activity.getAttribute('max'), '5.5');
    await control('room').selectOption('5');
    await control('follow').selectOption(clip.packets[1].frame.players[0].id);
    const phaseMenu = control('phase');
    assert.deepEqual(await phaseMenu.locator('option').allTextContents(),
      ['選擇階段畫格', '第 10 格 · 本段首格 · 執行中', '第 12 格 · 已暫停', '第 13 格 · 執行中']);
    for (const i of [2, 3, 0]) {
      await phaseMenu.selectOption(String(i));
      assert.match(await control('frame').innerText(), new RegExp('第 ' + (10 + i) + ' 格'));
      assert.equal(await control('room').inputValue(), '5');
      assert.equal(await control('follow').inputValue(), clip.packets[1].frame.players[0].id);
    }
    for (const [target, sequence] of [['5.5', 13], ['5.05', 11], ['5.10', 13], ['5', 10], ['4', 10], ['6', 10]]) {
      await activity.fill(target);
      await activity.press('Enter');
      assert.match(await control('frame').innerText(), new RegExp('第 ' + sequence + ' 格'));
      assert.equal(await control('room').inputValue(), '5');
      assert.equal(await control('follow').inputValue(), clip.packets[1].frame.players[0].id);
    }
    await load();
    assert.ok(await control('activity-seek').isHidden());
    assert.ok(await control('phase-field').isHidden());
    console.log('PASS: recorded activity time, paused duplicate ticks, sparse samples, clip boundaries and legacy files');
    assert.ok(await control('environment-field').isHidden());
    assert.equal(await control('event-count').innerText(), '2 個事件畫格');
    await control('event-kind').selectOption('ShotHit');
    await control('room').selectOption('1');
    assert.equal(await control('event-count').innerText(), '1 個事件畫格');
    await control('event-next').click();
    assert.match(await control('frame').innerText(), /第 12 格/);
    const gap = fixture();
    gap.clipName = '玩家再次入鏡';
    gap.endFrame = 15;
    gap.packets = [1, 0, 1, 1, 0, 1].map((source, index) => {
      const packet = structuredClone(gap.packets[source]);
      packet.frame.tick = packet.sequence = 10 + index;
      packet.elapsedMilliseconds = [0, 100, 200, 200, 200, 8000][index];
      return packet;
    });
    await control('file').setInputFiles({ name: 'gap.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(gap)) });
    await control('title').filter({ hasText: gap.clipName }).waitFor();
    await control('room').selectOption('1');
    const followed = gap.packets[1].frame.players[0].id;
    await control('follow').selectOption(followed);
    assert.ok(await control('follow-back').isHidden());
    await control('follow-next').evaluate(button => {
      document.getElementById('player-replay-play').click();
      button.click();
    });
    assert.equal(await control('play').innerText(), '播放');
    assert.match(await control('frame').innerText(), /第 11 格/);
    assert.ok(await control('follow-next').isHidden());
    await control('next').click();
    assert.ok(await control('follow-back').isVisible() && await control('follow-next').isVisible());
    await control('follow-next').click();
    assert.match(await control('frame').innerText(), /第 14 格/);
    await control('back').click();
    await control('follow-back').click();
    assert.match(await control('frame').innerText(), /第 11 格/);
    assert.equal(await control('follow').inputValue(), followed);
    assert.equal(await control('room').inputValue(), '1');
    await control('number').fill('15');
    await control('jump').getByRole('button').click();
    assert.ok(await control('follow-next').isHidden() && await control('follow-back').isVisible());
    await control('room').selectOption('5');
    assert.ok(await control('follow-next').isHidden() && await control('follow-back').isHidden());
    const seek = async value => {
      await control('seconds').fill(value);
      await control('seek').getByRole('button').click();
    };
    const timed = fixture();
    timed.clipName = '不等間距的時間定位';
    timed.endFrame = 14;
    timed.packets = [30001, 30103, 30103, 32222, 33337].map((elapsedMilliseconds, index) => ({
      ...structuredClone(timed.packets[1]), sequence: 10 + index, elapsedMilliseconds
    }));
    for (const [index, packet] of timed.packets.entries()) {
      if (index >= 1) packet.weather = 'Rain';
      packet.frame.night = index >= 2;
      packet.lightning = index >= 3;
    }
    await control('file').setInputFiles({ name: 'timed.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(timed)) });
    await control('message').filter({ hasText: '已載入 5 格' }).waitFor();
    assert.equal(await control('seconds').getAttribute('max'), '3.336');
    await control('room').selectOption('5');
    await control('follow').selectOption(timed.packets[0].frame.players[0].id);
    const weatherMenu = control('environment');
    assert.deepEqual(await weatherMenu.locator('option').allTextContents(), [
      '跳到畫格', '0.00 秒 · 第 10 格 · 晴朗 · 白天 · 雷電關閉', '0.102 秒 · 第 11 格 · 下雨 · 白天 · 雷電關閉',
      '0.102 秒 · 第 12 格 · 下雨 · 夜晚 · 雷電關閉', '2.221 秒 · 第 13 格 · 下雨 · 夜晚 · 雷電開啟'
    ]);
    await control('play').click();
    for (const index of [2, 1, 3, 0]) {
      const option = await weatherMenu.locator(`option[value="${index}"]`).innerText();
      await weatherMenu.selectOption(String(index));
      assert.ok((await control('frame').innerText()).includes(`第 ${10 + index} 格`));
      assert.ok(option.endsWith(await control('weather').innerText()));
      assert.equal(await control('play').innerText(), '播放');
      assert.equal(await control('room').inputValue(), '5');
      assert.equal(await control('follow').inputValue(), timed.packets[0].frame.players[0].id);
    }
    await seek('0');
    assert.match(await control('frame').innerText(), /第 10 格/);
    await control('play').click();
    await seek('0.102');
    assert.match(await control('frame').innerText(), /第 12 格/);
    assert.equal(await control('play').innerText(), '播放');
    await seek('2.220');
    assert.match(await control('frame').innerText(), /第 12 格/);
    assert.match(await control('time').innerText(), /2\.22 \/ 3\.336/);
    await control('play').evaluate(async button => {
      button.click();
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      button.click();
    });
    assert.match(await control('frame').innerText(), /第 13 格/);
    await seek('2.221');
    assert.match(await control('frame').innerText(), /第 13 格/);
    assert.match(await control('time').innerText(), /2\.221 \/ 3\.336/);
    for (const value of ['3.337', '-0.001', '0.0005', '']) {
      await seek(value);
      assert.equal(await control('seconds').evaluate(input => input.validity.valid), false);
      assert.match(await control('frame').innerText(), /第 13 格/);
    }
    await seek('3.336');
    assert.match(await control('frame').innerText(), /第 14 格/);
    assert.equal(await control('room').inputValue(), '5');
    assert.equal(await control('follow').inputValue(), timed.packets[0].frame.players[0].id);
    const instant = structuredClone(timed);
    instant.clipName = '同一毫秒的片段';
    for (const packet of instant.packets) packet.elapsedMilliseconds = 777;
    await control('file').setInputFiles({ name: 'instant.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(instant)) });
    await control('title').filter({ hasText: instant.clipName }).waitFor();
    assert.equal(await control('seconds').getAttribute('max'), '0');
    await seek('0');
    assert.match(await control('frame').innerText(), /第 14 格/);
    await control('back').click();
    assert.match(await control('frame').innerText(), /第 13 格/);
    await load();
    assert.equal(await control('seconds').inputValue(), '');
    assert.ok(await control('environment-field').isHidden());
    assert.equal(await control('seconds').getAttribute('max'), '0.4');
    const long = fixture();
    const frame = long.packets[0];
    const batch = Array.from({ length: 310 }, (_, i) => ({
      ...frame, frame: { ...frame.frame, tick: i }, sequence: 100 + i, elapsedMilliseconds: 6000 + 50 * i
    }));
    const part = (name, start, end) => ({ ...long, clipName: name, startFrame: batch[start].sequence,
      endFrame: batch[end].sequence, packets: batch.slice(start, end + 1) });
    const firstPart = part('上半場', 0, 155), lastPart = part('下半場', 155, 309);
    const chooseParts = (...parts) => control('file').setInputFiles(parts.map((data, i) =>
      ({ name: `clip-${i}.json`, mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(data)) })));
    await chooseParts(lastPart, firstPart);
    await control('message').filter({ hasText: '已載入 310 格' }).waitFor();
    assert.deepEqual(await control('segment').locator('option').allTextContents(),
      ['選擇片段', '上半場 · 第 100–255 格', '下半場 · 第 255–409 格']);
    await control('room').selectOption('1');
    await control('follow').selectOption(frame.frame.players[0].id);
    await control('segment').selectOption('155');
    assert.match(await control('frame').innerText(), /第 255 格/);
    await control('back').click();
    await control('play').click();
    await page.waitForFunction(() => Number(document.getElementById('replay-timeline').value) >= 156);
    await control('play').click();
    assert.equal(await control('follow').inputValue(), frame.frame.players[0].id);
    assert.equal(await control('room').inputValue(), '1');
    await seek('15.450');
    assert.match(await control('frame').innerText(), /第 409 格/);
    await chooseParts(part('起點', 0, 2), lastPart);
    await control('message').filter({ hasText: '缺少第 103 至 254 格' }).waitFor();
    assert.ok(await control('view').isHidden());
    await load();
    assert.ok(await control('segment-field').isHidden());
    await control('room').selectOption('1'); await control('event-next').click();
    assert.match(await control('event-frame').innerText(), /1 筆/);
    await control('room').selectOption('5');
    await control('event-back').click();
    assert.match(await control('frame').innerText(), /第 11 格/);
    await control('room').selectOption('3');
    assert.ok(await control('event-back').isDisabled() && await control('event-next').isDisabled());
    assert.ok(await control('event-frame').isHidden());
    await control('room').selectOption('all');
    await control('event-next').click();
    assert.match(await control('event-frame').innerText(), /2 筆/);
    const departedEvent = '00000000-0000-0000-0000-000000000010';
    clip.packets[0].frame.players.shift();
    clip.packets[2].events[0].eventId = departedEvent;
    clip.eventRooms = { [departedEvent]: 1 };
    await load();
    await control('room').selectOption('1');
    assert.ok(await control('follow').isDisabled());
    await control('event-next').click();
    assert.match(await control('frame').innerText(), /第 12 格/);
    assert.match(await control('event-frame').innerText(), /1 筆/);
    delete clip.eventRooms;
    clip.playerReplayVersion = 2;
    clip.roomId = 1;
    clip.header.roomIds = [1];
    for (const packet of clip.packets) packet.frame.players = [];
    clip.packets[1].events = [];
    clip.packets[2].events.splice(1);
    await load();
    await control('event-next').click();
    assert.match(await control('frame').innerText(), /第 12 格/);
    if (process.argv[3]) {
      await control('file').setInputFiles(resolve(process.argv[3]));
      await control('message').filter({ hasText: '已載入 2 格' }).waitFor();
      for (const selected of ['1', '5']) {
        await control('room').selectOption(selected);
        assert.equal(await control('event-count').innerText(), '1 個事件畫格');
        assert.match(await control('event-frame').innerText(), /玩家受傷 1 筆/);
        assert.equal(await control('follow').isDisabled(), selected === '1');
      }
      await control('room').selectOption('all');
      assert.match(await control('event-frame').innerText(), /玩家受傷 2 筆/);
      await seek(await control('seconds').getAttribute('max'));
      assert.ok(await control('next').isDisabled());
    }
    if (process.argv[4]) {
      const conditions = [
        ['linked', '暴風雨 · 夜晚 · 雷電開啟', 640],
        ['room-1', '下雨 · 白天 · 雷電關閉', 64], ['room-2', '下雨 · 白天 · 雷電關閉', 64],
        ['room-3', '暴風雨 · 夜晚 · 雷電開啟', 128], ['room-4', '濃霧 · 夜晚 · 雷電關閉', 0],
        ['room-5', '暴風雨 · 夜晚 · 雷電開啟', 128]
      ];
      const canvas = page.locator('#replay-canvas');
      for (const [name, label, rain] of conditions) {
        await control('file').setInputFiles(resolve(process.argv[4], name + '.json'));
        await control('title').filter({ hasText: name }).waitFor();
        assert.equal(await weatherMenu.locator('option').count(), 3);
        assert.equal(await control('weather').innerText(), '晴朗 · 白天 · 雷電關閉');
        assert.equal(await canvas.getAttribute('data-rain-count'), '0');
        await weatherMenu.selectOption('2');
        assert.match(await control('frame').innerText(), /第 3 格/);
        assert.equal(await control('weather').innerText(), label);
        assert.equal(await canvas.getAttribute('data-rain-count'), String(rain));
        await weatherMenu.selectOption('0');
        assert.equal(await control('weather').innerText(), '晴朗 · 白天 · 雷電關閉');
      }
      console.log('PASS: opening all six API exports, selecting environment changes and restoring the initial weather');
    }
    if (process.argv[5]) {
      const partFile = (scope, name) => resolve(process.argv[5], scope + '-' + name + '.json');
      for (const scope of ['full', 'room']) {
        await control('file').setInputFiles([partFile(scope, 'last'), partFile(scope, 'first')]);
        await control('message').filter({ hasText: '已載入 310 格' }).waitFor();
        await control('segment').selectOption('159');
        assert.match(await control('frame').innerText(), /第 160 格/);
        await control('next').click();
        assert.match(await control('frame').innerText(), /第 161 格/);
        assert.equal(await control('room').locator('option').count(), scope === 'full' ? 6 : 1);
        await seek(await control('seconds').getAttribute('max'));
        assert.match(await control('frame').innerText(), /第 310 格/);
      }
      await control('file').setInputFiles([partFile('full', 'first'), partFile('room', 'last')]);
      await control('message').filter({ hasText: '相同房間範圍' }).waitFor();
      assert.ok(await control('view').isHidden());
      console.log('PASS: consecutive sealed exports in full venue and room scope; mixed scopes refused');
    }
    assert.deepEqual(errors, []);
    assert.deepEqual(network, []);
    console.log('PASS: offline five-room events, nearest recorded player appearances, scoped reload and millisecond time seeking with irregular and duplicate timestamps');
  } finally { await browser.close(); }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
