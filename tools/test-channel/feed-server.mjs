// The place a test hub reads its feeds and downloads from. A test hub asks
// https://host/path as http://127.0.0.1:47613/host/path; this server answers
// with the file <feeds>/host/path. Loopback only, read only.
//
//   node tools/test-channel/feed-server.mjs [--feeds <folder>]
//
// publish.mjs puts the files there.

import { createReadStream, existsSync, statSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { FEED_PORT, defaultFeeds, isInside } from './lib.mjs';

export function startFeedServer({ feeds = defaultFeeds, port = FEED_PORT, log = () => {} } = {}) {
  const server = createServer((request, response) => {
    const answer = (status, text) => {
      log(`${status} ${request.method} ${request.url}`);
      response.writeHead(status, { 'Content-Type': 'text/plain; charset=utf-8', 'Cache-Control': 'no-store' });
      response.end(text);
    };
    if (request.method !== 'GET' && request.method !== 'HEAD') return answer(405, 'GET only');
    let parts;
    try {
      parts = decodeURIComponent(new URL(request.url, 'http://127.0.0.1').pathname).split('/').filter((part) => part !== '');
    } catch {
      return answer(400, 'bad address');
    }
    if (parts.length === 0 || parts.some((part) => part === '.' || part === '..' || /[\\:*?"<>|\0]/.test(part))) return answer(400, 'bad address');
    const file = join(feeds, ...parts);
    if (!isInside(feeds, file) || !existsSync(file) || !statSync(file).isFile()) return answer(404, 'not published');
    log(`200 ${request.method} ${request.url}`);
    response.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': statSync(file).size, 'Cache-Control': 'no-store' });
    if (request.method === 'HEAD') return response.end();
    return createReadStream(file).pipe(response);
  });
  return new Promise((resolve, reject) => {
    server.once('error', (error) => reject(error.code === 'EADDRINUSE'
      ? new Error(`Port ${port} is taken: another feed server is probably running.`) : error));
    // 127.0.0.1 only: nothing outside this machine can read the test feeds.
    server.listen(port, '127.0.0.1', () => resolve({
      port: server.address().port,
      close: () => new Promise((done) => { server.closeAllConnections(); server.close(() => done()); }),
    }));
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const args = process.argv.slice(2);
  if (args.length !== 0 && !(args.length === 2 && args[0] === '--feeds')) throw new Error('Usage: node tools/test-channel/feed-server.mjs [--feeds <folder>]');
  const feeds = args.length === 2 ? args[1] : defaultFeeds;
  await startFeedServer({ feeds, log: (line) => console.log(line) });
  console.log(`Test feeds from ${feeds} at http://127.0.0.1:${FEED_PORT}/ (Ctrl+C stops).`);
}
