const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const { createHash } = require('node:crypto');

module.exports = async function alignmentRoomDrafts({ context, tokens, base }) {
  const page = await context.newPage();
  const room = page.locator('#alignment-room'), run = page.locator('#alignment-run');
  const save = page.locator('#alignment-download'), summary = page.locator('#alignment-summary');
  const field = (marker, space, axis) => page.locator(`#alignment-${marker}-${space}-${axis}`);
  const reports = new Map();
  async function login() {
    await page.locator('#login-key').fill(tokens.Master);
    await page.locator('#login-form button').click();
    await page.locator('#tab-missions').click();
  }
  try {
    await page.goto(base + '/console/');
    await login();
    for (let id = 1; id <= 5; id++) {
      await room.selectOption(String(id));
      assert.equal(await field('a', 'tracking', 'x').inputValue(), '', 'A new room starts with empty tracking coordinates');
      assert.equal(await field('a', 'room', 'x').inputValue(), '-2');
      const ax = -2 + id / 8;
      const markers = [[ax, -2], [2, -2], [-2, 2]].map(([x, z]) => ({ room: { x, z }, tracking: { x: x + id, z: z - id } }));
      await field('a', 'room', 'x').fill(String(ax));
      for (const [index, name] of ['a', 'b', 'c'].entries()) {
        for (const axis of ['x', 'z']) await field(name, 'tracking', axis).fill(String(markers[index].tracking[axis]));
      }
      await run.click();
      await summary.filter({ hasText: '均在 5 公分' }).waitFor();
      const transfer = page.waitForEvent('download');
      await save.click();
      const downloaded = await transfer;
      assert.equal(downloaded.suggestedFilename(), `room-${id}-floor-alignment.json`);
      const raw = await fs.readFile(await downloaded.path(), 'utf8');
      const report = JSON.parse(raw);
      assert.equal(report.roomId, id);
      assert.deepEqual(report.roomOrigin, { x: (id - 3) * 14, z: 0 });
      assert.deepEqual(report.translation, { x: -id, z: id });
      assert.deepEqual(report.markers.map(({room, tracking}) => ({room, tracking})), markers);
      const verified = await page.evaluate(async ({ body, token }) => {
        const response = await fetch('/api/room-alignment/check-file', { method: 'POST', body,
          headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' } });
        if (!response.ok) throw Error('Alignment file check returned ' + response.status);
        return response.json();
      }, { body: raw, token: tokens.Master });
      assert.deepEqual(verified, { roomId: id, sha256: createHash('sha256').update(raw).digest('hex') });
      reports.set(id, report);
    }
    for (const id of [3, 1, 5, 2, 4]) {
      await room.selectOption(String(id));
      assert.ok(await save.isDisabled());
      for (const [i, name] of ['a','b','c'].entries()) {
        for (const space of ['room','tracking']) for (const axis of ['x','z'])
          assert.equal(Number(await field(name, space, axis).inputValue()), reports.get(id).markers[i][space][axis]);
      }
    }
    const endpoint = '**/api/room-alignment';
    let signalHeld;
    const held = new Promise(resolve => { signalHeld = resolve; });
    await page.route(endpoint, route => { signalHeld(route); });
    await run.click();
    const previousRequest = await held;
    await room.selectOption('2');
    await previousRequest.fulfill({ json: reports.get(4) });
    await page.unroute(endpoint);
    await run.click();
    await summary.filter({ hasText: '均在 5 公分' }).waitFor();
    assert.match(await page.locator('#alignment-transform').innerText(), /房間 2 ·/);
    await room.selectOption('4');
    const wrong = structuredClone(reports.get(4));
    wrong.markers[0].tracking.x += 1;
    for (const reply of [wrong, { ...reports.get(4), markers: [] }, { ...reports.get(4), withinTolerance: 'false' }]) {
      await page.route(endpoint, route => route.fulfill({ json: reply }));
      await run.click();
      await summary.filter({ hasText: '與本次房間或量測資料不符' }).waitFor();
      assert.ok(await save.isDisabled());
      assert.ok(await page.locator('#alignment-details').isHidden());
      await page.unroute(endpoint);
    }
    await run.click();
    await summary.filter({ hasText: '均在 5 公分' }).waitFor();
    assert.ok(await save.isEnabled());
    const originalC = reports.get(4).markers[2].tracking.x;
    await field('c', 'tracking', 'x').fill(String(originalC + 0.05));
    await run.click();
    await summary.filter({ hasText: '均在 5 公分' }).waitFor();
    assert.ok(await save.isEnabled());
    await field('c', 'tracking', 'x').fill(String(originalC + 0.051));
    await run.click();
    await summary.filter({ hasText: '超過 5 公分' }).waitFor();
    assert.match(await page.locator('#alignment-results tr').last().innerText(), /5\.10 公分/);
    assert.ok(await save.isDisabled());
    await page.locator('#logout').click();
    await login();
    for (const id of [1, 4, 5]) {
      await room.selectOption(String(id));
      assert.equal(await field('a', 'room', 'x').inputValue(), '-2');
      assert.equal(await field('a', 'tracking', 'x').inputValue(), '');
      assert.ok(await save.isDisabled());
    }
  } finally { await page.close(); }
};
