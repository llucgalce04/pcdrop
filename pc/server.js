'use strict';
// PC Drop receiver: accepts files, links and text from the PC Drop iPhone app.
// No dependencies. Config lives in config.json next to this file.
const http = require('http');
const fs = require('fs');
const path = require('path');
const os = require('os');
const crypto = require('crypto');
const { spawn } = require('child_process');
const { pipeline } = require('stream');

const ROOT = __dirname;
const cfg = JSON.parse(fs.readFileSync(path.join(ROOT, 'config.json'), 'utf8'));
const PORT = cfg.port || 8765;
const SAVE_DIR = path.resolve(cfg.saveDir || path.join(os.homedir(), 'Downloads', 'PC Drop'));
const NAME = cfg.name || os.hostname();
const TOKEN = Buffer.from(String(cfg.token || ''));
const LOG_FILE = path.join(ROOT, 'pcdrop.log');
const VERSION = '1.0.0';
const BATCH_TIMEOUT_MS = 60_000;

if (TOKEN.length < 16) {
  console.error('config.json: falta el token');
  process.exit(1);
}
fs.mkdirSync(SAVE_DIR, { recursive: true });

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

function authorized(req) {
  const m = /^Bearer\s+(.+)$/.exec(req.headers.authorization || '');
  if (!m) return false;
  const given = Buffer.from(m[1].trim());
  return given.length === TOKEN.length && crypto.timingSafeEqual(given, TOKEN);
}

function isTailscale(ip) {
  const [a, b] = ip.split('.').map(Number);
  return a === 100 && b >= 64 && b <= 127;
}

// LAN addresses the phone can cache, so it still finds us when Tailscale is off.
function lanAddresses() {
  const out = [];
  for (const list of Object.values(os.networkInterfaces())) {
    for (const a of list || []) {
      if ((a.family !== 'IPv4' && a.family !== 4) || a.internal) continue;
      if (a.address.startsWith('169.254.') || isTailscale(a.address)) continue;
      out.push(a.address);
    }
  }
  return out;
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

function noteReceived(batchId, total, filePath) {
  const id = batchId || crypto.randomBytes(4).toString('hex');
  let b = batches.get(id);
  if (!b) {
    b = { files: [], total: Math.max(1, total), timer: null };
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
  if (names.length === 1) {
    const f = encodeURIComponent(names[0]);
    toast({
      title: 'Recibido desde el iPhone',
      body: names[0],
      launch: `pcdrop://open?f=${f}`,
      actions: [
        { label: 'Abrir', uri: `pcdrop://open?f=${f}` },
        { label: 'Mostrar en carpeta', uri: `pcdrop://show?f=${f}` },
      ],
    });
  } else {
    const rest = names.length - 2;
    const shown = names.slice(0, 2).join(', ');
    toast({
      title: `${names.length} archivos recibidos`,
      body: rest > 0 ? `${shown} y ${rest} más` : shown,
      launch: 'pcdrop://folder',
      actions: [{ label: 'Abrir carpeta', uri: 'pcdrop://folder' }],
    });
  }
}

// ---------- Handlers ----------

function handleUpload(req, res, remote) {
  const name = safeName(req.headers['x-filename']);
  const total = parseInt(req.headers['x-total'], 10) || 1;
  const batch = String(req.headers['x-batch'] || '').slice(0, 64);
  const tmp = path.join(SAVE_DIR, `.pcdrop-${crypto.randomBytes(6).toString('hex')}.part`);
  const started = Date.now();

  pipeline(req, fs.createWriteStream(tmp), (err) => {
    if (err) {
      fs.rm(tmp, { force: true }, () => {});
      log('subida interrumpida', name, err.message);
      sendJSON(res, 400, { error: 'Transferencia interrumpida' });
      return;
    }
    try {
      const dest = reservePath(name);
      fs.renameSync(tmp, dest);
      const size = fs.statSync(dest).size;
      const secs = ((Date.now() - started) / 1000).toFixed(1);
      log('recibido', path.basename(dest), `${(size / 1048576).toFixed(1)}MB`, `${secs}s`, 'desde', remote);
      sendJSON(res, 200, { saved: path.basename(dest), size });
      noteReceived(batch, total, dest);
    } catch (e) {
      fs.rm(tmp, { force: true }, () => {});
      log('no se pudo guardar', name, e.message);
      sendJSON(res, 500, { error: 'No se pudo guardar el archivo en el PC' });
    }
  });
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
      body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    } catch {
      return sendJSON(res, 400, { error: 'JSON inválido' });
    }
    try {
      await fn(body, res);
    } catch (e) {
      log('error', e.message);
      sendJSON(res, 500, { error: e.message });
    }
  });
}

function handleLink(body, res) {
  let u;
  try { u = new URL(String(body.url || '')); } catch { return sendJSON(res, 400, { error: 'Enlace inválido' }); }
  if (u.protocol !== 'http:' && u.protocol !== 'https:') {
    return sendJSON(res, 400, { error: 'Solo se pueden abrir enlaces web' });
  }
  openUrl(u.href);
  log('enlace', u.href);
  toast({ title: 'Enlace abierto desde el iPhone', body: u.href, launch: u.href });
  sendJSON(res, 200, { ok: true });
}

async function handleText(body, res) {
  const text = String(body.text || '');
  if (!text) return sendJSON(res, 400, { error: 'Texto vacío' });
  await setClipboard(text);
  log('texto', `${text.length} caracteres`);
  const preview = text.length > 120 ? text.slice(0, 117) + '…' : text;
  toast({ title: 'Texto copiado al portapapeles', body: preview });
  sendJSON(res, 200, { ok: true });
}

// ---------- Server ----------

const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://pcdrop');
  const remote = (req.socket.remoteAddress || '').replace(/^::ffff:/, '');
  if (!authorized(req)) {
    log('rechazado', remote, req.method, url.pathname);
    sendJSON(res, 401, { error: 'Código incorrecto' });
    return;
  }
  try {
    if (req.method === 'GET' && url.pathname === '/hello') {
      return sendJSON(res, 200, { name: NAME, lan: lanAddresses(), version: VERSION });
    }
    if (req.method === 'POST' && url.pathname === '/upload') return handleUpload(req, res, remote);
    if (req.method === 'POST' && url.pathname === '/link') return readJSON(req, res, handleLink);
    if (req.method === 'POST' && url.pathname === '/text') return readJSON(req, res, handleText);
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

// Leftovers from transfers cut off by a crash or reboot.
for (const f of fs.readdirSync(SAVE_DIR)) {
  if (/^\.pcdrop-[0-9a-f]+\.part$/.test(f)) fs.rmSync(path.join(SAVE_DIR, f), { force: true });
}

server.listen(PORT, cfg.host || '0.0.0.0', () => {
  log(`PC Drop ${VERSION} escuchando en :${PORT} como "${NAME}", guardando en ${SAVE_DIR}`);
});
