'use strict';
// Which app opens what. Windows can't decode HEIC/HEVC here (no paid HEVC codec), so
// HEIC/HEIF photos go to ImageGlass (own decoder) and videos to VLC. Everything else
// opens with the normal Windows default.
const fs = require('fs');
const os = require('os');
const path = require('path');

const PHOTO_EXT = new Set(['.jpg', '.jpeg', '.png', '.gif', '.bmp', '.heic', '.heif', '.webp', '.tif', '.tiff', '.dng']);
const VIDEO_EXT = new Set(['.mov', '.mp4', '.m4v', '.avi', '.mkv', '.hevc', '.3gp']);
const NEEDS_OWN_DECODER = new Set(['.heic', '.heif']);

const IMAGE_VIEWERS = [
  path.join(os.homedir(), 'AppData', 'Local', 'Microsoft', 'WindowsApps', 'ImageGlass.exe'),
  'C:\\Program Files\\ImageGlass\\ImageGlass.exe',
];
const VIDEO_PLAYERS = [
  'C:\\Program Files\\VideoLAN\\VLC\\vlc.exe',
  'C:\\Program Files (x86)\\VideoLAN\\VLC\\vlc.exe',
];

function firstExisting(list) {
  return list.find((p) => {
    try { return fs.existsSync(p); } catch { return false; }
  }) || null;
}

function kindOf(file) {
  const ext = path.extname(file).toLowerCase();
  if (PHOTO_EXT.has(ext)) return 'photo';
  if (VIDEO_EXT.has(ext)) return 'video';
  return 'file';
}

/** Executable that should open this file, or null for the Windows default. */
function openerFor(file) {
  const ext = path.extname(file).toLowerCase();
  if (NEEDS_OWN_DECODER.has(ext)) return firstExisting(IMAGE_VIEWERS);
  if (VIDEO_EXT.has(ext)) return firstExisting(VIDEO_PLAYERS);
  return null;
}

module.exports = { kindOf, openerFor, PHOTO_EXT, VIDEO_EXT, NEEDS_OWN_DECODER };
