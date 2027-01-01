// Every public type of the client. This file imports nothing: the build
// turns it, together with index.ts, into the single hub-client.d.ts.

/** Why an update or a reload has to wait. The product gives the ids their texts. */
export interface BusyReason {
  /** Stable id, for example "scan" or "unsaved-profile". */
  id: string;
  /** Optional text for the user, in the product's language. */
  label?: string;
}

/** An update of the extension folder, as the hub's journal shows it. */
export interface HubOperation {
  operationId: string;
  /** queued, downloading, replacing, awaiting_confirmation, succeeded, failed, recovery_required */
  status: string;
  version: string | null;
  errorCode: string | null;
  previousVersion: string | null;
  /** The hub window can put the previous version back. */
  canRollback: boolean;
  rollbackVersion: string | null;
}

/** The hub's own update. */
export interface HubSelfUpdate {
  operationId: string;
  /** queued, downloading, replacing, verifying, succeeded, failed */
  status: string;
  version: string | null;
  errorCode: string | null;
}

/** An update or install of a component, as the hub's component journal shows it. */
export interface HubComponentOperation {
  operationId: string;
  /** queued, downloading, replacing, installing, verifying, succeeded, failed, recovery_required, dismissed */
  status: string;
  version: string | null;
  errorCode: string | null;
  /** The interactive full Setup rather than a silent update. */
  install: boolean;
  downloadedBytes: number | null;
  totalBytes: number | null;
}

/**
 * A program the extension needs besides its own folder. Today only MovieList
 * has one: the media player ("mediaPlayerSuite"), one per machine.
 */
export interface HubComponent {
  installed: boolean;
  /** The installed files are complete. */
  layoutValid: boolean;
  version: string | null;
  /** absent, installation_invalid, migration_required, installed */
  status: string;
  /** The component's maintenance service answers: a silent update is possible. */
  brokerAvailable: boolean;
  /** Null when the hub cannot tell. */
  running: boolean | null;
  ready: boolean;
  /** Local port the component serves on. */
  port: number | null;
  /** Absent, damaged or too old to update silently: only the interactive full Setup helps. */
  needsFullSetup: boolean;
  latestVersion: string | null;
  /** A silent update to `latestVersion` is possible. */
  updateAvailable: boolean;
  /** The hub version the latest component needs, when this hub is older. */
  requiredHubVersion: string | null;
  /** Why the hub could not read the component catalog (CATALOG_NOT_PUBLISHED, NETWORK_SLOW, ...). */
  catalogError: string | null;
  /** When the hub last read the catalog, milliseconds since the epoch. */
  checkedAt: number | null;
  /** The client installs newer versions on its own. The hub keeps this choice; a hub before 2.2 leaves it to this browser. */
  autoUpdate: boolean;
  /** Why the automatic update waits. Empty when nothing waits. */
  waitingFor: BusyReason[];
  operation: HubComponentOperation | null;
}

/**
 * - unknown: not asked yet
 * - ok: the hub answers
 * - missing: no hub is installed for this extension
 * - forbidden: a hub is installed but does not accept this extension id
 * - failing: the hub does not answer or answers nonsense
 * - outdated: the hub is too old for this client or for the latest release
 */
export type HubStatus = 'unknown' | 'ok' | 'missing' | 'forbidden' | 'failing' | 'outdated';

export interface HubInfo {
  status: HubStatus;
  version: string | null;
  latestVersion: string | null;
  updateAvailable: boolean;
  /** The hub version the latest release of the extension needs. */
  requiredVersion: string | null;
  feedError: string | null;
  update: HubSelfUpdate | null;
}

/**
 * - idle: nothing is happening
 * - updating: the hub downloads the release or replaces the folder
 * - reload_pending: the files on disk are another version than the running one
 * - failed: the last update did not finish; `operation.errorCode` says why
 * - needs_hub: the hub window has to be opened (interrupted update)
 */
export type HubPhase = 'idle' | 'updating' | 'reload_pending' | 'failed' | 'needs_hub';

/** What the client knows. Kept in chrome.storage.local, so pages can read and watch it. */
export interface HubState {
  schema: 1;
  productId: string;
  clientVersion: string;
  /** The version this extension process runs. */
  runningVersion: string;
  /** False in builds that only read the hub state (development and local builds). */
  enabled: boolean;
  /** The client installs newer releases on its own. Kept by the hub like `HubComponent.autoUpdate`. */
  autoUpdate: boolean;
  hub: HubInfo;
  /** The hub has a folder for this extension. */
  connected: boolean;
  /** The hub has seen this browser load the extension from that folder. */
  bindingVerified: boolean;
  /** This browser loads the extension from another folder than the hub manages. */
  folderMismatch: boolean;
  /** Version in the folder the hub manages. */
  installedVersion: string | null;
  /** Version of manifest.json in the folder this browser loaded. */
  diskVersion: string | null;
  latestVersion: string | null;
  updateAvailable: boolean;
  /** A version the user rolled back in the hub window; it is not installed automatically. */
  skippedVersion: string | null;
  notes: string | null;
  publishedAt: string | null;
  size: number | null;
  /** The release information is the last known one, not a fresh answer. */
  feedStale: boolean;
  feedError: string | null;
  /** When the hub last answered a check, milliseconds since the epoch. */
  checkedAt: number | null;
  operation: HubOperation | null;
  /** The extension's components by id, as the hub last described them. Empty for a product without any. */
  components: Record<string, HubComponent>;
  phase: HubPhase;
  /** Why the update or the reload waits. Empty when nothing waits. */
  waitingFor: BusyReason[];
  /** The last version change this client saw, until the product dismisses it. */
  lastUpdate: { version: string; previousVersion: string | null; at: number } | null;
  /** Without a hub: the latest published release, only to tell the user about it. */
  releaseWithoutHub: { version: string; checkedAt: number } | null;
  /** The last action that failed (status, check, apply, confirm, bind, abandon, hub_update, reload, component_apply, component_dismiss). */
  error: { action: string; code: string; message: string; at: number } | null;
  updatedAt: number;
}

export interface HubCommandOk {
  ok: true;
  state: HubState;
}

export interface HubCommandFailed {
  ok: false;
  /** A hub error code, or one of the client's: BUSY, HUB_MISSING, HUB_FORBIDDEN, HUB_FAILING, HUB_OUTDATED, READ_ONLY, NOTHING_TO_DO, PROOF_UNAVAILABLE, FOLDER_NOT_LOADED, RELOAD_NOT_APPLIED, COMPONENT_UNKNOWN. */
  code: string;
  message: string;
  /** With BUSY: what the pages are doing. */
  reasons?: BusyReason[];
  state: HubState;
}

export type HubCommandResult = HubCommandOk | HubCommandFailed;

/** What pages may ask the client to do. */
export type HubCommand =
  | { command: 'state' }
  | { command: 'check' }
  /** Starts the update. `force` skips the busy reasons after the user agreed. */
  | { command: 'update'; force?: boolean }
  /** Reloads onto the files already on disk. `force` skips the busy reasons. */
  | { command: 'reload'; force?: boolean }
  | { command: 'updateHub' }
  /** Kept by the hub for every browser; sent later when the hub cannot be asked now. */
  | { command: 'setAutoUpdate'; value: boolean }
  /** Tries again to prove to the hub which folder the browser loads. */
  | { command: 'bind' }
  | { command: 'dismissLastUpdate' }
  | { command: 'report' }
  /**
   * Updates a component to the latest version. `install` runs the interactive
   * full Setup (an absent or damaged component); `force` skips the busy reasons.
   */
  | { command: 'updateComponent'; componentId: string; install?: boolean; force?: boolean }
  /** Closes a failed component update, or one that waits for repair. */
  | { command: 'dismissComponent'; componentId: string }
  | { command: 'setComponentAutoUpdate'; componentId: string; value: boolean };

export interface HubReport {
  ok: true;
  /** JSON text for "copy report": state, settings and the recent log. No proofs. */
  report: string;
}

export interface HubClientOptions {
  /** The product id of the hub's table, for example "binder". */
  productId: string;
  /** The native messaging host, for example "com.binder.updater". */
  hostName: string;
  /**
   * True only in release builds. A client that is not enabled reads the hub
   * state and never binds, updates, confirms or abandons anything.
   */
  enabled: boolean;
  /** Asked before an update starts and again right before the reload. */
  busyReasons?: () => BusyReason[] | Promise<BusyReason[]>;
  /** Asked before a component update starts. Default: `busyReasons`. */
  componentBusyReasons?: (info: { componentId: string }) => BusyReason[] | Promise<BusyReason[]>;
  /** Called right before the hub is asked to replace the folder. */
  beforeUpdate?: (info: { version: string }) => void | Promise<void>;
  /** Called right before chrome.runtime.reload(): save what the reload destroys. Given 10 seconds. */
  beforeReload?: (info: { from: string; to: string }) => void | Promise<void>;
  /** Called once after the extension came up on another version. */
  afterUpdate?: (info: { version: string; previousVersion: string | null }) => void | Promise<void>;
  /** "owner/name" on GitHub. Asked once a day when there is no hub, to say that a release exists. */
  releasesRepository?: string;
  /** Minutes between scheduled checks. Default 360. */
  checkIntervalMinutes?: number;
  /** For tests: the browser the client talks to. Default: the real `chrome`. */
  platform?: HubPlatform;
}

export interface HubClient {
  /**
   * Registers the alarm, startup, install and message listeners and starts
   * the first pass. Call it synchronously while the service worker script is
   * evaluated, every time the worker starts.
   */
  attach(): void;
  /** One pass now: state of the hub, confirmation, reload, bind, check when due. */
  wake(): Promise<HubState>;
  getState(): Promise<HubState>;
  /** The same commands pages send, for the worker's own code. */
  run(command: HubCommand): Promise<HubCommandResult | HubReport>;
}

export interface PageBusyOptions {
  /** How long pages have to answer, milliseconds. Default 1500. */
  timeoutMs?: number;
  /**
   * An open page that did not answer counts as busy (reason id "page-silent").
   * Default true: a page that cannot say it is free is not reloaded under the user.
   */
  silentPagesAreBusy?: boolean;
}

/** The browser as the client sees it. `chromePlatform()` is the real one. */
export interface HubPlatform {
  /** Rejects with the browser's error text when the host cannot be reached. */
  sendNativeMessage(host: string, message: Record<string, unknown>): Promise<unknown>;
  storageGet(keys: string[]): Promise<Record<string, unknown>>;
  storageSet(items: Record<string, unknown>): Promise<void>;
  alarmGet(name: string): Promise<{ scheduledTime: number; periodInMinutes?: number } | undefined>;
  alarmCreate(name: string, info: { when?: number; delayInMinutes?: number; periodInMinutes?: number }): Promise<void>;
  alarmClear(name: string): Promise<void>;
  onAlarm(listener: (name: string) => void): void;
  onStartup(listener: () => void): void;
  onInstalled(listener: () => void): void;
  /**
   * Messages from this extension's own pages only (not from content scripts).
   * The listener returns a promise for messages it answers and undefined for the rest.
   */
  onMessage(listener: (message: unknown) => Promise<unknown> | undefined): void;
  manifestVersion(): string;
  /** Text of a file in the folder the browser loaded the extension from; null when it cannot be read. */
  readExtensionFile(name: string): Promise<string | null>;
  reload(): void;
  /** JSON of a public address; rejects on any failure. */
  fetchJson(url: string): Promise<unknown>;
  now(): number;
  random(): number;
  uuid(): string;
  /** Resolves after the time has passed. Aborting the signal drops the timer; the promise then never resolves. */
  sleep(milliseconds: number, cancel?: AbortSignal): Promise<void>;
}
