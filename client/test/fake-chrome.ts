// A browser made of plain objects: storage, alarms, a clock the test moves,
// native messaging to the fake hub, and an extension folder on the fake disk.
// A service worker is one `worker()` call; starting another one drops the
// listeners and timers of the one before, the way Chrome does.

import { createClient, type ClientCore } from '../src/client';
import type { HubClientOptions, HubPlatform, HubState } from '../src/types';
import { Disk, FakeHub, type FakePlayer, type FakeProduct } from './fake-hub';

export interface Clock {
  now: number;
}

interface Listeners {
  alarm: Array<(name: string) => void>;
  startup: Array<() => void>;
  installed: Array<() => void>;
  message: Array<(message: unknown) => Promise<unknown> | undefined>;
}

const tick = () => new Promise<void>((resolve) => setImmediate(resolve));

export class FakeBrowser {
  readonly storage = new Map<string, unknown>();
  readonly alarms = new Map<string, { scheduledTime: number; periodInMinutes?: number }>();
  /** Names of alarms in the order they were created, repeats included. */
  readonly alarmCreates: string[] = [];
  readonly fetches: string[] = [];
  /** The version Chrome loaded; it changes only when the extension is reloaded. */
  runningVersion: string;
  reloads = 0;
  random = 0.5;
  /** What api.github.com answers. */
  releases: unknown = new Error('offline');

  hostRegistered = true;
  hostForbidden = false;
  hostCrashes = false;
  hostHangs = false;
  /** A hub 1.x answers. */
  legacyHub = false;
  /** The build has no nativeMessaging permission. */
  noNativeMessaging = false;
  /** chrome.runtime.reload() does not pick up the files on disk. */
  reloadChangesNothing = false;

  private listeners: Listeners = { alarm: [], startup: [], installed: [], message: [] };
  private timers: Array<{ at: number; resolve: () => void; generation: number }> = [];
  private generation = 0;
  private pendingReload = false;
  private uuids = 0;

  constructor(
    private readonly clock: Clock,
    private readonly disk: Disk,
    private readonly hub: FakeHub | null,
    public folder: string,
  ) {
    this.runningVersion = disk.version(folder) ?? '0.0.0';
  }

  /** A new service worker. After chrome.runtime.reload() it runs the version on disk. */
  worker(): HubPlatform {
    if (this.pendingReload) {
      this.pendingReload = false;
      if (!this.reloadChangesNothing) this.runningVersion = this.disk.version(this.folder) ?? this.runningVersion;
    }
    this.generation += 1;
    const generation = this.generation;
    const listeners: Listeners = { alarm: [], startup: [], installed: [], message: [] };
    this.listeners = listeners;
    this.timers = [];
    return {
      sendNativeMessage: (host, message) => {
        if (this.noNativeMessaging) throw new TypeError('chrome.runtime.sendNativeMessage is not a function');
        return this.native(host, message);
      },
      storageGet: async (keys) => {
        const result: Record<string, unknown> = {};
        for (const key of keys) if (this.storage.has(key)) result[key] = structuredClone(this.storage.get(key));
        return result;
      },
      storageSet: async (items) => {
        for (const [key, value] of Object.entries(items)) this.storage.set(key, structuredClone(value));
      },
      alarmGet: async (name) => {
        const alarm = this.alarms.get(name);
        return alarm ? { ...alarm } : undefined;
      },
      alarmCreate: async (name, info) => {
        const minutes = info.delayInMinutes ?? info.periodInMinutes ?? 0;
        const alarm: { scheduledTime: number; periodInMinutes?: number } = { scheduledTime: info.when ?? this.clock.now + minutes * 60_000 };
        if (info.periodInMinutes !== undefined) alarm.periodInMinutes = info.periodInMinutes;
        this.alarms.set(name, alarm);
        this.alarmCreates.push(name);
      },
      alarmClear: async (name) => {
        this.alarms.delete(name);
      },
      onAlarm: (listener) => listeners.alarm.push(listener),
      onStartup: (listener) => listeners.startup.push(listener),
      onInstalled: (listener) => listeners.installed.push(listener),
      onMessage: (listener) => listeners.message.push(listener),
      manifestVersion: () => this.runningVersion,
      readExtensionFile: async (name) => this.disk.read(this.folder, name),
      reload: () => {
        this.reloads += 1;
        this.pendingReload = true;
      },
      fetchJson: async (url) => {
        this.fetches.push(url);
        if (this.releases instanceof Error) throw this.releases;
        return structuredClone(this.releases);
      },
      now: () => this.clock.now,
      random: () => this.random,
      uuid: () => {
        this.uuids += 1;
        return `00000000-0000-4000-8000-${this.uuids.toString(16).padStart(12, '0')}`;
      },
      sleep: (milliseconds, cancel) => new Promise<void>((resolve) => {
        const timer = { at: this.clock.now + milliseconds, resolve, generation };
        this.timers.push(timer);
        cancel?.addEventListener('abort', () => { this.timers = this.timers.filter((item) => item !== timer); }, { once: true });
      }),
    };
  }

  private async native(host: string, message: Record<string, unknown>): Promise<unknown> {
    const product = this.hub?.byHost(host);
    if (!this.hub || !product || !this.hostRegistered) throw new Error('Specified native messaging host not found.');
    if (this.hostForbidden) throw new Error('Access to the specified native messaging host is forbidden.');
    if (this.hostCrashes) throw new Error('Native host has exited.');
    if (this.hostHangs) return new Promise(() => undefined);
    if (this.legacyHub) return { ok: false, errorCode: 'PROTOCOL_VERSION_UNSUPPORTED', error: 'Unsupported updater protocol.' };
    return structuredClone(this.hub.handle(product, structuredClone(message)));
  }

  /** A message from one of the extension's pages. Undefined when nobody answers. */
  send(message: unknown): Promise<unknown> | undefined {
    for (const listener of this.listeners.message) {
      const answer = listener(message);
      if (answer) return answer;
    }
    return undefined;
  }

  fireStartup(): void {
    for (const listener of this.listeners.startup) listener();
  }

  fireInstalled(): void {
    for (const listener of this.listeners.installed) listener();
  }

  /** Lets everything that is ready to run, run. */
  async flush(): Promise<void> {
    for (let round = 0; round < 4; round += 1) await tick();
  }

  /** Moves the clock, firing timers and alarms on the way, in order. */
  async advance(milliseconds: number): Promise<void> {
    const end = this.clock.now + milliseconds;
    await this.flush();
    for (;;) {
      const timer = Math.min(...this.timers.filter((item) => item.generation === this.generation).map((item) => item.at));
      const alarm = Math.min(...[...this.alarms.values()].map((item) => item.scheduledTime));
      const next = Math.min(timer, alarm);
      if (next > end) break;
      this.clock.now = Math.max(this.clock.now, next);
      const due = this.timers.filter((item) => item.at <= this.clock.now);
      this.timers = this.timers.filter((item) => item.at > this.clock.now);
      for (const item of due) if (item.generation === this.generation) item.resolve();
      for (const [name, item] of [...this.alarms]) {
        if (item.scheduledTime > this.clock.now) continue;
        if (item.periodInMinutes) item.scheduledTime += item.periodInMinutes * 60_000;
        else this.alarms.delete(name);
        for (const listener of this.listeners.alarm) listener(name);
      }
      await this.flush();
    }
    this.clock.now = end;
    await this.flush();
  }

  state(): HubState {
    return this.storage.get('extensionHub.state') as HubState;
  }

  log(): Array<{ event: string; [detail: string]: unknown }> {
    return (this.storage.get('extensionHub.log') ?? []) as Array<{ event: string }>;
  }
}

export const MINUTE = 60_000;
export const HOUR = 60 * MINUTE;
export const FOLDER = 'C:/Users/someone/AppData/Local/Binder/Extension';
export const HOST = 'com.binder.updater';
export const MOVIE_FOLDER = 'C:/Users/someone/AppData/Local/MovieList/Extension';
export const MOVIE_HOST = 'com.movielist.updater';

export interface World {
  clock: Clock;
  disk: Disk;
  hub: FakeHub;
  product: FakeProduct;
  browser: FakeBrowser;
  /** The folder the hub manages and the browser loads. */
  folder: string;
  /** A new service worker with a client in it. Not attached: the test decides. */
  start(overrides?: Partial<HubClientOptions>): ClientCore;
  /** Another browser profile on the same machine. */
  profile(folder?: string): FakeBrowser;
  startIn(browser: FakeBrowser, overrides?: Partial<HubClientOptions>): ClientCore;
}

export interface MovieWorld extends World {
  player: FakePlayer;
}

function build(productId: string, host: string, folder: string, version: string): World {
  const clock: Clock = { now: Date.UTC(2026, 11, 13, 12, 0, 0) };
  const disk = new Disk();
  const hub = new FakeHub(disk, () => clock.now);
  const product = hub.addProduct(productId, host);
  disk.setVersion(folder, version);
  hub.connect(product, folder);
  hub.publish(product, { version });
  const browser = new FakeBrowser(clock, disk, hub, folder);
  const startIn = (target: FakeBrowser, overrides: Partial<HubClientOptions> = {}) =>
    createClient({ productId, hostName: host, enabled: true, platform: target.worker(), ...overrides });
  return {
    clock, disk, hub, product, browser, folder,
    start: (overrides) => startIn(browser, overrides),
    profile: (other = folder) => new FakeBrowser(clock, disk, hub, other),
    startIn,
  };
}

/** Binder 0.2.0 connected in a hub 2.0.0; 0.2.0 is the latest release. */
export function world(): World {
  return build('binder', HOST, FOLDER, '0.2.0');
}

/**
 * MovieList 1.8.0 connected in a hub 2.1.0, the latest release; its media
 * player 0.1.9 is installed with its maintenance service, and 0.1.9 is the
 * latest player.
 */
export function movieWorld(): MovieWorld {
  const w = build('movielist', MOVIE_HOST, MOVIE_FOLDER, '1.8.0');
  w.hub.version = '2.1.0';
  w.hub.hubFeed = { version: '2.1.0' };
  const player = w.hub.addPlayer(w.product);
  w.hub.installPlayer(player, '0.1.9');
  w.hub.publishPlayer(player, { version: '0.1.9' });
  return { ...w, player };
}
