'use strict';
// Handler for pcdrop:// links used by PC Drop notifications.
// It only ever opens things inside the PC Drop folder, so a web page that
// triggers pcdrop:// cannot use it to launch arbitrary files.
const fs = require('fs');
const path = require('path');
const os = require('os');
const { spawn } = require('child_process');

const cfg = JSON.parse(fs.readFileSync(path.join(__dirname, 'config.json'), 'utf8'));
const SAVE_DIR = path.resolve(cfg.saveDir || path.join(os.homedir(), 'Downloads', 'PC Drop'));

function explorer(arg) {
  spawn('explorer.exe', [arg], { detached: true, stdio: 'ignore', windowsVerbatimArguments: true }).unref();
}

let u;
try {
  u = new URL(process.argv[2] || '');
} catch {
  process.exit(1);
}

const action = u.hostname.toLowerCase(); // open | show | folder
const target = path.resolve(SAVE_DIR, u.searchParams.get('f') || '.');
const inside = target.startsWith(SAVE_DIR + path.sep);

if (action === 'folder' || !inside || !fs.existsSync(target)) {
  explorer(`"${SAVE_DIR}"`);
} else if (action === 'show') {
  explorer(`/select,"${target}"`);
} else {
  explorer(`"${target}"`);
}
