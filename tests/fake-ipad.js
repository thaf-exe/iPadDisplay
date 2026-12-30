// Stand-in for the iPad app: speaks the wire protocol independently of the host's code.
// node fake-ipad.js [--wifi] [--out file.h264] [--port 7701] [--seconds 20] [--touch] [--delay ms]
const net = require('net'), crypto = require('crypto'), fs = require('fs');
const arg = (n, d) => { const i = process.argv.indexOf('--' + n); return i < 0 ? d : process.argv[i + 1]; };
const has = n => process.argv.includes('--' + n);
const wifi = has('wifi'), out = arg('out'), port = +arg('port', 7701), delay = +arg('delay', 0);
const keyFile = arg('keys', require('path').join(require('os').tmpdir(), 'fake-ipad-key.json'));
const hmac = (k, ...p) => { const h = crypto.createHmac('sha256', k); p.forEach(x => h.update(x)); return h.digest(); };
const deviceId = Buffer.alloc(16, 0xAB);
const stats = { codec: null, video: 0, keys: 0, bytes: 0, cursorPos: 0, shapes: [], pings: 0, badRecords: 0, connections: 0, errors: [] };
const file = out ? fs.openSync(out, 'w') : null;

// Plays an Annex B file as if it were the iPad's camera. Make one with: ffmpeg -f lavfi -i testsrc2=s=1280x720:r=30
//   -t 10 -c:v libx264 -bf 0 -g 9999 -x264-params aud=1 camera.h264
function playCamera(s, send, which) {
  const f = fs.readFileSync(arg('camera')), at = [];
  for (let i = 0; (i = f.indexOf(Buffer.from([0, 0, 1]), i)) >= 0; i += 3) at.push(i + 3);
  const units = at.map((a, k) => { let e = k + 1 < at.length ? at[k + 1] - 3 : f.length; while (e > a && f[e - 1] === 0) e--; return f.subarray(a, e); });
  const frames = []; let sps, pps;
  for (const u of units) { const t = u[0] & 31; if (t === 9) frames.push({ key: 0, nal: [] }); else if (t === 7) sps = u; else if (t === 8) pps = u; else if (t !== 6) { const q = frames[frames.length - 1]; q.nal.push(u); if (t === 5) q.key = 1; } }
  const w = +arg('camera-width', 1280), h = +arg('camera-height', 720);
  s.camAt = 0;
  const from = process.hrtime.bigint(); let sent = 0;
  s.cam = setInterval(() => {
    if (s.destroyed) return clearInterval(s.cam);
    if (Number(process.hrtime.bigint() - from) / 1e6 < sent * 1000 / 30) return;
    sent++;
    const q = frames[s.camAt++ % frames.length];
    if (q.key) { const b = Buffer.alloc(9); b[0] = which; [w, h, sps.length, pps.length].forEach((v, i) => b.writeUInt16LE(v, 1 + i * 2)); send(0x84, Buffer.concat([b, sps, pps])); }
    const head = Buffer.alloc(5); head[0] = q.key; head.writeUInt32LE(40000, 1);
    send(0x85, Buffer.concat([head, ...q.nal.flatMap(u => { const l = Buffer.alloc(4); l.writeUInt32BE(u.length); return [l, u]; })]));
  }, 4);
}

net.createServer(s => {
  stats.connections++;
  s.setNoDelay(true);
  const nonceD = crypto.randomBytes(32);
  const born = Date.now(); let tapAt = 0, buf = Buffer.alloc(0), sec = null, ready = !wifi;
  const send = (type, body = Buffer.alloc(0)) => {
    let b = Buffer.concat([Buffer.from([type]), body]);
    if (sec) {
      const iv = crypto.randomBytes(16), c = crypto.createCipheriv('aes-256-cbc', sec.sendKey, iv);
      const rec = Buffer.concat([iv, c.update(b), c.final()]);
      const seq = Buffer.alloc(8); seq.writeBigUInt64LE(sec.sendSeq++);
      b = Buffer.concat([rec, hmac(sec.sendMac, seq, rec).subarray(0, 16)]);
    }
    const len = Buffer.alloc(4); len.writeInt32LE(b.length);
    if (!s.destroyed) s.write(Buffer.concat([len, b]));
  };
  if (has('garbage')) { s.write(crypto.randomBytes(400)); s.on('error', () => {}); return; }
  if (has('silent')) { s.on('error', () => {}); return; }
  if (has('stall')) setTimeout(() => { if (stats.connections === 1) s.pause(); }, +arg('stall'));
  if (has('drop-every')) setTimeout(() => s.destroy(), +arg('drop-every'));
  const hello = Buffer.alloc(9); hello.write('IPDD'); hello[4] = 1; hello.writeUInt16LE(2048, 5); hello.writeUInt16LE(1536, 7);
  send(1, Buffer.concat([hello, deviceId, nonceD]));

  const handle = b => {
    if (sec) {
      const rec = b.subarray(0, -16), seq = Buffer.alloc(8); seq.writeBigUInt64LE(sec.recvSeq++);
      if (!hmac(sec.recvMac, seq, rec).subarray(0, 16).equals(b.subarray(-16))) { stats.badRecords++; return s.destroy(); }
      const d = crypto.createDecipheriv('aes-256-cbc', sec.recvKey, rec.subarray(0, 16));
      b = Buffer.concat([d.update(rec.subarray(16)), d.final()]);
    }
    const type = b[0], p = b.subarray(1);
    if (type === 2) fs.writeFileSync(keyFile, JSON.stringify({ host: p.subarray(0, 16).toString('hex'), key: p.subarray(16, 48).toString('hex') }));
    else if (type === 3) {
      const k = JSON.parse(fs.readFileSync(keyFile)), key = Buffer.from(k.key, 'hex'), nonceH = p.subarray(16, 48);
      if (k.host !== p.subarray(0, 16).toString('hex') || !hmac(key, 'host', nonceD, nonceH).equals(p.subarray(48, 80))) { stats.errors.push('host auth'); return s.destroy(); }
      send(4, has('bad-proof') ? crypto.randomBytes(32) : hmac(key, 'ipad', nonceD, nonceH));
      const dk = l => hmac(key, l, nonceD, nonceH);
      sec = { sendKey: dk('d2h-enc'), recvKey: dk('h2d-enc'), sendMac: dk('d2h-mac'), recvMac: dk('h2d-mac'), sendSeq: 0n, recvSeq: 0n };
      ready = true;
    }
    else if (!ready) { stats.errors.push('data before auth'); s.destroy(); }
    else if (type === 0x10) {
      const sl = p.readUInt16LE(4), pl = p.readUInt16LE(6);
      stats.codec = `${p.readUInt16LE(0)}x${p.readUInt16LE(2)} sps=${p.subarray(8, 8 + sl).toString('hex')}`;
      if (file) for (const n of [p.subarray(8, 8 + sl), p.subarray(8 + sl, 8 + sl + pl)]) { fs.writeSync(file, Buffer.from([0, 0, 0, 1])); fs.writeSync(file, n); }
    } else if (type === 0x11) {
      if (tapAt && p.length > 4000) { (stats.lag ??= []).push(Number(process.hrtime.bigint() - tapAt) / 1e6); tapAt = 0; }
      stats.firstPictureMs ??= Date.now() - born;
      stats.video++; stats.lastVideo = Date.now(); stats.bytes += p.length; if (p[4] & 1) stats.keys++;
      if (file) for (let at = 5; at < p.length;) { const n = p.readUInt32BE(at); fs.writeSync(file, Buffer.from([0, 0, 0, 1])); fs.writeSync(file, p.subarray(at + 4, at + 4 + n)); at += 4 + n; }
      if (has('no-ack') && stats.video > 30 && stats.connections === 1) return;
      const ack = Buffer.alloc(8); p.copy(ack, 0, 0, 4); ack.writeUInt32LE(delay * 1000, 4);
      delay ? setTimeout(() => send(0x80, ack), delay) : send(0x80, ack);
    } else if (type === 0x12) stats.cursorPos++;
    else if (type === 0x13) stats.shapes.push(`${p.readUInt16LE(0)}x${p.readUInt16LE(2)}:${p.length - 4}`);
    else if (type === 0x16) {
      stats.camera = `which=${p[0]} ${p.readUInt16LE(1)}x${p.readUInt16LE(3)}@${p[5]} ${p.readUInt32LE(6)}`;
      clearInterval(s.cam);
      send(0x86, Buffer.from([p[0], p[0] ? 1 : 0]));
      if (p[0] && arg('camera')) playCamera(s, send, p[0]);
    } else if (type === 0x17) s.camAt = 0;
    else if (type === 0x15) stats.config = p.toString('hex');
    else if (type === 0x14) { stats.pings++; send(0x83); }
  };
  s.on('data', d => {
    buf = Buffer.concat([buf, d]);
    while (buf.length >= 4) { const n = buf.readInt32LE(0); if (buf.length < 4 + n) break; const m = buf.subarray(4, 4 + n); buf = buf.subarray(4 + n); try { handle(m); } catch (e) { stats.errors.push(e.message); } }
  });
  s.on('error', () => {});
  if (has('latency')) {
    // Tap, then time how long the changed picture takes to come back out of the encoder.
    const tap = ph => { const b = Buffer.alloc(7); b[0] = 1; b[2] = ph; b.writeUInt16LE(52000, 3); b.writeUInt16LE(52000, 5); send(0x81, b); };
    const gap = +arg('gap', 700);
    setTimeout(function next() { if (s.destroyed) return; tapAt = process.hrtime.bigint(); tap(0); setTimeout(() => tap(2), 60); setTimeout(next, gap + Math.random() * 17); }, +arg('touch-after', 5000));
  }
  if (has('drag')) {
    // One long, slow drag: a step every 100 ms, so each step's own delay can be seen.
    const d = (ph, x) => { const b = Buffer.alloc(7); b[0] = 1; b[2] = ph; b.writeUInt16LE(x, 3); b.writeUInt16LE(40000, 5); send(0x81, b); };
    setTimeout(() => d(0, 10000), 5000);
    for (let i = 1; i <= 40; i++) setTimeout(() => s.destroyed || d(1, 10000 + i * 1000), 5000 + i * 100);
    setTimeout(() => s.destroyed || d(2, 50000), 9200);
  }
  if (has('touch')) {
    // Tap the centre, then a held (motionless) finger at a quarter in, then a two-finger drag.
    const t = (...c) => { const b = Buffer.alloc(1 + c.length * 6); b[0] = c.length; c.forEach(([id, ph, x, y], i) => { const o = 1 + i * 6; b[o] = id; b[o + 1] = ph; b.writeUInt16LE(Math.round(x * 65535), o + 2); b.writeUInt16LE(Math.round(y * 65535), o + 4); }); send(0x81, b); };
    const at = (ms, f) => setTimeout(() => s.destroyed || f(), +arg('touch-after', 6000) + ms);
    at(0, () => t([0, 0, .5, .5])); at(60, () => t([0, 2, .5, .5]));
    at(600, () => t([0, 0, .25, .25])); at(1400, () => t([0, 2, .25, .25]));
    at(2000, () => t([0, 0, .4, .5], [1, 0, .6, .5]));
    for (let i = 1; i <= 10; i++) at(2000 + i * 16, () => t([0, 1, .4 - i * .01, .5], [1, 1, .6 + i * .01, .5]));
    at(2300, () => t([0, 2, .3, .5], [1, 2, .7, .5]));
  }
}).listen(port, '127.0.0.1');
setTimeout(() => { if (stats.lag) { const l = stats.lag.sort((a, b) => a - b), q = f => l[Math.floor(f * (l.length - 1))].toFixed(1); stats.lag = `touch to picture ms: n=${l.length} p10 ${q(.1)} median ${q(.5)} p90 ${q(.9)} max ${q(1)}`; } if (stats.lastVideo) stats.lastVideo = `${Date.now() - stats.lastVideo} ms before the end`; stats.shapes = [...new Set(stats.shapes)]; console.log(JSON.stringify(stats, null, 1)); process.exit(0); }, +arg('seconds', 20) * 1000);
