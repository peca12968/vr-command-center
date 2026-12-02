import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { FIELD_PROPS } from '../../src/VrCommand.Api/wwwroot/console/field-props-data.js';
import { fieldPropFactory, supportedAssets } from '../../src/VrCommand.Api/wwwroot/console/field-props.js';

test('Unity and the observer use identical original geometry data', async () => {
  const unity = JSON.parse(await readFile(new URL('../../clients/unity/Assets/VrCommand/Resources/VrCommand/field-props-v1.json', import.meta.url), 'utf8'));
  assert.deepEqual(unity, FIELD_PROPS);
  assert.equal(unity.assetSet, 'field-props-v1'); assert.equal(unity.origin, 'feet'); assert.equal(unity.units, 'metres');
});
test('field props fit the old gameplay envelopes without changing cover dimensions', () => {
  const make = fieldPropFactory();
  for (const [kind, size] of [['Sandbag', [2, .9, .7]], ['Barrel', [.7, 1.2, .7]]]) {
    const mesh = make(kind), box = mesh.geometry.boundingBox;
    const actual = [box.max.x - box.min.x, box.max.y - box.min.y, box.max.z - box.min.z];
    actual.forEach((n,i) => assert.ok(Math.abs(n - size[i]) < .0001));
    assert.ok(Math.abs(box.min.y) < .0001); assert.ok(mesh.geometry.index.count / 3 <= 400);
    assert.equal(mesh.geometry.getAttribute('position').count, mesh.geometry.getAttribute('color').count);
    mesh.geometry.dispose(); mesh.material.dispose();
  }
});
test('repeated views share geometry and material instead of allocating per prop', () => {
  const make = fieldPropFactory(), a = make('Barrel'), b = make('Barrel'), bags = make('Sandbag');
  assert.equal(a.geometry, b.geometry); assert.equal(a.material, bags.material); assert.notEqual(a.geometry, bags.geometry);
  assert.throws(() => make('UntrustedAssetPath'), /不支援/);
  a.geometry.dispose(); bags.geometry.dispose(); a.material.dispose();
});
test('only explicit supported profiles can select the new appearance', () => {
  for (const value of ['primitives-v1', 'field-props-v1', 'service-rifle-v1']) assert.ok(supportedAssets(value));
  for (const value of [null, '', 'field-props-v99', '../field-props-v1', undefined]) assert.equal(supportedAssets(value), false);
});

test('refined props reuse the atlas and fit the recorded shapes within the mobile geometry budget', async () => {
  const { REFINED_PROPS } = await import('../../src/VrCommand.Api/wwwroot/console/field-props-v2-data.js');
  const bytes = await readFile(new URL('../../clients/unity/Assets/VrCommand/Resources/VrCommand/field-props-v2.json', import.meta.url));
  assert.deepEqual(REFINED_PROPS, JSON.parse(bytes));
  const factory = fieldPropFactory(REFINED_PROPS.assetSet);
  const bags = factory('Sandbag'), barrel = factory('Barrel');
  assert.equal(factory('Sandbag').geometry, bags.geometry);
  assert.equal(bags.material, barrel.material);
  assert.equal(bags.material.map.image.data.length, 256 * 128 * 4);
  assert.ok(bags.material.map.generateMipmaps);
  for (const [mesh, size, triangles] of [[bags, [2,.9,.7], 400], [barrel, [.7,1.2,.7], 370]]) {
    const geometry = mesh.geometry;
    assert.equal(geometry.index.count, triangles * 3);
    assert.equal(geometry.attributes.uv.count, geometry.attributes.position.count);
    assert.ok(geometry.attributes.uv.array.every(n => n >= 0 && n <= 1));
    const {min,max} = geometry.boundingBox;
    for (const [axis,extent] of ['x','y','z'].map((axis,i) => [axis,size[i]]))
      assert.ok(Math.abs(max[axis] - min[axis] - extent) < .0001);
    geometry.dispose();
  }
  let released = false;
  bags.material.map.addEventListener('dispose', () => { released = true; });
  bags.material.dispose();
  assert.ok(released);
});
