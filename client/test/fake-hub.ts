// A hub made of plain objects, answering protocol v2 the way
// src/Hub/Protocol/V2.cs does: same fields, same order of refusals, same
// codes. The executor is driven by the test (swap, fail), so every moment of
// an update can be looked at.

export class Disk {
  private readonly folders = new Map<string, Map<string, string>>();

  folder(path: string): Map<string, string> {
    let files = this.folders.get(path);
    if (!files) {
      files = new Map();
      this.folders.set(path, files);
    }
    return files;
  }

  read(path: string, name: string): string | null {
    return this.folders.get(path)?.get(name) ?? null;
  }

  write(path: string, name: string, content: string): void {
    this.folder(path).set(name, content);
  }

  remove(path: string, name: string): void {
    this.folders.get(path)?.delete(name);
  }

  version(path: string): string | null {
    const manifest = this.read(path, 'manifest.json');
    if (manifest === null) return null;
    try {
      const version = (JSON.parse(manifest) as { version?: unknown }).version;
      return typeof version === 'string' ? version : null;
    } catch {
      return null;
    }
  }

  setVersion(path: string, version: string): void {
    this.write(path, 'manifest.json', JSON.stringify({ manifest_version: 3, name: 'Test', version }));
  }

  proofFiles(path: string): string[] {
    return [...this.folder(path).keys()].filter((name) => name.startsWith('hub-proof-'));
  }
}

export interface FakeFeed {
  version: string;
  notes?: string;
  publishedAt?: string;
  size?: number;
}

export interface Journal {
  operationId: string;
  status: string;
  version: string;
  errorCode: string | null;
  errorMessage: string | null;
  startedAt: number;
  lastProgressAt: number;
  previousVersion: string | null;
  confirmProofFile: string | null;
  confirmNonce: string | null;
  installPath: string;
  lastWorkingVersion: string | null;
}

/** components.json: the latest media player. */
export interface FakeCatalog {
  version: string;
  minUpdaterVersion?: string;
  apiMajor?: number;
}

export interface ComponentJournal {
  operationId: string;
  status: string;
  version: string;
  errorCode: string | null;
  install: boolean;
  downloadedBytes: number | null;
  totalBytes: number | null;
  updatedAt: number;
}

/** MovieList's media player as the hub reads it from the machine (SuiteInventory), its catalog and journal. */
export interface FakePlayer {
  installed: boolean;
  layoutValid: boolean;
  version: string | null;
  brokerAvailable: boolean;
  running: boolean | null;
  ready: boolean;
  port: number | null;
  /** components.json on the network; null means reading it fails with `catalogFailure`. */
  catalog: FakeCatalog | null;
  catalogFailure: string;
  /** The hub's verified copy on disk. */
  cache: (FakeCatalog & { checkedAt: number }) | null;
  journal: ComponentJournal | null;
  /** Operation ids whose work folder exists. */
  usedOperations: Set<string>;
}

interface ComponentFeedView {
  catalog: FakeCatalog | null;
  error: string | null;
  checkedAt: number | null;
}

export interface FakeProduct {
  id: string;
  host: string;
  /** Components: only MovieList's hub has one, the media player. Null for a product without components. */
  player: FakePlayer | null;
  config: { folder: string; bindingVerified: boolean; skippedVersion: string | null } | null;
  feed: FakeFeed | null;
  /** HTTP_404, FEED_INVALID, HUB_TOO_OLD, NETWORK_SLOW ... */
  feedError: string | null;
  feedStale: boolean;
  /** When the hub last read the feed successfully. */
  feedCheckedAt: number | null;
  requiredHubVersion: string | null;
  journal: Journal | null;
  proof: { file: string; nonce: string; folder: string; createdAt: number } | null;
  foreignState: boolean;
  /** The product mutex is held by another process. */
  locked: boolean;
  /** FolderRules refuses the folder with this code. */
  folderRefusal: string | null;
  executorFails: boolean;
  /** What was chosen in the window of the hub or in a browser; nothing until somebody does. */
  autoUpdates: Record<string, boolean>;
  /** The version of the extension whose client said that it obeys the choice. */
  obeyedSince: string | null;
}

export interface SelfUpdate {
  operationId: string;
  clientOperationId: string | null;
  status: string;
  version: string;
  errorCode: string | null;
  updatedAt: number;
}

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SECOND = 1000;
const PROOF_INTERVAL = 10 * SECOND;
const PROOF_LIFETIME = 10 * 60 * SECOND;
const CONFIRMATION_EXPIRY = 24 * 60 * 60 * SECOND;
const COMPONENT_FEED_AGE = 30 * 60 * SECOND;
const COMPONENT_PENDING = ['queued', 'downloading', 'replacing', 'installing', 'verifying', 'recovery_required'];
const COMPONENT_RUNNING = ['queued', 'downloading', 'replacing', 'installing', 'verifying'];

function compare(first: string, second: string): number {
  const a = first.split('.').map(Number);
  const b = second.split('.').map(Number);
  for (let index = 0; index < 4; index += 1) {
    const difference = (a[index] ?? 0) - (b[index] ?? 0);
    if (difference !== 0) return difference;
  }
  return 0;
}

/** The hub's serializer leaves null fields out, nested ones too. */
function withoutNulls(value: unknown): unknown {
  return JSON.parse(JSON.stringify(value, (_key, field: unknown) => (field === null ? undefined : field)));
}

export interface HubCall {
  action: string;
  request: Record<string, unknown>;
  answer: Record<string, unknown>;
}

export class FakeHub {
  version = '2.0.0';
  /** The hub's own feed. */
  hubFeed: { version: string } | null = { version: '2.0.0' };
  hubFeedError: string | null = null;
  selfUpdate: SelfUpdate | null = null;
  /** False makes it a hub before 2.2: it keeps no choice of automatic updates and does not know the action. */
  keepsAutoUpdates = true;
  /** Every request that reached the hub, with its answer. */
  readonly calls: HubCall[] = [];
  /** What happens on the machine right before the hub answers the next request of an action. Each runs once. */
  readonly before = new Map<string, () => void>();
  private readonly products = new Map<string, FakeProduct>();
  private counter = 0;

  constructor(readonly disk: Disk, private readonly now: () => number) {}

  addProduct(id: string, host: string): FakeProduct {
    const product: FakeProduct = {
      id, host, player: null, config: null, feed: null, feedError: 'HTTP_404', feedStale: false, feedCheckedAt: null, requiredHubVersion: null,
      journal: null, proof: null, foreignState: false, locked: false, folderRefusal: null, executorFails: false,
      autoUpdates: {}, obeyedSince: null,
    };
    this.products.set(host, product);
    return product;
  }

  /** Gives the product the media player component: absent from the machine, no catalog published. */
  addPlayer(product: FakeProduct): FakePlayer {
    product.player = {
      installed: false, layoutValid: false, version: null, brokerAvailable: false, running: null, ready: false, port: null,
      catalog: null, catalogFailure: 'CATALOG_NOT_PUBLISHED', cache: null, journal: null, usedOperations: new Set(),
    };
    return product.player;
  }

  /** The player installed by its Setup, its service running on port 3000; null takes it away. */
  installPlayer(player: FakePlayer, version: string | null, broker = true): void {
    Object.assign(player, version === null
      ? { installed: false, layoutValid: false, version: null, brokerAvailable: false, running: null, ready: false, port: null }
      : { installed: true, layoutValid: true, version, brokerAvailable: broker, running: true, ready: true, port: 3000 });
  }

  publishPlayer(player: FakePlayer, catalog: FakeCatalog): void {
    player.catalog = { apiMajor: 1, ...catalog };
  }

  /** The component worker reports a phase; `succeeded` also installs the version. */
  componentProgress(player: FakePlayer, status: string, errorCode: string | null = null): void {
    const journal = player.journal;
    if (!journal) throw new Error('No component update is running.');
    journal.status = status;
    journal.errorCode = errorCode;
    journal.updatedAt = this.now();
    if (status === 'succeeded') this.installPlayer(player, journal.version, true);
  }

  byHost(host: string): FakeProduct | undefined {
    return this.products.get(host);
  }

  /** Connects a folder the way the hub window does. */
  connect(product: FakeProduct, folder: string, bindingVerified = false): void {
    product.config = { folder, bindingVerified, skippedVersion: null };
  }

  publish(product: FakeProduct, feed: FakeFeed): void {
    product.feed = feed;
    product.feedError = null;
    product.feedStale = false;
  }

  actions(): string[] {
    return this.calls.map((call) => call.action);
  }

  count(action: string): number {
    return this.calls.filter((call) => call.action === action).length;
  }

  private token(length: number): string {
    this.counter += 1;
    return this.counter.toString(16).padStart(length, '0').slice(-length);
  }

  // ---- the executor, driven by the test ----

  progress(product: FakeProduct, status: 'downloading' | 'replacing'): void {
    if (!product.journal) throw new Error('No update is running.');
    product.journal.status = status;
    product.journal.lastProgressAt = this.now();
  }

  /** The release is in the folder; the hub waits for the browser to confirm. */
  swap(product: FakeProduct): void {
    const journal = product.journal;
    if (!journal) throw new Error('No update is running.');
    const file = `hub-proof-${this.token(16)}.json`;
    const nonce = `confirm-${this.token(12)}`;
    this.removeFolderProof(product);
    const files = this.disk.folder(journal.installPath);
    for (const name of [...files.keys()]) if (name.startsWith('hub-proof-')) files.delete(name);
    this.disk.setVersion(journal.installPath, journal.version);
    this.disk.write(journal.installPath, file, JSON.stringify({ nonce }));
    journal.status = 'awaiting_confirmation';
    journal.confirmProofFile = file;
    journal.confirmNonce = nonce;
    journal.lastWorkingVersion = journal.previousVersion;
    journal.lastProgressAt = this.now();
  }

  /** "Update" in the hub window, or another browser: the whole update happens without this client. */
  updateElsewhere(product: FakeProduct): void {
    if (!product.config || !product.feed) throw new Error('Nothing to install.');
    product.journal = {
      operationId: '11111111-2222-4333-8444-555555555555', status: 'queued', version: product.feed.version, errorCode: null, errorMessage: null,
      startedAt: this.now(), lastProgressAt: this.now(), previousVersion: this.disk.version(product.config.folder),
      confirmProofFile: null, confirmNonce: null, installPath: product.config.folder, lastWorkingVersion: null,
    };
    this.swap(product);
  }

  /** "Go back" in the hub window (RollbackCore). */
  rollback(product: FakeProduct, version: string): void {
    const journal = product.journal;
    if (!journal || !product.config) throw new Error('Nothing to roll back.');
    product.config.skippedVersion = this.disk.version(product.config.folder);
    this.disk.setVersion(journal.installPath, version);
    Object.assign(journal, { status: 'failed', errorCode: 'ROLLED_BACK', errorMessage: 'Rolled back in Extension Hub.', lastProgressAt: this.now(), lastWorkingVersion: null });
  }

  fail(product: FakeProduct, code: string, status: 'failed' | 'recovery_required' = 'failed'): void {
    if (!product.journal) throw new Error('No update is running.');
    product.journal.status = status;
    product.journal.errorCode = code;
    product.journal.errorMessage = `The update failed: ${code}.`;
    product.journal.lastProgressAt = this.now();
  }

  finishSelfUpdate(succeeded = true): void {
    if (!this.selfUpdate) throw new Error('The hub is not updating itself.');
    this.selfUpdate.status = succeeded ? 'succeeded' : 'failed';
    this.selfUpdate.errorCode = succeeded ? null : 'HUB_UPDATE_FAILED';
    this.selfUpdate.updatedAt = this.now();
    if (succeeded) this.version = this.selfUpdate.version;
  }

  // ---- protocol v2 ----

  handle(product: FakeProduct, request: Record<string, unknown>): Record<string, unknown> {
    const event = this.before.get(String(request.action));
    this.before.delete(String(request.action));
    event?.();
    const answer = this.answer(product, request);
    this.calls.push({ action: String(request.action), request, answer });
    return answer;
  }

  private answer(product: FakeProduct, request: Record<string, unknown>): Record<string, unknown> {
    let requestId = typeof request.requestId === 'string' ? request.requestId : null;
    if (requestId !== null && requestId.length > 64) requestId = null;
    const respond = (ok: boolean, fields: Record<string, unknown>) => withoutNulls({
      ok, protocolVersion: 2, productId: product.id, hubVersion: this.version, requestId, ...fields,
    }) as Record<string, unknown>;
    const error = (code: string, message: string) => respond(false, { errorCode: code, error: message });
    const str = (name: string) => (typeof request[name] === 'string' ? (request[name] as string) : null);

    if (request.productId !== product.id) return error('PRODUCT_MISMATCH', 'The request names another product than the caller\'s origin.');
    const config = product.config;
    const notConnected = () => error('NOT_CONNECTED', 'The product is not connected in Extension Hub.');
    const busy = () => error('UPDATE_IN_PROGRESS', 'Another update operation is already running.');
    const notLoaded = () => error('FOLDER_NOT_LOADED', 'The browser loads this extension from another folder. Connect that folder in Extension Hub.');

    const chosen = () => (this.keepsAutoUpdates && config ? { ...product.autoUpdates } : null);
    if (config && ['hello', 'status', 'check'].includes(String(request.action)) && str('obeysAutoUpdates') === this.disk.version(config.folder))
      product.obeyedSince = str('obeysAutoUpdates');

    switch (this.keepsAutoUpdates || request.action !== 'auto_update' ? request.action : null) {
      case 'auto_update': {
        const target = str('target');
        if ((target !== 'extension' && !(target === 'mediaPlayerSuite' && product.player)) || typeof request.value !== 'boolean')
          return error('REQUEST_INVALID', 'The choice names no component of this product.');
        if (!config) return notConnected();
        product.autoUpdates[target] = request.value;
        return respond(true, { autoUpdates: chosen() });
      }

      case 'hello':
      case 'status': {
        if (!config) return respond(true, { connected: false, foreignState: product.foreignState ? true : null, hubUpdate: this.hubUpdateView() });
        this.maintain(product);
        let proofFile: string | null = null;
        if (request.action === 'hello' && !product.locked) proofFile = this.placeFolderProof(product);
        return respond(true, {
          connected: true,
          configured: true,
          installedVersion: this.disk.version(config.folder),
          bindingVerified: config.bindingVerified,
          skippedVersion: config.skippedVersion,
          proofFile,
          operation: this.operationView(product),
          hubUpdate: this.hubUpdateView(),
          autoUpdates: chosen(),
          // Only the cached catalog: hello and status never wait for the network.
          components: this.componentsView(product, product.player ? this.cachedComponentFeed(product.player) : null),
        });
      }

      case 'check': {
        const installed = config ? this.disk.version(config.folder) : null;
        const latest = product.feed;
        const hubLatest = this.hubFeed?.version ?? null;
        // The hub names the time its copy of the feed was read, and calls the
        // copy stale whenever the read behind this answer failed.
        if (latest && !product.feedError && !product.feedStale) product.feedCheckedAt = this.now();
        const force = request.force === true;
        const components = product.player && config ? this.componentFeed(product.player, force) : null;
        return respond(true, {
          connected: config !== null,
          installedVersion: installed,
          latestVersion: latest?.version ?? null,
          notes: latest?.notes ?? null,
          publishedAt: latest?.publishedAt ?? null,
          size: latest?.size ?? null,
          updateAvailable: latest !== null && installed !== null && compare(latest.version, installed) > 0
            && config?.skippedVersion !== latest.version,
          skippedVersion: config?.skippedVersion ?? null,
          stale: product.feedStale || product.feedError !== null,
          checkedAt: latest ? new Date(product.feedCheckedAt ?? this.now()).toISOString() : null,
          feedError: product.feedError,
          requiredHubVersion: product.requiredHubVersion,
          hub: {
            version: this.version,
            latestVersion: hubLatest,
            updateAvailable: hubLatest !== null && compare(hubLatest, this.version) > 0,
            feedError: this.hubFeedError,
          },
          autoUpdates: chosen(),
          components: components ? this.componentsView(product, components) : null,
        });
      }

      case 'bind': {
        if (product.locked) return busy();
        if (!config) return notConnected();
        if (!this.consumeFolderProof(product, str('proof'))) return notLoaded();
        config.bindingVerified = true;
        return respond(true, { bindingVerified: true });
      }

      case 'apply': {
        const operationId = str('operationId');
        if (operationId === null || !GUID.test(operationId)) return error('REQUEST_INVALID', 'The update request is incomplete.');
        if (!config) return notConnected();
        if (this.selfUpdateRuns()) return error('HUB_UPDATING', 'Extension Hub is updating itself.');
        const wanted = str('version');
        const feed = product.feed;
        if (!feed) {
          return error(product.feedError === 'HUB_TOO_OLD' ? 'HUB_TOO_OLD' : 'FEED_UNAVAILABLE',
            `The release feed is unavailable: ${product.feedError ?? 'unknown'}.`);
        }
        if (wanted !== null && feed.version !== wanted) return error('VERSION_MISMATCH', 'The latest release is not the requested version.');
        // The proof is spent whether or not the update then starts.
        if (product.locked) return busy();
        if (!this.consumeFolderProof(product, str('proof'))) return notLoaded();
        config.bindingVerified = true;

        // StartApplyCore: a player worker holds the product only once it runs; until then its journal says so.
        if (product.player?.journal && COMPONENT_RUNNING.includes(product.player.journal.status))
          return error('UPDATE_IN_PROGRESS', 'A component update is already running.');
        const existing = product.journal;
        if (existing?.status === 'recovery_required')
          return error('RECOVERY_REQUIRED', existing.errorMessage ?? 'The previous update requires recovery before another update can start.');
        this.maintain(product);
        if (existing && ['queued', 'downloading', 'replacing', 'awaiting_confirmation'].includes(existing.status)) return busy();
        const current = this.disk.version(config.folder);
        if (current !== null && compare(feed.version, current) <= 0)
          return error('UPDATE_NOT_NEWER', 'The release is not newer than the installed version.');
        if (product.folderRefusal) return error(product.folderRefusal, 'The folder cannot be replaced.');
        if (current === null) return error('EXTENSION_FOLDER_INVALID', 'The installed version cannot be read from the extension folder.');
        if (config.skippedVersion === feed.version)
          return error('VERSION_SKIPPED', 'This version was rolled back in Extension Hub and is not installed again automatically.');
        if (product.executorFails) return error('EXECUTOR_START_FAILED', 'The update process could not be started.');
        product.journal = {
          operationId: operationId.toLowerCase(), status: 'queued', version: feed.version, errorCode: null, errorMessage: null,
          startedAt: this.now(), lastProgressAt: this.now(), previousVersion: current, confirmProofFile: null, confirmNonce: null,
          installPath: config.folder, lastWorkingVersion: null,
        };
        return respond(true, { status: 'queued', operationId: product.journal.operationId, version: feed.version });
      }

      case 'confirm': {
        if (!config) return notConnected();
        const operationId = str('operationId');
        if (operationId === null || !GUID.test(operationId)) return error('CONFIRMATION_INVALID', 'The update operation identifier is invalid.');
        if (product.locked) return busy();
        const journal = product.journal;
        const version = str('version');
        const waits = journal !== null && (journal.status === 'awaiting_confirmation'
          || (journal.status === 'failed' && journal.errorCode === 'CONFIRMATION_EXPIRED'));
        if (!journal || journal.operationId !== operationId || journal.version !== version || !waits)
          return error('CONFIRMATION_INVALID', 'No matching update is waiting for confirmation.');
        const installed = this.disk.version(config.folder);
        if (installed === null || version === null || compare(version, installed) !== 0)
          return error('CONFIRMATION_INVALID', 'The installed extension version does not match the update.');
        if (!journal.confirmNonce || journal.confirmNonce !== str('proof'))
          return error('FOLDER_NOT_LOADED', 'The browser does not load the folder Extension Hub updated.');
        journal.status = 'succeeded';
        journal.errorCode = null;
        journal.errorMessage = null;
        journal.lastProgressAt = this.now();
        journal.lastWorkingVersion = null;
        if (journal.confirmProofFile) this.disk.remove(journal.installPath, journal.confirmProofFile);
        config.bindingVerified = true;
        return respond(true, { status: 'succeeded', version: journal.version });
      }

      case 'abandon': {
        if (!config) return notConnected();
        if (product.locked) return busy();
        if (!this.consumeFolderProof(product, str('proof'))) return notLoaded();
        const operationId = str('operationId');
        if (operationId === null || !GUID.test(operationId)) return error('ABANDON_INVALID', 'The update operation identifier is invalid.');
        const journal = product.journal;
        if (!journal || journal.operationId !== operationId || journal.status !== 'awaiting_confirmation')
          return error('ABANDON_INVALID', 'No matching update is waiting for confirmation.');
        journal.status = 'failed';
        journal.errorCode = str('reason') === 'RELOAD_VERSION_MISMATCH' ? 'RELOAD_VERSION_MISMATCH' : 'CONFIRMATION_ABANDONED';
        journal.errorMessage = 'Chrome did not load the updated folder.';
        journal.lastProgressAt = this.now();
        return respond(true, { status: 'failed', operationId: journal.operationId });
      }

      case 'hub_update': {
        const given = str('operationId');
        const clientId = given !== null && GUID.test(given) ? given.toLowerCase() : null;
        if (!this.hubFeed)
          return error('HUB_FEED_UNAVAILABLE', `The Extension Hub release feed is unavailable: ${this.hubFeedError ?? 'unknown'}.`);
        if (this.selfUpdateRuns()) {
          return clientId !== null && this.selfUpdate?.clientOperationId === clientId
            ? respond(true, { status: 'queued', hubUpdate: this.hubUpdateView() })
            : error('HUB_UPDATING', 'Extension Hub is already updating itself.');
        }
        if (compare(this.hubFeed.version, this.version) <= 0)
          return error('HUB_UP_TO_DATE', 'Extension Hub is already at this version or newer.');
        for (const other of this.products.values())
          if (other.journal && ['queued', 'downloading', 'replacing'].includes(other.journal.status))
            return error('PRODUCT_BUSY', 'An extension or component update is running.');
        this.selfUpdate = {
          operationId: `self-${this.token(8)}`, clientOperationId: clientId, status: 'queued', version: this.hubFeed.version,
          errorCode: null, updatedAt: this.now(),
        };
        return respond(true, { status: 'queued', hubUpdate: this.hubUpdateView() });
      }

      case 'component_apply': {
        const player = product.player;
        if (!player) return error('COMPONENT_NOT_AVAILABLE', 'This product has no components.');
        const operationId = str('operationId');
        if (str('componentId') !== 'mediaPlayerSuite' || operationId === null || !GUID.test(operationId))
          return error('REQUEST_INVALID', 'The component request is incomplete.');
        if (!config) return notConnected();
        if (this.selfUpdateRuns()) return error('HUB_UPDATING', 'Extension Hub is updating itself.');
        const install = request.install === true;
        const wanted = str('version');
        let feed = this.componentFeed(player, false);
        if (wanted !== null && feed.catalog && feed.catalog.version !== wanted) feed = this.componentFeed(player, true);
        const latest = feed.catalog;
        if (!latest) return error('CATALOG_UNAVAILABLE', `The component catalog is unavailable: ${feed.error ?? 'no media player'}.`);
        if (wanted !== null && latest.version !== wanted) return error('VERSION_MISMATCH', 'The latest media player is not the requested version.');
        if (product.locked) return busy();
        if (!this.consumeFolderProof(product, str('proof'))) return notLoaded();

        // StartComponent
        const id = operationId.toLowerCase();
        const current = player.journal;
        if (current?.operationId === id && COMPONENT_PENDING.includes(current.status))
          return respond(true, { status: current.status, operationId: id, version: current.version });
        if ((current && COMPONENT_RUNNING.includes(current.status)) || this.selfUpdateRuns())
          return error('UPDATE_IN_PROGRESS', 'Another component is running.');
        this.maintain(product);
        if (product.journal && ['queued', 'downloading', 'replacing', 'awaiting_confirmation'].includes(product.journal.status))
          return error('UPDATE_IN_PROGRESS', 'An extension update needs completion.');
        const rejected = (code: string) => error(code, 'The component update could not be started.');
        if (latest.minUpdaterVersion !== undefined && compare(this.version, latest.minUpdaterVersion) < 0) return rejected('UPDATER_UPGRADE_REQUIRED');
        if (latest.apiMajor !== undefined && latest.apiMajor !== 1) return rejected('SUITE_API_UNSUPPORTED');
        if (!(install && this.needsFullSetup(player))) {
          if (!player.installed) return rejected('SUITE_NOT_INSTALLED');
          if (!player.layoutValid) return rejected('SUITE_INSTALLATION_INVALID');
          if (player.version === null) return rejected('SUITE_MIGRATION_REQUIRED');
          if (compare(latest.version, player.version) <= 0) return rejected('COMPONENT_NOT_NEWER');
        }
        if (player.usedOperations.has(id)) return error('OPERATION_ID_REUSED', 'Use a new operation identity.');
        player.usedOperations.add(id);
        player.journal = {
          operationId: id, status: 'queued', version: latest.version, errorCode: null, install, downloadedBytes: null, totalBytes: null,
          updatedAt: this.now(),
        };
        return respond(true, { status: 'queued', operationId: id, version: latest.version });
      }

      case 'component_dismiss': {
        const player = product.player;
        if (!player) return error('COMPONENT_NOT_AVAILABLE', 'This product has no components.');
        if (!config) return notConnected();
        if (product.locked) return error('UPDATE_IN_PROGRESS', 'A component worker is running.');
        if (!this.consumeFolderProof(product, str('proof'))) return notLoaded();
        const given = str('operationId');
        const operationId = given !== null && GUID.test(given) ? given.toLowerCase() : null;
        const journal = player.journal;
        if (!journal || journal.operationId !== operationId || (journal.status !== 'failed' && journal.status !== 'recovery_required'))
          return error('DISMISS_INVALID', 'No matching component operation can be dismissed.');
        journal.status = 'dismissed';
        journal.updatedAt = this.now();
        return respond(true, { status: 'dismissed', operationId: journal.operationId });
      }

      default:
        return error('ACTION_UNSUPPORTED', 'Unsupported hub action.');
    }
  }

  // ---- the media player (src/Hub/Components/ComponentFeed.cs) ----

  private needsFullSetup(player: FakePlayer): boolean {
    return !player.installed || !player.layoutValid || player.version === null;
  }

  private cachedComponentFeed(player: FakePlayer): ComponentFeedView | null {
    return player.cache ? { catalog: player.cache, error: null, checkedAt: player.cache.checkedAt } : null;
  }

  /** GetComponentFeed: the cached copy while it is younger than 30 minutes, else the network. */
  private componentFeed(player: FakePlayer, force: boolean): ComponentFeedView {
    const cached = player.cache;
    if (cached && !force) {
      const age = this.now() - cached.checkedAt;
      if (age >= 0 && age < COMPONENT_FEED_AGE) return { catalog: cached, error: null, checkedAt: cached.checkedAt };
    }
    if (player.catalog) {
      player.cache = { ...player.catalog, checkedAt: this.now() };
      return { catalog: player.cache, error: null, checkedAt: player.cache.checkedAt };
    }
    return { catalog: cached, error: player.catalogFailure, checkedAt: cached?.checkedAt ?? null };
  }

  private componentsView(product: FakeProduct, feed: ComponentFeedView | null): Record<string, unknown> | null {
    const player = product.player;
    if (!player) return null;
    const full = this.needsFullSetup(player);
    const latest = feed?.catalog ?? null;
    const hubTooOld = latest?.minUpdaterVersion !== undefined && compare(this.version, latest.minUpdaterVersion) < 0;
    const journal = player.journal;
    return {
      mediaPlayerSuite: {
        installed: player.installed,
        layoutValid: player.layoutValid,
        version: player.version,
        status: !player.installed ? 'absent' : !player.layoutValid ? 'installation_invalid' : player.version === null ? 'migration_required' : 'installed',
        brokerAvailable: player.brokerAvailable,
        running: player.running,
        ready: player.ready,
        port: player.port,
        needsFullSetup: full,
        latestVersion: latest?.version ?? null,
        updateAvailable: latest !== null && !hubTooOld && !full && (latest.apiMajor === undefined || latest.apiMajor === 1)
          && compare(latest.version, player.version!) > 0,
        requiredHubVersion: hubTooOld ? latest.minUpdaterVersion : null,
        catalogError: feed?.error ?? null,
        checkedAt: feed?.checkedAt != null ? new Date(feed.checkedAt).toISOString() : null,
        operation: journal && {
          operationId: journal.operationId,
          status: journal.status,
          version: journal.version,
          errorCode: journal.errorCode,
          install: journal.install,
          downloadedBytes: journal.downloadedBytes,
          totalBytes: journal.totalBytes,
          updatedAt: new Date(journal.updatedAt).toISOString(),
        },
      },
    };
  }

  private selfUpdateRuns(): boolean {
    return this.selfUpdate !== null && ['queued', 'downloading', 'replacing', 'verifying'].includes(this.selfUpdate.status);
  }

  private hubUpdateView(): Record<string, unknown> | null {
    const self = this.selfUpdate;
    return self && {
      operationId: self.clientOperationId ?? self.operationId,
      status: self.status,
      version: self.version,
      errorCode: self.errorCode,
      updatedAt: new Date(self.updatedAt).toISOString(),
    };
  }

  private operationView(product: FakeProduct): Record<string, unknown> | null {
    const journal = product.journal;
    if (!journal) return null;
    return {
      operationId: journal.operationId,
      status: journal.status,
      version: journal.version,
      errorCode: journal.errorCode,
      errorMessage: journal.errorMessage,
      startedAt: new Date(journal.startedAt).toISOString(),
      lastProgressAt: new Date(journal.lastProgressAt).toISOString(),
      previousVersion: journal.previousVersion,
      confirmProofFile: journal.status === 'awaiting_confirmation' || journal.status === 'failed' ? journal.confirmProofFile : null,
      canRollback: journal.lastWorkingVersion !== null,
      rollbackVersion: journal.lastWorkingVersion,
      manual: null,
    };
  }

  /** A replacement nobody confirmed in a day is closed; the files stay. */
  private maintain(product: FakeProduct): void {
    const journal = product.journal;
    if (journal?.status === 'awaiting_confirmation' && this.now() - journal.lastProgressAt > CONFIRMATION_EXPIRY) {
      journal.status = 'failed';
      journal.errorCode = 'CONFIRMATION_EXPIRED';
      journal.errorMessage = 'The installed version was never confirmed by the browser.';
    }
  }

  private placeFolderProof(product: FakeProduct): string | null {
    const config = product.config;
    if (!config) return null;
    const existing = product.proof;
    const now = this.now();
    if (existing && existing.folder === config.folder && now - existing.createdAt < PROOF_INTERVAL && now >= existing.createdAt
      && this.disk.read(existing.folder, existing.file) !== null) return existing.file;
    this.removeFolderProof(product);
    if (product.folderRefusal) return null;
    const proof = { file: `hub-proof-${this.token(16)}.json`, nonce: `folder-${this.token(12)}`, folder: config.folder, createdAt: now };
    this.disk.write(proof.folder, proof.file, JSON.stringify({ nonce: proof.nonce }));
    product.proof = proof;
    return proof.file;
  }

  private consumeFolderProof(product: FakeProduct, nonce: string | null): boolean {
    const proof = product.proof;
    const valid = proof !== null && nonce !== null && nonce !== '' && product.config !== null
      && proof.folder === product.config.folder && this.now() - proof.createdAt < PROOF_LIFETIME && proof.nonce === nonce;
    this.removeFolderProof(product);
    return valid;
  }

  private removeFolderProof(product: FakeProduct): void {
    if (product.proof) this.disk.remove(product.proof.folder, product.proof.file);
    product.proof = null;
  }
}
