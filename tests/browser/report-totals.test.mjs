import assert from 'node:assert/strict';
import test from 'node:test';
import { playerScoreTotals, scorePlayerLabels } from '../../src/VrCommand.Api/wwwroot/console/report-ui.js';

test('same-name replacements keep distinct labels even with matching short player IDs', () => {
  const old = { name: '小林', roomId: 3, playerId: '01234567-1111-4111-8111-111111111111' };
  const current = { ...old, playerId: '01234567-2222-4222-8222-222222222222' };
  const unique = { ...old, name: '小陳', playerId: 'abcdef01-3333-4333-8333-333333333333' };
  const labels = scorePlayerLabels([old, current, unique], [{ id: current.playerId, roomId: 3, seat: 4 }]);
  assert.deepEqual(labels.map(row => row.tableName), [
    `小林 · 房間 3 · 已離場 · ${old.playerId}`, `小林 · 房間 3 · 第 5 席 · ${current.playerId}`, '小陳'
  ]);
  assert.equal(labels[0].optionName, labels[0].tableName);
  assert.equal(labels[1].optionName, labels[1].tableName);
  assert.equal(labels[2].optionName, '小陳 · 房間 3 · abcdef01');
});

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
