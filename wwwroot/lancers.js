import * as THREE from 'three';
import { loadModel3D } from './model-loader.js';
import { mergeGeometries } from './vendor/three/examples/jsm/utils/BufferGeometryUtils.js';

const V = (x = 0, y = 0, z = 0) => new THREE.Vector3(x, y, z);
const clamp = THREE.MathUtils.clamp;
const GAP_MS = 130, WAITING_MAX = 40, FALL_LIFE = 3.4, TRI_BUDGET = 250000;

const KINDS = {
  tomate: { size: 0.62, bounce: 0.35, force: 1, burst: { n: 12, colors: [0xd8281e, 0xf05a3c, 0xa81510], size: 0.085, life: 0.7, power: 1.3 } },
  peluche: { size: 1.15, bounce: 0.4, force: 0.9 },
  coussin: { size: 1.05, bounce: 0.25, force: 1 },
  ballon: { size: 0.85, bounce: 0.78, force: 0.8 },
  canard: { size: 0.8, bounce: 0.55, force: 0.7 },
  confettis: { size: 0.5, bounce: 0, force: 0.35, pop: true, burst: { n: 40, colors: [0xff4d6d, 0xffd23f, 0x3ddc97, 0x3fa7ff, 0xb26bff, 0xff9f1c], size: 0.1, life: 2.4, power: 2.1, paper: true } },
};
const RANDOM = ['tomate', 'peluche', 'coussin', 'ballon', 'canard'];
const USER = { size: 1, bounce: 0.4, force: 1 };

function part(geo, color, pos = [0, 0, 0], scale = 1, rot = null) {
  const s = Array.isArray(scale) ? scale : [scale, scale, scale];
  geo.scale(...s);
  if (rot) geo.rotateX(rot[0]).rotateY(rot[1]).rotateZ(rot[2]);
  geo.translate(...pos);
  const n = geo.attributes.position.count, c = new THREE.Color(color), a = new Float32Array(n * 3);
  for (let i = 0; i < n; i++) c.toArray(a, i * 3);
  geo.setAttribute('color', new THREE.BufferAttribute(a, 3));
  return geo;
}
const ball = (w = 18, h = 12) => new THREE.SphereGeometry(0.5, w, h);

const BUILD = {
  tomate: () => [
    part(ball(22, 16), 0xd8281e, [0, 0, 0], [1, 0.84, 1]),
    ...[0, 1, 2, 3, 4].map(i => {
      const a = i / 5 * Math.PI * 2;
      return part(new THREE.ConeGeometry(0.07, 0.3, 5), 0x3f8f2f, [Math.sin(a) * 0.13, 0.405, Math.cos(a) * 0.13], [1, 1, 0.35], [Math.PI / 2 + 0.18, a, 0]);
    }),
    part(new THREE.CylinderGeometry(0.03, 0.04, 0.13, 6), 0x3f8f2f, [0, 0.46, 0]),
  ],
  peluche: () => {
    const fur = 0xa8693a, light = 0xe3b98a, dark = 0x2a1a12;
    return [
      part(ball(), fur, [0, -0.17, 0], [0.5, 0.52, 0.44]), part(ball(), light, [0, -0.17, 0.07], [0.34, 0.37, 0.34]),
      part(ball(), fur, [0, 0.22, 0], [0.46, 0.42, 0.42]), part(ball(), light, [0, 0.16, 0.17], [0.2, 0.15, 0.16]),
      part(ball(10, 8), dark, [0, 0.19, 0.25], [0.06, 0.045, 0.04]),
      ...[-1, 1].flatMap(s => [
        part(ball(12, 8), fur, [s * 0.18, 0.4, -0.01], [0.17, 0.17, 0.09]), part(ball(10, 8), light, [s * 0.18, 0.4, 0.025], [0.1, 0.1, 0.05]),
        part(ball(8, 6), dark, [s * 0.085, 0.265, 0.185], 0.045),
        part(ball(12, 8), fur, [s * 0.28, -0.07, 0.06], [0.16, 0.32, 0.17], [0, 0, s * 0.7]),
        part(ball(12, 8), fur, [s * 0.16, -0.39, 0.12], [0.19, 0.19, 0.3]), part(ball(10, 8), light, [s * 0.16, -0.39, 0.255], [0.12, 0.12, 0.05]),
      ]),
    ];
  },
  coussin: () => {
    const g = new THREE.BoxGeometry(1, 1, 1, 14, 14, 1), p = g.attributes.position;
    for (let i = 0; i < p.count; i++) {
      const x = p.getX(i), y = p.getY(i), f = (1 - Math.abs(2 * x) ** 3) * (1 - Math.abs(2 * y) ** 3);
      const pinch = 1 - 0.1 * (1 - Math.abs(2 * x * 2 * y));
      p.setXYZ(i, x * pinch, y * pinch, Math.sign(p.getZ(i)) * (0.012 + 0.2 * Math.sqrt(Math.max(0, f))));
    }
    g.computeVertexNormals();
    return [part(g, 0x6f4bd8), ...[-1, 1].map(s => part(ball(10, 8), 0xffd23f, [0, 0, s * 0.205], [0.1, 0.1, 0.04]))];
  },
  ballon: () => {
    const g = ball(24, 16), colors = [0xffffff, 0xe8382f, 0xffffff, 0xffc928, 0xffffff, 0x2f86e8].map(x => new THREE.Color(x));
    const out = g.toNonIndexed(), q = out.attributes.position, a = new Float32Array(q.count * 3);
    for (let i = 0; i < q.count; i += 3) {
      const x = (q.getX(i) + q.getX(i + 1) + q.getX(i + 2)) / 3, z = (q.getZ(i) + q.getZ(i + 1) + q.getZ(i + 2)) / 3;
      const c = colors[Math.floor((Math.atan2(z, x) / (Math.PI * 2) + 1) % 1 * 6) % 6];
      for (let k = 0; k < 3; k++) c.toArray(a, (i + k) * 3);
    }
    out.setAttribute('color', new THREE.BufferAttribute(a, 3));
    return [out];
  },
  canard: () => [
    part(ball(), 0xffd21f, [0, -0.14, -0.03], [0.72, 0.5, 0.9]), part(ball(), 0xffd21f, [0, 0.21, 0.16], 0.5),
    part(new THREE.ConeGeometry(0.12, 0.26, 10), 0xffd21f, [0, 0.03, -0.46], [1.2, 1, 0.8], [-0.9, 0, 0]),
    part(ball(12, 8), 0xff8a1f, [0, 0.17, 0.43], [0.24, 0.09, 0.22]),
    ...[-1, 1].flatMap(s => [part(ball(8, 6), 0x1a1a1a, [s * 0.12, 0.29, 0.35], 0.07), part(ball(12, 8), 0xf5bd10, [s * 0.34, -0.1, -0.05], [0.12, 0.28, 0.5])]),
  ],
  confettis: () => [part(ball(16, 12), 0xff4d6d, [0, 0, 0], 1), part(new THREE.TorusGeometry(0.46, 0.07, 8, 24), 0xffd23f), part(new THREE.TorusGeometry(0.46, 0.07, 8, 24), 0x3fa7ff, [0, 0, 0], 1, [0, Math.PI / 2, 0])],
};

export function createThrower({ scene, rig, renderer, camera, height, bounds, cloneSkinned, onHit }) {
  const protos = new Map();
  const active = [], waiting = [], bursts = [];
  let nextAt = 0, turn = 1;
  const material = new THREE.MeshStandardMaterial({ vertexColors: true, roughness: 0.6 });

  function builtin(kind) {
    if (!protos.has(kind)) {
      const geo = mergeGeometries(BUILD[kind]());
      protos.set(kind, Promise.resolve({ tris: 0, make: () => new THREE.Mesh(geo, material) }));
    }
    return protos.get(kind);
  }
  function userModel(file) {
    if (!protos.has(file)) {
      const p = loadModel3D('./objets/' + encodeURIComponent(file)).then(async gltf => {
        const src = gltf.scene, extra = [];
        src.traverse(o => { if (o.isLight || o.isCamera) extra.push(o); });
        for (const o of extra) o.removeFromParent();
        let tris = 0, skinned = false;
        src.traverse(o => {
          if (!o.isMesh) return;
          tris += (o.geometry.index ? o.geometry.index.count : o.geometry.attributes.position.count) / 3;
          skinned ||= !!o.isSkinnedMesh;
          o.frustumCulled = false;
        });
        src.updateMatrixWorld(true);
        const box = new THREE.Box3().setFromObject(src), s = box.getSize(V()), k = 1 / Math.max(s.x, s.y, s.z, 1e-6);
        const proto = new THREE.Group(), inner = new THREE.Group();
        inner.add(src);
        inner.scale.setScalar(k);
        inner.position.copy(box.getCenter(V())).multiplyScalar(-k);
        proto.add(inner);
        try { await renderer.compileAsync(proto, camera(), scene); } catch { }
        return { tris, make: () => skinned ? cloneSkinned(proto) : proto.clone(true) };
      });
      p.catch(e => { console.warn('Objet à lancer introuvable :', file, e); protos.delete(file); });
      protos.set(file, p);
    }
    return protos.get(file);
  }

  function rng(seed) { let s = (Math.abs(seed | 0) % 2147483646) + 1; return () => (s = (s * 16807) % 2147483647) / 2147483647; }

  function request(ev) {
    const rnd = rng(ev.seed || Math.random() * 1e9);
    const n = clamp(ev.n | 0 || 1, 1, 30);
    for (let i = 0; i < n; i++) {
      const what = ev.o === 'hasard' ? RANDOM[Math.floor(rnd() * RANDOM.length)] : String(ev.o || '');
      const item = { what, max: clamp(ev.max | 0 || 10, 1, 30), expr: ev.x || '', r: [rnd(), rnd(), rnd(), rnd(), rnd(), rnd(), rnd()], proto: null, dead: false };
      if (waiting.length >= WAITING_MAX) return;
      const load = what.startsWith('objet:') ? userModel(what.slice(6)) : KINDS[what] ? builtin(what) : null;
      if (!load) continue;
      load.then(p => { item.proto = p; }).catch(() => { item.dead = true; });
      waiting.push(item);
    }
  }

  function targetOf(o) {
    if (o.mini) {
      const h = rig.minis.h;
      return { at: o.mini.holder.position.clone().add(V(0, h * 0.62, 0)), radius: h * 0.26 };
    }
    const a = rig.anchors?.[o.where] || rig.anchors?.tete || rig.anchors?.corps;
    const at = a ? a.bone.localToWorld(a.local.clone()) : rig.modelBox.getCenter(V());
    return { at, radius: o.headR * (o.where === 'corps' ? 0.7 : 0.85) };
  }

  function spawn(item, now) {
    const kind = KINDS[item.what] || USER, r = item.r;
    const minis = rig.minis?.list;
    const H = minis ? rig.minis.h : height();
    const o = {
      kind, H, where: r[0] < 0.7 ? 'tete' : 'corps', mini: minis ? minis[Math.floor(r[0] * minis.length) % minis.length] : null, what: item.what, proto: item.proto,
      headR: minis ? H * 0.26 : clamp((rig.headTop || 0.18) * H, H * 0.07, H * 0.26), expr: item.expr, t: 0, hit: false, life: 0, r,
    };
    const size = o.size = (minis ? H * 0.6 : Math.max(o.headR, H * 0.15)) * kind.size;
    const cam = camera();
    cam.updateMatrixWorld();
    const right = V().setFromMatrixColumn(cam.matrixWorld, 0);
    right.y = 0;
    if (right.lengthSq() < 1e-6) right.set(1, 0, 0);
    right.normalize();
    const tg = targetOf(o);
    const dist = cam.position.distanceTo(tg.at);
    const half = cam.isOrthographicCamera ? (cam.right - cam.left) / 2 / cam.zoom : dist * Math.tan(THREE.MathUtils.degToRad(cam.fov / 2)) * cam.aspect;
    const D = Math.min(Math.max(H * 1.1, half * 1.15 + size), H * 5);
    const front = Math.min(D * 0.55, cam.isOrthographicCamera ? Infinity : dist * 0.35);
    turn = -turn;
    o.start = tg.at.clone().addScaledVector(right, turn * D * (0.85 + r[1] * 0.2)).add(V(0, H * (r[2] * 0.5 - 0.05), front * (0.7 + r[3] * 0.4)));
    o.T = clamp(0.5 + 0.13 * D / H, 0.6, 1.1);
    o.arc = H * (0.18 + r[4] * 0.22);
    o.axis = V(r[5] - 0.5, r[6] - 0.5, r[1] - 0.5).normalize();
    o.spin = (5 + r[3] * 7) * (r[6] < 0.5 ? -1 : 1);
    o.group = new THREE.Group();
    const body = item.proto.make();
    body.traverse(m => { m.userData.noShadow = true; m.userData.sharedRes = true; m.frustumCulled = false; });
    o.group.add(body);
    o.group.scale.setScalar(size);
    o.group.position.copy(o.start);
    o.group.quaternion.setFromAxisAngle(o.axis, r[2] * 6);
    scene.add(o.group);
    o.floor = bounds();
    active.push(o);
    nextAt = now + GAP_MS;
  }

  function impact(o) {
    const { dir } = o;
    onHit({ dir, force: o.kind.force, where: o.where, mini: o.mini, expr: o.expr });
    if (o.kind.burst) burst(o.group.position, o.kind.burst, Math.max(o.headR, o.H * 0.15), o.H);
    if (o.kind.pop) { o.gone = true; return; }
    o.hit = true;
    o.hitAt = 0;
    const side = V(-dir.z, 0, dir.x).multiplyScalar((o.r[2] - 0.5) * 0.5);
    o.vel = dir.clone().multiplyScalar(-(0.2 + o.r[3] * 0.3)).add(side).multiplyScalar(o.H).add(V(0, o.H * (1.0 + o.r[4] * 0.6), 0));
    o.spin *= -0.7;
  }

  const _q = new THREE.Quaternion();
  function step(o, dt) {
    _q.setFromAxisAngle(o.axis, o.spin * dt);
    o.group.quaternion.premultiply(_q);
    if (!o.hit) {
      o.t = Math.min(1, o.t + dt / o.T);
      const { at, radius } = targetOf(o);
      const away = o.start.clone().sub(at).normalize();
      const end = at.addScaledVector(away, radius + o.size * 0.22);
      o.group.position.lerpVectors(o.start, end, o.t);
      o.group.position.y += o.arc * 4 * o.t * (1 - o.t);
      if (o.t >= 1) {
        o.dir = V(-away.x, 0, -away.z);
        if (o.dir.lengthSq() < 1e-6) o.dir.set(0, 0, -1);
        o.dir.normalize();
        impact(o);
      }
      return;
    }
    o.life += dt;
    o.hitAt += dt;
    const p = o.group.position, half = o.size * 0.42, before = p.y - half;
    o.vel.y -= o.H * 5.5 * dt;
    p.addScaledVector(o.vel, dt);
    for (const f of o.floor.planes) {
      if (o.vel.y >= 0 || before < f.y - 1e-4 || p.y - half > f.y) continue;
      if (f.box && (p.x < f.box.min.x || p.x > f.box.max.x || p.z < f.box.min.z || p.z > f.box.max.z)) continue;
      p.y = f.y + half;
      o.vel.y = -o.vel.y * o.kind.bounce;
      if (o.vel.y < o.H * 0.25) o.vel.y = 0;
      o.vel.x *= 0.75; o.vel.z *= 0.75;
      o.spin *= 0.55;
      break;
    }
    const squash = Math.exp(-o.hitAt * 9) * Math.cos(o.hitAt * 26) * 0.28;
    const fade = clamp((FALL_LIFE - o.life) / 0.35, 0, 1);
    o.group.scale.set(1 + squash * 0.6, 1 - squash, 1 + squash * 0.6).multiplyScalar(o.size * Math.max(fade, 1e-3));
    if (o.life >= FALL_LIFE || p.y < o.floor.bottom - o.size) o.gone = true;
  }

  const _m = new THREE.Matrix4(), _s = V(), _c = new THREE.Color();
  function burst(at, def, headR, H) {
    let b = bursts.find(x => !x.on && x.max >= def.n);
    if (!b) {
      if (bursts.length >= 5) b = bursts.reduce((x, y) => x.age / x.def.life > y.age / y.def.life ? x : y);
      else {
        const mesh = new THREE.InstancedMesh(new THREE.PlaneGeometry(1, 0.6), new THREE.MeshBasicMaterial({ side: THREE.DoubleSide }), 40);
        mesh.frustumCulled = false;
        mesh.userData.noShadow = true;
        mesh.instanceMatrix.setUsage(THREE.DynamicDrawUsage);
        mesh.setColorAt(0, _c.set(0xffffff));
        scene.add(mesh);
        b = { mesh, max: 40 };
        bursts.push(b);
      }
    }
    Object.assign(b, { on: true, age: 0, def, H, size: headR * def.size * 1.6, bits: [] });
    b.mesh.visible = true;
    b.mesh.count = def.n;
    for (let i = 0; i < def.n; i++) {
      const a = Math.random() * Math.PI * 2, up = Math.random();
      b.bits.push({
        p: at.clone(), v: V(Math.cos(a) * (0.4 + Math.random()), 0.5 + up * 1.3, Math.sin(a) * (0.4 + Math.random())).multiplyScalar(H * def.power * 0.5),
        q: new THREE.Quaternion().random(), ax: V().randomDirection(), sp: 4 + Math.random() * 10, w: Math.random() * 6,
      });
      b.mesh.setColorAt(i, _c.set(def.colors[i % def.colors.length]));
    }
    b.mesh.instanceColor.needsUpdate = true;
  }
  function stepBurst(b, dt) {
    b.age += dt;
    if (b.age >= b.def.life) { b.on = false; b.mesh.visible = false; return; }
    const k = clamp((b.def.life - b.age) / 0.4, 0, 1) * b.size;
    const drag = b.def.paper ? Math.exp(-2.6 * dt) : 1, g = b.H * (b.def.paper ? 1.5 : 5);
    b.bits.forEach((x, i) => {
      x.v.multiplyScalar(drag);
      x.v.y -= g * dt;
      x.p.addScaledVector(x.v, dt);
      if (b.def.paper) x.p.x += Math.sin(b.age * 5 + x.w) * b.H * 0.05 * dt;
      x.q.premultiply(_q.setFromAxisAngle(x.ax, x.sp * dt));
      b.mesh.setMatrixAt(i, _m.compose(x.p, x.q, _s.setScalar(k)));
    });
    b.mesh.instanceMatrix.needsUpdate = true;
  }

  function update(now, dt) {
    if (!waiting.length && !active.length && !bursts.some(b => b.on)) return false;
    if (waiting.length && now >= nextAt) {
      const i = waiting.findIndex(w => w.dead || w.proto);
      if (i >= 0) {
        const w = waiting[i];
        const heavy = w.proto?.tris ? Math.max(1, Math.floor(TRI_BUDGET / w.proto.tris)) : Infinity;
        if (w.dead) waiting.splice(i, 1);
        else if (active.length < w.max && active.filter(a => a.proto === w.proto).length < heavy) { waiting.splice(i, 1); spawn(w, now); }
      }
    }
    for (let i = active.length - 1; i >= 0; i--) {
      const o = active[i];
      step(o, dt);
      if (o.gone) { scene.remove(o.group); active.splice(i, 1); }
    }
    for (const b of bursts) if (b.on) stepBurst(b, dt);
    return true;
  }

  return { request, update, active, waiting, bursts };
}
