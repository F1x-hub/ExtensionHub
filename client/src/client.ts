// The client: what an extension's service worker runs to stay on the latest
// release with the help of Extension Hub.
//
// One pass asks the hub for its state and does whatever that state calls for:
// confirm an update the browser has picked up, reload onto newer files, prove
// to the hub which folder the browser loads, check for a release, start an
// update. Passes run one at a time and every one ends with the state saved,
// because the worker may be stopped at any moment.

import { createBridge, HubError, readProof, type Bridge, type HubAnswer } from './bridge';
import { chromePlatform } from './platform';
import { COMPONENT_ID, loadMemory, saveMemory, type FailureCount, type Memory } from './store';
import type {
  BusyReason, HubClient, HubClientOptions, HubCommand, HubCommandResult, HubComponent, HubComponentOperation, HubOperation,
  HubPlatform, HubReport, HubSelfUpdate, HubState,
} from './types';
import { compareVersions, isVersion, sameVersion } from './versions';

declare const __HUB_CLIENT_VERSION__: string;
export const CLIENT_VERSION: string = typeof __HUB_CLIENT_VERSION__ === 'string' ? __HUB_CLIENT_VERSION__ : 'dev';

export const MESSAGE_TYPE = 'extension-hub';
export const CHECK_ALARM = 'extension-hub:check';
export const RETRY_ALARM = 'extension-hub:retry';
export const OPERATION_ALARM = 'extension-hub:operation';

const MINUTE = 60_000;
/** After a check that failed. */
const RETRY_MINUTES = [1, 2, 5, 10, 30];
/** While pages are busy. */
const WAIT_MINUTES = [1, 2, 5];
/** Before the same release is tried again automatically. */
const FAILURE_MINUTES = [30, 120, 360, 1440];
const failureMinutes = (failure: FailureCount): number => FAILURE_MINUTES[Math.min(failure.count, FAILURE_MINUTES.length) - 1] ?? 1440;
const PROOF_RETRY_MS = 10 * MINUTE;
/** A browser known to load another folder asks again once a day, or when the user says so. */
const MISMATCH_RETRY_MS = 24 * 60 * MINUTE;
const HUB_UPDATE_RETRY_MS = 6 * 60 * MINUTE;
const RELEASE_ASK_MS = 24 * 60 * MINUTE;
const FAST_POLL_MS = 2000;
const FAST_POLL_LIMIT = 150;
const HOOK_LIMIT_MS = 10_000;
/** Automatic reloads onto the same files before the client gives up. */
const MAX_RELOADS = 2;

const OPERATION_IN_FLIGHT = new Set(['queued', 'downloading', 'replacing']);
const HUB_UPDATE_IN_FLIGHT = new Set(['queued', 'downloading', 'replacing', 'verifying']);
/** A component worker runs and holds the product in the hub. */
const COMPONENT_IN_FLIGHT = new Set(['queued', 'downloading', 'replacing', 'installing', 'verifying']);
/** Someone else holds the hub: try again soon, this is not a failed update. */
const TRANSIENT = new Set(['UPDATE_IN_PROGRESS', 'HUB_UPDATING', 'PROOF_UNAVAILABLE', 'FEED_UNAVAILABLE', 'PRODUCT_BUSY', 'CATALOG_UNAVAILABLE']);

/** The extension itself among the choices of automatic updates; a component goes by its id. */
const EXTENSION = 'extension';

type Check = 'no' | 'due' | 'now' | 'force';
type Outcome = { ok: true } | { ok: false; code: string; message: string; reasons?: BusyReason[] };

const DONE: Outcome = { ok: true };
const refused = (code: string, message: string, reasons?: BusyReason[]): Outcome =>
  reasons ? { ok: false, code, message, reasons } : { ok: false, code, message };

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
const text = (value: unknown): string | null => (typeof value === 'string' && value !== '' ? value : null);

function operationOf(value: unknown): HubOperation | null {
  if (!isObject(value)) return null;
  const operationId = text(value.operationId);
  const status = text(value.status);
  if (!operationId || !status) return null;
  return {
    operationId,
    status,
    version: text(value.version),
    errorCode: text(value.errorCode),
    previousVersion: text(value.previousVersion),
    canRollback: value.canRollback === true,
    rollbackVersion: text(value.rollbackVersion),
  };
}

function hubUpdateOf(value: unknown): HubSelfUpdate | null {
  if (!isObject(value)) return null;
  const operationId = text(value.operationId);
  const status = text(value.status);
  if (!operationId || !status) return null;
  return { operationId, status, version: text(value.version), errorCode: text(value.errorCode) };
}

const hubUpdateRuns = (update: HubSelfUpdate | null): boolean => update !== null && HUB_UPDATE_IN_FLIGHT.has(update.status);

const count = (value: unknown): number | null => (typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : null);

function componentOperationOf(value: unknown): HubComponentOperation | null {
  if (!isObject(value)) return null;
  const operationId = text(value.operationId);
  const status = text(value.status);
  if (!operationId || !status) return null;
  return {
    operationId,
    status,
    version: text(value.version),
    errorCode: text(value.errorCode),
    install: value.install === true,
    downloadedBytes: count(value.downloadedBytes),
    totalBytes: count(value.totalBytes),
  };
}

/** A component as the hub describes it; what the client adds comes from `previous` and the settings. */
function componentOf(value: unknown, autoUpdate: boolean, previous: HubComponent | undefined): HubComponent | null {
  if (!isObject(value)) return null;
  const checked = text(value.checkedAt);
  const checkedAt = checked === null ? Number.NaN : Date.parse(checked);
  const port = value.port;
  const updateAvailable = value.updateAvailable === true;
  const operation = componentOperationOf(value.operation);
  const runs = operation !== null && COMPONENT_IN_FLIGHT.has(operation.status);
  return {
    installed: value.installed === true,
    layoutValid: value.layoutValid === true,
    version: text(value.version),
    status: text(value.status) ?? 'unknown',
    brokerAvailable: value.brokerAvailable === true,
    running: typeof value.running === 'boolean' ? value.running : null,
    ready: value.ready === true,
    port: typeof port === 'number' && Number.isInteger(port) && port > 0 && port < 65536 ? port : null,
    needsFullSetup: value.needsFullSetup === true,
    latestVersion: text(value.latestVersion),
    updateAvailable,
    requiredHubVersion: text(value.requiredHubVersion),
    catalogError: text(value.catalogError),
    checkedAt: Number.isFinite(checkedAt) ? checkedAt : null,
    autoUpdate,
    // Pages stay busy across answers; nothing waits once there is nothing to install.
    waitingFor: updateAvailable && !runs ? previous?.waitingFor ?? [] : [],
    operation,
  };
}

const componentRuns = (state: HubState): boolean =>
  Object.values(state.components).some((component) => component.operation !== null && COMPONENT_IN_FLIGHT.has(component.operation.status));

/** The component of that id; never one of Object.prototype's properties. */
function componentById(state: HubState, id: unknown): HubComponent | null {
  return typeof id === 'string' && COMPONENT_ID.test(id) && Object.prototype.hasOwnProperty.call(state.components, id)
    ? state.components[id] ?? null
    : null;
}

/** The client and what the tests need to wait for it. */
export interface ClientCore extends HubClient {
  /** Resolves when every pass asked for so far has finished. */
  settled(): Promise<void>;
}

export function createClient(options: HubClientOptions): ClientCore {
  if (!/^[a-z0-9-]{1,40}$/.test(options.productId)) throw new Error('createHubClient: productId is not a product id.');
  if (!/^[a-z0-9_]+(\.[a-z0-9_]+)*$/.test(options.hostName)) throw new Error('createHubClient: hostName is not a native messaging host name.');
  return new Client(options);
}

class Client implements ClientCore {
  private readonly options: HubClientOptions;
  private readonly platform: HubPlatform;
  private readonly bridge: Bridge;
  private readonly enabled: boolean;
  private readonly interval: number;

  private memory: Promise<Memory> | null = null;
  private queue: Promise<unknown> = Promise.resolve();
  private wakeQueued: Promise<HubState> | null = null;
  private attached = false;
  private noted = false;
  private polling = false;
  /** chrome.runtime.reload() was called: this worker is about to go. */
  private reloading = false;

  constructor(options: HubClientOptions) {
    this.options = options;
    this.platform = options.platform ?? chromePlatform();
    this.bridge = createBridge(this.platform, options.hostName, options.productId);
    this.enabled = options.enabled === true;
    const minutes = options.checkIntervalMinutes;
    this.interval = typeof minutes === 'number' && minutes >= 1 ? minutes : 360;
  }

  // ---- public ----

  attach(): void {
    if (this.attached) return;
    this.attached = true;
    const quiet = (work: Promise<unknown>) => { work.catch(() => undefined); };
    this.platform.onAlarm((name) => {
      if (name === CHECK_ALARM) quiet(this.pass('now'));
      else if (name === RETRY_ALARM) quiet(this.enqueue((memory) => this.retry(memory)));
      else if (name === OPERATION_ALARM) quiet(this.pass('due'));
    });
    this.platform.onStartup(() => quiet(this.wake()));
    this.platform.onInstalled(() => quiet(this.wake()));
    this.platform.onMessage((message) =>
      isObject(message) && message.type === MESSAGE_TYPE ? this.run(message as unknown as HubCommand) : undefined);
    quiet(this.wake());
  }

  wake(): Promise<HubState> {
    // Startup, install and attach arrive together: one pass serves them all.
    if (this.wakeQueued) return this.wakeQueued;
    const queued = this.enqueue(async (memory) => {
      this.wakeQueued = null;
      await this.doPass(memory, 'due', true);
      return snapshot(memory.state);
    });
    this.wakeQueued = queued;
    queued.catch(() => { if (this.wakeQueued === queued) this.wakeQueued = null; });
    return queued;
  }

  getState(): Promise<HubState> {
    return this.enqueue(async (memory) => snapshot(memory.state));
  }

  async run(command: HubCommand): Promise<HubCommandResult | HubReport> {
    try {
      return await this.enqueue((memory) => this.execute(memory, command));
    } catch (error) {
      const memory = await this.load();
      return { ok: false, code: 'CLIENT_FAILED', message: messageOf(error), state: snapshot(memory.state) };
    }
  }

  settled(): Promise<void> {
    const seen = this.queue;
    return seen.then(() => (this.queue === seen ? undefined : this.settled()));
  }

  // ---- the queue ----

  private load(): Promise<Memory> {
    this.memory ??= loadMemory(this.platform, this.options.productId, CLIENT_VERSION, this.enabled);
    return this.memory;
  }

  /** Runs tasks one after another; the state is saved after each. */
  private enqueue<T>(task: (memory: Memory) => Promise<T>): Promise<T> {
    const run = this.queue.then(async () => {
      const memory = await this.load();
      try {
        return await task(memory);
      } finally {
        await saveMemory(this.platform, memory);
      }
    });
    this.queue = run.catch(() => undefined);
    return run;
  }

  private pass(check: Check): Promise<HubState> {
    return this.enqueue(async (memory) => {
      await this.doPass(memory, check, true);
      return snapshot(memory.state);
    });
  }

  // ---- commands from pages ----

  private async execute(memory: Memory, command: HubCommand): Promise<HubCommandResult | HubReport> {
    const { state } = memory;
    const answer = (outcome: Outcome): HubCommandResult =>
      outcome.ok ? { ok: true, state: snapshot(state) } : { ...outcome, state: snapshot(state) };

    switch (command.command) {
      case 'state':
        return answer(DONE);

      case 'check': {
        const checked = await this.doPass(memory, 'force', true);
        return answer(checked ?? this.hubRefusal(memory) ?? DONE);
      }

      case 'update': {
        const force = command.force === true;
        const checked = await this.doPass(memory, isVersion(state.latestVersion) ? 'no' : 'force', false);
        if (this.reloading) return answer(DONE);
        if (state.phase === 'reload_pending') return answer(await this.reload(memory, force, true));
        const hub = this.hubRefusal(memory);
        if (hub) return answer(hub);
        if (checked && !checked.ok) return answer(checked);
        return answer(await this.startUpdate(memory, force, true));
      }

      case 'reload': {
        await this.doPass(memory, 'no', false);
        if (this.reloading) return answer(DONE);
        return answer(await this.reload(memory, command.force === true, true));
      }

      case 'updateHub': {
        const checked = await this.doPass(memory, isVersion(state.hub.latestVersion) ? 'no' : 'force', false);
        const hub = this.hubRefusal(memory);
        if (hub && state.hub.status !== 'outdated') return answer(hub);
        if (checked && !checked.ok) return answer(checked);
        return answer(await this.updateHub(memory));
      }

      case 'setAutoUpdate':
        await this.chooseHere(memory, EXTENSION, command.value === true);
        return answer(DONE);

      case 'bind': {
        if (!this.enabled) return answer(refused('READ_ONLY', 'This build only reads the hub state.'));
        if (!(await this.refresh(memory))) return answer(this.hubRefusal(memory) ?? refused('HUB_FAILING', 'Extension Hub does not answer.'));
        if (!state.connected) return answer(refused('NOT_CONNECTED', 'The extension is not connected in Extension Hub.'));
        return answer(await this.proveFolder(memory, null));
      }

      case 'dismissLastUpdate':
        state.lastUpdate = null;
        return answer(DONE);

      case 'report':
        return { ok: true, report: this.report(memory) };

      case 'updateComponent': {
        const known = componentById(state, command.componentId);
        const checked = await this.doPass(memory, known && isVersion(known.latestVersion) ? 'no' : 'force', false);
        if (this.reloading) return answer(DONE);
        const hub = this.hubRefusal(memory);
        if (hub) return answer(hub);
        if (checked && !checked.ok) return answer(checked);
        return answer(await this.startComponent(memory, command.componentId, command.install === true, command.force === true, true));
      }

      case 'dismissComponent': {
        await this.doPass(memory, 'no', false);
        if (this.reloading) return answer(DONE);
        const hub = this.hubRefusal(memory);
        if (hub) return answer(hub);
        return answer(await this.dismissComponent(memory, command.componentId));
      }

      case 'setComponentAutoUpdate': {
        const id = command.componentId;
        if (typeof id !== 'string' || !COMPONENT_ID.test(id) || id === EXTENSION) return answer(refused('COMPONENT_UNKNOWN', 'This extension has no such component.'));
        await this.chooseHere(memory, id, command.value === true);
        return answer(DONE);
      }

      default:
        return answer(refused('COMMAND_UNKNOWN', 'The client does not know this command.'));
    }
  }

  // ---- automatic updates: one choice, kept by the hub ----

  /** The switch of the extension. The pass takes the choice to the hub and, when it is on, acts on it. */
  private async chooseHere(memory: Memory, target: string, value: boolean): Promise<void> {
    this.obey(memory, target, value);
    const { unsent } = memory.settings;
    if (this.enabled && !unsent.includes(target)) unsent.push(target);
    await this.doPass(memory, value ? 'due' : 'no', value);
  }

  private obey(memory: Memory, target: string, value: boolean): void {
    const { state, settings, internal } = memory;
    if (target === EXTENSION) {
      if (settings.autoUpdate !== value) this.log(memory, 'settings.autoUpdate', { value });
      settings.autoUpdate = value;
      state.autoUpdate = value;
      if (!value && internal.waiting?.what === 'update') {
        internal.waiting = null;
        state.waitingFor = [];
      }
      return;
    }
    if ((settings.componentAutoUpdate[target] !== false) !== value) this.log(memory, 'settings.componentAutoUpdate', { component: target, value });
    settings.componentAutoUpdate[target] = value;
    const component = componentById(state, target);
    if (component) {
      component.autoUpdate = value;
      if (!value) component.waitingFor = [];
    }
    if (!value && internal.waiting?.what === 'component' && internal.waiting.component === target) internal.waiting = null;
  }

  /**
   * The hub's word counts, except for a choice made here that it has not
   * heard yet. "Off" from the time before the hub kept the choice is told to
   * it once. A hub that sends no `autoUpdates` leaves the choice here.
   */
  private async agree(memory: Memory, answer: HubAnswer): Promise<void> {
    const kept = answer.autoUpdates;
    if (!this.enabled || !isObject(kept)) return;
    const { settings, internal } = memory;
    for (const target of [EXTENSION, ...Object.keys(memory.state.components)]) {
      const here = target === EXTENSION ? settings.autoUpdate : settings.componentAutoUpdate[target] !== false;
      const there = typeof kept[target] === 'boolean' ? kept[target] : null;
      const unsent = settings.unsent.includes(target);
      if (there !== here && (unsent || (there === null && !here && internal.folderProven))) {
        try {
          await this.bridge.call('auto_update', { target, value: here });
        } catch (error) {
          // Not an error to show: the choice holds here and is sent at the next contact.
          this.log(memory, 'auto_update.failed', { target, code: error instanceof HubError ? error.code : messageOf(error) });
          continue;
        }
      } else if (there !== null && !unsent) this.obey(memory, target, there);
      if (unsent) settings.unsent = settings.unsent.filter((entry) => entry !== target);
    }
  }

  /** Tells the hub with every question that this client obeys its choice: only then the hub shows a switch. */
  private ask(action: 'status' | 'hello' | 'check', fields: Record<string, unknown> = {}): Promise<HubAnswer> {
    return this.bridge.call(action, this.enabled ? { ...fields, obeysAutoUpdates: this.platform.manifestVersion() } : fields);
  }

  /** Why nothing can be asked of the hub right now, if so. */
  private hubRefusal(memory: Memory): Outcome | null {
    switch (memory.state.hub.status) {
      case 'ok':
        return null;
      case 'missing':
        return refused('HUB_MISSING', 'Extension Hub is not installed.');
      case 'forbidden':
        return refused('HUB_FORBIDDEN', 'Extension Hub does not accept this extension.');
      case 'outdated':
        return refused('HUB_OUTDATED', 'Extension Hub has to be updated first.');
      default:
        return refused('HUB_FAILING', 'Extension Hub does not answer.');
    }
  }

  // ---- one pass ----

  /** Returns what the check came to, when one was made. */
  private async doPass(memory: Memory, check: Check, automatic: boolean): Promise<Outcome | null> {
    if (this.reloading) return null;
    const { state } = memory;
    try {
      await this.noteRun(memory);
      await this.ensureAlarms();

      const answer = await this.refresh(memory);
      await this.lookAtFolder(memory);
      if (answer) await this.confirmIfActivated(memory, answer);

      // Newer files are already in the folder: no hub is needed to pick them up.
      if (this.enabled && state.phase === 'reload_pending') {
        await this.reload(memory, false, false);
        if (this.reloading) return null;
      }
      const seen = state.diskVersion;
      if (!answer) {
        // A hub that crashed or hung is asked again soon; one that is absent is not.
        if (state.hub.status === 'failing') await this.retryLater(memory);
        return null;
      }

      await this.proveFolderIfNeeded(memory);
      let checked: Outcome | null = null;
      const wanted = check === 'force' || check === 'now' || (check === 'due' && this.checkDue(memory));
      if (wanted && (this.enabled || check === 'force')) checked = await this.check(memory, check === 'force');
      if (automatic) await this.act(memory);
      if (this.reloading) return checked;
      // The folder was replaced while this pass was asking the hub.
      if (this.enabled && state.phase === 'reload_pending' && state.diskVersion !== seen) {
        await this.reload(memory, false, false);
        if (this.reloading) return checked;
      }
      await this.keepOperationAlarm(memory);
      // The moment between two folders, or a damaged one: nothing else would look again.
      if (state.diskVersion === null) await this.retryLater(memory);
      return checked;
    } catch (error) {
      this.log(memory, 'pass.failed', { message: messageOf(error) });
      return refused('CLIENT_FAILED', messageOf(error));
    }
  }

  /** The retry alarm: pages may still be busy, and then the hub is not bothered. */
  private async retry(memory: Memory): Promise<void> {
    if (this.reloading) return;
    const waiting = memory.internal.waiting;
    if (waiting) {
      const id = waiting.component;
      const component = waiting.what === 'component' ? componentById(memory.state, id) : null;
      const reasons = waiting.what === 'component' ? await this.componentReasons(id ?? '') : await this.reasons();
      if (reasons.length > 0) {
        if (waiting.what !== 'component') memory.state.waitingFor = reasons;
        else if (component) component.waitingFor = reasons;
        await this.waitForPages(memory, waiting.what, id);
        return;
      }
    }
    await this.doPass(memory, 'now', true);
  }

  private async noteRun(memory: Memory): Promise<void> {
    if (this.noted) return;
    this.noted = true;
    const { state, internal } = memory;
    const running = this.platform.manifestVersion();
    state.runningVersion = running;
    const previous = internal.lastRunVersion;
    if (internal.reload && sameVersion(internal.reload.target, running)) internal.reload = null;
    if (previous === running) return;
    if (previous !== null && this.enabled) {
      state.lastUpdate = { version: running, previousVersion: previous, at: this.platform.now() };
      state.waitingFor = [];
      internal.waiting = null;
      this.log(memory, 'version.changed', { from: previous, to: running });
      await this.hook('afterUpdate', () => this.options.afterUpdate?.({ version: running, previousVersion: previous }), memory);
    }
    // Written after the hook: a worker stopped half-way calls it again.
    internal.lastRunVersion = running;
  }

  private async ensureAlarms(): Promise<void> {
    if (!this.enabled) {
      // A build that only reads must not be woken by alarms of a release build.
      for (const name of [CHECK_ALARM, RETRY_ALARM, OPERATION_ALARM])
        if (await this.platform.alarmGet(name)) await this.platform.alarmClear(name);
      return;
    }
    // Creating an alarm that exists would push the check back on every wake-up.
    const existing = await this.platform.alarmGet(CHECK_ALARM);
    if (existing && existing.periodInMinutes === this.interval) return;
    await this.platform.alarmCreate(CHECK_ALARM, {
      delayInMinutes: this.interval * (0.5 + 0.5 * this.platform.random()),
      periodInMinutes: this.interval,
    });
  }

  private async readDiskVersion(): Promise<string | null> {
    const manifest = await this.platform.readExtensionFile('manifest.json');
    if (manifest === null) return null;
    try {
      const parsed: unknown = JSON.parse(manifest);
      return isObject(parsed) && isVersion(parsed.version) ? parsed.version : null;
    } catch {
      return null;
    }
  }

  /**
   * Reads the version in the folder and compares it with what the hub said.
   * Always after an answer of the hub, never before: the hub names a finished
   * replacement only once the files are in place, so a version read later is
   * never older than the operation. Read earlier, it can be, and the finished
   * update then looks like one this browser already runs.
   */
  private async lookAtFolder(memory: Memory): Promise<void> {
    memory.state.diskVersion = await this.readDiskVersion();
    this.settlePhase(memory);
  }

  /** Asks the hub what it knows. Null when it could not be asked. */
  private async refresh(memory: Memory): Promise<HubAnswer | null> {
    try {
      const answer = await this.ask('status');
      this.takeStatus(memory, answer);
      await this.agree(memory, answer);
      return answer;
    } catch (error) {
      this.fail(memory, 'status', error);
      if (memory.state.hub.status === 'missing') await this.askReleases(memory);
      return null;
    }
  }

  /** The answer of `status` and `hello`. */
  private takeStatus(memory: Memory, answer: HubAnswer): void {
    const { state, internal } = memory;
    const hub = state.hub;
    const before = hub.update;
    hub.version = text(answer.hubVersion) ?? hub.version;
    hub.update = hubUpdateOf(answer.hubUpdate);
    if (hub.version && hub.latestVersion && isVersion(hub.version) && isVersion(hub.latestVersion)
      && compareVersions(hub.latestVersion, hub.version) <= 0) hub.updateAvailable = false;
    const tooOld = hub.version !== null && hub.requiredVersion !== null && isVersion(hub.version) && isVersion(hub.requiredVersion)
      && compareVersions(hub.version, hub.requiredVersion) < 0;
    hub.status = tooOld ? 'outdated' : 'ok';
    if (!tooOld) hub.requiredVersion = null;
    // The hub has just updated itself: what it said about releases is stale.
    if (hubUpdateRuns(before) && hub.update?.status === 'succeeded') internal.checkTriedAt = null;
    state.releaseWithoutHub = null;
    if (state.error && (state.error.action === 'status' || /^HUB_(MISSING|FORBIDDEN|FAILING|OUTDATED)$/.test(state.error.code))) state.error = null;

    state.connected = answer.connected === true;
    this.takeComponents(memory, answer.components);
    if (!state.connected) {
      state.bindingVerified = false;
      state.installedVersion = null;
      state.skippedVersion = null;
      state.operation = null;
      state.updateAvailable = false;
      return;
    }
    state.bindingVerified = answer.bindingVerified === true;
    state.installedVersion = text(answer.installedVersion);
    state.skippedVersion = text(answer.skippedVersion);
    state.operation = operationOf(answer.operation);
    if (state.installedVersion && state.latestVersion && isVersion(state.installedVersion) && isVersion(state.latestVersion)
      && compareVersions(state.latestVersion, state.installedVersion) <= 0) state.updateAvailable = false;

    const operation = state.operation;
    if (operation?.status === 'failed' && operation.errorCode !== 'CONFIRMATION_EXPIRED'
      && internal.failedOperationId !== operation.operationId) {
      internal.failedOperationId = operation.operationId;
      if (operation.version) this.countFailure(memory, operation.version);
      this.log(memory, 'update.failed', { operation: operation.operationId, code: operation.errorCode });
    }
    if (operation?.status === 'succeeded') internal.failure = null;
  }

  /** The `components` field of status, hello and check. A hub without it (or a product without any) has none. */
  private takeComponents(memory: Memory, value: unknown): void {
    const { state, settings, internal } = memory;
    const previous = state.components;
    const components: Record<string, HubComponent> = {};
    if (state.connected && isObject(value)) {
      for (const [id, raw] of Object.entries(value)) {
        if (!COMPONENT_ID.test(id)) continue;
        const known = Object.prototype.hasOwnProperty.call(previous, id) ? previous[id] : undefined;
        const component = componentOf(raw, settings.componentAutoUpdate[id] !== false, known);
        if (component) components[id] = component;
      }
    }
    state.components = components;

    for (const [id, component] of Object.entries(components)) {
      const operation = component.operation;
      if (operation?.status === 'failed' && internal.componentFailedOperations[id] !== operation.operationId) {
        internal.componentFailedOperations[id] = operation.operationId;
        if (operation.version && !operation.install) this.countComponentFailure(memory, id, operation.version);
        this.log(memory, 'component.failed', { component: id, operation: operation.operationId, code: operation.errorCode });
      }
      if (operation?.status === 'succeeded') delete internal.componentFailures[id];
    }
    // Nothing is left to wait for: the component is gone, up to date or already updating.
    const waiting = internal.waiting;
    if (waiting?.what === 'component') {
      const component = componentById(state, waiting.component);
      if (!component || component.waitingFor.length === 0 || !component.autoUpdate) internal.waiting = null;
    }
  }

  private settlePhase(memory: Memory): void {
    const { state } = memory;
    const operation = state.operation;
    const disk = state.diskVersion;
    if (operation && OPERATION_IN_FLIGHT.has(operation.status)) state.phase = 'updating';
    else if (disk !== null && !sameVersion(disk, state.runningVersion)) state.phase = 'reload_pending';
    else if (operation?.status === 'recovery_required') state.phase = 'needs_hub';
    else if (operation?.status === 'failed' && !sameVersion(operation.version, state.runningVersion)) state.phase = 'failed';
    else state.phase = 'idle';
    if (state.phase !== 'reload_pending' && memory.internal.waiting?.what === 'reload') {
      memory.internal.waiting = null;
      state.waitingFor = [];
    }
  }

  // ---- confirmation ----

  /**
   * The hub replaced the folder and waits to hear that the browser runs the
   * new version. Asked at every worker start, not only after an install event:
   * an unpacked extension gets that event at every reload.
   */
  private async confirmIfActivated(memory: Memory, answer: HubAnswer): Promise<void> {
    const { state } = memory;
    const operation = state.operation;
    if (!this.enabled || !operation || !operation.version) return;
    const waits = operation.status === 'awaiting_confirmation'
      || (operation.status === 'failed' && operation.errorCode === 'CONFIRMATION_EXPIRED');
    if (!waits || !sameVersion(operation.version, state.runningVersion)) return;

    // Only a browser that loads the replaced folder can read this file.
    const proofFile = isObject(answer.operation) ? answer.operation.confirmProofFile : null;
    const proof = await readProof(this.platform, proofFile);
    if (proof === null) {
      this.log(memory, 'confirm.no_proof', { operation: operation.operationId });
      return;
    }
    try {
      await this.bridge.call('confirm', { operationId: operation.operationId, version: operation.version, proof });
      operation.status = 'succeeded';
      operation.errorCode = null;
      state.bindingVerified = true;
      state.folderMismatch = false;
      state.error = null;
      memory.internal.folderProven = true;
      memory.internal.failure = null;
      this.settlePhase(memory);
      this.log(memory, 'confirm.done', { operation: operation.operationId, version: operation.version });
    } catch (error) {
      this.fail(memory, 'confirm', error);
    }
  }

  // ---- folder proof ----

  private async proveFolderIfNeeded(memory: Memory): Promise<void> {
    const { state, internal } = memory;
    // A component worker holds the product: the hub places no proof until it is done.
    if (!this.enabled || !state.connected || state.phase === 'updating' || componentRuns(state)) return;
    const stray = this.strayOperation(memory);
    if (!stray && internal.folderProven) return;
    const now = this.platform.now();
    const wait = state.folderMismatch ? MISMATCH_RETRY_MS : PROOF_RETRY_MS;
    if (internal.proofTriedAt !== null && now >= internal.proofTriedAt && now - internal.proofTriedAt < wait) return;
    await this.proveFolder(memory, stray);
  }

  /**
   * An update that waits for a confirmation nobody can give: the managed
   * folder no longer holds that version, and this browser runs what it holds.
   */
  private strayOperation(memory: Memory): HubOperation | null {
    const { state } = memory;
    const operation = state.operation;
    if (operation?.status !== 'awaiting_confirmation' || !operation.version || state.diskVersion === null) return null;
    if (sameVersion(operation.version, state.runningVersion) || sameVersion(operation.version, state.diskVersion)) return null;
    return sameVersion(state.installedVersion, state.diskVersion) ? operation : null;
  }

  /** A fresh nonce from a file the hub has just placed in the managed folder. */
  private async freshProof(memory: Memory): Promise<{ proof: string } | { code: string; message: string }> {
    const hello = await this.ask('hello');
    this.takeStatus(memory, hello);
    await this.agree(memory, hello);
    await this.lookAtFolder(memory);
    if (!memory.state.connected) return { code: 'NOT_CONNECTED', message: 'The extension is not connected in Extension Hub.' };
    if (text(hello.proofFile) === null)
      return { code: 'PROOF_UNAVAILABLE', message: 'Extension Hub could not write to the extension folder just now.' };
    const proof = await readProof(this.platform, hello.proofFile);
    return proof === null
      ? { code: 'FOLDER_NOT_LOADED', message: 'The browser loads this extension from another folder than Extension Hub manages.' }
      : { proof };
  }

  private noteFolder(memory: Memory, loaded: boolean): void {
    memory.state.folderMismatch = !loaded;
    memory.internal.folderProven = loaded;
    if (loaded) {
      memory.state.bindingVerified = true;
      memory.internal.proofTriedAt = null;
    }
  }

  private async proveFolder(memory: Memory, stray: HubOperation | null): Promise<Outcome> {
    memory.internal.proofTriedAt = this.platform.now();
    try {
      const fresh = await this.freshProof(memory);
      if (!('proof' in fresh)) {
        if (fresh.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
        this.log(memory, 'bind.refused', { code: fresh.code });
        return refused(fresh.code, fresh.message);
      }
      if (stray) {
        await this.bridge.call('abandon', { operationId: stray.operationId, reason: 'RELOAD_VERSION_MISMATCH', proof: fresh.proof });
        if (memory.state.operation?.operationId === stray.operationId) {
          memory.state.operation.status = 'failed';
          memory.state.operation.errorCode = 'RELOAD_VERSION_MISMATCH';
        }
        memory.internal.failedOperationId = stray.operationId;
        if (stray.version) this.countFailure(memory, stray.version);
        this.log(memory, 'abandon.done', { operation: stray.operationId });
      } else {
        await this.bridge.call('bind', { proof: fresh.proof });
        this.log(memory, 'bind.done');
      }
      this.noteFolder(memory, true);
      this.settlePhase(memory);
      return DONE;
    } catch (error) {
      if (error instanceof HubError && error.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
      return this.fail(memory, stray ? 'abandon' : 'bind', error);
    }
  }

  // ---- checking ----

  private checkDue(memory: Memory): boolean {
    const tried = memory.internal.checkTriedAt;
    const now = this.platform.now();
    return tried === null || now < tried || now - tried >= this.interval * MINUTE;
  }

  private async check(memory: Memory, force: boolean): Promise<Outcome> {
    const { state, internal } = memory;
    const installedBefore = state.installedVersion;
    internal.checkTriedAt = this.platform.now();
    let answer: HubAnswer;
    try {
      answer = await this.ask('check', force ? { force: true } : {});
    } catch (error) {
      await this.retryLater(memory);
      return this.fail(memory, 'check', error);
    }

    state.connected = answer.connected === true;
    this.takeComponents(memory, answer.components);
    state.installedVersion = text(answer.installedVersion);
    state.latestVersion = text(answer.latestVersion);
    state.notes = text(answer.notes);
    state.publishedAt = text(answer.publishedAt);
    state.size = typeof answer.size === 'number' ? answer.size : null;
    state.updateAvailable = answer.updateAvailable === true;
    state.skippedVersion = text(answer.skippedVersion);
    state.feedStale = answer.stale === true;
    state.feedError = text(answer.feedError);
    state.checkedAt = this.platform.now();

    const hub = isObject(answer.hub) ? answer.hub : {};
    state.hub.version = text(hub.version) ?? text(answer.hubVersion) ?? state.hub.version;
    state.hub.latestVersion = text(hub.latestVersion);
    state.hub.updateAvailable = hub.updateAvailable === true;
    state.hub.feedError = text(hub.feedError);
    state.hub.requiredVersion = text(answer.requiredHubVersion);
    // The release exists, but this hub is too old to install it.
    state.hub.status = state.feedError === 'HUB_TOO_OLD' ? 'outdated' : 'ok';
    if (state.error?.action === 'check') state.error = null;
    this.log(memory, 'check.done', {
      latest: state.latestVersion, available: state.updateAvailable, feedError: state.feedError, hubLatest: state.hub.latestVersion,
    });

    await this.agree(memory, answer);
    if (state.feedError !== null && state.feedError !== 'HUB_TOO_OLD') await this.retryLater(memory);
    else internal.retryStep = 0;
    // The folder was replaced meanwhile; this answer does not say by what.
    if (state.installedVersion !== installedBefore && await this.refresh(memory)) await this.lookAtFolder(memory);
    return DONE;
  }

  /** The next attempt after a failed check: 1, 2, 5, 10, then every 30 minutes. */
  private async retryLater(memory: Memory): Promise<void> {
    if (!this.enabled) return;
    const step = Math.min(memory.internal.retryStep, RETRY_MINUTES.length - 1);
    memory.internal.retryStep += 1;
    await this.scheduleRetry(RETRY_MINUTES[step] ?? 30);
  }

  /** Never moves an earlier retry further away. */
  private async scheduleRetry(minutes: number): Promise<void> {
    const now = this.platform.now();
    const when = now + minutes * MINUTE;
    const existing = await this.platform.alarmGet(RETRY_ALARM);
    if (existing && existing.scheduledTime > now && existing.scheduledTime <= when) return;
    await this.platform.alarmCreate(RETRY_ALARM, { when });
  }

  // ---- what happens on its own ----

  private async act(memory: Memory): Promise<void> {
    const { state, settings, internal } = memory;
    if (!this.enabled || this.reloading) return;
    if (state.hub.status !== 'ok' && state.hub.status !== 'outdated') return;
    // One thing at a time: the hub refuses a second update while one runs.
    if (state.phase === 'updating' || hubUpdateRuns(state.hub.update) || componentRuns(state)) return;

    if (settings.autoUpdate) {
      // The hub first: a release may need a newer one.
      const now = this.platform.now();
      const hubTried = internal.hubUpdateTriedAt;
      if (state.hub.updateAvailable && (hubTried === null || now < hubTried || now - hubTried >= HUB_UPDATE_RETRY_MS)) {
        await this.updateHub(memory);
        if (hubUpdateRuns(state.hub.update)) return;
      }
      if (state.hub.status !== 'ok') return;
      await this.actExtension(memory);
    }
    if (state.hub.status === 'ok') await this.actComponents(memory);
  }

  private async actExtension(memory: Memory): Promise<void> {
    const { state } = memory;
    if (!state.connected || !state.updateAvailable || (state.phase !== 'idle' && state.phase !== 'failed')) return;
    // Updating a folder this browser does not load is another browser's business.
    if (state.folderMismatch) return;
    // The hub starts nothing new until the last replacement is confirmed or expires.
    if (state.operation?.status === 'awaiting_confirmation') return;
    const hold = this.failureHold(memory);
    if (hold > 0) {
      await this.scheduleRetry(Math.ceil(hold / MINUTE));
      return;
    }
    const started = await this.startUpdate(memory, false, false);
    if (started.ok || started.code === 'BUSY') return;
    if (TRANSIENT.has(started.code)) await this.retryLater(memory);
    else if (state.latestVersion) await this.scheduleRetry(this.countFailure(memory, state.latestVersion));
  }

  /**
   * A newer component is installed silently, through its maintenance
   * service, when the user has not turned that off. A component that needs
   * the interactive Setup or waits for repair is left to the user.
   */
  private async actComponents(memory: Memory): Promise<void> {
    const { state } = memory;
    if (!state.connected || state.folderMismatch || (state.phase !== 'idle' && state.phase !== 'failed')) return;
    if (state.operation?.status === 'awaiting_confirmation' || hubUpdateRuns(state.hub.update) || componentRuns(state)) return;
    for (const [id, component] of Object.entries(state.components)) {
      if (!component.autoUpdate || !component.updateAvailable || !component.brokerAvailable || component.needsFullSetup) continue;
      if (component.requiredHubVersion !== null || component.operation?.status === 'recovery_required') continue;
      const version = component.latestVersion;
      if (!isVersion(version)) continue;
      const hold = this.componentFailureHold(memory, id, version);
      if (hold > 0) {
        await this.scheduleRetry(Math.ceil(hold / MINUTE));
        continue;
      }
      const started = await this.startComponent(memory, id, false, false, false);
      if (started.ok || started.code === 'BUSY') return;
      if (TRANSIENT.has(started.code)) await this.retryLater(memory);
      else await this.scheduleRetry(this.countComponentFailure(memory, id, version));
      return;
    }
  }

  /** Counts a failed automatic update; returns the minutes to wait before the next. */
  private countFailure(memory: Memory, version: string): number {
    memory.internal.failure = this.nextFailure(memory.internal.failure, version);
    return failureMinutes(memory.internal.failure);
  }

  private countComponentFailure(memory: Memory, id: string, version: string): number {
    const failure = this.nextFailure(memory.internal.componentFailures[id] ?? null, version);
    memory.internal.componentFailures[id] = failure;
    return failureMinutes(failure);
  }

  private nextFailure(previous: FailureCount | null, version: string): FailureCount {
    return { version, count: previous && previous.version === version ? previous.count + 1 : 1, at: this.platform.now() };
  }

  /** Milliseconds until the release that failed may be tried again; zero when it may. */
  private failureHold(memory: Memory): number {
    return this.holdOf(memory.internal.failure, memory.state.latestVersion);
  }

  private componentFailureHold(memory: Memory, id: string, version: string): number {
    return this.holdOf(memory.internal.componentFailures[id] ?? null, version);
  }

  private holdOf(failure: FailureCount | null, version: string | null): number {
    if (!failure || failure.version !== version) return 0;
    const wait = failureMinutes(failure) * MINUTE;
    const now = this.platform.now();
    return now >= failure.at && now - failure.at < wait ? failure.at + wait - now : 0;
  }

  // ---- updating ----

  private async startUpdate(memory: Memory, force: boolean, manual: boolean): Promise<Outcome> {
    const { state } = memory;
    if (!this.enabled) return refused('READ_ONLY', 'This build only reads the hub state.');
    if (!state.connected) return refused('NOT_CONNECTED', 'The extension is not connected in Extension Hub.');
    if (state.phase === 'updating') return DONE;
    // The component worker holds the product in the hub until it is done.
    if (componentRuns(state)) return refused('UPDATE_IN_PROGRESS', 'A component update has to finish first.');
    const version = state.latestVersion;
    if (!state.updateAvailable || !isVersion(version)) return refused('NOTHING_TO_DO', 'There is no newer release to install.');

    // First question about busy pages; the second comes before the reload.
    if (!force) {
      const reasons = await this.reasons();
      if (reasons.length > 0) {
        state.waitingFor = reasons;
        if (memory.settings.autoUpdate) await this.waitForPages(memory, 'update');
        return refused('BUSY', 'Pages of the extension are busy.', reasons);
      }
    }
    state.waitingFor = [];
    memory.internal.waiting = null;

    try {
      await this.hook('beforeUpdate', () => this.options.beforeUpdate?.({ version }), memory);
      const fresh = await this.freshProof(memory);
      if (!('proof' in fresh)) {
        if (fresh.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
        return this.fail(memory, 'apply', new HubError(fresh.code, fresh.message));
      }
      // The hub window or another browser was faster.
      const phase = memory.state.phase;
      if (phase === 'updating') {
        await this.keepOperationAlarm(memory);
        this.pollSoon();
        return DONE;
      }
      if (phase === 'reload_pending') return await this.reload(memory, force, manual);
      // Turned off in the hub since the pass began.
      if (!manual && !memory.settings.autoUpdate) return DONE;
      const operationId = this.platform.uuid();
      const answer = await this.bridge.call('apply', { operationId, version, proof: fresh.proof });
      state.operation = {
        operationId: text(answer.operationId) ?? operationId,
        status: text(answer.status) ?? 'queued',
        version: text(answer.version) ?? version,
        errorCode: null,
        previousVersion: state.installedVersion,
        canRollback: false,
        rollbackVersion: null,
      };
      state.phase = 'updating';
      state.error = null;
      this.noteFolder(memory, true);
      this.log(memory, 'apply.started', { operation: state.operation.operationId, version, manual });
      await this.keepOperationAlarm(memory);
      this.pollSoon();
      return DONE;
    } catch (error) {
      if (error instanceof HubError) {
        if (error.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
        if (error.code === 'HUB_TOO_OLD') state.hub.status = 'outdated';
        // The hub knows another latest release than this client does.
        if (error.code === 'VERSION_MISMATCH' || error.code === 'UPDATE_NOT_NEWER') memory.internal.checkTriedAt = null;
      }
      return this.fail(memory, 'apply', error);
    }
  }

  private async updateHub(memory: Memory): Promise<Outcome> {
    const { state } = memory;
    if (!this.enabled) return refused('READ_ONLY', 'This build only reads the hub state.');
    if (hubUpdateRuns(state.hub.update)) return DONE;
    memory.internal.hubUpdateTriedAt = this.platform.now();
    const operationId = this.platform.uuid();
    try {
      const answer = await this.bridge.call('hub_update', { operationId });
      state.hub.update = hubUpdateOf(answer.hubUpdate)
        ?? { operationId, status: 'queued', version: state.hub.latestVersion, errorCode: null };
      this.log(memory, 'hub_update.started', { version: state.hub.update.version });
      await this.keepOperationAlarm(memory);
      this.pollSoon();
      return DONE;
    } catch (error) {
      if (error instanceof HubError && error.code === 'HUB_UP_TO_DATE') {
        state.hub.updateAvailable = false;
        return refused('NOTHING_TO_DO', 'Extension Hub is already up to date.');
      }
      return this.fail(memory, 'hub_update', error);
    }
  }

  // ---- components ----

  /**
   * Starts a component update; `install` asks for the interactive full Setup.
   * The hub reads the catalog itself and checks the version this client saw.
   */
  private async startComponent(memory: Memory, id: string, install: boolean, force: boolean, manual: boolean): Promise<Outcome> {
    const { state, internal } = memory;
    if (!this.enabled) return refused('READ_ONLY', 'This build only reads the hub state.');
    if (!state.connected) return refused('NOT_CONNECTED', 'The extension is not connected in Extension Hub.');
    const component = componentById(state, id);
    if (!component) return refused('COMPONENT_UNKNOWN', 'Extension Hub knows no such component of this extension.');
    if (component.operation && COMPONENT_IN_FLIGHT.has(component.operation.status)) return DONE;
    if (componentRuns(state) || state.phase === 'updating' || state.operation?.status === 'awaiting_confirmation')
      return refused('UPDATE_IN_PROGRESS', 'Another update has to finish first.');
    if (hubUpdateRuns(state.hub.update)) return refused('HUB_UPDATING', 'Extension Hub is updating itself.');
    if (component.requiredHubVersion !== null) return refused('HUB_OUTDATED', 'Extension Hub has to be updated first.');
    const version = component.latestVersion;
    if (!isVersion(version) || (!install && !component.updateAvailable))
      return refused('NOTHING_TO_DO', 'There is no newer version of this component to install.');

    if (!force) {
      const reasons = await this.componentReasons(id);
      if (reasons.length > 0) {
        component.waitingFor = reasons;
        if (component.autoUpdate && !install) await this.waitForPages(memory, 'component', id);
        return refused('BUSY', 'Pages of the extension are busy.', reasons);
      }
    }
    component.waitingFor = [];
    if (internal.waiting?.what === 'component' && internal.waiting.component === id) internal.waiting = null;

    try {
      const fresh = await this.freshProof(memory);
      if (!('proof' in fresh)) {
        if (fresh.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
        return this.fail(memory, 'component_apply', new HubError(fresh.code, fresh.message));
      }
      if (!manual && componentById(state, id)?.autoUpdate === false) return DONE;
      const operationId = this.platform.uuid();
      const answer = await this.bridge.call('component_apply', { componentId: id, operationId, version, install, proof: fresh.proof });
      const operation: HubComponentOperation = {
        operationId: text(answer.operationId) ?? operationId,
        status: text(answer.status) ?? 'queued',
        version: text(answer.version) ?? version,
        errorCode: null,
        install,
        downloadedBytes: null,
        totalBytes: null,
      };
      // hello replaced the description: the operation goes on the current one.
      const current = componentById(state, id);
      if (current) {
        current.operation = operation;
        current.waitingFor = [];
      }
      if (state.error?.action.startsWith('component_')) state.error = null;
      this.noteFolder(memory, true);
      this.log(memory, 'component.started', { component: id, operation: operation.operationId, version, install, manual });
      await this.keepOperationAlarm(memory);
      this.pollSoon();
      return DONE;
    } catch (error) {
      if (error instanceof HubError) {
        if (error.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
        // The hub knows another latest version, or a newer hub is needed: ask again.
        if (['VERSION_MISMATCH', 'COMPONENT_NOT_NEWER', 'UPDATER_UPGRADE_REQUIRED'].includes(error.code)) internal.checkTriedAt = null;
      }
      return this.fail(memory, 'component_apply', error);
    }
  }

  /** Closes a failed component update, or one that waits for repair, in the hub's journal. */
  private async dismissComponent(memory: Memory, id: string): Promise<Outcome> {
    const { state } = memory;
    if (!this.enabled) return refused('READ_ONLY', 'This build only reads the hub state.');
    if (!state.connected) return refused('NOT_CONNECTED', 'The extension is not connected in Extension Hub.');
    const component = componentById(state, id);
    if (!component) return refused('COMPONENT_UNKNOWN', 'Extension Hub knows no such component of this extension.');
    const operation = component.operation;
    if (!operation || (operation.status !== 'failed' && operation.status !== 'recovery_required'))
      return refused('NOTHING_TO_DO', 'No failed component update waits to be closed.');
    try {
      const fresh = await this.freshProof(memory);
      if (!('proof' in fresh)) {
        if (fresh.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
        return this.fail(memory, 'component_dismiss', new HubError(fresh.code, fresh.message));
      }
      const answer = await this.bridge.call('component_dismiss', { componentId: id, operationId: operation.operationId, proof: fresh.proof });
      const current = componentById(state, id)?.operation;
      if (current?.operationId === operation.operationId) current.status = text(answer.status) ?? 'dismissed';
      if (state.error?.action.startsWith('component_')) state.error = null;
      this.noteFolder(memory, true);
      this.log(memory, 'component.dismissed', { component: id, operation: operation.operationId });
      return DONE;
    } catch (error) {
      if (error instanceof HubError && error.code === 'FOLDER_NOT_LOADED') this.noteFolder(memory, false);
      return this.fail(memory, 'component_dismiss', error);
    }
  }

  private async keepOperationAlarm(memory: Memory): Promise<void> {
    if (!this.enabled) return;
    const busy = memory.state.phase === 'updating' || hubUpdateRuns(memory.state.hub.update) || componentRuns(memory.state);
    const existing = await this.platform.alarmGet(OPERATION_ALARM);
    if (busy && !existing) await this.platform.alarmCreate(OPERATION_ALARM, { delayInMinutes: 1, periodInMinutes: 1 });
    if (!busy && existing) await this.platform.alarmClear(OPERATION_ALARM);
  }

  /** While this worker lives, an update is followed every two seconds; the alarm is the fallback. */
  private pollSoon(): void {
    if (this.polling) return;
    this.polling = true;
    const follow = async () => {
      try {
        for (let round = 0; round < FAST_POLL_LIMIT && !this.reloading; round += 1) {
          await this.platform.sleep(FAST_POLL_MS);
          const state = await this.pass('due');
          if (state.phase !== 'updating' && !hubUpdateRuns(state.hub.update) && !componentRuns(state)) break;
        }
      } finally {
        this.polling = false;
      }
    };
    follow().catch(() => undefined);
  }

  // ---- reloading ----

  /** Reloads the extension onto the files that are already in its folder. */
  private async reload(memory: Memory, force: boolean, manual: boolean): Promise<Outcome> {
    const { state, internal } = memory;
    if (!this.enabled) return refused('READ_ONLY', 'This build only reads the hub state.');
    const target = state.diskVersion;
    if (target === null || sameVersion(target, state.runningVersion))
      return refused('NOTHING_TO_DO', 'The extension already runs the files in its folder.');

    const guard = internal.reload?.target === target ? internal.reload : null;
    if (!manual && guard && guard.count >= MAX_RELOADS) {
      // The browser reloaded and still runs the old version: more reloads will not help.
      const message = 'The browser did not pick up the new files. Reload the extension on the extensions page.';
      if (state.error?.code !== 'RELOAD_NOT_APPLIED')
        state.error = { action: 'reload', code: 'RELOAD_NOT_APPLIED', message, at: this.platform.now() };
      return refused('RELOAD_NOT_APPLIED', message);
    }

    // Second question about busy pages: minutes may have passed since the first.
    if (!force) {
      const reasons = await this.reasons();
      if (reasons.length > 0) {
        state.waitingFor = reasons;
        await this.waitForPages(memory, 'reload');
        return refused('BUSY', 'Pages of the extension are busy.', reasons);
      }
    }
    state.waitingFor = [];
    internal.waiting = null;

    await this.hook('beforeReload', () => this.options.beforeReload?.({ from: state.runningVersion, to: target }), memory);
    internal.reload = { target, from: state.runningVersion, count: (guard?.count ?? 0) + 1, at: this.platform.now() };
    this.log(memory, 'reload', { from: state.runningVersion, to: target, manual });
    await saveMemory(this.platform, memory);
    this.reloading = true;
    this.platform.reload();
    return DONE;
  }

  private async waitForPages(memory: Memory, what: 'update' | 'reload' | 'component', component?: string): Promise<void> {
    const waiting = memory.internal.waiting;
    const same = waiting?.what === what && waiting.component === component ? waiting : null;
    const step = same ? Math.min(same.step + 1, WAIT_MINUTES.length - 1) : 0;
    memory.internal.waiting = component === undefined
      ? { what, since: same?.since ?? this.platform.now(), step }
      : { what, component, since: same?.since ?? this.platform.now(), step };
    await this.scheduleRetry(WAIT_MINUTES[step] ?? 5);
  }

  private reasons(): Promise<BusyReason[]> {
    const ask = this.options.busyReasons;
    return ask ? this.cleanReasons(() => ask()) : Promise.resolve([]);
  }

  private componentReasons(componentId: string): Promise<BusyReason[]> {
    const ask = this.options.componentBusyReasons;
    return ask ? this.cleanReasons(() => ask({ componentId })) : this.reasons();
  }

  private async cleanReasons(ask: () => BusyReason[] | Promise<BusyReason[]>): Promise<BusyReason[]> {
    try {
      const reasons = await ask();
      if (!Array.isArray(reasons)) return [];
      const known = new Set<string>();
      const result: BusyReason[] = [];
      for (const reason of reasons) {
        if (!isObject(reason) || typeof reason.id !== 'string' || reason.id === '' || known.has(reason.id)) continue;
        known.add(reason.id);
        result.push(typeof reason.label === 'string' && reason.label ? { id: reason.id, label: reason.label } : { id: reason.id });
      }
      return result;
    } catch {
      // A product that cannot say whether it is busy is treated as busy.
      return [{ id: 'busy-check-failed' }];
    }
  }

  // ---- without a hub ----

  /** Once a day: is there a release at all. Nothing is ever installed from this answer. */
  private async askReleases(memory: Memory): Promise<void> {
    const repository = this.options.releasesRepository;
    if (!this.enabled || !repository || !/^[A-Za-z0-9-]+\/[A-Za-z0-9._-]+$/.test(repository)) return;
    const { state, internal } = memory;
    const now = this.platform.now();
    if (internal.releaseAskedAt !== null && now >= internal.releaseAskedAt && now - internal.releaseAskedAt < RELEASE_ASK_MS) return;
    internal.releaseAskedAt = now;
    try {
      const release = await this.platform.fetchJson(`https://api.github.com/repos/${repository}/releases/latest`);
      const tag = isObject(release) ? text(release.tag_name) : null;
      const version = tag?.replace(/^v/, '') ?? null;
      state.releaseWithoutHub = isVersion(version) && compareVersions(version, state.runningVersion) > 0
        ? { version, checkedAt: now }
        : null;
      this.log(memory, 'releases.asked', { version });
    } catch (error) {
      this.log(memory, 'releases.failed', { message: messageOf(error) });
    }
  }

  // ---- small things ----

  private async hook(name: string, call: () => void | Promise<void> | undefined, memory: Memory): Promise<void> {
    const returned = new AbortController();
    try {
      await Promise.race([Promise.resolve().then(call), this.platform.sleep(HOOK_LIMIT_MS, returned.signal)]);
    } catch (error) {
      this.log(memory, 'hook.failed', { hook: name, message: messageOf(error) });
    } finally {
      returned.abort();
    }
  }

  private fail(memory: Memory, action: string, error: unknown): Outcome {
    const known = error instanceof HubError ? error : new HubError('CLIENT_FAILED', messageOf(error));
    if (known.unreachable) memory.state.hub.status = known.unreachable;
    memory.state.error = { action, code: known.code, message: known.message, at: this.platform.now() };
    this.log(memory, `${action}.failed`, { code: known.code });
    return refused(known.code, known.message);
  }

  private log(memory: Memory, event: string, detail: Record<string, unknown> = {}): void {
    memory.log.push({ ...detail, t: this.platform.now(), event });
  }

  private report(memory: Memory): string {
    const agent = (globalThis as { navigator?: { userAgent?: string } }).navigator?.userAgent ?? null;
    return JSON.stringify({
      generatedAt: new Date(this.platform.now()).toISOString(),
      clientVersion: CLIENT_VERSION,
      productId: this.options.productId,
      hostName: this.options.hostName,
      browser: agent,
      state: memory.state,
      settings: memory.settings,
      internal: memory.internal,
      log: memory.log,
    }, null, 2);
  }
}

function snapshot(state: HubState): HubState {
  return JSON.parse(JSON.stringify(state)) as HubState;
}

function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}
