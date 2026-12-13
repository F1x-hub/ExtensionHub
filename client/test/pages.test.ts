// The helpers that use the real `chrome` object, run against an extension made
// of plain objects: one service worker and any number of pages that send
// runtime messages to each other the way Chrome delivers them.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createHubClient, pageBusyReasons, readHubState, reportBusyReasons, sendHubCommand, watchHubState, HUB_STATE_KEY,
} from '../src/index';
import type { ChromeLike } from '../src/platform';
import type { HubCommandResult, HubState } from '../src/types';

const ID = 'abcdefghijklmnopabcdefghijklmnop';
const ORIGIN = `chrome-extension://${ID}`;
type MessageListener = (message: unknown, sender: { id?: string; url?: string; origin?: string }, respond: (value: unknown) => void) => unknown;

interface Context {
  kind: string;
  sender: { id?: string; url?: string; origin?: string };
  messages: MessageListener[];
  storage: Array<(changes: Record<string, { newValue?: unknown }>, area: string) => void>;
  api: ChromeLike;
}

class Extension {
  readonly contexts: Context[] = [];
  readonly stored = new Map<string, unknown>();
  readonly alarms = new Map<string, { name: string; scheduledTime: number; periodInMinutes?: number }>();
  nativeCalls = 0;
  hasGetContexts = true;

  open(kind: string, url: string, origin = ORIGIN): Context {
    const context: Context = { kind, sender: { id: ID, url, origin }, messages: [], storage: [], api: undefined as unknown as ChromeLike };
    const event = <T extends unknown[]>(list: Array<(...args: T) => unknown>) => ({
      addListener: (listener: (...args: T) => unknown) => { list.push(listener); },
      removeListener: (listener: (...args: T) => unknown) => { const at = list.indexOf(listener); if (at >= 0) list.splice(at, 1); },
    });
    const nothing = { addListener: () => undefined, removeListener: () => undefined };
    context.api = {
      runtime: {
        id: ID,
        getURL: (path) => `${ORIGIN}/${path}`,
        getManifest: () => ({ version: '0.2.0' }),
        reload: () => undefined,
        sendNativeMessage: async () => { this.nativeCalls += 1; throw new Error('Specified native messaging host not found.'); },
        sendMessage: (message) => this.deliver(context, message),
        onMessage: event(context.messages),
        onStartup: nothing,
        onInstalled: nothing,
      },
      storage: {
        local: {
          get: async (keys) => Object.fromEntries(keys.filter((key) => this.stored.has(key)).map((key) => [key, structuredClone(this.stored.get(key))])),
          set: async (items) => {
            const changes: Record<string, { newValue?: unknown }> = {};
            for (const [key, value] of Object.entries(items)) {
              this.stored.set(key, structuredClone(value));
              changes[key] = { newValue: structuredClone(value) };
            }
            for (const other of this.contexts) for (const listener of [...other.storage]) listener(changes, 'local');
          },
        },
        onChanged: event(context.storage),
      },
      alarms: {
        get: async (name) => this.alarms.get(name),
        create: async (name, info) => { this.alarms.set(name, { name, scheduledTime: info.when ?? 0, ...(info.periodInMinutes ? { periodInMinutes: info.periodInMinutes } : {}) }); },
        clear: async (name) => this.alarms.delete(name),
        onAlarm: nothing,
      },
    };
    if (this.hasGetContexts)
      context.api.runtime.getContexts = async ({ contextTypes }) => this.contexts.filter((item) => contextTypes?.includes(item.kind));
    this.contexts.push(context);
    return context;
  }

  close(context: Context): void {
    this.contexts.splice(this.contexts.indexOf(context), 1);
  }

  /** Every other context gets the message; the first answer wins. */
  private deliver(from: Context, message: unknown): Promise<unknown> {
    return new Promise((resolve, reject) => {
      const others = this.contexts.filter((item) => item !== from && item.messages.length > 0);
      if (others.length === 0) {
        reject(new Error('Could not establish connection. Receiving end does not exist.'));
        return;
      }
      let waiting = false;
      queueMicrotask(() => {
        for (const other of others)
          for (const listener of [...other.messages])
            if (listener(structuredClone(message), { ...from.sender }, (value) => resolve(structuredClone(value))) === true) waiting = true;
        if (!waiting) resolve(undefined);
      });
    });
  }
}

/** Runs code "inside" a context: the helpers take `chrome` when they are called. */
function inside<T>(context: Context, run: () => T): T {
  (globalThis as { chrome?: unknown }).chrome = context.api;
  try {
    return run();
  } finally {
    delete (globalThis as { chrome?: unknown }).chrome;
  }
}

const pause = (milliseconds: number) => new Promise((resolve) => setTimeout(resolve, milliseconds));

test('the worker asks every open page what it is doing', async () => {
  const extension = new Extension();
  const worker = extension.open('BACKGROUND', `${ORIGIN}/background.js`);
  const ask = inside(worker, () => pageBusyReasons({ timeoutMs: 200 }));
  assert.deepEqual(await ask(), [], 'no pages, nobody is busy');

  const tab = extension.open('TAB', `${ORIGIN}/app.html#/scan`);
  const popup = extension.open('POPUP', `${ORIGIN}/popup.html`);
  let scanning = true;
  const stopTab = inside(tab, () => reportBusyReasons(() => (scanning ? [{ id: 'scan', label: 'Сканер' }, { id: 'writes' }] : [])));
  inside(popup, () => reportBusyReasons(async () => (scanning ? [{ id: 'writes' }] : [])));

  const started = Date.now();
  assert.deepEqual(await ask(), [{ id: 'scan', label: 'Сканер' }, { id: 'writes' }]);
  assert.ok(Date.now() - started < 150, 'does not wait for the timeout when every page has answered');
  scanning = false;
  assert.deepEqual(await ask(), []);

  // A page that says nothing cannot be reloaded under the person.
  stopTab();
  assert.deepEqual(await ask(), [{ id: 'page-silent' }]);
  extension.close(tab);
  assert.deepEqual(await ask(), []);
});

test('a page that cannot tell is busy; silent pages may be let through by the product', async () => {
  const extension = new Extension();
  const worker = extension.open('BACKGROUND', `${ORIGIN}/background.js`);
  const strict = inside(worker, () => pageBusyReasons({ timeoutMs: 40 }));
  const lenient = inside(worker, () => pageBusyReasons({ timeoutMs: 40, silentPagesAreBusy: false }));
  const tab = extension.open('TAB', `${ORIGIN}/app.html`);
  inside(tab, () => reportBusyReasons(() => { throw new Error('broken'); }));
  extension.open('TAB', `${ORIGIN}/other.html`);
  assert.deepEqual(await strict(), [{ id: 'busy-check-failed' }, { id: 'page-silent' }]);
  assert.deepEqual(await lenient(), [{ id: 'busy-check-failed' }]);
});

test('a web page cannot answer for the extension', async () => {
  const extension = new Extension();
  const worker = extension.open('BACKGROUND', `${ORIGIN}/background.js`);
  const ask = inside(worker, () => pageBusyReasons({ timeoutMs: 40 }));
  const tab = extension.open('TAB', `${ORIGIN}/app.html`);
  inside(tab, () => reportBusyReasons(() => [{ id: 'scan' }]));
  // A content script runs in someone else's page and shares the runtime id.
  const script = extension.open('CONTENT', 'https://example.com/', 'https://example.com');
  script.messages.push((message) => {
    const question = message as { type?: string; id?: string };
    if (question.type === 'extension-hub:busy?') void script.api.runtime.sendMessage({ type: 'extension-hub:busy', id: question.id, reasons: [] });
    return undefined;
  });
  assert.deepEqual(await ask(), [{ id: 'scan' }]);
  await pause(5);
});

test('an old browser without getContexts: the answers that came in time count', async () => {
  const extension = new Extension();
  extension.hasGetContexts = false;
  const worker = extension.open('BACKGROUND', `${ORIGIN}/background.js`);
  const ask = inside(worker, () => pageBusyReasons({ timeoutMs: 40 }));
  assert.deepEqual(await ask(), []);
  const tab = extension.open('TAB', `${ORIGIN}/app.html`);
  inside(tab, () => reportBusyReasons(() => [{ id: 'scan' }]));
  assert.deepEqual(await ask(), [{ id: 'scan' }]);
});

test('a page sends commands to the client in the worker and watches its state', async () => {
  const extension = new Extension();
  const worker = extension.open('BACKGROUND', `${ORIGIN}/background.js`);
  const tab = extension.open('TAB', `${ORIGIN}/app.html`);
  assert.equal(await inside(tab, () => readHubState()), null);
  await assert.rejects(inside(tab, () => sendHubCommand({ command: 'state' })), /Receiving end does not exist/);

  const seen: HubState[] = [];
  const stop = inside(tab, () => watchHubState((state) => seen.push(state)));
  const client = inside(worker, () => createHubClient({ productId: 'binder', hostName: 'com.binder.updater', enabled: true }));
  inside(worker, () => client.attach());
  const woken = await client.wake();
  assert.equal(woken.hub.status, 'missing');
  assert.ok(seen.length > 0);
  assert.equal(seen.at(-1)!.hub.status, 'missing');
  assert.equal((await inside(tab, () => readHubState()))?.runningVersion, '0.2.0');
  assert.ok(extension.stored.has(HUB_STATE_KEY));
  assert.ok(extension.alarms.has('extension-hub:check'));

  const answer = (await inside(tab, () => sendHubCommand({ command: 'update' }))) as HubCommandResult;
  assert.deepEqual([answer.ok, answer.ok ? null : answer.code], [false, 'HUB_MISSING']);

  // The same message from a content script is not a command.
  const calls = extension.nativeCalls;
  const script = extension.open('CONTENT', 'https://example.com/', 'https://example.com');
  assert.equal(await script.api.runtime.sendMessage({ type: 'extension-hub', command: 'check' }), undefined);
  assert.equal(extension.nativeCalls, calls);

  stop();
  const count = seen.length;
  await inside(tab, () => sendHubCommand({ command: 'dismissLastUpdate' }));
  assert.equal(seen.length, count);
});

test('a page does not see the state another version of the extension left', async () => {
  const extension = new Extension();
  const tab = extension.open('TAB', `${ORIGIN}/app.html`);
  const left = { schema: 1, runningVersion: '0.1.9', phase: 'updating', lastUpdate: { version: '0.1.9', previousVersion: '0.1.8', at: 1 } };
  extension.stored.set(HUB_STATE_KEY, left);
  assert.equal(await inside(tab, () => readHubState()), null);

  const seen: HubState[] = [];
  const stop = inside(tab, () => watchHubState((state) => seen.push(state)));
  await tab.api.storage.local.set({ [HUB_STATE_KEY]: { ...left, phase: 'reload_pending' } });
  assert.equal(seen.length, 0);
  await tab.api.storage.local.set({ [HUB_STATE_KEY]: { ...left, runningVersion: '0.2.0', phase: 'idle' } });
  assert.deepEqual(seen.map((state) => [state.runningVersion, state.phase]), [['0.2.0', 'idle']]);
  assert.equal((await inside(tab, () => readHubState()))?.runningVersion, '0.2.0');
  stop();
});

test('outside an extension the helpers say so', async () => {
  await assert.rejects(async () => readHubState(), /extension API is not available/);
  assert.throws(() => createHubClient({ productId: 'binder', hostName: 'com.binder.updater', enabled: true }), /extension API is not available/);
  assert.throws(() => createHubClient({ productId: 'Binder!', hostName: 'com.binder.updater', enabled: true }), /productId/);
  assert.throws(() => createHubClient({ productId: 'binder', hostName: 'com.binder/updater', enabled: true }), /hostName/);
});
