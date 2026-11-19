'use strict';
// Handler for pcdrop:// links used by PC Drop notifications.
//   pcdrop://open?f=NAME   open a received file
//   pcdrop://show?f=NAME   show it in Explorer
//   pcdrop://folder        open the PC Drop folder
//   pcdrop://pair?id=ID&allow=1|0   answer a pairing request
// Files are only ever opened inside the PC Drop folder, so a web page that
// triggers pcdrop:// cannot use it to launch arbitrary files, and pairing ids
// are random 128-bit values only the requesting phone and this PC know.
const fs = require('fs');
const path = require('path');
const os = require('os');
const { spawn } = require('child_process');
const { openerFor } = require('./openers');

const cfg = JSON.parse(fs.readFileSync(path.join(__dirname, 'config.json'), 'utf8'));
const SAVE_DIR = path.resolve(cfg.saveDir || path.join(os.homedir(), 'Downloads', 'PC Drop'));

function explorer(arg) {
  spawn('explorer.exe', [arg], { detached: true, stdio: 'ignore', windowsVerbatimArguments: true }).unref();
}

function answerPairing(id, allow) {
  return fetch(`http://127.0.0.1:${cfg.port || 8765}/pair/decide`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${cfg.token}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ id, allow }),
  }).catch(() => {});
}

let u;
try {
  u = new URL(process.argv[2] || '');
} catch {
  process.exit(1);
}

const action = u.hostname.toLowerCase();

if (action === 'pair') {
  answerPairing(u.searchParams.get('id') || '', u.searchParams.get('allow') === '1');
} else {
  const target = path.resolve(SAVE_DIR, u.searchParams.get('f') || '.');
  const inside = target.startsWith(SAVE_DIR + path.sep);
  if (action === 'folder' || !inside || !fs.existsSync(target)) {
    explorer(`"${SAVE_DIR}"`);
  } else if (action === 'show') {
    explorer(`/select,"${target}"`);
  } else if (openerFor(target)) {
    spawn(openerFor(target), [target], { detached: true, stdio: 'ignore' }).unref();
  } else {
    explorer(`"${target}"`);
  }
}
