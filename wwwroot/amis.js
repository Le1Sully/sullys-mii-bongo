import * as THREE from 'three';
import { loadModel3D } from './model-loader.js';

const V = (x = 0, y = 0, z = 0) => new THREE.Vector3(x, y, z);
const damp = (a, b, k, dt) => THREE.MathUtils.lerp(a, b, 1 - Math.exp(-k * dt));
const clamp = THREE.MathUtils.clamp;
const AX = V(1, 0, 0), AY = V(0, 1, 0), AZ = V(0, 0, 1);
const rot = (axis, a) => new THREE.Quaternion().setFromAxisAngle(axis, a);

const MAX = 6, TEX = 512, SHOULDER = 0.41, REF = 0.185, SCALE = 0.36, HALF = 0.09, BASE = 'Défaut.glb';
const LEGS = ['Leg_1_L', 'Leg_2_L', 'Ankle_L', 'Leg_1_R', 'Leg_2_R', 'Ankle_R'];
const ROWS = [{ y: 0.28, z: -0.3 }, { y: 0.48, z: -0.54 }], ROW_DEPTH = 0.24, SEAT_GAP = 0.27, SEAT_SCALE = 1.25;
const NEED = ['Head', 'Spine_1', 'Arm_1_L', 'Arm_2_L', 'Wrist_L', 'Arm_1_R', 'Arm_2_R', 'Wrist_R'];

const SKIN = ['#ffd9b8', '#f6c39a', '#e2a273', '#b9764a', '#8a5433', '#5f3a24'];
const HAIR = ['#1f1a17', '#4a2a17', '#8a4b1f', '#c98a35', '#ecd07a', '#a8331f', '#8b8b93', '#3b56c4', '#d2609a', '#2f8f6b'];
const SHIRT = ['#d23b2b', '#f08a1d', '#f2c52e', '#5fae3a', '#1f7a5a', '#38a9d6', '#2747b8', '#7a45b5', '#e06aa6', '#f4f4f0', '#33343d'];
const PANTS = ['#2f3542', '#4a5a86', '#6b5a48', '#7f7f86', '#23262e'];
const EXTRAS = ['casque', 'lunettes', 'couettes', 'chignon', 'bonnet', 'casquette', 'noeud', 'couronne', 'rien'];

const mat = (color, o = {}) => new THREE.MeshStandardMaterial({ color, roughness: 0.65, ...o });
const wp = o => o.getWorldPosition(V());

const LAMP = '( NUM_POINT_LIGHTS > 0 )';
function ignoreLamps(m) {
  m.onBeforeCompile = shader => {
    shader.fragmentShader = shader.fragmentShader.replace('#include <lights_fragment_begin>', THREE.ShaderChunk.lights_fragment_begin.replace(LAMP, '( 0 > 0 )'));
  };
  m.customProgramCacheKey = () => 'sans-lampes';
  m.needsUpdate = true;
}

function seedOf(key) {
  let h = 2166136261;
  for (const c of key) h = Math.imul(h ^ c.charCodeAt(0), 16777619);
  return h >>> 0;
}
function randomFrom(seed) {
  let a = seed;
  return () => {
    a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}
function lookFor(key) {
  const r = randomFrom(seedOf(key)), pick = a => a[Math.floor(r() * a.length)], between = (a, b) => a + r() * (b - a);
  return {
    skin: pick(SKIN), hair: pick(HAIR), shirt: pick(SHIRT), pants: pick(PANTS), extra: pick(EXTRAS),
    eyes: pick(['points', 'ronds', 'cils', 'blases', 'rieurs']), mouth: pick(['sourire', 'droite', 'chat', 'sourire']),
    iris: pick(['#3b6fc4', '#2f8f5b', '#7a4a22', '#6b6b78']), gap: between(92, 125), browY: between(-14, 16), browTilt: between(-0.28, 0.28), browW: between(14, 30),
    cheeks: pick(['roses', 'taches', '', '', '']), beard: r() < 0.18, size: between(0.86, 1.02), width: between(0.92, 1.1),
  };
}

function drawEyes(g, look, closed) {
  for (const s of [-1, 1]) {
    g.save();
    g.translate(512 + s * look.gap, 500);
    g.scale(s, 1);
    g.lineCap = 'round';
    g.save();
    g.fillStyle = look.hair;
    g.translate(0, -95 + look.browY);
    g.rotate(look.browTilt);
    g.beginPath(); g.roundRect(-70, -look.browW / 2, 140, look.browW, look.browW / 2); g.fill();
    g.restore();
    g.strokeStyle = g.fillStyle = '#17131a';
    g.lineWidth = 15;
    if (closed || look.eyes === 'rieurs') {
      g.beginPath(); g.moveTo(-54, 0); g.quadraticCurveTo(0, closed ? 42 : -42, 54, 0); g.stroke();
    } else if (look.eyes === 'points') {
      g.beginPath(); g.ellipse(0, 0, 27, 38, 0, 0, 7); g.fill();
      g.fillStyle = '#fff'; g.beginPath(); g.arc(-8, -14, 9, 0, 7); g.fill();
    } else {
      const h = look.eyes === 'blases' ? 34 : 52;
      g.fillStyle = '#fff'; g.beginPath(); g.ellipse(0, 0, 66, h, 0, 0, 7); g.fill();
      g.save(); g.clip();
      for (const [c, r] of [[look.iris, 37], ['#17131a', 20]]) { g.fillStyle = c; g.beginPath(); g.arc(-4, 2, r, 0, 7); g.fill(); }
      g.fillStyle = '#fff'; g.beginPath(); g.arc(9 * s, -13, 10, 0, 7); g.fill();
      g.restore();
      g.lineWidth = 13; g.beginPath(); g.ellipse(0, 0, 66, h, 0, Math.PI * 1.02, Math.PI * 1.98); g.stroke();
      if (look.eyes === 'cils') {
        g.lineWidth = 10;
        for (const a of [-0.35, -0.75]) { g.beginPath(); g.moveTo(66 * Math.cos(a), h * Math.sin(a)); g.lineTo(90 * Math.cos(a), (h + 24) * Math.sin(a)); g.stroke(); }
      }
    }
    g.restore();
    if (look.cheeks === 'roses') { g.fillStyle = '#e8564f66'; g.beginPath(); g.ellipse(512 + s * 200, 610, 52, 34, 0, 0, 7); g.fill(); }
    if (look.cheeks === 'taches') for (const [a, b] of [[170, 590], [205, 602], [186, 624]]) { g.fillStyle = '#8a4b1f99'; g.beginPath(); g.arc(512 + s * a, b, 9, 0, 7); g.fill(); }
  }
}

function drawMouth(g, kind, level, hair, beard) {
  if (beard) {
    g.fillStyle = hair;
    g.beginPath(); g.moveTo(512, 640); g.quadraticCurveTo(400, 620, 380, 690); g.quadraticCurveTo(450, 665, 512, 668);
    g.quadraticCurveTo(574, 665, 644, 690); g.quadraticCurveTo(624, 620, 512, 640); g.fill();
  }
  const y = beard ? 705 : 690;
  g.strokeStyle = g.fillStyle = '#17131a';
  g.lineCap = 'round';
  g.lineWidth = 14;
  g.beginPath();
  if (!level) {
    if (kind === 'droite') { g.moveTo(462, y); g.lineTo(562, y); }
    else if (kind === 'chat') { g.moveTo(446, y - 8); g.quadraticCurveTo(478, y + 34, 512, y); g.quadraticCurveTo(546, y + 34, 578, y - 8); }
    else { g.moveTo(446, y - 10); g.quadraticCurveTo(512, y + 48, 578, y - 10); }
    g.stroke();
    return;
  }
  const w = [0, 46, 62, 80][level], h = [0, 22, 46, 78][level];
  g.moveTo(512 - w, y - 12); g.quadraticCurveTo(512, y - 26, 512 + w, y - 12);
  g.quadraticCurveTo(512 + w * 0.8, y + h, 512, y + h); g.quadraticCurveTo(512 - w * 0.8, y + h, 512 - w, y - 12);
  g.fill();
  if (level > 1) { g.save(); g.clip(); g.fillStyle = '#d9574d'; g.beginPath(); g.ellipse(512, y + h, w * 0.62, h * 0.55, 0, 0, 7); g.fill(); g.restore(); }
}

function mouthBox(img) {
  const c = document.createElement('canvas');
  c.width = c.height = 256;
  const g = c.getContext('2d', { willReadFrequently: true });
  g.drawImage(img, 0, 0, 256, 256);
  const d = g.getImageData(0, 0, 256, 256).data, ink = (x, y) => d[(y * 256 + x) * 4 + 3] > 60, bands = [];
  let open = null;
  for (let y = 130; y < 232; y++) {
    let hit = false;
    for (let x = 112; x < 144 && !hit; x++) hit = ink(x, y);
    if (hit) { if (!open) bands.push(open = { a: y, b: y }); open.b = y; } else if (open && y - open.b > 3) open = null;
  }
  const m = bands.filter(b => b.a > 140).sort((p, q) => (q.b - q.a) - (p.b - p.a))[0];
  if (!m) return { x: 512, y: 690, w: 132, top: 640, bottom: 740 };
  let l = 128, r = 128;
  for (let y = m.a; y <= m.b; y++) for (let x = 70; x < 186; x++) if (ink(x, y)) { l = Math.min(l, x); r = Math.max(r, x); }
  return { x: (l + r + 1) * 2, y: (m.a + m.b + 1) * 2, w: (r - l + 1) * 4, top: m.a * 4 - 10, bottom: m.b * 4 + 14 };
}

const drawnPaint = look => (g, level, closed) => { drawEyes(g, look, closed); drawMouth(g, look.mouth, level, look.hair, look.beard); };
function ownPaint() {
  let box = null;
  return (g, level, closed, img) => {
    g.drawImage(img, 0, 0, 1024, 1024);
    if (!level) return;
    box ||= mouthBox(img);
    g.clearRect(box.x - box.w / 2 - 14, box.top, box.w + 28, box.bottom - box.top);
    const k = clamp(box.w / 132, 0.6, 1.5);
    g.translate(box.x, box.y); g.scale(k, k); g.translate(-512, -690);
    drawMouth(g, 'sourire', level);
  };
}

function faceOf(root, paint) {
  let mask = null;
  root.traverse(o => { if (o.isMesh) for (const m of [].concat(o.material)) if (m.name === 'Mask' && m.map) mask = m; });
  if (!mask) return null;
  const orig = mask.map, cache = new Map();
  const show = (level, closed) => {
    const key = level + (closed ? 'f' : 'o');
    let t = cache.get(key);
    if (!t) {
      const c = document.createElement('canvas');
      c.width = c.height = TEX;
      const g = c.getContext('2d');
      g.scale(TEX / 1024, TEX / 1024);
      paint(g, level, closed, orig.image);
      t = new THREE.CanvasTexture(c);
      for (const p of ['flipY', 'colorSpace', 'wrapS', 'wrapT', 'channel']) t[p] = orig[p];
      t.anisotropy = 4;
      cache.set(key, t);
    }
    if (mask.map !== t) { mask.map = t; mask.needsUpdate = true; }
  };
  show.dispose = () => { for (const t of cache.values()) t.dispose(); orig.dispose(); };
  return show;
}

function addExtra(root, bones, look) {
  if (look.extra === 'rien') return;
  const face = new THREE.Box3(), all = new THREE.Box3();
  root.traverse(o => {
    if (!o.isMesh) return;
    const n = [].concat(o.material)[0].name, b = new THREE.Box3().setFromObject(o);
    if (n === 'Faceline') { face.union(b); all.union(b); }
    if (n === 'Hair') all.union(b);
  });
  if (face.isEmpty()) return;
  const s = all.getSize(V()), c = all.getCenter(V()), g = new THREE.Group(), color = look.shirt, H = look.hair, white = '#f4f0e4';
  const put = (geo, m, x, y, z, f) => { const o = new THREE.Mesh(geo, m); o.position.set(x, y, z); f?.(o); g.add(o); };
  const ball = (r, col, x, y, z, sc) => put(new THREE.SphereGeometry(r, 20, 14), mat(col), x, y, z, o => sc && o.scale.set(...sc));
  const cap = (y, sy) => put(new THREE.SphereGeometry(1, 28, 14, 0, Math.PI * 2, 0, Math.PI / 2), mat(color, { side: THREE.DoubleSide }), c.x, y, c.z, o => o.scale.set(s.x * 0.54, sy, s.z * 0.55));
  const kinds = {
    casque() {
      put(new THREE.TorusGeometry(s.x * 0.545, s.x * 0.035, 10, 32, Math.PI), mat('#25262e'), c.x, c.y, c.z);
      for (const k of [-1, 1]) put(new THREE.CylinderGeometry(s.y * 0.17, s.y * 0.17, s.x * 0.1, 24), mat(color), c.x + k * s.x * 0.54, c.y - s.y * 0.06, c.z, o => { o.rotation.z = Math.PI / 2; });
    },
    lunettes() {
      const f = face.getSize(V()), y = face.min.y + f.y * 0.53, z = face.max.z + 0.004, m = mat('#1d1d25');
      for (const k of [-1, 1]) put(new THREE.TorusGeometry(f.x * 0.145, f.x * 0.016, 8, 28), m, c.x + k * f.x * 0.185, y, z - f.z * 0.03, o => { o.rotation.y = k * 0.18; });
      put(new THREE.BoxGeometry(f.x * 0.09, f.x * 0.022, f.x * 0.02), m, c.x, y, z);
    },
    couettes() { for (const k of [-1, 1]) { ball(s.x * 0.17, H, c.x + k * s.x * 0.56, c.y + s.y * 0.12, c.z - s.z * 0.05, [0.9, 1.25, 0.9]); ball(s.x * 0.06, color, c.x + k * s.x * 0.47, c.y + s.y * 0.22, c.z); } },
    chignon() { ball(s.x * 0.2, H, c.x, all.max.y + s.x * 0.1, c.z - s.z * 0.05); ball(s.x * 0.21, color, c.x, all.max.y, c.z - s.z * 0.05, [0.8, 0.25, 0.8]); },
    bonnet() {
      cap(c.y + s.y * 0.14, s.y * 0.46);
      put(new THREE.TorusGeometry(1, 0.13, 10, 32), mat(white), c.x, c.y + s.y * 0.15, c.z, o => { o.rotation.x = Math.PI / 2; o.scale.set(s.x * 0.52, s.z * 0.53, s.y * 0.4); });
      ball(s.x * 0.1, white, c.x, c.y + s.y * 0.62, c.z);
    },
    casquette() {
      cap(c.y + s.y * 0.16, s.y * 0.42);
      put(new THREE.CylinderGeometry(s.x * 0.36, s.x * 0.36, s.y * 0.025, 28), mat(color), c.x, c.y + s.y * 0.17, c.z + s.z * 0.5, o => { o.scale.z = 0.85; o.rotation.x = 0.12; });
    },
    noeud() {
      const x = c.x + s.x * 0.26, y = all.max.y - s.y * 0.05;
      for (const k of [-1, 1]) put(new THREE.ConeGeometry(s.x * 0.12, s.x * 0.22, 16), mat(color), x + k * s.x * 0.11, y, c.z + s.z * 0.22, o => { o.rotation.z = k * Math.PI / 2; o.scale.z = 0.5; });
      ball(s.x * 0.05, color, x, y, c.z + s.z * 0.24);
    },
    couronne() {
      const m = mat('#f2c52e', { metalness: 0.4, roughness: 0.35, side: THREE.DoubleSide });
      put(new THREE.CylinderGeometry(s.x * 0.27, s.x * 0.25, s.y * 0.1, 28, 1, true), m, c.x, all.max.y + s.y * 0.02, c.z);
      for (let i = 0; i < 6; i++) { const a = i / 6 * Math.PI * 2; put(new THREE.ConeGeometry(s.x * 0.06, s.y * 0.12, 4), m, c.x + Math.cos(a) * s.x * 0.26, all.max.y + s.y * 0.12, c.z + Math.sin(a) * s.x * 0.26); }
    },
  };
  kinds[look.extra]?.();
  root.add(g);
  g.position.copy(root.worldToLocal(V()));
  g.scale.setScalar(1 / root.scale.x);
  root.updateMatrixWorld(true);
  bones.Head.attach(g);
}

async function loadBody(url) {
  const root = (await loadModel3D(url)).scene, bones = {};
  root.traverse(o => {
    if ((NEED.includes(o.name) || LEGS.includes(o.name)) && !bones[o.name]) bones[o.name] = o;
    if (o.isMesh) { o.frustumCulled = false; for (const m of [].concat(o.material)) if (m.metalness !== undefined) m.metalness = 0.05; }
  });
  if (NEED.some(n => !bones[n])) throw new Error('corps incomplet : ' + url);
  root.updateMatrixWorld(true);
  const box = new THREE.Box3().setFromObject(root), k = SHOULDER / ((wp(bones.Arm_1_L).y + wp(bones.Arm_1_R).y) / 2 - box.min.y);
  root.scale.multiplyScalar(k);
  root.updateMatrixWorld(true);
  const low = new THREE.Box3().setFromObject(root).min.y, mid = wp(bones.Arm_1_L).add(wp(bones.Arm_1_R)).multiplyScalar(0.5);
  root.position.set(root.position.x - mid.x, root.position.y - low, root.position.z - mid.z + 0.024);
  root.updateMatrixWorld(true);
  return { root, bones };
}

const q1 = new THREE.Quaternion(), q2 = new THREE.Quaternion();
function turn(bone, q) {
  bone.updateWorldMatrix(true, false);
  bone.getWorldQuaternion(q1);
  bone.parent.getWorldQuaternion(q2).invert();
  bone.quaternion.copy(q2.multiply(q).multiply(q1));
  bone.updateMatrixWorld(true);
}
function aim(bone, child, target) {
  const from = wp(bone), cur = wp(child).sub(from).normalize();
  turn(bone, new THREE.Quaternion().setFromUnitVectors(cur, target.clone().sub(from).normalize()));
}
function reachFor(arm, target, pole, scale) {
  const S = wp(arm.upper), a = arm.a * scale, b = arm.b * scale, n = target.clone().sub(S);
  const d = clamp(n.length(), Math.abs(a - b) + 1e-4, (a + b) * 0.998);
  n.normalize();
  const cos = clamp((a * a + d * d - b * b) / (2 * a * d), -1, 1);
  const m = pole.clone().addScaledVector(n, -pole.dot(n)).normalize();
  aim(arm.upper, arm.lower, S.clone().addScaledVector(n, a * cos).addScaledVector(m, a * Math.sqrt(1 - cos * cos)));
  aim(arm.lower, arm.end, S.clone().addScaledVector(n, d));
}

function makeStand() {
  const group = new THREE.Group(), c = document.createElement('canvas');
  c.width = c.height = 128;
  const g = c.getContext('2d');
  g.fillStyle = '#7d1b22'; g.fillRect(0, 0, 128, 128);
  g.fillStyle = '#a82a30'; g.beginPath(); g.moveTo(64, 0); g.lineTo(128, 64); g.lineTo(64, 128); g.lineTo(0, 64); g.fill();
  const side = mat('#7d1b22', { roughness: 0.8 });
  const rows = ROWS.map(() => {
    const map = new THREE.CanvasTexture(c);
    map.wrapS = map.wrapT = THREE.RepeatWrapping;
    map.colorSpace = THREE.SRGBColorSpace;
    map.anisotropy = 4;
    const front = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), [side, side, side, side, mat('#ffffff', { map, roughness: 0.8 }), side]), plank = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), mat('#b98249', { roughness: 0.6 }));
    group.add(front, plank);
    return { front, plank, map };
  });
  group.visible = false;
  return {
    group,
    shape(left, right, s, up, back) {
      const w = left + right, x = (right - left) / 2, th = 0.022 * s;
      rows.forEach((r, i) => {
        const h = Math.max(1e-3, ROWS[i].y * s * up - th), depth = ROW_DEPTH * s, z = ROWS[i].z * s - back - depth / 2;
        r.front.scale.set(w, h, depth);
        r.front.position.set(x, h / 2, z);
        r.plank.scale.set(w + 0.03 * s, th, depth + 0.03 * s);
        r.plank.position.set(x, h + th / 2, z + 0.005 * s);
        r.map.repeat.set(w / (0.12 * s), ROWS[i].y / 0.12);
        r.map.offset.set((-left / (0.12 * s)) % 1, 0);
      });
    },
  };
}

export function createFriends({ scene, rig, camera, tableChanged, reframe, arrived }) {
  const people = new Map();
  let models = [], lastScene = null, shape = '', count = 0;
  const allowed = { [-1]: true, 1: true };
  let stand = null, bench = false;
  const riser = { up: 0, left: 0, right: 0, wantL: 0, wantR: 0 };
  const unit = () => (rig.table ? rig.table.thick / 0.12 : REF) / REF;
  const present = () => [...people.values()].filter(p => !p.leaving);

  function free(p) {
    scene.remove(p.group);
    p.face?.dispose();
    p.group.traverse(o => { o.geometry?.dispose(); for (const m of [].concat(o.material || [])) m.dispose(); });
  }

  function chooseModel(p) {
    const used = new Set(present().filter(x => x !== p).map(x => x.model));
    if (!models.length) return null;
    const start = seedOf(p.key) % models.length;
    for (let i = 0; i < models.length; i++) { const m = models[(start + i) % models.length]; if (!used.has(m) && !p.bad?.has(m)) return m; }
    return null;
  }

  async function dress(p) {
    const look = lookFor(p.key);
    let body = null;
    while (!body) {
      p.model = chooseModel(p);
      try {
        if (p.model) { body = await loadBody('./mii/Amis/' + encodeURIComponent(p.model)); p.face = faceOf(body.root, ownPaint()); }
        else {
          body = await loadBody('./mii/' + encodeURIComponent(BASE));
          body.root.traverse(o => {
            if (!o.isMesh) return;
            for (const m of [].concat(o.material)) {
              if (m.name === 'Faceline') m.color.set(look.skin);
              else if (m.name === 'Hair') m.color.set(look.hair);
              else if (/Body/.test(o.name)) m.color.set(look.shirt);
              else if (/Legs/.test(o.name)) m.color.set(look.pants);
            }
          });
          addExtra(body.root, body.bones, look);
          p.face = faceOf(body.root, drawnPaint(look));
        }
      } catch (e) {
        console.warn('Mii ami :', e);
        if (!p.model) { people.delete(p.key); return; }
        (p.bad ||= new Set()).add(p.model);
      }
    }
    const { root, bones } = body;
    p.size = p.model ? 1 : look.size;
    p.width = p.model ? 1 : look.width;
    p.rest = [];
    root.traverse(o => { if (o.isBone || NEED.includes(o.name)) p.rest.push([o, o.quaternion.clone()]); });
    const arm = (u, l, e) => { const A = wp(bones[u]), B = wp(bones[l]), C = wp(bones[e]); return { upper: bones[u], lower: bones[l], end: bones[e], a: A.distanceTo(B), b: B.distanceTo(C), x: A.x }; };
    p.legs = LEGS.every(n => bones[n]) ? [arm('Leg_1_L', 'Leg_2_L', 'Ankle_L'), arm('Leg_1_R', 'Leg_2_R', 'Ankle_R')].sort((a, b) => a.x - b.x) : null;
    p.hipY = p.legs ? (wp(p.legs[0].upper).y + wp(p.legs[1].upper).y) / 2 : 0;
    p.arms = [arm('Arm_1_L', 'Arm_2_L', 'Wrist_L'), arm('Arm_1_R', 'Arm_2_R', 'Wrist_R')].sort((a, b) => a.x - b.x);
    p.headY = wp(bones.Head).y + 0.17;
    p.bones = bones;
    root.traverse(o => { if (o.isMesh) { o.userData.noShadow = true; for (const m of [].concat(o.material)) ignoreLamps(m); } });
    p.group.add(root);
    for (const l of [0, 1, 2, 3]) p.face?.(l, false);
    p.ready = true;
    p.wave = 1.8;
    if (!people.has(p.key) || people.get(p.key) !== p) { free(p); return; }
    layout();
    arrived?.();
  }

  function add(f) {
    const p = { key: f.k, group: new THREE.Group(), talking: !!f.v, talk: 0, level: 0, levelAt: 0, blinkAt: 2, here: 0, wave: 0, phase: seedOf(f.k) % 90 / 10, side: 0, order: ++count };
    p.group.visible = false;
    p.group.userData.shadowKind = 'perso';
    p.ring = new THREE.Mesh(new THREE.RingGeometry(0.262, 0.284, 56), new THREE.MeshBasicMaterial({ color: '#3ddc84', transparent: true, opacity: 0, depthWrite: false, side: THREE.DoubleSide }));
    p.ring.userData.noShadow = true;
    p.group.add(p.ring);
    scene.add(p.group);
    people.set(p.key, p);
    dress(p);
  }

  function layoutBench(T) {
    const s = unit(), body = rig.modelBox ? (rig.modelBox.max.x - rig.modelBox.min.x) / 2 : 0.2 * s, start = Math.max(0.4 * s, body + 0.17 * s), count = { [-1]: 0, 1: 0 };
    const list = present().sort((a, b) => a.order - b.order);
    for (const p of [...list.filter(p => p.side), ...list.filter(p => !p.side)]) {
      if (!p.side) p.side = !allowed[-1] ? 1 : !allowed[1] ? -1 : count[-1] <= count[1] ? -1 : 1;
      const i = count[p.side]++, row = i % 2, x = start + (row * 0.5 + (i >> 1)) * SEAT_GAP * s;
      p.spot = { x: p.side * x, y: ROWS[row].y * s, z: ROWS[row].z * s - bench.back, yaw: -p.side * 0.22, seat: true };
    }
    const reach = side => count[side] ? Math.max(...list.filter(p => p.side === side).map(p => Math.abs(p.spot.x))) + 0.2 * s : 0.3 * s;
    riser.wantL = reach(-1);
    riser.wantR = reach(1);
    T.wantL = T.wantR = 0;
  }

  function layout() {
    const T = rig.table;
    if (!T) return;
    if (bench) { layoutBench(T); return; }
    const s = unit(), z = T.desk.position.z + (T.d ?? T.deskD) * 0.06, y = T.deskY, half = (T.baseW ?? T.deskW) / 2, blocks = [];
    const block = o => {
      const b = new THREE.Box3().setFromObject(o);
      if (!b.isEmpty() && b.max.y > y + 0.004 && b.min.y < y + 0.36 * s && b.max.z > z - 0.07 * s && b.min.z < z + 0.07 * s) blocks.push([b.min.x, b.max.x]);
    };
    for (const g of rig.userScene?.children || []) if (g.visible && !g.children.some(c => c.isLight)) block(g);
    const w = HALF * s, start = 0.3 * s + w * 0.3, placed = { [-1]: [], 1: [] };
    const next = side => {
      let x = start;
      for (let i = 0; i < 160; i++, x += 0.02 * s) {
        const a = side * x - w, b = side * x + w;
        if (!blocks.some(k => a < k[1] && b > k[0]) && !placed[side].some(k => Math.abs(k - x) < w * 2.05)) break;
      }
      return x;
    };
    const list = present().sort((a, b) => a.order - b.order);
    for (const p of [...list.filter(p => p.side), ...list.filter(p => !p.side)]) {
      if (!p.side) {
        const l = next(-1), r = next(1);
        p.side = !allowed[-1] ? 1 : !allowed[1] ? -1 : Math.abs(l - r) < 0.01 * s ? (placed[-1].length <= placed[1].length ? -1 : 1) : l < r ? -1 : 1;
      }
      const x = next(p.side);
      placed[p.side].push(x);
      p.spot = { x: p.side * x, y, z, yaw: -p.side * 0.3 };
    }
    for (const [side, k] of [[-1, 'wantL'], [1, 'wantR']]) T[k] = placed[side].length ? Math.max(0, Math.max(...placed[side]) + w * 1.15 - half) : 0;
  }

  function set(ev) {
    if (!rig.table) return;
    models = Array.isArray(ev.mii) ? ev.mii.map(String) : [];
    const right = ev.d !== false, left = ev.g !== false || !right;
    if (right !== allowed[1] || left !== allowed[-1] || !!ev.e !== !!bench) {
      const moved = !!ev.e !== !!bench;
      bench = ev.e ? { back: (rig.seated ? 0.3 : 0) * unit() } : false;
      Object.assign(allowed, { [-1]: left, 1: right });
      const before = new Map(present().map(p => [p, p.side]));
      for (const p of before.keys()) p.side = 0;
      layout();
      for (const [p, side] of before) if (moved || (side && p.side !== side)) Object.assign(p, { pos: null, here: 0, wave: 1.4 });
    }
    const list = (Array.isArray(ev.l) ? ev.l : []).filter(f => typeof f?.k === 'string').slice(0, MAX), keys = new Set(list.map(f => f.k));
    for (const p of people.values()) if (!keys.has(p.key)) p.leaving = true;
    for (const f of list) {
      const p = people.get(f.k);
      if (!p) add(f);
      else { p.leaving = false; p.talking = !!f.v; }
    }
    layout();
  }
  function talk(ev) { const p = people.get(ev.k); if (p) p.talking = !!ev.v; }

  function step(p, t, dt, s) {
    p.here = damp(p.here, p.leaving ? 0 : 1, p.leaving ? 7 : 5, dt);
    if (p.here > 0.995 && !p.leaving) p.here = 1;
    p.group.visible = p.here > 0.02;
    if (!p.pos) p.pos = { ...p.spot };
    const seat = !!p.spot.seat;
    for (const k of ['x', 'y', 'z', 'yaw']) p.pos[k] = damp(p.pos[k], p.spot[k], 6, dt);
    const on = p.talking && !p.leaving;
    p.talk = damp(p.talk, on ? 1 : 0, on ? 16 : 10, dt);
    if (t > p.levelAt) { p.levelAt = t + 0.07 + Math.random() * 0.08; p.level = on ? [0, 1, 1, 2, 2, 3][Math.floor(Math.random() * 6)] : 0; }
    if (t > p.blinkAt + 0.13) p.blinkAt = t + 1.6 + Math.random() * 3.4;
    p.face?.(p.level, t > p.blinkAt);
    p.wave = Math.max(0, p.wave - dt);

    const k = Math.max(1e-3, SCALE * (seat ? SEAT_SCALE : 1) * s * p.size * p.here), sit = seat && p.legs, thigh = sit ? p.legs[0].a : 0;
    p.group.position.set(p.pos.x, p.pos.y - (sit ? (p.hipY - 0.035) * k : 0), p.pos.z - (sit ? thigh * 0.75 * k : seat ? 0.12 * s : 0));
    p.group.rotation.y = p.pos.yaw;
    p.group.scale.set(k * p.width, k, k);
    for (const [b, q] of p.rest) b.quaternion.copy(q);
    p.group.updateMatrixWorld(true);
    const G = p.group.getWorldQuaternion(new THREE.Quaternion()), Gi = G.clone().invert(), inG = q => G.clone().multiply(q).multiply(Gi);
    turn(p.bones.Spine_1, inG(rot(AX, 0.02 + Math.sin(t * 1.4 + p.phase) * 0.012).multiply(rot(AZ, Math.sin(t * 0.9 + p.phase) * 0.02 + Math.sin(t * 3.1 + p.phase) * 0.03 * p.talk))));
    turn(p.bones.Head, inG(rot(AY, Math.sin(t * 0.5 + p.phase) * 0.12).multiply(rot(AX, Math.sin(t * 9 + p.phase) * 0.05 * p.talk)).multiply(rot(AZ, Math.sin(t * 2.3 + p.phase) * 0.05 * p.talk))));
    const swing = i => sit ? Math.sin(t * 1.7 + p.phase + i * 1.9) * 0.16 : 0;
    if (sit) p.legs.forEach((leg, i) => {
      const side = i ? 1 : -1, local = (o, v) => p.group.localToWorld(p.group.worldToLocal(wp(o)).add(v));
      aim(leg.upper, leg.lower, local(leg.upper, V(side * 0.1, -0.02, 1)));
      aim(leg.lower, leg.end, local(leg.lower, V(side * 0.02, -1, 0.12 + swing(i))));
    });
    p.arms.forEach((arm, i) => {
      const side = i ? 1 : -1, g = sit ? V(side * 0.075, p.hipY + 0.045, 0.02 + thigh * 0.8) : V(side * 0.115, 0.26, 0.05);
      if (i === (p.phase > 4.5 ? 1 : 0)) g.lerp(V(side * 0.15, 0.41 + Math.sin(t * 6 + p.phase) * 0.035, 0.12), p.talk * 0.9);
      if (i === 1 && p.wave > 0) g.lerp(V(0.17 + Math.sin(t * 15) * 0.045, 0.56, 0.05), Math.min(1, p.wave * 4));
      reachFor(arm, p.group.localToWorld(g), V(side, -0.6, -0.3).normalize().applyQuaternion(G), k);
    });
    p.ring.position.set(0, p.headY, -0.12);
    p.ring.quaternion.copy(Gi).multiply(camera().quaternion);
    p.ring.material.opacity = p.talk * 0.95;
  }

  function update(t, dt) {
    const T = rig.table;
    if (!T || (!people.size && !T.extL && !T.extR && !riser.up)) return false;
    if (rig.userScene !== lastScene || T.key !== shape) { lastScene = rig.userScene; layout(); }
    let moving = false;
    for (const [k, want] of [['extL', T.wantL || 0], ['extR', T.wantR || 0]]) {
      const cur = T[k] || 0;
      if (Math.abs(cur - want) < 1e-4) { if (cur !== want) { T[k] = want; moving = true; } continue; }
      T[k] = damp(cur, want, 5, dt);
      moving = true;
    }
    if (moving) tableChanged();
    shape = T.key;
    const s = unit();
    const want = bench && present().some(p => p.ready) ? 1 : 0;
    if (want || riser.up) {
      if (!stand) { stand = makeStand(); scene.add(stand.group); }
      if (!riser.up) Object.assign(riser, { left: riser.wantL, right: riser.wantR });
      const old = [riser.up, riser.left, riser.right];
      riser.up = Math.abs(riser.up - want) < 2e-3 ? want : damp(riser.up, want, want ? 7 : 5, dt);
      for (const [k, w] of [['left', riser.wantL], ['right', riser.wantR]]) riser[k] = Math.abs(riser[k] - w) < 1e-4 ? w : damp(riser[k], w, 6, dt);
      if (old.some((v, i) => v !== [riser.up, riser.left, riser.right][i])) {
        moving = true;
        if (bench) riser.back = bench.back;
        stand.shape(riser.left, riser.right, s, riser.up, riser.back || 0);
        stand.group.visible = riser.up > 0.01;
        if (riser.up === want) arrived?.();
      }
    }
    for (const p of [...people.values()]) {
      if (!p.ready || !p.spot) { if (p.leaving && !p.ready) people.delete(p.key); continue; }
      const before = p.here;
      step(p, t, dt, s);
      if (Math.abs(p.here - before) > 1e-4) moving = true;
      if (p.leaving && p.here < 0.03) { free(p); people.delete(p.key); layout(); moving = true; }
    }
    if (moving) reframe();
    return moving;
  }

  function expand(box, deep) {
    const s = unit();
    const T = rig.table, whole = T?.desk.visible ? Math.max(riser.up, Math.min(1, ((T.extL || 0) + (T.extR || 0)) / (0.15 * s))) : 0;
    if (whole) {
      const half = (T.baseW ?? T.deskW) / 2;
      box.min.x = Math.min(box.min.x, THREE.MathUtils.lerp(box.min.x, -half - (T.extL || 0), whole));
      box.max.x = Math.max(box.max.x, THREE.MathUtils.lerp(box.max.x, half + (T.extR || 0), whole));
    }
    if (deep && riser.up) {
      const b = riser.back || 0, u = riser.up;
      box.min.x = Math.min(box.min.x, THREE.MathUtils.lerp(box.min.x, -riser.left, u));
      box.max.x = Math.max(box.max.x, THREE.MathUtils.lerp(box.max.x, riser.right, u));
      box.min.z = Math.min(box.min.z, THREE.MathUtils.lerp(box.min.z, (ROWS[1].z - ROW_DEPTH) * s - b, u));
    }
    for (const p of people.values()) {
      if (!p.ready || !p.pos) continue;
      const w = HALF * s * (p.spot.seat ? SEAT_SCALE * 1.05 : 1.15), x = p.pos.x, e = p.here;
      if (x < 0) box.min.x = Math.min(box.min.x, THREE.MathUtils.lerp(box.min.x, x - w, e)); else box.max.x = Math.max(box.max.x, THREE.MathUtils.lerp(box.max.x, x + w, e));
    }
    return box;
  }

  return { set, talk, update, expand, layout, people };
}
