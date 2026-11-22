const assert = require('node:assert/strict');

module.exports = async function checkCalibrationBatch(page, files) {
  const batch = page.locator('#mr-venue-batch'), status = page.locator('#mr-venue-status');
  const input = id => page.locator('#mr-venue-alignment-' + id);
  const ids = [4, 2, 5, 1, 3];
  const payload = ids.map((room, i) => ({ name: `scan-${i}.json`, mimeType: 'application/json', buffer: files[room - 1] }));
  await page.locator('#mr-venue-batch:enabled').waitFor();
  await batch.setInputFiles(payload);
  await page.waitForFunction(() => !document.querySelector('#mr-venue-batch').disabled);
  assert.equal(await status.textContent(), '已依房號填入五份鎖定的校正檔。');
  async function checkFiles() {
    for (const [i, room] of ids.entries()) {
      const selected = await input(room).evaluate(async node => ({
        name: node.files[0].name, bytes: Array.from(new Uint8Array(await node.files[0].arrayBuffer()))
      }));
      assert.equal(selected.name, payload[i].name);
      assert.deepEqual(Buffer.from(selected.bytes), files[room - 1]);
    }
  }
  await checkFiles();
  await batch.setInputFiles(payload.slice(1));
  await status.filter({ hasText: '請選擇五份' }).waitFor();
  await batch.setInputFiles([...payload.slice(0, 4), payload[0]]);
  await status.filter({ hasText: '房間 4 有兩份檔案' }).waitFor();
  await batch.setInputFiles([...payload.slice(0, 4), { ...payload[4], buffer: Buffer.concat([payload[4].buffer, Buffer.from('\n')]) }]);
  await status.filter({ hasText: '房間 3 的檔案與本場鎖定的原始檔不符' }).waitFor();
  await checkFiles();
};
