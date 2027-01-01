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
  /** Components the user does not want updated on their own: false. Missing means true. */
  componentAutoUpdate: Record<string, boolean>;
  /** Choices made here that the hub has not heard of yet: "extension" or a component id. */
  unsent: string[];
}

export interface FailureCount {
  version: string;
  count: number;
  at: number;
}

/** A component id as the hub names them ("mediaPlayerSuite"); also keeps "__proto__" out of the maps. */
export const COMPONENT_ID = /^[A-Za-z][A-Za-z0-9]{0,39}$/;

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
  /** What waits for the pages to finish; `component` names the component for "component". */
  waiting: { what: 'update' | 'reload' | 'component'; component?: string; since: number; step: number } | null;
  /** Automatic updates that failed, so the same release is not hammered. */
  failure: FailureCount | null;
  /** The operation whose failure is already counted. */
  failedOperationId: string | null;
  /** The same for each component. */
  componentFailures: Record<string, FailureCount>;
  componentFailedOperations: Record<string, string>;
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
    components: {},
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
    componentFailures: {},
    componentFailedOperations: {},
    hubUpdateTriedAt: null,
    releaseAskedAt: null,
  };
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** The entries of a stored map whose key is a component id and whose value passes `keep`. */
function componentMap<T>(value: unknown, keep: (entry: unknown) => entry is T): Record<string, T> {
  const result: Record<string, T> = {};
  if (!isObject(value)) return result;
  for (const [id, entry] of Object.entries(value)) if (COMPONENT_ID.test(id) && keep(entry)) result[id] = entry;
  return result;
}

const isFailureCount = (value: unknown): value is FailureCount => isObject(value) && typeof value.version === 'string'
  && typeof value.count === 'number' && typeof value.at === 'number';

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

  const settings: Settings = { autoUpdate: true, componentAutoUpdate: {}, unsent: [] };
  const storedSettings = stored[SETTINGS_KEY];
  if (isObject(storedSettings) && typeof storedSettings.autoUpdate === 'boolean') settings.autoUpdate = storedSettings.autoUpdate;
  if (isObject(storedSettings))
    settings.componentAutoUpdate = componentMap(storedSettings.componentAutoUpdate, (entry): entry is boolean => typeof entry === 'boolean');
  if (isObject(storedSettings) && Array.isArray(storedSettings.unsent))
    settings.unsent = storedSettings.unsent.filter((entry): entry is string => typeof entry === 'string');
  state.autoUpdate = settings.autoUpdate;
  // Pages see the last description until the hub answers; a malformed one is dropped.
  state.components = componentMap(state.components, isObject) as unknown as HubState['components'];
  for (const [id, component] of Object.entries(state.components)) {
    component.autoUpdate = settings.componentAutoUpdate[id] !== false;
    if (!Array.isArray(component.waitingFor)) component.waitingFor = [];
  }

  const storedInternal = stored[INTERNAL_KEY];
  const internal: Internal = { ...emptyInternal(), ...(isObject(storedInternal) ? (storedInternal as Partial<Internal>) : {}) };
  internal.componentFailures = componentMap(internal.componentFailures, isFailureCount);
  internal.componentFailedOperations = componentMap(internal.componentFailedOperations,
    (entry): entry is string => typeof entry === 'string');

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
