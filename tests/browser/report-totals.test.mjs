import assert from 'node:assert/strict';
import test from 'node:test';
import { playerScoreTotals } from '../../src/VrCommand.Api/wwwroot/console/report-ui.js';

function player(ammoUsed, shotsHit) {
  return { ammoUsed, shotsHit, kills: 0, hitsReceived: 0, damageTaken: 0 };
}

test('scope accuracy counts shots across players and rounds midpoint ties to even', () => {
  assert.equal(playerScoreTotals([player(1, 1), player(31, 0)]).accuracyPercent, 3.12);
  assert.equal(playerScoreTotals([player(1, 1), player(31, 2)]).accuracyPercent, 9.38);
  assert.equal(playerScoreTotals([player(0, 0)]).accuracyPercent, 0);
});

test('scope counts preserve exact sums and omit totals for imprecise inputs', () => {
  const maximum = Number.MAX_SAFE_INTEGER;
  const totals = playerScoreTotals([player(maximum, 0), player(2, 1)]);
  assert.equal(totals.ammoUsed, BigInt(maximum) + 2n);
  assert.equal(playerScoreTotals([player(maximum + 1, 0)]), null);
});
