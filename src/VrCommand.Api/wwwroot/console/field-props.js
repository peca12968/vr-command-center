import * as THREE from './vendor/three/three.module.js';
import { FIELD_PROPS } from './field-props-data.js';

import { REFINED_PROPS } from './field-props-v2-data.js';
export const REFINED_ASSETS = REFINED_PROPS.assetSet;

export const LEGACY_ASSETS = 'primitives-v1';
export const FIELD_ASSETS = 'field-props-v1';
export function supportedAssets(value) { return value === LEGACY_ASSETS || value === FIELD_ASSETS || value === 'service-rifle-v1' || value === 'combatants-v1' || value === 'weapon-actions-v1' || value === 'armed-combatants-v1' || value === 'combat-effects-v1' || value === 'player-fire-v1' || value === 'player-body-v1' || value === REFINED_ASSETS; }

// One cached geometry per kind and one vertex-colour material per scene load.
// Positions and winding use the same world axes as the recorded rigs / rays.
export function fieldPropFactory(profile = FIELD_ASSETS) {
  const props = profile === REFINED_ASSETS ? REFINED_PROPS.props : FIELD_PROPS.props;
  const geometries = new Map();
  const material = new THREE.MeshStandardMaterial({ color: 0xffffff, roughness: .85, vertexColors: true });
  if (profile === REFINED_ASSETS) {
    const rgba = Uint8Array.from(atob(REFINED_PROPS.detail), c => c.charCodeAt(0));
    const atlas = new THREE.DataTexture(rgba, 256, 128);
    atlas.magFilter = THREE.LinearFilter;
    atlas.minFilter = THREE.LinearMipmapLinearFilter;
    atlas.generateMipmaps = true;
    atlas.needsUpdate = true;
    material.map = atlas;
    material.addEventListener('dispose', () => atlas.dispose());
  }
  return kind => {
    if (!geometries.has(kind)) {
      const data = props.find(value => value.kind === kind);
      if (!data) throw new Error('不支援的軍事掩體素材。');
      const geometry = new THREE.BufferGeometry();
      geometry.setAttribute('position', new THREE.Float32BufferAttribute(data.positions, 3));
      geometry.setAttribute('normal', new THREE.Float32BufferAttribute(data.normals, 3));
      const rgb = []; for (let i = 0; i < data.colors.length; i += 4) rgb.push(...data.colors.slice(i, i + 3));
      geometry.setAttribute('color', new THREE.Float32BufferAttribute(rgb, 3));
      if (data.uv) geometry.setAttribute('uv', new THREE.Float32BufferAttribute(data.uv, 2));
      geometry.setIndex(data.triangles); geometry.computeBoundingBox(); geometry.computeBoundingSphere();
      geometries.set(kind, geometry);
    }
    return new THREE.Mesh(geometries.get(kind), material);
  };
}
