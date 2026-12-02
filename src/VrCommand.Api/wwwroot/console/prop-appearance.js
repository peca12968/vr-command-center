import * as THREE from './vendor/three/three.module.js';
import { fieldPropFactory, REFINED_ASSETS } from './field-props.js';

export function createPropAppearance(container) {
  const renderer = new THREE.WebGLRenderer({ antialias: true });
  renderer.setPixelRatio(Math.min(devicePixelRatio || 1, 1.5));
  renderer.setClearColor(0x161f1a);
  renderer.domElement.className = 'prop-appearance-canvas';
  renderer.domElement.setAttribute('aria-hidden', 'true');
  container.append(renderer.domElement);

  const scene = new THREE.Scene();
  const camera = new THREE.OrthographicCamera(-1, 1, 1, -1, .05, 60);
  const light = new THREE.DirectionalLight(0xffe4be, 2.25);
  light.position.set(-3, 6, 4);
  scene.add(new THREE.HemisphereLight(0xe1e8d6, 0x504532, 1.8), light);
  const grid = new THREE.GridHelper(6, 6, 0x7c8f68, 0x445649);
  grid.position.y = -.002;
  scene.add(grid);

  const makeProp = fieldPropFactory(REFINED_ASSETS);
  const objects = new Map();
  let active, placement, overhead, drawnWidth, drawnHeight;
  let frame = 0;
  function draw() {
    frame = 0;
    const { clientWidth: width, clientHeight: height } = container;
    if (!active || !width || !height) return;
    if (width !== drawnWidth || height !== drawnHeight) {
      renderer.setSize(width, height, false);
      drawnWidth = width;
      drawnHeight = height;
    }
    const aspect = width / height;
    const rise = Math.abs(placement.y);
    const span = Math.max(1.12, 1.38 / aspect, .85 + rise * .66);
    Object.assign(camera, { left: -span * aspect, right: span * aspect, top: span, bottom: -span });
    camera.updateProjectionMatrix();

    // Translate the local coordinate origin to the integer part of the room coordinates. The grid and
    // mesh keep the same fractional room coordinates as the placement map.
    const x = placement.x % 1, z = placement.z % 1;
    const y = placement.y;
    active.position.set(x, y, z);
    // Match the map: +X points right and +Z points up in the overhead view.
    scene.scale.z = overhead ? -1 : 1;
    const targetY = overhead ? y : (y + active.geometry.boundingBox.max.y) / 2;
    camera.up.set(0, overhead ? 0 : 1, overhead ? -1 : 0);
    camera.position.set(x + (overhead ? 0 : 2.7), targetY + 12 * (overhead ? 1 : .31), overhead ? -z : z + 5);
    camera.lookAt(x, targetY, overhead ? -z : z);
    renderer.render(scene, camera);
  }
  function schedule() { if (!frame) frame = requestAnimationFrame(draw); }
  const resize = new ResizeObserver(schedule);
  resize.observe(container);

  return {
    show(kind, position, yaw, fromAbove) {
      if (!objects.has(kind)) objects.set(kind, makeProp(kind));
      if (active) scene.remove(active);
      active = objects.get(kind);
      active.rotation.y = (yaw % 360) * Math.PI / 180;
      scene.add(active);
      placement = position;
      overhead = fromAbove;
      schedule();
    },
    dispose() {
      resize.disconnect();
      cancelAnimationFrame(frame);
      for (const object of objects.values()) object.geometry.dispose();
      objects.values().next().value?.material.dispose();
      grid.geometry.dispose();
      grid.material.dispose();
      renderer.dispose();
      renderer.domElement.remove();
      renderer.forceContextLoss();
    },
  };
}
