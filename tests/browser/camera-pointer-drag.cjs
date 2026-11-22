const assert = require('node:assert/strict');

module.exports = async function checkCameraPointerDrag(page, canvas) {
  await canvas.scrollIntoViewIfNeeded();
  const bounds = await canvas.boundingBox();
  const point = (fraction, id) => ({ x: bounds.x + fraction * bounds.width, y: bounds.y + bounds.height / 2, id });
  const first = point(0.35, 1), second = point(0.70, 2);
  const camera = () => canvas.getAttribute('data-camera');
  const before = await camera();
  const touch = await page.context().newCDPSession(page);
  const send = (type, touchPoints) => touch.send('Input.dispatchTouchEvent', { type, touchPoints });
  async function move(points, primary) {
    // Chromium may deliver a coalesced move after the protocol command returns.
    const signal = await canvas.evaluateHandle((node, primary) => {
      const state = { delivered: false };
      function moved(event) {
        if (event.isPrimary !== primary) return;
        node.removeEventListener('pointermove', moved);
        state.delivered = true;
      }
      node.addEventListener('pointermove', moved);
      return state;
    }, primary);
    try {
      await send('touchMove', points);
      await page.waitForFunction(signal => signal.delivered, signal, { timeout: 5000 });
    } finally { await signal.dispose(); }
  }
  try {
    await touch.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 2 });
    await send('touchStart', [first]);
    await send('touchStart', [first, second]);
    await move([first, { ...second, x: second.x + 32 }], false);
    assert.equal(await camera(), before, 'Moving the second finger must leave the camera in place');
    // A cancellation from another pointer must not end the captured gesture.
    await canvas.dispatchEvent('pointercancel', { pointerId: 9999 });
    await move([{ ...first, x: first.x + 48, y: first.y + 26 }, { ...second, x: second.x + 32 }], true);
    const after = await camera();
    assert.notEqual(after, before, 'The first finger must still orbit the camera');
    await send('touchEnd', []);
    assert.equal(await camera(), after);
    return { before, after };
  } finally {
    await touch.send('Emulation.setTouchEmulationEnabled', { enabled: false });
    await touch.detach();
  }
};
