const assert = require('node:assert/strict');
const path = require('node:path');

module.exports = async function propAppearanceBrowser({ context, api, tokens, base, screenshots }) {
  const page = await context.newPage();
  const node = id => page.locator('#' + id);
  const panel = node('prop-appearance-panel'), angle = node('prop-appearance-angle');
  const placement = node('prop-appearance-placement'), canvas = panel.locator('canvas');
  async function login() {
    await page.goto(base + '/console/');
    await node('login-key').fill(tokens.Master);
    await page.locator('#login-form button').click();
    await node('tab-missions').click();
  }
  async function field(id, value) {
    await node(id).fill(String(value));
    await node(id).blur();
  }
  try {
    await login();
    await node('draft-name').fill('場景物件預覽配置測試');
    await node('add-sandbag').click();
    await field('prop-x', -2.4);
    await field('prop-z', 1.7);
    await field('prop-yaw', 35);
    await node('add-barrel').click();
    await field('prop-x', 2.1);
    await field('prop-z', -1.3);
    await node('prop-select').selectOption('0');
    assert.equal(await canvas.count(), 0);
    const draftStatus = await node('draft-status').textContent();
    const historyStatus = await node('prop-history-status').textContent();
    await panel.locator('summary').click();
    await canvas.waitFor();
    const perspective = await canvas.screenshot({ path: screenshots && path.join(screenshots, 'sandbag-perspective.png') });
    assert.equal(await placement.textContent(), 'X -2.4 · Y 0 · Z 1.7 公尺 · 35°');
    await angle.click();
    assert.equal(await angle.getAttribute('aria-pressed'), 'true');
    const overhead = await canvas.screenshot({ path: screenshots && path.join(screenshots, 'sandbag-overhead.png') });
    assert.notDeepEqual(overhead, perspective);
    const overheadShape = await page.evaluate(async png => {
      const image = new Image();
      image.src = 'data:image/png;base64,' + png;
      await image.decode();
      const canvas = document.createElement('canvas');
      canvas.width = image.width;
      canvas.height = image.height;
      const ctx = canvas.getContext('2d');
      ctx.drawImage(image, 0, 0);
      const { data } = ctx.getImageData(0, 0, canvas.width, canvas.height);
      let count = 0, sumX = 0, sumY = 0, sumXY = 0;
      for (let y = 0; y < canvas.height; y++) for (let x = 0; x < canvas.width; x++) {
        const i = (y * canvas.width + x) * 4;
        if (data[i] <= data[i + 1] + 5 || data[i] <= data[i + 2] + 12) continue;
        count++;
        sumX += x;
        sumY += y;
        sumXY += x * y;
      }
      return { count, height: canvas.height, centreY: sumY / count, slope: sumXY / count - sumX * sumY / count ** 2 };
    }, overhead.toString('base64'));
    assert.ok(overheadShape.count > 300 && Math.abs(overheadShape.centreY / overheadShape.height - .5) < .08,
      'The overhead model stays centered after a fractional Z move');
    assert.ok(overheadShape.slope > 0, 'A positive yaw turns clockwise on both the preview and the map');
    assert.equal(await node('draft-status').textContent(), draftStatus);
    assert.equal(await node('prop-history-status').textContent(), historyStatus);
    assert.equal(await node('prop-layer').locator('[data-selected=true]').getAttribute('transform'), 'translate(-2.4 -1.7) rotate(35)');

    await node('layout-map').press('ArrowRight');
    assert.equal(await placement.textContent(), 'X -1.9 · Y 0 · Z 1.7 公尺 · 35°');
    await node('rotate-prop').click();
    await node('undo-prop').click();
    assert.equal(await placement.textContent(), 'X -1.9 · Y 0 · Z 1.7 公尺 · 35°');
    await node('prop-select').selectOption('1');
    assert.equal(await placement.textContent(), 'X 2.1 · Y 0 · Z -1.3 公尺 · 0°');
    assert.notDeepEqual(await canvas.screenshot(), overhead);

    await field('prop-asset', 'unknown-legacy');
    await node('prop-appearance-status').filter({ hasText: '這個素材沒有可預覽的 3D 模型。' }).waitFor();
    await canvas.waitFor({ state: 'detached' });
    await node('undo-prop').click();
    await canvas.waitFor();
    await node('tab-operations').click();
    await canvas.waitFor({ state: 'detached' });
    await node('tab-missions').click();
    await canvas.waitFor();

    await page.locator('#mission-form button[type=submit]').click();
    await node('draft-status').filter({ hasText: '已儲存於' }).waitFor();
    const id = await node('mission-version').inputValue();
    const props = (await api('/missions/' + id)).definition.props;
    assert.deepEqual(props, [
      { assetId: 'sandbag', position: { x: -1.9, y: 0, z: 1.7 }, yawDegrees: 35 },
      { assetId: 'barrel', position: { x: 2.1, y: 0, z: -1.3 }, yawDegrees: 0 },
    ]);

    await page.route('**/prop-appearance.js', route => route.abort());
    await login();
    await node('edit-mission').selectOption(id);
    await node('load-mission').click();
    await page.waitForFunction(saved => document.querySelector('#mission-version').value === saved, id);
    await panel.locator('summary').click();
    await node('prop-appearance-status').filter({ hasText: '這個瀏覽器目前無法顯示 3D 預覽。' }).waitFor();
    assert.equal(await canvas.count(), 0);
    assert.equal(await node('prop-x').inputValue(), '-1.9');
    assert.equal(await node('prop-yaw').inputValue(), '35');
    await node('layout-map').press('ArrowLeft');
    assert.equal(await node('prop-x').inputValue(), '-2.4');
  } finally { await page.close(); }
};
