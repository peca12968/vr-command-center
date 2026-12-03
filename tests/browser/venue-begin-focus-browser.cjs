const assert = require('node:assert/strict');

module.exports = async function checkVenueBeginFocus(page) {
  const size = page.locator('#venue-begin-size');
  const roomLink = page.getByRole('button', { name: '查看房間 1 名冊', exact: true });
  const seat = page.locator('[data-begin-seat-room="1"] [data-begin-seat="5"]');
  const seatLink = seat.getByRole('button');
  const focused = () => page.evaluate(() => document.activeElement?.getAttribute('aria-label'));
  // Changing the policy via script models an update without moving keyboard focus.
  async function setSize(value, state) {
    await size.evaluate((select, next) => {
      select.value = next;
      select.dispatchEvent(new Event('change', { bubbles: true }));
    }, value);
    await page.waitForFunction(expected => (
      document.querySelector('[data-begin-seat-room="1"] [data-begin-seat="5"]')?.dataset.seatState === expected
    ), state);
  }
  await size.selectOption('2');
  await roomLink.focus();
  await setSize('1', 'OutsideStage');
  assert.equal(await focused(), '查看房間 1 名冊');

  await seatLink.focus();
  const original = await focused();
  assert.ok(original?.startsWith('查看房間 1 第 5 席名冊'));
  await setSize('2', 'OutsideStage');
  assert.equal(await focused(), original);

  await setSize('5', 'Unknown');
  assert.equal(await page.evaluate(() => document.activeElement?.id), 'venue-phase-title');
  await size.focus();
  await setSize('2', 'OutsideStage');
  assert.equal(await page.evaluate(() => document.activeElement?.id), 'venue-begin-size');
  await size.selectOption('5');
};
