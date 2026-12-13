// What the client keeps in chrome.storage.local. Only the service worker
// writes these keys; pages read the state and watch it change.

import type { HubPlatform, HubState } from './types';

export const STATE_KEY = 'extensionHub.state';
export const SETTINGS_KEY = 'extensionHub.settings';
export const INTERNAL_KEY = 'extensionHub.internal';
export const LOG_KEY = 'extensionHub.log';
const LOG_LIMIT = 200;

export interface Settings {
  autoUpdate: boolean;
}

/** Bookkeeping that pages have no use for. */
export interface Internal {
  /** The version the previous worker ran: a change means the extension was updated. */
  lastRunVersion: string | null;
  /** When the last check was attempted, whatever came of it. */
  checkTriedAt: number | null;
  /** Step of the retry backoff after a failed check. */
  retryStep: number;
  /** This browser has proved to the hub that it loads the managed folder. */
  folderProven: boolean;
  /** When the folder proof was last attempted without success. */
  proofTriedAt: number | null;
  /** Reloads onto the files on disk, to notice a reload that changes nothing. */
  reload: { target: string; from: string; count: number; at: number } | null;
  /** What waits for the pages to finish. */
  waiting: { what: 'update' | 'reload'; since: number; step: number } | null;
  /** Automatic updates that failed, so the same release is not hammered. */
  failure: { version: string; count: number; at: number } | null;
  /** The operation whose failure is already counted. */
  failedOperationId: string | null;
  hubUpdateTriedAt: number | null;
  /** Without a hub: when GitHub was last asked about releases. */
  releaseAskedAt: number | null;
}

export interface LogEntry {
  /** Milliseconds since the epoch. */
  t: number;
  event: string;
  [detail: string]: unknown;
}

export interface Memory {
  state: HubState;
  settings: Settings;
  internal: Internal;
  log: LogEntry[];
}

export function emptyState(productId: string, clientVersion: string, runningVersion: string, enabled: boolean): HubState {
  return {
    schema: 1,
    productId,
    clientVersion,
    runningVersion,
    enabled,
    autoUpdate: true,
    hub: { status: 'unknown', version: null, latestVersion: null, updateAvailable: false, requiredVersion: null, feedError: null, update: null },
    connected: false,
    bindingVerified: false,
    folderMismatch: false,
    installedVersion: null,
    diskVersion: null,
    latestVersion: null,
    updateAvailable: false,
    skippedVersion: null,
    notes: null,
    publishedAt: null,
    size: null,
    feedStale: false,
    feedError: null,
    checkedAt: null,
    operation: null,
    phase: 'idle',
    waitingFor: [],
    lastUpdate: null,
    releaseWithoutHub: null,
    error: null,
    updatedAt: 0,
  };
}

export function emptyInternal(): Internal {
  return {
    lastRunVersion: null,
    checkTriedAt: null,
    retryStep: 0,
    folderProven: false,
    proofTriedAt: null,
    reload: null,
    waiting: null,
    failure: null,
    failedOperationId: null,
    hubUpdateTriedAt: null,
    releaseAskedAt: null,
  };
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export async function loadMemory(platform: HubPlatform, productId: string, clientVersion: string, enabled: boolean): Promise<Memory> {
  const stored = await platform.storageGet([STATE_KEY, SETTINGS_KEY, INTERNAL_KEY, LOG_KEY]);
  const fresh = emptyState(productId, clientVersion, platform.manifestVersion(), enabled);
  const previous = stored[STATE_KEY];
  // A state of another product or another shape is not carried over.
  const state = isObject(previous) && previous.schema === 1 && previous.productId === productId
    ? { ...fresh, ...(previous as Partial<HubState>), clientVersion, runningVersion: fresh.runningVersion, enabled }
    : fresh;
  state.hub = { ...fresh.hub, ...(isObject(state.hub) ? state.hub : {}) };
  if (!Array.isArray(state.waitingFor)) state.waitingFor = [];

  const settings: Settings = { autoUpdate: true };
  const storedSettings = stored[SETTINGS_KEY];
  if (isObject(storedSettings) && typeof storedSettings.autoUpdate === 'boolean') settings.autoUpdate = storedSettings.autoUpdate;
  state.autoUpdate = settings.autoUpdate;

  const storedInternal = stored[INTERNAL_KEY];
  const internal: Internal = { ...emptyInternal(), ...(isObject(storedInternal) ? (storedInternal as Partial<Internal>) : {}) };

  const storedLog = stored[LOG_KEY];
  const log = Array.isArray(storedLog) ? (storedLog.filter(isObject) as LogEntry[]).slice(-LOG_LIMIT) : [];
  return { state, settings, internal, log };
}

export async function saveMemory(platform: HubPlatform, memory: Memory): Promise<void> {
  memory.state.updatedAt = platform.now();
  if (memory.log.length > LOG_LIMIT) memory.log.splice(0, memory.log.length - LOG_LIMIT);
  await platform.storageSet({
    [STATE_KEY]: memory.state,
    [SETTINGS_KEY]: memory.settings,
    [INTERNAL_KEY]: memory.internal,
    [LOG_KEY]: memory.log,
  });
}
