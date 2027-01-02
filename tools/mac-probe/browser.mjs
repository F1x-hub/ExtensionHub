// Drives a Chromium browser over --remote-debugging-pipe: loads an unpacked
// extension into a throwaway profile and calls a native host from its page.

import { spawn } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

export class Browser {
  #child;
  #next = 0;
  #waiting = new Map();
  #buffer = '';

  constructor(executable, profile, extra = []) {
    mkdirSync(profile, { recursive: true });
    this.profile = profile;
    this.#child = spawn(executable, [
      `--user-data-dir=${profile}`, '--remote-debugging-pipe', '--enable-unsafe-extension-debugging',
      '--no-first-run', '--no-default-browser-check', '--use-mock-keychain', ...extra, 'about:blank'
    ], { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });
    this.exited = new Promise(resolve => {
      this.#child.once('exit', code => resolve(code));
      this.#child.once('error', error => resolve(error.message));
    });
    this.exited.then(code => {
      for (const { reject } of this.#waiting.values()) reject(new Error(`the browser ended: ${code}`));
      this.#waiting.clear();
    });
    this.#child.stdio[3].on('error', () => {});
    this.#child.stdio[4].on('error', () => {});
    this.#child.stdio[4].setEncoding('utf8').on('data', text => this.#read(text));
  }

  get pid() { return this.#child.pid; }

  #read(text) {
    this.#buffer += text;
    for (let end; (end = this.#buffer.indexOf('\0')) >= 0;) {
      const message = JSON.parse(this.#buffer.slice(0, end));
      this.#buffer = this.#buffer.slice(end + 1);
      const waiting = this.#waiting.get(message.id);
      if (!waiting) continue;
      this.#waiting.delete(message.id);
      if (message.error) waiting.reject(new Error(message.error.message));
      else waiting.resolve(message.result);
    }
  }

  send(method, params = {}, sessionId = undefined, timeout = 60_000) {
    const id = ++this.#next;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#waiting.delete(id);
        reject(new Error(`${method}: no answer in ${timeout / 1000} s`));
      }, timeout);
      const done = settle => value => { clearTimeout(timer); settle(value); };
      this.#waiting.set(id, { resolve: done(resolve), reject: done(reject) });
      this.#child.stdio[3].write(JSON.stringify({ id, method, params, sessionId }) + '\0');
    });
  }

  /** Loads the extension and opens its page; returns the extension id. */
  async load(folder) {
    const { id } = await this.send('Extensions.loadUnpacked', { path: folder });
    const { targetId } = await this.send('Target.createTarget', { url: `chrome-extension://${id}/page.html` });
    ({ sessionId: this.session } = await this.send('Target.attachToTarget', { targetId, flatten: true }));
    for (let attempt = 0; attempt < 50; attempt++) {
      if (await this.evaluate('typeof chrome?.runtime?.sendNativeMessage === "function"', 5_000).catch(() => false)) return id;
      await new Promise(resolve => setTimeout(resolve, 200));
    }
    throw new Error('the extension page has no chrome.runtime.sendNativeMessage');
  }

  async evaluate(expression, timeout) {
    const answer = await this.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, this.session, timeout);
    if (answer.exceptionDetails) throw new Error(answer.exceptionDetails.exception?.description ?? answer.exceptionDetails.text);
    return answer.result.value;
  }

  /** One sendNativeMessage call: { ms, answer } or { ms, error } with the text an extension sees. */
  call(host, message, timeout = 60_000) {
    return this.evaluate(`(async () => {
      const started = performance.now();
      const ms = () => Math.round(performance.now() - started);
      try { const answer = await chrome.runtime.sendNativeMessage(${JSON.stringify(host)}, ${JSON.stringify(message)}); return { ms: ms(), answer }; }
      catch (error) { return { ms: ms(), error: String(error.message) }; }
    })()`, timeout);
  }

  /** Where this profile looks for the manifests of native hosts on macOS. */
  get hostFolder() { return join(this.profile, 'NativeMessagingHosts'); }

  async close() {
    this.send('Browser.close').catch(() => {});
    await Promise.race([this.exited, new Promise(resolve => setTimeout(resolve, 10_000))]);
    this.#child.kill('SIGKILL');
  }
}
