// Draws icon.svg of the Mac hub in every size macOS asks for and writes icon.icns
// beside it. Run by hand when the drawing changes; the result is in git, because
// macOS has no tool of its own that reads SVG.
//
//   node tools/release/make-icon.mjs --chrome <path of Chrome>

import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { need, readArguments } from './lib.mjs';

const chrome = need(readArguments(process.argv.slice(2), ['chrome']), 'chrome');
const folder = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', 'src', 'Hub', 'Platform', 'Mac');
// Types of entries that hold a PNG, with its size: each place has one picture
// for an ordinary screen and one for two pixels a point.
const ENTRIES = Object.entries({ icp4: 16, icp5: 32, ic07: 128, ic08: 256, ic09: 512, ic10: 1024, ic11: 32, ic12: 64, ic13: 256, ic14: 512 });

const svg = Buffer.from(readFileSync(join(folder, 'icon.svg'))).toString('base64');
const work = mkdtempSync(join(tmpdir(), 'hub-icon-'));
writeFileSync(join(work, 'draw.html'), `<body><script>
const image = new Image();
image.onload = () => {
  const drawn = {};
  for (const size of ${JSON.stringify([...new Set(ENTRIES.map(([, size]) => size))])}) {
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = size;
    canvas.getContext('2d').drawImage(image, 0, 0, size, size);
    drawn[size] = canvas.toDataURL('image/png').split(',')[1];
  }
  document.body.textContent = 'DRAWN' + JSON.stringify(drawn) + 'END';
};
image.src = 'data:image/svg+xml;base64,${svg}';
</script>`);
const page = execFileSync(chrome, ['--headless=new', '--disable-gpu', `--user-data-dir=${join(work, 'profile')}`, '--virtual-time-budget=5000', '--dump-dom',
  pathToFileURL(join(work, 'draw.html')).href], { encoding: 'utf8', maxBuffer: 1 << 26, windowsHide: true });
const drawn = JSON.parse(/DRAWN(\{.*\})END/.exec(page)[1]);

const head = (type, length) => { const bytes = Buffer.alloc(8); bytes.write(type, 'latin1'); bytes.writeUInt32BE(length + 8, 4); return bytes; };
const parts = ENTRIES.flatMap(([type, size]) => { const png = Buffer.from(drawn[size], 'base64'); return [head(type, png.length), png]; });
const body = Buffer.concat(parts);
writeFileSync(join(folder, 'icon.icns'), Buffer.concat([head('icns', body.length), body]));
console.log(`icon.icns: ${ENTRIES.length} pictures, ${body.length + 8} bytes. Drawn in ${work}.`);
