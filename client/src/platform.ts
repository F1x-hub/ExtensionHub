// The only place that touches `chrome`. Everything else talks to HubPlatform,
// so the tests run the client against a browser made of plain objects.

import type { HubPlatform } from './types';

type Callback<T> = (value: T) => void;

interface ChromeEvent<T extends unknown[]> {
  addListener(listener: (...args: T) => unknown): void;
  removeListener(listener: (...args: T) => unknown): void;
}

interface ChromeSender {
  id?: string;
  url?: string;
  origin?: string;
}

interface ChromeAlarm {
  name: string;
  scheduledTime: number;
  periodInMinutes?: number;
}

/** The part of the extension API the client and the page helpers use. */
export interface ChromeLike {
  runtime: {
    id: string;
    getURL(path: string): string;
    getManifest(): { version: string };
    reload(): void;
    sendNativeMessage(host: string, message: object): Promise<unknown>;
    sendMessage(message: unknown): Promise<unknown>;
    getContexts?(filter: { contextTypes?: string[] }): Promise<unknown[]>;
    onMessage: ChromeEvent<[message: unknown, sender: ChromeSender, sendResponse: Callback<unknown>]>;
    onStartup: ChromeEvent<[]>;
    onInstalled: ChromeEvent<[details: unknown]>;
  };
  storage: {
    local: {
      get(keys: string[]): Promise<Record<string, unknown>>;
      set(items: Record<string, unknown>): Promise<void>;
    };
    onChanged: ChromeEvent<[changes: Record<string, { newValue?: unknown }>, area: string]>;
  };
  alarms: {
    get(name: string): Promise<ChromeAlarm | undefined>;
    create(name: string, info: { when?: number; delayInMinutes?: number; periodInMinutes?: number }): Promise<void> | void;
    clear(name: string): Promise<boolean>;
    onAlarm: ChromeEvent<[alarm: ChromeAlarm]>;
  };
}

export function chromeApi(): ChromeLike {
  const api = (globalThis as { chrome?: ChromeLike }).chrome;
  if (!api?.runtime?.id) throw new Error('The extension API is not available here.');
  return api;
}

/** True for a message sent by one of the extension's own pages. */
export function isOwnPage(api: ChromeLike, sender: ChromeSender): boolean {
  const origin = `chrome-extension://${api.runtime.id}`;
  if (sender.id !== api.runtime.id) return false;
  if (sender.origin !== undefined) return sender.origin === origin;
  return typeof sender.url === 'string' && sender.url.startsWith(`${origin}/`);
}

export function chromePlatform(): HubPlatform {
  const api = chromeApi();
  return {
    sendNativeMessage: (host, message) => api.runtime.sendNativeMessage(host, message),
    storageGet: (keys) => api.storage.local.get(keys),
    storageSet: (items) => api.storage.local.set(items),
    alarmGet: (name) => api.alarms.get(name),
    alarmCreate: async (name, info) => { await api.alarms.create(name, info); },
    alarmClear: async (name) => { await api.alarms.clear(name); },
    onAlarm: (listener) => api.alarms.onAlarm.addListener((alarm) => listener(alarm.name)),
    onStartup: (listener) => api.runtime.onStartup.addListener(listener),
    onInstalled: (listener) => api.runtime.onInstalled.addListener(() => listener()),
    onMessage: (listener) => api.runtime.onMessage.addListener((message, sender, sendResponse) => {
      if (!isOwnPage(api, sender)) return undefined;
      const answer = listener(message);
      if (!answer) return undefined;
      answer.then(sendResponse, () => sendResponse(undefined));
      return true; // the answer comes later
    }),
    manifestVersion: () => api.runtime.getManifest().version,
    readExtensionFile: async (name) => {
      try {
        const response = await fetch(api.runtime.getURL(name), { cache: 'no-store' });
        return response.ok ? await response.text() : null;
      } catch {
        return null;
      }
    },
    reload: () => api.runtime.reload(),
    fetchJson: async (url) => {
      const response = await fetch(url, { cache: 'no-store', credentials: 'omit' });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      return response.json() as Promise<unknown>;
    },
    now: () => Date.now(),
    random: () => Math.random(),
    uuid: () => crypto.randomUUID(),
    sleep: (milliseconds, cancel) => new Promise((resolve) => {
      const timer = setTimeout(resolve, milliseconds);
      cancel?.addEventListener('abort', () => clearTimeout(timer), { once: true });
    }),
  };
}
