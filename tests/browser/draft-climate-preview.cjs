const assert = require('node:assert/strict');
const path = require('node:path');

module.exports = async function draftClimatePreview({context, api, tokens, base, screenshots}) {
  const page = await context.newPage();
  const get = id => page.locator('#' + id);
  const panel = get('prop-appearance-panel'), canvas = panel.locator('canvas');
  const climate = get('prop-appearance-climate'), compare = get('prop-appearance-lightning');
  const shot = name => canvas.screenshot({ path: screenshots && path.join(screenshots, name + '.png') });
  try {
    await page.goto(base + '/console/');
    await get('login-key').fill(tokens.Master);
    await page.locator('#login-form button').click();
    await get('tab-missions').click();
    await panel.locator('summary').click();
    await get('prop-appearance-room').click();
    await canvas.waitFor();
    assert.equal(await climate.textContent(), '晴朗 · 白天 · 閃電關閉');
    assert.equal(await compare.isVisible(), false);
    await get('draft-name').fill('全房環境預覽');
    await get('add-sandbag').click();
    await get('prop-x').fill('-2.5');
    await get('prop-x').blur();
    await get('add-barrel').click();
    await get('prop-x').fill('2.5');
    await get('prop-x').blur();

    const clear = await shot('clear-day');
    await get('draft-weather').selectOption('Fog');
    assert.equal(await climate.textContent(), '濃霧 · 白天 · 閃電關閉');
    assert.notDeepEqual(await shot('fog-day'), clear);
    await get('draft-weather').selectOption('Storm');
    await get('draft-time').selectOption('Night');
    await get('draft-lightning').check();
    assert.equal(await climate.textContent(), '暴風雨 · 夜晚 · 閃電開啟');
    const history = await get('prop-history-status').textContent();
    const storm = await shot('storm-night');
    await compare.click();
    assert.equal(await compare.getAttribute('aria-pressed'), 'true');
    const lit = await shot('storm-lightning');
    assert.notDeepEqual(lit, storm);
    assert.deepEqual(await canvas.screenshot(), lit, 'Lightning comparison stays still until dismissed');
    assert.equal(await get('prop-history-status').textContent(), history);
    await compare.click();
    assert.deepEqual(await canvas.screenshot(), storm);
    await get('draft-lightning').uncheck();
    assert.equal(await compare.isVisible(), false);
    await get('draft-lightning').check();

    await page.locator('#mission-form button[type=submit]').click();
    await get('draft-status').filter({hasText: '已儲存於'}).waitFor();
    const id = await get('mission-version').inputValue();
    const definition = (await api('/missions/' + id)).definition;
    assert.deepEqual(definition.environment, { mode: 'VR', weather: 'Storm', timeOfDay: 'Night', lightning: true });
    assert.deepEqual(definition.props.map(prop => prop.position.x), [-2.5, 2.5]);
    await get('tab-operations').click();
    await canvas.waitFor({state:'detached'});
    await get('tab-missions').click();
    await canvas.waitFor();
    assert.equal(await climate.textContent(), '暴風雨 · 夜晚 · 閃電開啟');
    assert.equal(await compare.getAttribute('aria-pressed'), 'false');
  } finally { await page.close(); }
};
