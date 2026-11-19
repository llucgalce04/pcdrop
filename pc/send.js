'use strict';
// "Enviar a › iPhone (PC Drop)": queues the selected files for the iPhone.
// Usage: node send.js <file> [file...]   (Explorer passes the selection as arguments)
const path = require('path');
const cfg = require(path.join(__dirname, 'config.json'));

const paths = process.argv.slice(2).map((p) => path.resolve(p));
if (!paths.length) process.exit(0);

fetch(`http://127.0.0.1:${cfg.port || 8765}/outbox/add`, {
  method: 'POST',
  headers: { Authorization: `Bearer ${cfg.token}`, 'Content-Type': 'application/json' },
  body: JSON.stringify({ paths }),
}).catch(() => process.exit(1));
