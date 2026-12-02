import * as THREE from './vendor/three/three.module.js';
import { fieldPropFactory, REFINED_ASSETS } from './field-props.js';
import { environmentPreviewStyle, rainPoint } from './environment-style.js';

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
  const ambient = new THREE.HemisphereLight(0xe1e8d6, 0x504532, 1.8);
  scene.add(ambient, light);
  const rainPositions = new Float32Array(128 * 6);
  const rainGeometry = new THREE.BufferGeometry();
  rainGeometry.setAttribute('position', new THREE.BufferAttribute(rainPositions, 3));
  const rain = new THREE.LineSegments(rainGeometry, new THREE.LineBasicMaterial({
    color: 0x99bbcc, transparent: true, opacity: .6, depthWrite: false
  }));
  rain.frustumCulled = false;
  rain.visible = false;
  scene.add(rain);
  let previousClimate;
  function showClimate(environment, compare) {
    const night = environment?.timeOfDay === 'Night';
    const flash = Boolean(environment?.lightning && compare);
    const key = environment ? environment.weather + '/' + night + '/' + flash : '';
    if (previousClimate === key) return;
    previousClimate = key;
    if (!environment) {
      renderer.setClearColor(0x161f1a);
      scene.fog = null;
      light.color.setHex(0xffe4be);
      light.position.set(-3, 6, 4);
      light.intensity = 2.25;
      ambient.intensity = 1.8;
      rain.visible = false;
      return;
    }
    const style = environmentPreviewStyle(environment.weather, night, flash);
    const sky = new THREE.Color(...style.sky);
    renderer.setClearColor(sky);
    scene.fog = style.fog ? new THREE.FogExp2(sky, style.fog) : null;
    light.color.setRGB(night && !style.flash ? .6 : 1, night && !style.flash ? .72 : 1, 1);
    light.position.set(night ? -10 : 10, night ? 12 : 18, night ? 8 : -8);
    light.intensity = style.sun;
    ambient.intensity = style.ambient;
    const count = style.rain === 1 ? 128 : style.rain > 0 ? 64 : 0;
    for (let index = 0; index < count; index++) {
      const { x, y, z } = rainPoint(3, index, 0);
      rainPositions.set([x, y, z, x, Math.max(0, y - .32), z], index * 6);
    }
    rainGeometry.attributes.position.needsUpdate = true;
    rainGeometry.setDrawRange(0, count * 2);
    rain.visible = count > 0;
  }
  const grid = new THREE.GridHelper(6, 6, 0x7c8f68, 0x445649);
  grid.position.y = -.002;
  const roomGrid = new THREE.GridHelper(20, 20, 0x7c8f68, 0x445649);
  roomGrid.position.y = -.002;
  function outline(size, color, depthTest) {
    const corners = [[-1,-1], [1,-1], [1,1], [-1,1]];
    const geometry = new THREE.BufferGeometry().setFromPoints(corners.map(([x,z]) => new THREE.Vector3(x * size, 0, z * size)));
    return new THREE.LineLoop(geometry, new THREE.LineBasicMaterial({ color, depthTest }));
  }
  const border = outline(6, 0x9dae86, true);
  const selection = outline(1, 0xf5dc78, false);
  selection.renderOrder = 1;
  scene.add(grid, roomGrid, border, selection);

  const makeProp = fieldPropFactory(REFINED_ASSETS);
  const objects = new Map(['Sandbag', 'Barrel'].map(kind => [kind, makeProp(kind)]));
  for (const object of objects.values()) scene.add(object);
  const batches = new Map();
  const pose = new THREE.Object3D();
  let active, placement, overhead, room, drawnWidth, drawnHeight;
  let frame = 0;
  function draw() {
    frame = 0;
    const { clientWidth: width, clientHeight: height } = container;
    if ((!active && !room) || !width || !height) return;
    if (width !== drawnWidth || height !== drawnHeight) {
      renderer.setSize(width, height, false);
      drawnWidth = width;
      drawnHeight = height;
    }
    // With overhead viewing, +X points right and +Z points up.
    scene.scale.z = overhead ? -1 : 1;
    camera.up.set(0, overhead ? 0 : 1, overhead ? -1 : 0);
    grid.visible = !room;
    roomGrid.visible = border.visible = Boolean(room);
    for (const object of objects.values()) object.visible = !room && object === active;
    for (const batch of batches.values()) batch.visible = Boolean(room);

    const aspect = width / height;
    if (room) drawRoom(aspect);
    else drawDetail(aspect);
    camera.updateProjectionMatrix();
    renderer.render(scene, camera);
  }
  function setSpan(span, aspect) {
    Object.assign(camera, { left: -span * aspect, right: span * aspect, top: span, bottom: -span });
  }
  function drawDetail(aspect) {
    selection.visible = false;
    const rise = Math.abs(placement.y);
    setSpan(Math.max(1.12, 1.38 / aspect, .85 + rise * .66), aspect);

    // Translate the local coordinate origin to the integer part of the room coordinates. The grid and
    // mesh keep the same fractional room coordinates as the placement map.
    const x = placement.x % 1, z = placement.z % 1;
    const y = placement.y;
    active.position.set(x, y, z);
    const targetY = overhead ? y : (y + active.geometry.boundingBox.max.y) / 2;
    camera.position.set(x + (overhead ? 0 : 2.7), targetY + 12 * (overhead ? 1 : .31), overhead ? -z : z + 5);
    camera.lookAt(x, targetY, overhead ? -z : z);
  }
  function drawRoom(aspect) {
    let horizontal = 6, vertical = 0;
    for (const batch of batches.values()) batch.count = 0;
    selection.visible = false;
    for (const prop of room) {
      const { x, y, z } = prop.position;
      const rotation = (prop.yaw % 360) * Math.PI / 180;
      const object = objects.get(prop.kind);
      let batch = batches.get(prop.kind);
      if (!batch) {
        // Reserve up to the editor's 500 props in one draw per kind.
        batch = new THREE.InstancedMesh(object.geometry, object.material, 500);
        batch.count = 0;
        batch.instanceMatrix.setUsage(THREE.DynamicDrawUsage);
        batch.frustumCulled = false;
        batches.set(prop.kind, batch);
        scene.add(batch);
      }
      pose.position.set(x, y, z);
      pose.rotation.y = rotation;
      pose.updateMatrix();
      batch.setMatrixAt(batch.count++, pose.matrix);

      const { max } = object.geometry.boundingBox;
      horizontal = Math.max(horizontal, Math.abs(x) + 1.1, Math.abs(z) + 1.1);
      vertical = Math.max(vertical, Math.abs(y) + max.y);
      if (prop.selected) {
        selection.position.set(x, y + .02, z);
        selection.rotation.y = rotation;
        selection.scale.set(max.x + .11, 1, max.z + .11);
        selection.visible = true;
      }
    }
    for (const batch of batches.values()) batch.instanceMatrix.needsUpdate = true;
    const span = overhead ? horizontal + .65 : horizontal * 1.25 + .45;
    setSpan(Math.max(span, span / aspect, (horizontal + vertical) * .75), aspect);
    camera.position.set(overhead ? 0 : 11, overhead ? 27 : 19, overhead ? 0 : 19);
    camera.lookAt(0, .35, 0);
  }
  function schedule() { if (!frame) frame = requestAnimationFrame(draw); }
  const resize = new ResizeObserver(schedule);
  resize.observe(container);

  return {
    show(kind, position, yaw, fromAbove) {
      room = null;
      showClimate(null, false);
      active = objects.get(kind);
      active.rotation.y = (yaw % 360) * Math.PI / 180;
      placement = position;
      overhead = fromAbove;
      schedule();
    },
    showRoom(props, fromAbove, environment, compare = false) {
      showClimate(environment, compare);
      room = props;
      overhead = fromAbove;
      schedule();
    },
    dispose() {
      resize.disconnect();
      cancelAnimationFrame(frame);
      for (const object of objects.values()) object.geometry.dispose();
      objects.values().next().value?.material.dispose();
      for (const batch of batches.values()) batch.dispose();
      for (const guide of [grid, roomGrid, border, selection, rain]) {
        guide.geometry.dispose();
        guide.material.dispose();
      }
      renderer.dispose();
      renderer.domElement.remove();
      renderer.forceContextLoss();
    },
  };
}
