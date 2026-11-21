'use strict';
// PC Drop receiver: accepts files, links and text from paired iPhones.
// Pairing works like Bluetooth: the phone asks, the PC shows a code + Allow/Deny,
// and an approved phone gets its own token. Nothing about this PC is baked into the app.
// No dependencies. Config lives in config.json next to this file.
const http = require('http');
const fs = require('fs');
const path = require('path');
const os = require('os');
const crypto = require('crypto');
const { spawn, spawnSync } = require('child_process');
const { kindOf, openerFor, NEEDS_OWN_DECODER } = require('./openers');
const { pipeline, Transform } = require('stream');

const ROOT = __dirname;
const CONFIG_PATH = path.join(ROOT, 'config.json');
const cfg = JSON.parse(fs.readFileSync(CONFIG_PATH, 'utf8'));
const PORT = cfg.port || 8765;
const SAVE_DIR = path.resolve(cfg.saveDir || path.join(os.homedir(), 'Downloads', 'PC Drop'));
const NAME = cfg.name || os.hostname();
const ADMIN_TOKEN = String(cfg.token || ''); // local only: used by open.js to approve pairings
const LOG_FILE = path.join(ROOT, 'pcdrop.log');
const VERSION = '1.3.0';
const BATCH_TIMEOUT_MS = 60_000;
const PAIR_TTL_MS = 120_000;
const MAX_PENDING_PAIRS = 3;

if (ADMIN_TOKEN.length < 16) {
  console.error('config.json: falta el token');
  process.exit(1);
}
cfg.devices = Array.isArray(cfg.devices) ? cfg.devices : [];
if (!cfg.id) {
  cfg.id = crypto.randomBytes(8).toString('hex');
  saveConfig();
}
fs.mkdirSync(SAVE_DIR, { recursive: true });

function saveConfig() {
  const tmp = CONFIG_PATH + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify(cfg, null, 2));
  fs.renameSync(tmp, CONFIG_PATH);
}

function log(...parts) {
  const line = `[${new Date().toISOString()}] ${parts.join(' ')}\n`;
  try {
    if (fs.existsSync(LOG_FILE) && fs.statSync(LOG_FILE).size > 1_000_000) {
      fs.renameSync(LOG_FILE, LOG_FILE + '.old');
    }
    fs.appendFileSync(LOG_FILE, line);
  } catch {
    // Logging must never take the server down.
  }
  process.stdout.write(line);
}

function sendJSON(res, code, obj) {
  if (res.headersSent || res.destroyed) return;
  const body = JSON.stringify(obj);
  res.writeHead(code, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(body),
  });
  res.end(body);
}

function sameToken(given, expected) {
  const a = Buffer.from(given);
  const b = Buffer.from(String(expected));
  return a.length === b.length && crypto.timingSafeEqual(a, b);
}

function isLoopback(ip) {
  return ip === '127.0.0.1' || ip === '::1';
}

// The paired device (or the local admin) behind a request, or null.
function whoIs(req, remote) {
  const m = /^Bearer\s+(\S+)$/.exec(req.headers.authorization || '');
  if (!m) return null;
  if (isLoopback(remote) && sameToken(m[1], ADMIN_TOKEN)) return { name: 'este PC', admin: true };
  return cfg.devices.find((d) => sameToken(m[1], d.token)) || null;
}

function isTailscale(ip) {
  const [a, b] = ip.split('.').map(Number);
  return a === 100 && b >= 64 && b <= 127;
}

// Every address a paired phone may use: Tailscale first (works away from home), then LAN.
function addresses() {
  const tailscale = [];
  const lan = [];
  for (const list of Object.values(os.networkInterfaces())) {
    for (const a of list || []) {
      if ((a.family !== 'IPv4' && a.family !== 4) || a.internal || a.address.startsWith('169.254.')) continue;
      (isTailscale(a.address) ? tailscale : lan).push(a.address);
    }
  }
  return [...tailscale, ...lan];
}

function safeName(raw) {
  let n = String(raw || '');
  try { n = decodeURIComponent(n); } catch { /* keep it as it came */ }
  n = n.split(/[\\/]/).pop();
  n = n.replace(/[<>:"|?*\x00-\x1f]/g, '_').replace(/[. ]+$/, '').trim();
  if (!n || /^\.+$/.test(n)) n = 'archivo';
  if (/^(con|prn|aux|nul|com\d|lpt\d)(\.|$)/i.test(n)) n = '_' + n;
  if (n.length > 150) {
    const ext = path.extname(n).slice(0, 16);
    n = n.slice(0, 150 - ext.length) + ext;
  }
  return n;
}

// Claims "name", "name (1)", ... atomically so parallel uploads never overwrite each other.
function reservePath(name) {
  const ext = path.extname(name);
  const base = name.slice(0, name.length - ext.length);
  for (let i = 0; i < 10_000; i++) {
    const candidate = path.join(SAVE_DIR, i === 0 ? name : `${base} (${i})${ext}`);
    try {
      fs.closeSync(fs.openSync(candidate, 'wx'));
      return candidate;
    } catch (e) {
      if (e.code !== 'EEXIST') throw e;
    }
  }
  throw new Error('no hay nombre libre');
}

// ---------- Windows integration ----------

function toast(data) {
  if (cfg.noToasts) return log('toast (silenciado):', data.title, '|', data.body);
  const arg = Buffer.from(JSON.stringify(data), 'utf8').toString('base64');
  const ps = spawn('powershell.exe', [
    '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
    '-File', path.join(ROOT, 'toast.ps1'), arg,
  ], { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] });
  let err = '';
  ps.stderr.on('data', (d) => { err += d; });
  ps.on('error', (e) => log('toast: no se pudo lanzar', e.message));
  ps.on('close', (code) => { if (code !== 0) log('toast: error', code, err.trim()); });
}

// ---------- Overlay cards (notifier.exe, top-left, fade + blur away) ----------
// One long-lived notifier gets a JSON line per card. If it isn't running, or it answers
// "SKIP <id>" because a full-screen game/video is in front, we show a Windows toast instead.

const NOTIFIER = path.join(ROOT, 'notifier.exe');
const fallbacks = new Map();
let notifier = null;
let notifierStarts = 0;

function startNotifier() {
  if (cfg.overlay === false || !fs.existsSync(NOTIFIER)) return;
  const child = spawn(NOTIFIER, ['--theme', cfg.theme || 'dark'], { stdio: ['pipe', 'pipe', 'ignore'] });
  notifier = child;
  notifierStarts++;
  const startedAt = Date.now();
  let buffer = '';
  child.stdout.on('data', (d) => {
    buffer += d.toString('utf8');
    let nl;
    while ((nl = buffer.indexOf('\n')) >= 0) {
      const line = buffer.slice(0, nl).trim();
      buffer = buffer.slice(nl + 1);
      const closed = /^CLOSED (\S+)/.exec(line);
      if (closed && outbox.has(closed[1])) {
        dropBatch(outbox.get(closed[1]));
        log('envío al iPhone cancelado desde la tarjeta');
      }
      const m = /^SKIP (\S+)/.exec(line);
      if (m && fallbacks.has(m[1])) {
        log('aviso: pantalla completa delante, uso notificación de Windows');
        toast(fallbacks.get(m[1]));
      }
      if (m) fallbacks.delete(m[1]);
      if (line.startsWith('SEND ')) sendFromTray(line.slice(5));
      if (line.startsWith('CLIP ')) clipboardToPhone(line.slice(5));
      if (line === 'HOTKEY busy') log('aviso: otro programa ya usa Ctrl+Alt+C; queda solo el menú del icono');
    }
  });
  child.stdin.on('error', () => {});
  trayStatus(true);
  child.on('error', (e) => log('notifier: error', e.message));
  child.on('exit', (code) => {
    if (notifier === child) notifier = null;
    log('notifier: terminó', code);
    if (Date.now() - startedAt > 60_000) notifierStarts = 0; // only give up on a crash loop
    if (notifierStarts < 5) setTimeout(startNotifier, 2000);
  });
}

// Live updates (progress, a file of the batch finished). Dropped if the notifier isn't running.
function sendToNotifier(msg) {
  if (!notifier || notifier.exitCode !== null) return false;
  try {
    notifier.stdin.write(JSON.stringify(msg) + '\n');
    return true;
  } catch {
    return false;
  }
}

// The tray icon's menu: PC name, paired phones, Tailscale address. Re-sent when it changes.
let lastTrayStatus = '';
function trayStatus(force) {
  const msg = {
    op: 'status',
    name: NAME,
    version: VERSION,
    folder: SAVE_DIR,
    devices: cfg.devices.map((d) => d.name || 'iPhone'),
    tailscale: addresses().find(isTailscale) || null,
  };
  const json = JSON.stringify(msg);
  if (!force && json === lastTrayStatus) return;
  if (sendToNotifier(msg)) lastTrayStatus = json;
}
setInterval(trayStatus, 20_000).unref();

// "Enviar al iPhone…" in the tray menu: the notifier answers "SEND [paths]".
function sendFromTray(json) {
  let paths = [];
  try { paths = JSON.parse(json); } catch { /* ignore a garbled line */ }
  const r = queueForPhone(Array.isArray(paths) ? paths.map(String) : []);
  if (r.error) notify({ kind: 'file', title: 'No se envió al iPhone', subtitle: r.error }, { title: 'No se envió al iPhone', body: r.error });
}

// "Enviar portapapeles al iPhone" / Ctrl+Alt+C: the notifier read the clipboard for us.
function clipboardToPhone(json) {
  let c = {};
  try { c = JSON.parse(json) || {}; } catch { /* ignore a garbled line */ }
  let r;
  if (Array.isArray(c.files)) r = queueForPhone(c.files.map(String));
  else if (typeof c.image === 'string') r = queueForPhone([c.image], { temp: isClipFile(c.image) });
  else if (typeof c.text === 'string' && c.text.trim()) r = queueText(c.text);
  else r = { error: c.error || 'Copia texto, una imagen o archivos y vuelve a probar', title: 'El portapapeles está vacío' };
  if (!r.error) return;
  const title = r.title || 'No se envió al iPhone';
  notify({ kind: 'text', title, subtitle: r.error, source: 'para el iPhone' }, { title, body: r.error });
}

// Final card ("done" for a transfer, "show" for links/text/pairing), with a Windows toast as fallback.
function notify(card, fallbackToast) {
  if (cfg.noToasts) return log('aviso (silenciado):', card.title, '|', card.subtitle);
  const fb = crypto.randomBytes(4).toString('hex');
  fallbacks.set(fb, fallbackToast);
  setTimeout(() => fallbacks.delete(fb), 15_000);
  if (!sendToNotifier({ op: 'show', id: crypto.randomBytes(4).toString('hex'), ...card, fb })) {
    fallbacks.delete(fb);
    toast(fallbackToast);
  }
}

// ---------- Previews Windows can't make itself (HEIC, video frames) ----------
// Made in memory with FFmpeg and handed straight to the notifier: nothing is written to disk,
// only the untouched original stays in the PC Drop folder.

const FFMPEG = findFfmpeg();

function findFfmpeg() {
  if (cfg.ffmpeg && fs.existsSync(cfg.ffmpeg)) return cfg.ffmpeg;
  try {
    const out = spawnSync('where.exe', ['ffmpeg'], { encoding: 'utf8', windowsHide: true });
    const first = (out.stdout || '').split(/\r?\n/).find((l) => l.trim());
    return first ? first.trim() : null;
  } catch {
    return null;
  }
}

function previewOf(file) {
  const video = kindOf(file) === 'video';
  if (!FFMPEG || !(video || NEEDS_OWN_DECODER.has(path.extname(file).toLowerCase()))) return Promise.resolve(null);
  return new Promise((resolve) => {
    const args = ['-v', 'error', ...(video ? ['-ss', '0.3'] : []), '-i', file, '-frames:v', '1',
      '-vf', 'scale=720:720:force_original_aspect_ratio=decrease', '-f', 'image2pipe', '-c:v', 'mjpeg', '-q:v', '4', 'pipe:1'];
    const ff = spawn(FFMPEG, args, { windowsHide: true, stdio: ['ignore', 'pipe', 'ignore'] });
    const chunks = [];
    const timer = setTimeout(() => ff.kill(), 10_000);
    ff.stdout.on('data', (c) => chunks.push(c));
    ff.on('error', () => { clearTimeout(timer); resolve(null); });
    ff.on('close', (code) => {
      clearTimeout(timer);
      const jpg = Buffer.concat(chunks);
      resolve(code === 0 && jpg.length ? 'data:image/jpeg;base64,' + jpg.toString('base64') : null);
    });
  });
}

function openUrl(url) {
  spawn('rundll32.exe', ['url.dll,FileProtocolHandler', url], { detached: true, stdio: 'ignore' }).unref();
}

function setClipboard(text) {
  return new Promise((resolve, reject) => {
    const ps = spawn('powershell.exe', [
      '-NoProfile', '-NonInteractive', '-Command',
      '[Console]::InputEncoding = [Text.Encoding]::UTF8; Set-Clipboard -Value ([Console]::In.ReadToEnd())',
    ], { windowsHide: true, stdio: ['pipe', 'ignore', 'pipe'] });
    let err = '';
    ps.stderr.on('data', (d) => { err += d; });
    ps.on('error', reject);
    ps.on('close', (code) => (code === 0 ? resolve() : reject(new Error(err.trim() || `exit ${code}`))));
    ps.stdin.end(text, 'utf8');
  });
}

// ---------- Batches: one notification per share, not per file ----------

const batches = new Map();

function noteReceived(batchId, total, filePath, from) {
  const id = batchId || crypto.randomBytes(4).toString('hex');
  let b = batches.get(id);
  if (!b) {
    b = { files: [], total: Math.max(1, total), from, timer: null };
    batches.set(id, b);
  }
  b.files.push(filePath);
  clearTimeout(b.timer);
  if (b.files.length >= b.total) flush(id);
  else b.timer = setTimeout(() => flush(id), BATCH_TIMEOUT_MS);
}

function flush(id) {
  const b = batches.get(id);
  if (!b) return;
  batches.delete(id);
  clearTimeout(b.timer);
  const names = b.files.map((f) => path.basename(f));
  const kinds = b.files.map(kindOf);
  const images = b.files.filter((f) => kindOf(f) !== 'file').slice(0, 3);
  const base = { op: 'done', id, source: b.from, folder: SAVE_DIR, images };
  if (names.length === 1) {
    const f = encodeURIComponent(names[0]);
    const titles = { photo: 'Foto recibida', video: 'Vídeo recibido', file: 'Archivo recibido' };
    notify(
      { ...base, kind: kinds[0], title: titles[kinds[0]], subtitle: names[0], path: b.files[0], opener: openerFor(b.files[0]) },
      {
        title: `Recibido desde ${b.from}`,
        body: names[0],
        launch: `pcdrop://open?f=${f}`,
        actions: [
          { label: 'Abrir', uri: `pcdrop://open?f=${f}` },
          { label: 'Mostrar en carpeta', uri: `pcdrop://show?f=${f}` },
        ],
      },
    );
  } else {
    const n = names.length;
    const rest = n - 2;
    const shown = names.slice(0, 2).join(', ');
    const list = rest > 0 ? `${shown} y ${rest} más` : shown;
    let title = `${n} archivos recibidos`;
    let kind = 'files';
    if (kinds.every((k) => k === 'photo')) [title, kind] = [`${n} fotos recibidas`, 'photos'];
    else if (kinds.every((k) => k === 'video')) [title, kind] = [`${n} vídeos recibidos`, 'videos'];
    notify(
      { ...base, kind, title, subtitle: list, count: n },
      {
        title: `${n} archivos recibidos desde ${b.from}`,
        body: list,
        launch: 'pcdrop://folder',
        actions: [{ label: 'Abrir carpeta', uri: 'pcdrop://folder' }],
      },
    );
  }
}

// ---------- Pairing ----------

const pairs = new Map(); // id -> { code, device, ip, created, status, token }

function pairExpired(p) {
  return p.status === 'pending' && Date.now() - p.created > PAIR_TTL_MS;
}

function prunePairs() {
  for (const [id, p] of pairs) {
    if (Date.now() - p.created > PAIR_TTL_MS + 60_000) pairs.delete(id);
  }
}

function handlePairRequest(body, res, remote) {
  prunePairs();
  // A new request from the same phone replaces its previous one.
  for (const p of pairs.values()) {
    if (p.ip === remote && p.status === 'pending') p.status = 'expired';
  }
  const open = [...pairs.values()].filter((p) => p.status === 'pending' && !pairExpired(p));
  if (open.length >= MAX_PENDING_PAIRS) {
    return sendJSON(res, 429, { error: 'Demasiadas solicitudes, espera un momento' });
  }
  const device = String(body.device || 'iPhone').replace(/[^\p{L}\p{N} '’._-]/gu, '').trim().slice(0, 40) || 'iPhone';
  const id = crypto.randomBytes(16).toString('hex');
  const code = String(crypto.randomInt(1000, 10000));
  pairs.set(id, { code, device, ip: remote, created: Date.now(), status: 'pending', token: null });
  log('emparejamiento solicitado', device, 'desde', remote, 'código', code);
  toast({
    title: `${device} quiere enviarte archivos`,
    body: `Código ${code}. Permite solo si es el mismo que ves en el iPhone.`,
    scenario: 'reminder',
    actions: [
      { label: 'Permitir', uri: `pcdrop://pair?id=${id}&allow=1` },
      { label: 'Rechazar', uri: `pcdrop://pair?id=${id}&allow=0` },
    ],
  });
  sendJSON(res, 200, { id, code, expiresIn: PAIR_TTL_MS / 1000 });
}

function handlePairStatus(url, res, remote) {
  const p = pairs.get(url.searchParams.get('id') || '');
  if (!p || p.ip !== remote) return sendJSON(res, 200, { status: 'unknown' });
  if (pairExpired(p)) p.status = 'expired';
  if (p.status !== 'approved') return sendJSON(res, 200, { status: p.status });
  pairs.delete(url.searchParams.get('id')); // the token is handed out exactly once
  sendJSON(res, 200, { status: 'approved', token: p.token, pc: { id: cfg.id, name: NAME }, hosts: addresses() });
}

function handlePairDecide(body, res) {
  const p = pairs.get(String(body.id || ''));
  if (!p || p.status !== 'pending' || pairExpired(p)) {
    toast({ title: 'Solicitud caducada', body: 'Vuelve a tocar el PC en el iPhone para emparejar.' });
    return sendJSON(res, 404, { error: 'Solicitud caducada' });
  }
  if (body.allow) {
    p.token = crypto.randomBytes(32).toString('hex');
    p.status = 'approved';
    cfg.devices.push({
      id: crypto.randomBytes(4).toString('hex'),
      name: p.device,
      token: p.token,
      added: new Date().toISOString(),
      firstIp: p.ip,
    });
    saveConfig();
    trayStatus();
    log('emparejado', p.device, 'desde', p.ip);
    notify(
      { kind: 'device', title: `${p.device} emparejado`, subtitle: 'Ya puede enviarte archivos a este PC' },
      { title: `${p.device} emparejado`, body: 'Ya puede enviarte archivos a este PC.' },
    );
  } else {
    p.status = 'denied';
    log('emparejamiento rechazado', p.device, 'desde', p.ip);
  }
  sendJSON(res, 200, { ok: true });
}

// ---------- Transfers ----------

function handleUpload(req, res, remote, who) {
  const name = safeName(req.headers['x-filename']);
  const total = Math.max(1, parseInt(req.headers['x-total'], 10) || 1);
  const index = Math.min(total - 1, Math.max(0, parseInt(req.headers['x-index'], 10) || 0));
  const batch = String(req.headers['x-batch'] || crypto.randomBytes(4).toString('hex')).slice(0, 64);
  const length = parseInt(req.headers['content-length'], 10) || 0;
  const kind = kindOf(name);
  const tmp = path.join(SAVE_DIR, `.pcdrop-${crypto.randomBytes(6).toString('hex')}.part`);
  const started = Date.now();

  // Live progress for the card on screen (whole batch: finished files + this one).
  let received = 0;
  let lastReport = 0;
  const report = (force) => {
    const now = Date.now();
    if (!force && now - lastReport < 120) return;
    lastReport = now;
    const part = length ? Math.min(1, received / length) : 0;
    sendToNotifier({ op: 'progress', id: batch, kind, name, index, count: total, fraction: (index + part) / total, source: who.name });
  };
  const counter = new Transform({
    transform(chunk, _encoding, done) {
      received += chunk.length;
      report(false);
      done(null, chunk);
    },
  });
  if (!cfg.noToasts) report(true);

  pipeline(req, counter, fs.createWriteStream(tmp), (err) => {
    if (err) {
      fs.rm(tmp, { force: true }, () => {});
      log('subida interrumpida', name, err.message);
      sendJSON(res, 400, { error: 'Transferencia interrumpida' });
      uploadFailed(batch, name);
      return;
    }
    try {
      const dest = reservePath(name);
      fs.renameSync(tmp, dest);
      const size = fs.statSync(dest).size;
      const secs = ((Date.now() - started) / 1000).toFixed(1);
      log('recibido', path.basename(dest), `${(size / 1048576).toFixed(1)}MB`, `${secs}s`, 'de', who.name, remote);
      sendJSON(res, 200, { saved: path.basename(dest), size });
      previewOf(dest).then((thumb) => {
        sendToNotifier({ op: 'file', id: batch, kind, path: dest, thumb });
        noteReceived(batch, total, dest, who.name);
      });
    } catch (e) {
      fs.rm(tmp, { force: true }, () => {});
      log('no se pudo guardar', name, e.message);
      sendJSON(res, 500, { error: 'No se pudo guardar el archivo en el PC' });
      uploadFailed(batch, name);
    }
  });
}

// The phone stops a share at the first error: show what did arrive, or say it failed.
function uploadFailed(batchId, name) {
  const b = batches.get(batchId);
  if (b && b.files.length) return flush(batchId);
  sendToNotifier({ op: 'fail', id: batchId, title: 'Transferencia interrumpida', subtitle: name });
}

function readJSON(req, res, fn) {
  const chunks = [];
  let size = 0;
  req.on('data', (c) => {
    size += c.length;
    if (size > 2_000_000) {
      sendJSON(res, 413, { error: 'Demasiado grande' });
      req.destroy();
    } else {
      chunks.push(c);
    }
  });
  req.on('end', async () => {
    let body;
    try {
      body = JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}');
    } catch {
      return sendJSON(res, 400, { error: 'JSON inválido' });
    }
    try {
      await fn(body);
    } catch (e) {
      log('error', e.message);
      sendJSON(res, 500, { error: e.message });
    }
  });
}

function handleLink(body, res, who) {
  let u;
  try { u = new URL(String(body.url || '')); } catch { return sendJSON(res, 400, { error: 'Enlace inválido' }); }
  if (u.protocol !== 'http:' && u.protocol !== 'https:') {
    return sendJSON(res, 400, { error: 'Solo se pueden abrir enlaces web' });
  }
  openUrl(u.href);
  log('enlace de', who.name, u.href);
  const shortUrl = (u.host + u.pathname + u.search).replace(/^www\./, '').replace(/\/$/, '');
  notify(
    { kind: 'link', title: 'Enlace abierto', subtitle: shortUrl, source: who.name, url: u.href },
    { title: `Enlace abierto desde ${who.name}`, body: u.href, launch: u.href },
  );
  sendJSON(res, 200, { ok: true });
}

async function handleText(body, res, who) {
  const text = String(body.text || '');
  if (!text) return sendJSON(res, 400, { error: 'Texto vacío' });
  await setClipboard(text);
  log('texto de', who.name, `${text.length} caracteres`);
  const oneLine = text.replace(/\s+/g, ' ').trim();
  const preview = oneLine.length > 120 ? oneLine.slice(0, 117) + '…' : oneLine;
  notify(
    { kind: 'text', title: 'Texto copiado', subtitle: preview, source: who.name },
    { title: `Texto copiado desde ${who.name}`, body: preview },
  );
  sendJSON(res, 200, { ok: true });
}

// ---------- PC → iPhone (outbox) ----------
// Explorer's "Enviar a › iPhone (PC Drop)" runs send.js, which queues files here. iOS doesn't let
// an app receive in the background, so the PC Drop app collects them as soon as it is opened.

const OUTBOX_TTL_MS = 15 * 60_000;
const MAX_CLIP_TEXT = 1_000_000;
// id -> { id, created, started, items: [{ id, path, name, size, kind, temp? } | { id, name, size, kind: 'text'|'link', text }] }
const outbox = new Map();

// Pictures taken from the clipboard are written here by the notifier and deleted once sent.
const CLIP_DIR = path.join(os.tmpdir(), 'PCDrop');

function isClipFile(p) {
  return path.resolve(p).toLowerCase().startsWith(CLIP_DIR.toLowerCase() + path.sep);
}

function dropBatch(b) {
  outbox.delete(b.id);
  const temps = b.items.filter((i) => i.temp);
  // A little later: the final card may still be showing the picture.
  if (temps.length) setTimeout(() => temps.forEach((i) => fs.rm(i.path, { force: true }, () => {})), 30_000);
}

function snippet(text, max = 120) {
  const oneLine = String(text).replace(/\s+/g, ' ').trim();
  return oneLine.length > max ? oneLine.slice(0, max - 1) + '…' : oneLine;
}

const isLink = (text) => /^https?:\/\/\S+$/i.test(text.trim());

function outboxKind(b) {
  if (b.items.length === 1) return b.items[0].kind;
  if (b.items.every((i) => i.kind === 'photo')) return 'photos';
  if (b.items.every((i) => i.kind === 'video')) return 'videos';
  return 'files';
}

// Kind of a live (progress) card: decides whether it shows a picture area.
function outboxCardKind(b) {
  const k = outboxKind(b);
  return k === 'photos' ? 'photo' : k === 'videos' ? 'video' : k === 'files' ? 'file' : k;
}

function outboxCard(b, extra) {
  const n = b.items.length;
  const kind = outboxCardKind(b);
  sendToNotifier({
    op: 'progress', id: b.id, kind, count: n, index: 0, fraction: 0, source: 'para el iPhone',
    title: kind === 'text' ? 'Texto listo para tu iPhone' : kind === 'link' ? 'Enlace listo para tu iPhone'
      : n === 1 ? 'Listo para tu iPhone' : `${n} archivos listos para tu iPhone`,
    subtitle: 'Abre PC Drop en el iPhone para recibir',
    ...extra,
  });
}

function outboxAdd(body, res) {
  const r = queueForPhone(Array.isArray(body.paths) ? body.paths.map(String) : []);
  if (r.error) return sendJSON(res, 400, { error: r.error });
  sendJSON(res, 200, { ok: true, ...r });
}

// Queues local files for the iPhone (from "Enviar a", the Start menu, the tray menu, the clipboard).
function queueForPhone(paths, { temp = false } = {}) {
  const items = [];
  for (const p of paths) {
    try {
      const st = fs.statSync(p);
      if (st.isFile()) items.push({ id: crypto.randomBytes(6).toString('hex'), path: p, name: path.basename(p), size: st.size, kind: kindOf(p), temp });
    } catch {
      // vanished or unreadable: skip it
    }
  }
  if (!items.length) return { error: 'Nada que enviar (solo archivos, no carpetas)' };
  return enqueue(items);
}

// Copied text or a link: the app puts it in the iPhone's clipboard. Older app versions download
// it as a .txt file instead (that's what /outbox/file serves for it).
function queueText(text) {
  if (text.length > MAX_CLIP_TEXT) return { error: 'El texto copiado es demasiado largo (máx. 1 millón de caracteres)' };
  const link = isLink(text);
  return enqueue([{
    id: crypto.randomBytes(6).toString('hex'),
    name: link ? 'Enlace.txt' : 'Texto copiado.txt',
    size: Buffer.byteLength(text),
    kind: link ? 'link' : 'text',
    text: link ? text.trim() : text,
  }]);
}

function enqueue(items) {
  // Explorer may call us once per selected file: things queued within 2 s go together.
  let b = [...outbox.values()].find((x) => !x.started && Date.now() - x.created < 2000);
  if (!b) {
    b = { id: 'out-' + crypto.randomBytes(5).toString('hex'), created: Date.now(), started: false, items: [] };
    outbox.set(b.id, b);
  }
  b.items.push(...items);
  log('para el iPhone:', items.map((i) => (i.text != null ? `${i.kind === 'link' ? 'enlace' : 'texto'} (${i.text.length} caracteres)` : i.name)).join(', '));
  if (!b.pushTimer) b.pushTimer = setTimeout(() => pushForBatch(b), PUSH_DELAY_MS); // once the batch is complete
  outboxCard(b);
  for (const it of items) {
    if (!it.path || it.kind === 'file') continue;
    previewOf(it.path).then((thumb) => sendToNotifier({ op: 'file', id: b.id, kind: it.kind, path: it.path, thumb }));
  }
  return { batch: b.id, count: b.items.length };
}

function handleOutboxList(res) {
  lastOutboxPoll = Date.now();
  const b = [...outbox.values()].sort((x, y) => x.created - y.created)[0];
  if (!b) return sendJSON(res, 200, { batch: null, items: [] });
  sendJSON(res, 200, {
    batch: b.id,
    from: NAME,
    items: b.items.map(({ id, name, size, kind, text }) => ({ id, name, size, kind, text })),
  });
}

function handleOutboxFile(url, res) {
  const b = outbox.get(url.searchParams.get('batch') || '');
  const it = b && b.items.find((i) => i.id === url.searchParams.get('id'));
  if (!it) return sendJSON(res, 404, { error: 'Ya no está disponible' });
  if (it.text != null) {
    // Only older app versions ask for this: they keep the text as a .txt in Files.
    b.started = true;
    const body = Buffer.from(it.text, 'utf8');
    res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': body.length });
    return res.end(body);
  }
  let st;
  try { st = fs.statSync(it.path); } catch { return sendJSON(res, 404, { error: 'El archivo ya no existe en el PC' }); }
  b.started = true;
  const index = b.items.indexOf(it);
  const n = b.items.length;
  let sent = 0;
  let last = 0;
  const report = (force) => {
    const now = Date.now();
    if (!force && now - last < 120) return;
    last = now;
    const part = st.size ? Math.min(1, sent / st.size) : 1;
    const pct = `${Math.round(part * 100)} %`;
    outboxCard(b, {
      index, fraction: (index + part) / n, title: 'Enviando al iPhone…',
      subtitle: n > 1 ? `${index + 1} de ${n} · ${pct}` : `${it.name} · ${pct}`,
    });
  };
  const counter = new Transform({
    transform(chunk, _encoding, done) {
      sent += chunk.length;
      report(false);
      done(null, chunk);
    },
  });
  res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': st.size });
  report(true);
  pipeline(fs.createReadStream(it.path), counter, res, (err) => {
    if (err) log('envío al iPhone cortado', it.name, err.message);
  });
}

function handleOutboxAck(body, res) {
  const b = outbox.get(String(body.batch || ''));
  if (!b) return sendJSON(res, 200, { ok: true });
  dropBatch(b);
  const photos = Number(body.photos) || 0;
  const files = Number(body.files) || 0;
  const copied = Number(body.copied) || 0;
  const n = b.items.length;
  const texts = b.items.filter((i) => i.text != null);
  let title;
  let subtitle;
  if (texts.length === n && copied) {
    title = texts[0].kind === 'link' ? 'Enlace copiado en el iPhone' : 'Texto copiado en el iPhone';
    subtitle = snippet(texts[0].text);
  } else {
    const where = [];
    if (photos) where.push(photos === 1 ? '1 en Fotos' : `${photos} en Fotos`);
    if (files) where.push(files === 1 ? '1 en Archivos' : `${files} en Archivos`);
    if (copied) where.push('texto en el portapapeles');
    title = !photos && !files && !copied ? 'No se pudo guardar en el iPhone'
      : n === 1 ? 'Enviado al iPhone' : `${n} archivos enviados al iPhone`;
    subtitle = where.length ? `Guardado: ${where.join(' y ')}` : 'Vuelve a intentarlo';
  }
  log('enviado al iPhone', `${n} elemento(s)`, subtitle);
  const first = b.items[0];
  const real = first.path && !first.temp; // clipboard pictures are deleted: nothing to open later
  notify(
    {
      op: 'done', id: b.id, kind: outboxKind(b), title, subtitle, source: 'para el iPhone', count: n,
      images: b.items.filter((i) => i.kind === 'photo' || i.kind === 'video').slice(0, 3).map((i) => i.path),
      path: n === 1 && real ? first.path : undefined,
      folder: real ? path.dirname(first.path) : undefined,
    },
    { title, body: subtitle },
  );
  sendJSON(res, 200, { ok: true });
}

// ---------- Phone notifications (through Bark) ----------
// iOS only lets an app receive pushes with its developer's Apple keys, which a re-signed app
// doesn't have. Bark (free, open source, App Store) is the messenger: the app hands us the
// phone's Bark address, and tapping the notification opens pcdrop://, i.e. PC Drop itself.
// The text goes through Bark's server, so it never names the PC, its owner or the files.

const PUSH_DELAY_MS = 2500;
const PUSH_OPEN_URL = 'pcdrop://recibir';
let lastOutboxPoll = 0; // the app polls every 2 s while it is open: then no push is needed

function parseBark(raw) {
  let u;
  try { u = new URL(String(raw || '').trim()); } catch { return null; }
  if (u.protocol !== 'https:') return null;
  const key = u.pathname.split('/').filter(Boolean)[0];
  if (!key || !/^[A-Za-z0-9]{8,64}$/.test(key)) return null;
  return { server: u.origin, key };
}

async function barkPush(bark, title, body) {
  try {
    const res = await fetch(`${bark.server}/push`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json; charset=utf-8' },
      body: JSON.stringify({
        device_key: bark.key, title, body, url: PUSH_OPEN_URL, group: 'PC Drop',
        icon: cfg.pushIcon || undefined, isArchive: '0',
      }),
      signal: AbortSignal.timeout(10_000),
    });
    const answer = await res.json().catch(() => ({}));
    if (res.ok && answer.code === 200) return null;
    return answer.message || `HTTP ${res.status}`;
  } catch (e) {
    return e.message;
  }
}

function describeBatch(b) {
  const n = b.items.length;
  const k = outboxKind(b);
  if (k === 'text') return 'un texto';
  if (k === 'link') return 'un enlace';
  if (k === 'photo' || k === 'photos') return n === 1 ? '1 foto' : `${n} fotos`;
  if (k === 'video' || k === 'videos') return n === 1 ? '1 vídeo' : `${n} vídeos`;
  return n === 1 ? '1 archivo' : `${n} archivos`;
}

function pushForBatch(b) {
  if (!outbox.has(b.id) || b.started) return;
  if (Date.now() - lastOutboxPoll < 6000) return; // the app is open and will pick it up itself
  const targets = new Map();
  for (const d of cfg.devices) if (d.bark && d.bark.key) targets.set(d.bark.key, d.bark);
  if (!targets.size) return;
  const body = `Tu PC quiere enviarte ${describeBatch(b)}. Toca para recibir.`;
  for (const bark of targets.values()) {
    barkPush(bark, 'PC Drop', body).then((err) => log(err ? `aviso al iPhone falló: ${err}` : 'aviso enviado al iPhone'));
  }
}

async function handleNotifyRegister(body, res, who) {
  if (who.admin) return sendJSON(res, 403, { error: 'Solo desde el iPhone' });
  const bark = parseBark(body.url);
  if (!bark) return sendJSON(res, 400, { error: 'Eso no parece una dirección de Bark. Copia la que empieza por https://api.day.app/' });
  const err = await barkPush(bark, 'Avisos activados', 'PC Drop te avisará así cuando el PC te envíe algo.');
  if (err) return sendJSON(res, 502, { error: `Bark no aceptó la dirección (${err})` });
  who.bark = { ...bark, added: new Date().toISOString() };
  saveConfig();
  log('avisos activados para', who.name, 'vía', bark.server);
  sendJSON(res, 200, { ok: true });
}

function handleNotifyOff(res, who) {
  if (who.admin) return sendJSON(res, 403, { error: 'Solo desde el iPhone' });
  delete who.bark;
  saveConfig();
  log('avisos desactivados para', who.name);
  sendJSON(res, 200, { ok: true });
}

// Nobody opened the app in time: drop the batch and say so. Batches that started but never
// finished (the app was closed mid-way) go quietly after a few hours.
setInterval(() => {
  for (const b of outbox.values()) {
    const age = Date.now() - b.created;
    if (b.started) {
      if (age > 6 * 60 * 60_000) dropBatch(b);
      continue;
    }
    if (age < OUTBOX_TTL_MS) continue;
    dropBatch(b);
    sendToNotifier({ op: 'fail', id: b.id, title: 'No se envió al iPhone', subtitle: 'Abre PC Drop en el iPhone y vuelve a enviarlo' });
  }
}, 60_000).unref();

// ---------- Server ----------

const helloSeen = new Map(); // Tailscale address -> last time it said hello

const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://pcdrop');
  const remote = (req.socket.remoteAddress || '').replace(/^::ffff:/, '');
  const who = whoIs(req, remote);
  try {
    // Public: lets a phone find this PC and ask to pair. Reveals only the PC's display name.
    if (req.method === 'GET' && url.pathname === '/hello') {
      // Note phones arriving over Tailscale (once a minute each), to check remote access works.
      if (isTailscale(remote) && Date.now() - (helloSeen.get(remote) || 0) > 60_000) {
        helloSeen.set(remote, Date.now());
        log('hola por Tailscale desde', remote, who ? `(${who.name}, emparejado)` : '(sin emparejar)');
      }
      const info = { app: 'pcdrop', id: cfg.id, name: NAME, version: VERSION, paired: Boolean(who) };
      if (who) info.hosts = addresses();
      if (who && !who.admin) info.notify = Boolean(who.bark);
      return sendJSON(res, 200, info);
    }
    if (req.method === 'POST' && url.pathname === '/pair/request') {
      return readJSON(req, res, (body) => handlePairRequest(body, res, remote));
    }
    if (req.method === 'GET' && url.pathname === '/pair/status') return handlePairStatus(url, res, remote);

    if (!who) {
      log('rechazado', remote, req.method, url.pathname);
      return sendJSON(res, 401, { error: 'Este iPhone no está emparejado con el PC' });
    }
    if (req.method === 'GET' && url.pathname === '/pair/pending') {
      // Local only: lets the owner approve a phone remotely (e.g. over RDP or from a script).
      if (!who.admin) return sendJSON(res, 403, { error: 'Solo desde el propio PC' });
      const list = [...pairs.entries()]
        .filter(([, p]) => p.status === 'pending' && !pairExpired(p))
        .map(([id, p]) => ({ id, code: p.code, device: p.device, ip: p.ip, ageSeconds: Math.round((Date.now() - p.created) / 1000) }));
      return sendJSON(res, 200, { pending: list });
    }
    if (req.method === 'POST' && url.pathname === '/pair/decide') {
      if (!who.admin) return sendJSON(res, 403, { error: 'Solo desde el propio PC' });
      return readJSON(req, res, (body) => handlePairDecide(body, res));
    }
    if (req.method === 'POST' && url.pathname === '/outbox/add') {
      if (!who.admin) return sendJSON(res, 403, { error: 'Solo desde el propio PC' });
      return readJSON(req, res, (body) => outboxAdd(body, res));
    }
    if (req.method === 'POST' && url.pathname === '/notify/register') return readJSON(req, res, (body) => handleNotifyRegister(body, res, who));
    if (req.method === 'POST' && url.pathname === '/notify/off') return handleNotifyOff(res, who);
    if (req.method === 'GET' && url.pathname === '/outbox') return handleOutboxList(res);
    if (req.method === 'GET' && url.pathname === '/outbox/file') return handleOutboxFile(url, res);
    if (req.method === 'POST' && url.pathname === '/outbox/ack') return readJSON(req, res, (body) => handleOutboxAck(body, res));
    if (req.method === 'POST' && url.pathname === '/upload') return handleUpload(req, res, remote, who);
    if (req.method === 'POST' && url.pathname === '/link') return readJSON(req, res, (body) => handleLink(body, res, who));
    if (req.method === 'POST' && url.pathname === '/text') return readJSON(req, res, (body) => handleText(body, res, who));
    sendJSON(res, 404, { error: 'No encontrado' });
  } catch (e) {
    log('error', e.stack || e.message);
    sendJSON(res, 500, { error: e.message });
  }
});

// Big videos over a slow link can take a while: no overall request deadline.
server.requestTimeout = 0;
server.headersTimeout = 60_000;

server.on('error', (e) => {
  log('servidor: error', e.message);
  process.exit(1); // the scheduled task restarts us
});

process.on('uncaughtException', (e) => log('excepción', e.stack || e.message));
process.on('unhandledRejection', (e) => log('promesa rechazada', (e && e.stack) || e));

// Leftovers from transfers cut off by a crash or reboot.
for (const f of fs.readdirSync(SAVE_DIR)) {
  if (/^\.pcdrop-[0-9a-f]+\.part$/.test(f)) fs.rmSync(path.join(SAVE_DIR, f), { force: true });
}
// Clipboard pictures of a previous run (the outbox doesn't survive a restart).
fs.rmSync(CLIP_DIR, { recursive: true, force: true });

startNotifier();

server.listen(PORT, cfg.host || '0.0.0.0', () => {
  log(`PC Drop ${VERSION} escuchando en :${PORT} como "${NAME}" (${cfg.devices.length} iPhone emparejados), guardando en ${SAVE_DIR}`);
});
