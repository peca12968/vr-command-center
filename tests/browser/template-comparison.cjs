const assert = require('node:assert/strict');
const fs = require('node:fs/promises');

module.exports = async ({ context, api, tokens, base }) => {
  const saved = await api('/missions', 'POST', {
    name: '草稿備份比對', briefing: '核對場景配置', durationSeconds: 180,
    environment: { mode: 'VR', weather: 'Clear', timeOfDay: 'Day', lightning: false },
    enemies: { count: 0, behavior: 'Hold', autoAttack: false },
    props: [{ assetId: 'barrel', position: { x: 1, y: 0, z: 2 }, yawDegrees: 30 }]
  }, 'Master', 201);
  const source = await context.newPage(), target = await context.newPage();
  const panel = target.locator('#template-comparison'), summary = panel.locator('summary');
  const rows = panel.locator('tbody tr');
  const upload = target.locator('#mission-template-file');
  const requests = [];
  target.on('request', request => {
    if (request.method() !== 'GET') requests.push(new URL(request.url()).pathname);
  });
  async function checkFile(file) {
    await upload.setInputFiles(file);
    await target.locator('#check-mission-template').click();
    await panel.waitFor();
    await summary.click();
    await panel.locator('#template-comparison-status').filter({ hasText: /差異|相同/ }).waitFor();
  }
  try {
    for (const page of [source, target]) {
      await page.goto(base + '/console/');
      await page.locator('#login-key').fill(tokens.Master);
      await page.locator('#login-form button').click();
      await page.locator('#tab-missions').click();
      await page.locator('#edit-mission').selectOption(saved.id);
      await page.locator('#load-mission').click();
      await page.locator('#draft-status').filter({ hasText: '第 1 版' }).waitFor();
    }
    await source.locator('#prop-x').fill('1.375'); await source.locator('#prop-x').blur();
    const started = source.waitForEvent('download');
    await source.locator('#export-draft-template').click();
    const download = await started;
    const file = { name: download.suggestedFilename(), mimeType: 'application/json', buffer: await fs.readFile(await download.path()) };
    requests.length = 0;
    await checkFile(file);
    assert.deepEqual(await rows.allTextContents(), ['物件 1barrel · (1.375, 0, 2) m · 30°barrel · (1, 0, 2) m · 30°']);
    assert.equal(await target.locator('#prop-x').inputValue(), '1');
    await target.locator('#prop-x').fill('1.375'); await target.locator('#prop-x').blur();
    assert.equal(await panel.evaluate(node => node.open), false);
    await summary.click();
    await panel.getByText('範本與目前草稿相同。').waitFor();
    assert.equal(await rows.count(), 0);
    await target.locator('#add-sandbag').click();
    await summary.click(); await rows.first().waitFor();
    assert.deepEqual(await rows.first().locator('th, td').allTextContents(), ['物件 2', '（無物件）', 'sandbag · (0, 0, 0) m · 0°']);
    assert.ok(await target.locator('#undo-prop').isEnabled());
    await upload.setInputFiles({ ...file, buffer: Buffer.from('{}') });
    await target.locator('#check-mission-template').click();
    await target.locator('#notice.error').waitFor();
    assert.ok(await panel.isHidden());
    assert.ok(await target.locator('#use-mission-template').isDisabled());
    assert.equal(await target.locator('#prop-select option').count(), 2);
    assert.deepEqual(requests.filter(route => route.startsWith('/api/mission') && route !== '/api/mission-layout'),
      ['/api/mission-templates/check-file', '/api/mission-templates/check-file']);
    target.once('dialog', dialog => dialog.accept());
    await target.reload();
    await target.locator('#login-key').fill(tokens.Master);
    await target.locator('#login-form button').click();
    await target.locator('#tab-missions').click();
    assert.ok(await panel.isHidden());
    await checkFile(file);
    await target.locator('#use-mission-template').click();
    assert.equal(await target.locator('#draft-name').inputValue(), saved.definition.name);
    assert.equal(await target.locator('#prop-x').inputValue(), '1.375');
    assert.equal(await target.locator('#prop-select option').count(), 1);
    assert.ok(await panel.isHidden());
    assert.ok(await target.locator('#save-revision').isDisabled());
    assert.equal((await api('/missions/' + saved.id + '/history')).headId, saved.id);
    await target.locator('#edit-mission').selectOption(saved.id);
    target.once('dialog', dialog => dialog.accept());
    await target.locator('#load-mission').click();
    await target.locator('#draft-status').filter({ hasText: '第 1 版' }).waitFor();
    await target.locator('#draft-duration').fill('360');
    const imported = JSON.parse(file.buffer);
    imported.definition.name = '另一份任務';
    imported.definition.environment = { mode: 'MR', weather: 'Storm', timeOfDay: 'Night', lightning: true };
    await checkFile({ ...file, buffer: Buffer.from(JSON.stringify(imported)) });
    await target.locator('#use-template-environment').click();
    assert.equal(await target.locator('#draft-mode').inputValue(), 'MR');
    assert.equal(await target.locator('#draft-weather').inputValue(), 'Storm');
    assert.equal(await target.locator('#prop-x').inputValue(), '1');
    await summary.click();
    await target.locator('#use-template-layout').click();
    assert.equal(await target.locator('#prop-x').inputValue(), '1.375');
    await target.locator('#undo-prop').click();
    assert.equal(await target.locator('#prop-x').inputValue(), '1');
    assert.equal(await target.locator('#draft-time').inputValue(), 'Night');
    await target.locator('#redo-prop').click();
    const unchanged = await api('/missions/' + saved.id + '/history');
    assert.equal(unchanged.headId, saved.id);
    await target.locator('#save-revision').click();
    await target.locator('#draft-status').filter({ hasText: '第 2 版' }).waitFor();
    const head = await api('/missions/' + saved.id + '/history');
    const revision = await api('/missions/' + head.headId + '/version');
    assert.equal(revision.seriesId, unchanged.seriesId);
    assert.deepEqual(revision.mission.definition, {
      ...saved.definition, durationSeconds: 360, environment: imported.definition.environment, props: imported.definition.props
    });
    await target.locator('#load-mission').click();
    await target.locator('#draft-status').filter({ hasText: '已載入草稿' }).waitFor();
    assert.equal(await target.locator('#draft-duration').inputValue(), '360');
    assert.equal(await target.locator('#draft-briefing').inputValue(), saved.definition.briefing);
    assert.ok(await target.locator('#draft-lightning').isChecked());
    assert.equal(await target.locator('#prop-x').inputValue(), '1.375');
    imported.definition.props = [];
    await checkFile({ ...file, buffer: Buffer.from(JSON.stringify(imported)) });
    await target.locator('#use-template-environment').click();
    assert.ok((await target.locator('#draft-status').innerText()).includes('已載入草稿'));
    await target.locator('#use-template-layout').click();
    assert.ok(await target.locator('#prop-inspector').isHidden());
    await target.locator('#undo-prop').click();
    assert.equal(await target.locator('#prop-x').inputValue(), '1.375');
    assert.equal((await api('/missions/' + saved.id + '/history')).headId, head.headId);
    // Reuse only the environment and the layout of version 1 in the version 2 draft.
    const briefing = '保留本次編輯的內容';
    await target.locator('#draft-briefing').fill(briefing);
    await target.locator('#mission-version').selectOption(saved.id);
    await target.locator('#compare-version').click();
    const comparison = target.locator('#mission-comparison');
    await comparison.locator('#mission-comparison-summary').filter({ hasText: '第 1 版' }).waitFor();
    await comparison.locator('#use-version-environment').click();
    assert.equal(await target.locator('#draft-mode').inputValue(), saved.definition.environment.mode);
    assert.equal(await target.locator('#prop-x').inputValue(), '1.375');
    assert.ok(!(await comparison.locator('tbody th').allTextContents()).includes('環境模式'));
    await comparison.locator('#use-version-layout').click();
    assert.equal(await target.locator('#prop-x').inputValue(), '1');
    assert.deepEqual(await comparison.locator('tbody th').allTextContents(), ['任務內容', '任務時間']);
    assert.equal(await target.locator('#draft-duration').inputValue(), '360');
    await target.locator('#undo-prop').click();
    assert.ok(await comparison.isHidden());
    assert.equal(await target.locator('#prop-x').inputValue(), '1.375');
    assert.equal(await target.locator('#draft-mode').inputValue(), saved.definition.environment.mode);
    await target.locator('#redo-prop').click();
    assert.equal((await api('/missions/' + saved.id + '/history')).headId, head.headId);
    await target.locator('#save-revision').click();
    await target.locator('#draft-status').filter({ hasText: '第 3 版' }).waitFor();
    const third = await api('/missions/' + (await api('/missions/' + saved.id + '/history')).headId + '/version');
    assert.equal(third.previousId, head.headId);
    assert.deepEqual(third.mission.definition, { ...saved.definition, briefing, durationSeconds: 360 });
    assert.deepEqual((await api('/missions/' + saved.id)).definition, saved.definition);
    assert.deepEqual((await api('/missions/' + head.headId)).definition, revision.mission.definition);
    imported.definition.briefing = '  請在入口集合。\r\n\r\n保留末行空白。  ';
    imported.definition.durationSeconds = 600;
    await checkFile({ ...file, buffer: Buffer.from(JSON.stringify(imported)) });
    await target.locator('#use-template-duration').click();
    assert.equal(await target.locator('#draft-duration').inputValue(), '600');
    assert.equal(await target.locator('#draft-briefing').inputValue(), briefing);
    await summary.click();
    await target.locator('#use-template-briefing').click();
    assert.equal(await target.locator('#draft-briefing').inputValue(), imported.definition.briefing.replaceAll('\r\n', '\n'));
    assert.equal((await api('/missions/' + saved.id + '/history')).headId, third.mission.id);
    await target.locator('#save-revision').click();
    await target.locator('#draft-status').filter({ hasText: '第 4 版' }).waitFor();
    const fourth = await api('/missions/' + (await api('/missions/' + saved.id + '/history')).headId + '/version');
    assert.equal(fourth.previousId, third.mission.id);
    assert.deepEqual(fourth.mission.definition, { ...third.mission.definition, briefing: imported.definition.briefing, durationSeconds: 600 });
    // Bring back the first version's time while keeping the imported briefing verbatim.
    await target.locator('#mission-version').selectOption(saved.id);
    await target.locator('#compare-version').click();
    await comparison.locator('#use-version-duration').click();
    assert.deepEqual(await comparison.locator('tbody th').allTextContents(), ['任務內容']);
    const finalBriefing = '核對場景配置\n補充集合地點';
    await comparison.locator('#use-version-briefing').click();
    assert.equal(await target.locator('#draft-briefing').inputValue(), saved.definition.briefing);
    await target.locator('#draft-briefing').fill(finalBriefing);
    await target.locator('#save-revision').click();
    await target.locator('#draft-status').filter({ hasText: '第 5 版' }).waitFor();
    const fifth = await api('/missions/' + (await api('/missions/' + saved.id + '/history')).headId + '/version');
    assert.equal(fifth.previousId, fourth.mission.id);
    assert.deepEqual(fifth.mission.definition, { ...saved.definition, briefing: finalBriefing });
    await target.locator('#launch-version').click();
    await target.locator('#launch-preview-version').filter({ hasText: '第 5 版' }).waitFor();
    assert.equal(await target.locator('#launch-preview-duration').innerText(), '180 秒');
    assert.equal(await target.locator('#launch-preview-briefing-text').textContent(), finalBriefing);
    await target.locator('#tab-missions').click();
    await target.locator('#mission-version').selectOption(saved.id);
    await target.locator('#compare-version').click();
    await comparison.waitFor();
    await target.locator('#mission-version').selectOption(head.headId);
    assert.ok(await comparison.isHidden());
    await target.locator('#logout').click();
    await target.locator('#login-key').fill(tokens.Room1);
    await target.locator('#login-form button').click();
    await target.locator('#tab-missions').click();
    await target.locator('#edit-mission').selectOption(fifth.mission.id);
    await target.locator('#load-mission').click();
    await target.locator('#draft-status').filter({ hasText: '第 5 版' }).waitFor();
    await target.locator('#mission-version').selectOption(saved.id);
    await target.locator('#compare-version').click();
    await comparison.waitFor();
    for (const id of ['use-version-briefing', 'use-version-duration', 'use-version-environment', 'use-version-layout']) {
      const button = comparison.locator('#' + id);
      assert.ok(await button.isHidden() && await button.isDisabled());
    }
  } finally { await Promise.all([source.close(), target.close()]); }
};
