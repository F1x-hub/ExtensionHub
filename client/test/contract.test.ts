// contracts/client-v2/scenario.json (Binder) and player.json (MovieList's media
// player) are conversations with the hub. The hub's own tests replay them
// against the real hub code (tests/Hub.Tests/ClientContract.cs); here they are
// replayed against the fake hub the client tests run on. So the fake cannot
// drift from the hub without one of the two replays failing, and the last test
// checks that the client sends nothing the scenarios do not cover.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import playerFile from '../../contracts/client-v2/player.json';
import scenarioFile from '../../contracts/client-v2/scenario.json';
import shapesFile from '../../contracts/client-v2/shapes.json';
import { FakeBrowser, FOLDER, MINUTE, movieWorld, world, type World } from './fake-chrome';
import type { FakePlayer } from './fake-hub';

interface Step {
  name?: string;
  request?: Record<string, unknown>;
  answer?: Record<string, unknown>;
  absent?: string[];
  event?: string;
  version?: string;
  hours?: number;
  minHubVersion?: string;
  code?: string;
}
interface Scenario {
  protocolVersion: number;
  productId: string;
  steps: Step[];
}
const scenarios: Array<[string, Scenario]> = [
  ['scenario.json', scenarioFile as unknown as Scenario],
  ['player.json', playerFile as unknown as Scenario],
];
// Field names of every answer, recorded from the hub itself (see ClientContract.cs).
const shapes = shapesFile as unknown as Record<string, Record<string, string[]>>;
const PROOF_FILE = /^hub-proof-[0-9a-f]{16}\.json$/;

function mismatch(expected: unknown, actual: unknown, path: string): string | null {
  if (expected === '<string>') return typeof actual === 'string' && actual !== '' ? null : `${path}: expected a string, got ${JSON.stringify(actual)}`;
  if (expected === '<number>') return typeof actual === 'number' ? null : `${path}: expected a number, got ${JSON.stringify(actual)}`;
  if (expected === '<proof file>') return typeof actual === 'string' && PROOF_FILE.test(actual) ? null : `${path}: expected a proof file name, got ${JSON.stringify(actual)}`;
  if (typeof expected === 'object' && expected !== null) {
    if (typeof actual !== 'object' || actual === null) return `${path}: expected an object, got ${JSON.stringify(actual)}`;
    for (const [key, value] of Object.entries(expected)) {
      const found = mismatch(value, (actual as Record<string, unknown>)[key], `${path}.${key}`);
      if (found) return found;
    }
    return null;
  }
  return expected === actual ? null : `${path}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`;
}

function shapeOf(value: Record<string, unknown>, path: string, shape: Record<string, string[]>): Record<string, string[]> {
  shape[path] = Object.keys(value).sort();
  for (const [key, inner] of Object.entries(value)) {
    if (typeof inner === 'object' && inner !== null && !Array.isArray(inner)) shapeOf(inner as Record<string, unknown>, path === '' ? key : `${path}.${key}`, shape);
  }
  return shape;
}

function sorted(shape: Record<string, string[]>): Record<string, string[]> {
  return Object.fromEntries(Object.entries(shape).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)));
}

function at(answer: Record<string, unknown>, path: string): unknown {
  let value: unknown = answer;
  for (const part of path.split('.')) value = typeof value === 'object' && value !== null ? (value as Record<string, unknown>)[part] : undefined;
  return value;
}

/** A world of the scenario's product before anything happened: nothing connected, nothing published. */
function blankWorld(productId: string): { w: World; player: FakePlayer | null } {
  let w: World;
  let player: FakePlayer | null = null;
  if (productId === 'movielist') {
    const movie = movieWorld();
    player = movie.player;
    player.catalog = null;
    player.cache = null;
    movie.hub.installPlayer(player, null);
    w = movie;
  } else {
    w = world();
  }
  w.product.config = null;
  w.product.feed = null;
  w.product.feedError = 'HTTP_404';
  w.hub.hubFeed = null;
  w.hub.hubFeedError = 'HTTP_404';
  w.disk.folder(w.folder).clear();
  return { w, player };
}

async function replay(file: string, scenario: Scenario, differences: string[]): Promise<number> {
  const { w, player } = blankWorld(scenario.productId);
  const platform = w.browser.worker();
  const host = w.product.host;
  const folder = w.folder;
  const thePlayer = (): FakePlayer => {
    assert.ok(player, `${file}: the product has no media player`);
    return player;
  };

  // A proof is read when the hub names its file, the way the client does it:
  // the hub removes the file as soon as the proof is used.
  let folderProof: string | null = null;
  let confirmProof: string | null = null;
  const nonce = (proofFile: string): string => {
    const content = w.disk.read(folder, proofFile);
    assert.ok(content !== null, `${proofFile} is not in the folder`);
    return (JSON.parse(content) as { nonce: string }).nonce;
  };
  const known = (proof: string | null, what: string): string => {
    assert.ok(proof !== null, `no ${what} was given yet`);
    return proof;
  };

  let requests = 0;
  for (const step of scenario.steps) {
    if (step.event) {
      if (step.event === 'connect') {
        w.disk.setVersion(folder, step.version!);
        w.hub.connect(w.product, folder);
      } else if (step.event === 'player') {
        w.hub.installPlayer(thePlayer(), step.version ?? null);
      } else if (step.event === 'publishPlayer') {
        w.hub.publishPlayer(thePlayer(), step.minHubVersion ? { version: step.version!, minUpdaterVersion: step.minHubVersion } : { version: step.version! });
      } else if (step.event === 'playerFails') {
        w.hub.componentProgress(thePlayer(), 'failed', step.code!);
      } else if (step.event === 'publish') {
        w.hub.publish(w.product, { version: step.version!, notes: `Test release ${step.version}`, publishedAt: '2026-12-13T10:00:00Z', size: 1000 });
      } else if (step.event === 'executor') {
        w.hub.swap(w.product);
      } else if (step.event === 'clock') {
        w.clock.now += step.hours! * 60 * MINUTE;
      } else if (step.event === 'publishHub') {
        w.hub.hubFeed = { version: step.version ?? w.hub.version };
        w.hub.hubFeedError = null;
      } else {
        assert.fail(`unknown event ${step.event}`);
      }
      continue;
    }

    requests += 1;
    const fields: Record<string, unknown> = {};
    for (const [key, value] of Object.entries(step.request!)) {
      if (value === '<folder proof>') fields[key] = known(folderProof, 'folder proof');
      else if (value === '<confirm proof>') fields[key] = known(confirmProof, 'confirm proof');
      else fields[key] = value;
    }
    const requestId = `contract-${requests}`;
    const answer = (await platform.sendNativeMessage(host, {
      protocolVersion: scenario.protocolVersion, productId: scenario.productId, requestId, ...fields,
    })) as Record<string, unknown>;

    const where = `${file}, step "${step.name}"`;
    assert.deepEqual([answer.protocolVersion, answer.productId, answer.requestId, typeof answer.hubVersion],
      [2, scenario.productId, requestId, 'string'], `${where}: envelope`);
    assert.equal(mismatch(step.answer, answer, 'answer'), null, where);
    assert.ok(shapes[step.name!], `${where}: shapes.json has no such step`);
    const got = sorted(shapeOf(answer, '', {}));
    const want = sorted(shapes[step.name!]!);
    for (const path of new Set([...Object.keys(got), ...Object.keys(want)])) {
      const extra = (got[path] ?? []).filter((key) => !(want[path] ?? []).includes(key));
      const missing = (want[path] ?? []).filter((key) => !(got[path] ?? []).includes(key));
      if (extra.length > 0 || missing.length > 0) {
        differences.push(`${where}, ${path === '' ? 'answer' : path}: the hub does not send [${extra.join(', ')}], the fake hub does not send [${missing.join(', ')}]`);
      }
    }
    for (const path of step.absent ?? []) assert.equal(at(answer, path), undefined, `${where}: ${path} must be absent`);

    if (typeof answer.proofFile === 'string') folderProof = nonce(answer.proofFile);
    const confirmFile = at(answer, 'operation.confirmProofFile');
    if (typeof confirmFile === 'string' && w.disk.read(folder, confirmFile) !== null) confirmProof = nonce(confirmFile);
  }
  return requests;
}

test('the fake hub answers the contract scenarios like the hub', async () => {
  const differences: string[] = [];
  let requests = 0;
  for (const [file, scenario] of scenarios) {
    const replayed = await replay(file, scenario, differences);
    assert.ok(replayed >= 30, `${file} was replayed`);
    requests += replayed;
  }
  assert.deepEqual(differences, [], 'the fake hub and the hub answer with different fields');
  assert.equal(Object.keys(shapes).length, requests, 'shapes.json has a step the scenarios lost');
});

function shape(request: Record<string, unknown>): string {
  const fields = Object.keys(request).filter((key) => !['protocolVersion', 'productId', 'requestId', 'action'].includes(key)).sort();
  return `${String(request.action)}(${fields.join(',')})`;
}

test('the client sends only requests the scenarios cover', async () => {
  const covered = new Set(scenarios.flatMap(([, scenario]) => scenario.steps.filter((step) => step.request).map((step) => shape(step.request!))));
  const sent = new Set<string>();
  const collect = (from: World) => {
    for (const call of from.hub.calls) {
      sent.add(shape(call.request));
      assert.equal(call.request.protocolVersion, 2);
      assert.equal(call.request.productId, from.product.id);
    }
  };
  const command = (browser: FakeBrowser, name: string) => browser.send({ type: 'extension-hub', command: name });

  // An update from the first check to the confirmation, and a manual check.
  let w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  let client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'check');
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  await w.start().wake();
  assert.equal(w.product.journal?.status, 'succeeded');
  collect(w);

  // A replacement that is abandoned.
  w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);
  w.disk.setVersion(FOLDER, '0.2.0');
  await w.browser.advance(2000);
  assert.equal(w.product.journal?.errorCode, 'RELOAD_VERSION_MISMATCH');
  collect(w);

  // An update of the hub itself.
  w = world();
  w.hub.hubFeed = { version: '2.1.0' };
  client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('hub_update'), 1);
  collect(w);

  // The switch of the extension.
  await w.browser.send({ type: 'extension-hub', command: 'setAutoUpdate', value: false });
  assert.deepEqual(w.product.autoUpdates, { extension: false });
  collect(w);

  // A build that only reads says nothing of obeying.
  w = world();
  client = w.start({ enabled: false });
  client.attach();
  await client.settled();
  await command(w.browser, 'check');
  collect(w);

  // MovieList: the player is updated on its own, fails, and the failure is closed.
  const movie = movieWorld();
  movie.hub.publishPlayer(movie.player, { version: '0.2.0' });
  client = movie.start();
  client.attach();
  await client.settled();
  assert.equal(movie.player.journal?.status, 'queued');
  movie.hub.componentProgress(movie.player, 'failed', 'SUITE_UPDATE_FAILED');
  await movie.browser.send({ type: 'extension-hub', command: 'dismissComponent', componentId: 'mediaPlayerSuite' });
  assert.equal(movie.player.journal?.status, 'dismissed');
  // And installed by the full Setup once it is gone.
  movie.hub.installPlayer(movie.player, null);
  await movie.browser.send({ type: 'extension-hub', command: 'updateComponent', componentId: 'mediaPlayerSuite', install: true });
  assert.equal(movie.player.journal?.install, true);
  collect(movie);

  assert.deepEqual([...sent].sort(), [
    'abandon(operationId,proof,reason)', 'apply(operationId,proof,version)', 'auto_update(target,value)', 'bind(proof)', 'check(force)',
    'check(force,obeysAutoUpdates)', 'check(obeysAutoUpdates)',
    'component_apply(componentId,install,operationId,proof,version)', 'component_dismiss(componentId,operationId,proof)',
    'confirm(operationId,proof,version)', 'hello(obeysAutoUpdates)', 'hub_update(operationId)', 'status()',
    'status(obeysAutoUpdates)',
  ]);
  for (const request of sent) assert.ok(covered.has(request), `the scenarios have no request like ${request}`);
});
