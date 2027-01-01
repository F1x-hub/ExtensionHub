// Puts the mockup into one file, docs/design/mockup.html, and rewrites the
// table of texts in docs/design/README.md from the texts of the hub.
//
//   node docs/design/mockup/bundle.mjs
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const read = name => readFileSync(join(here, name), 'utf8');

const page = read('index.html')
  .replace(/<link rel="stylesheet" href="([\w.]+)">/g, (_, name) => `<style>\n${read(name)}</style>`)
  .replace(/<script src="([\w.]+)"><\/script>/g, (_, name) => `<script>\n${read(name)}</script>`)
  .replace('<head>', '<head>\n  <!-- Made by mockup/bundle.mjs. Change the files in mockup/, not this one. -->');
writeFileSync(join(here, '..', 'mockup.html'), page);

const scope = {};
new Function('window', read('../../../src/Hub/Hub/texts.js'))(scope);
const cell = text => text.replaceAll('|', '\\|');
const rows = Object.entries(scope.HUB_TEXTS).map(([key, [ru, en]]) => `| \`${key}\` | ${cell(ru)} | ${cell(en)} |`);
const readme = join(here, '..', 'README.md');
const text = readFileSync(readme, 'utf8');
const [start, end] = ['<!-- texts:start -->', '<!-- texts:end -->'];
if (!text.includes(start) || !text.includes(end)) throw new Error('README.md has no place for the texts');
writeFileSync(readme, text.slice(0, text.indexOf(start) + start.length)
  + `\n| Key | Russian | English |\n| --- | --- | --- |\n${rows.join('\n')}\n` + text.slice(text.indexOf(end)));
console.log(`mockup.html: ${Math.round(page.length / 1024)} KB, texts: ${rows.length}`);
