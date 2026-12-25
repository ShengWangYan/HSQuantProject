import * as THREE from 'https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js';
import { OrbitControls } from 'https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/controls/OrbitControls.js';

const canvas = document.getElementById('canvas');
const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, alpha: false });
renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
renderer.shadowMap.enabled = true;
renderer.shadowMap.type = THREE.PCFSoftShadowMap;

const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(48, 1, 0.1, 120);
const controls = new OrbitControls(camera, canvas);
controls.enableDamping = true;
controls.dampingFactor = 0.06;
controls.minDistance = 6;
controls.maxDistance = 36;
controls.maxPolarAngle = Math.PI * 0.48;
controls.target.set(0, 0.4, 0);

const ambient = new THREE.AmbientLight(0xffffff, 0.55);
scene.add(ambient);
const sun = new THREE.DirectionalLight(0xffffff, 0.85);
sun.position.set(6, 14, 8);
sun.castShadow = true;
sun.shadow.mapSize.set(1024, 1024);
scene.add(sun);

const room = new THREE.Group();
scene.add(room);

let deskMeshes = [];
let labelSprites = [];
let layout = { rows: 6, cols: 8, seats: [], names: {}, theme: 'dark' };
let highlightMesh = null;
let cameraTimer = null;

function post(obj) {
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.postMessage(obj);
  }
}

function clearRoom() {
  for (const m of deskMeshes) room.remove(m);
  for (const s of labelSprites) room.remove(s);
  deskMeshes = [];
  labelSprites = [];
  if (highlightMesh) {
    room.remove(highlightMesh);
    highlightMesh = null;
  }
}

function makeLabel(text, color) {
  const c = document.createElement('canvas');
  const ctx = c.getContext('2d');
  const pad = 8;
  ctx.font = '600 22px Segoe UI, sans-serif';
  const w = Math.min(256, Math.ceil(ctx.measureText(text).width) + pad * 2);
  c.width = w;
  c.height = 40;
  ctx.font = '600 22px Segoe UI, sans-serif';
  ctx.fillStyle = color;
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.fillText(text, w / 2, 21);
  const tex = new THREE.CanvasTexture(c);
  tex.minFilter = THREE.LinearFilter;
  const mat = new THREE.SpriteMaterial({ map: tex, transparent: true });
  const spr = new THREE.Sprite(mat);
  spr.scale.set(w / 80, 0.5, 1);
  return spr;
}

function themeColors() {
  const dark = layout.theme === 'dark';
  return {
    floor: dark ? 0x2a2a2e : 0xe8e8ec,
    desk: dark ? 0x4a5568 : 0xc9d4e3,
    deskTop: dark ? 0x5c6b7f : 0xdce4ef,
    podium: dark ? 0x6b4c2a : 0x8b6914,
    empty: dark ? 0x3d4a5c : 0xb8c5d6,
    occupied: dark ? 0x2d6a9f : 0x4a90c4,
    highlight: 0x0078d4,
    label: dark ? '#f5f5f5' : '#1a1a1a',
  };
}

function rebuild() {
  clearRoom();
  const t = themeColors();
  scene.background = new THREE.Color(t.floor);
  scene.fog = new THREE.Fog(t.floor, 28, 55);

  const rows = layout.rows || 6;
  const cols = layout.cols || 8;
  const spacingX = 1.15;
  const spacingZ = 1.05;
  const width = (cols - 1) * spacingX;
  const depth = (rows - 1) * spacingZ;

  const floorGeo = new THREE.PlaneGeometry(width + 4, depth + 7);
  const floorMat = new THREE.MeshStandardMaterial({ color: t.floor, roughness: 0.92 });
  const floor = new THREE.Mesh(floorGeo, floorMat);
  floor.rotation.x = -Math.PI / 2;
  floor.position.set(0, 0, -depth / 2);
  floor.receiveShadow = true;
  room.add(floor);

  const podiumGeo = new THREE.BoxGeometry(3.2, 0.55, 1.1);
  const podiumMat = new THREE.MeshStandardMaterial({ color: t.podium, roughness: 0.55 });
  const podium = new THREE.Mesh(podiumGeo, podiumMat);
  podium.position.set(0, 0.28, depth / 2 + 1.35);
  podium.castShadow = true;
  podium.receiveShadow = true;
  room.add(podium);

  const deskGeo = new THREE.BoxGeometry(0.95, 0.42, 0.62);
  const topGeo = new THREE.BoxGeometry(0.98, 0.06, 0.66);

  for (let r = 0; r < rows; r++) {
    for (let c = 0; c < cols; c++) {
      const index = r * cols + c;
      const sid = layout.seats[index] || 0;
      const name = sid && layout.names[String(sid)] ? layout.names[String(sid)] : '—';
      const occupied = sid !== 0;
      const baseColor = occupied ? t.occupied : t.empty;

      const group = new THREE.Group();
      group.userData.index = index;

      const bodyMat = new THREE.MeshStandardMaterial({ color: baseColor, roughness: 0.7 });
      const body = new THREE.Mesh(deskGeo, bodyMat);
      body.position.y = 0.21;
      body.castShadow = true;
      body.receiveShadow = true;
      group.add(body);

      const topMat = new THREE.MeshStandardMaterial({ color: t.deskTop, roughness: 0.45 });
      const top = new THREE.Mesh(topGeo, topMat);
      top.position.y = 0.45;
      top.castShadow = true;
      group.add(top);

      const x = c * spacingX - width / 2;
      const z = r * spacingZ - depth / 2;
      group.position.set(x, 0, z);
      room.add(group);
      deskMeshes.push(group);

      if (occupied && name !== '—') {
        const spr = makeLabel(name.length > 8 ? name.slice(0, 8) + '…' : name, t.label);
        spr.position.set(x, 0.92, z);
        room.add(spr);
        labelSprites.push(spr);
      }
    }
  }

  applyCameraFromLayout();
}

function applyCameraFromLayout() {
  const az = layout.cameraAzimuth ?? 0.65;
  const el = layout.cameraElevation ?? 0.52;
  const dist = layout.cameraDistance ?? 15;
  const targetY = 0.45;
  const cx = dist * Math.cos(el) * Math.sin(az);
  const cy = dist * Math.sin(el) + targetY;
  const cz = dist * Math.cos(el) * Math.cos(az);
  camera.position.set(cx, cy, cz);
  controls.target.set(0, targetY, -((layout.rows || 6) - 1) * 1.05 * 0.25);
  controls.update();
}

function resize() {
  const w = canvas.clientWidth || 400;
  const h = canvas.clientHeight || 300;
  renderer.setSize(w, h, false);
  camera.aspect = w / h;
  camera.updateProjectionMatrix();
}

function raycast(clientX, clientY) {
  const rect = canvas.getBoundingClientRect();
  const x = ((clientX - rect.left) / rect.width) * 2 - 1;
  const y = -((clientY - rect.top) / rect.height) * 2 + 1;
  const ray = new THREE.Raycaster();
  ray.setFromCamera(new THREE.Vector2(x, y), camera);
  const hits = ray.intersectObjects(deskMeshes, true);
  for (const hit of hits) {
    let o = hit.object;
    while (o && o.userData.index === undefined && o.parent) o = o.parent;
    if (o && o.userData.index !== undefined) return o.userData.index;
  }
  return -1;
}

window.pickAt = (x, y) => raycast(x, y);

function setHighlight(index) {
  if (highlightMesh) {
    room.remove(highlightMesh);
    highlightMesh = null;
  }
  if (index < 0 || index >= deskMeshes.length) return;
  const g = deskMeshes[index];
  const box = new THREE.BoxHelper(g, themeColors().highlight);
  highlightMesh = box;
  room.add(box);
}

canvas.addEventListener('pointerdown', (e) => {
  const idx = raycast(e.clientX, e.clientY);
  if (idx >= 0) post({ type: 'pick', index: idx });
});

controls.addEventListener('end', () => scheduleCameraPost());
controls.addEventListener('change', () => {
  if (highlightMesh) highlightMesh.update?.();
});

function scheduleCameraPost() {
  if (cameraTimer) clearTimeout(cameraTimer);
  cameraTimer = setTimeout(() => {
    const offset = camera.position.clone().sub(controls.target);
    const dist = offset.length();
    const azimuth = Math.atan2(offset.x, offset.z);
    const elevation = Math.asin(offset.y / dist);
    post({
      type: 'camera',
      azimuth,
      elevation,
      distance: dist,
    });
  }, 120);
}

window.addEventListener('resize', resize);

if (window.chrome && window.chrome.webview) {
  window.chrome.webview.addEventListener('message', (ev) => {
    let msg = ev.data;
    if (typeof msg === 'string') {
      try { msg = JSON.parse(msg); } catch { return; }
    }
    if (!msg || !msg.type) return;
    switch (msg.type) {
      case 'layout':
        layout = { ...layout, ...msg };
        rebuild();
        break;
      case 'highlight':
        setHighlight(typeof msg.index === 'number' ? msg.index : -1);
        break;
      case 'ray':
        setHighlight(raycast(msg.x, msg.y));
        break;
      default:
        break;
    }
  });
}

function animate() {
  requestAnimationFrame(animate);
  controls.update();
  renderer.render(scene, camera);
}

resize();
rebuild();
animate();
post({ type: 'ready' });