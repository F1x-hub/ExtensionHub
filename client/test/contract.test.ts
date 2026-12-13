// contracts/client-v2/scenario.json is one conversation with the hub. The hub's
// own tests replay it against the real hub code (tests/Hub.Tests/ClientContract.cs);
// here it is replayed against the fake hub the client tests run on. So the fake
// cannot drift from the hub without one of the two replays failing, and the
// last test checks that the client sends nothing the scenario does not cover.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import scenarioFile from '../../contracts/client-v2/scenario.json';
import shapesFile from '../../contracts/client-v2/shapes.json';
import { FakeBrowser, FOLDER, HOST, MINUTE, world } from './fake-chrome';

interface Step {
  name?: string;
  request?: Record<string, unknown>;
  answer?: Record<string, unknown>;
  absent?: string[];
  event?: string;
  version?: string;
  hours?: number;
}
const scenario = scenarioFile as unknown as { protocolVersion: number; productId: string; steps: Step[] };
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

test('the fake hub answers the contract scenario like the hub', async () => {
  const w = world();
  w.product.config = null;
  w.product.feed = null;
  w.product.feedError = 'HTTP_404';
  w.hub.hubFeed = null;
  w.hub.hubFeedError = 'HTTP_404';
  w.disk.folder(FOLDER).clear();
  const platform = w.browser.worker();

  // A proof is read when the hub names its file, the way the client does it:
  // the hub removes the file as soon as the proof is used.
  let folderProof: string | null = null;
  let confirmProof: string | null = null;
  const nonce = (file: string): string => {
    const content = w.disk.read(FOLDER, file);
    assert.ok(content !== null, `${file} is not in the folder`);
    return (JSON.parse(content) as { nonce: string }).nonce;
  };
  const known = (proof: string | null, what: string): string => {
    assert.ok(proof !== null, `no ${what} was given yet`);
    return proof;
  };

  let requests = 0;
  const differences: string[] = [];
  for (const step of scenario.steps) {
    if (step.event) {
      if (step.event === 'connect') {
        w.disk.setVersion(FOLDER, step.version!);
        w.hub.connect(w.product, FOLDER);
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
    const answer = (await platform.sendNativeMessage(HOST, {
      protocolVersion: scenario.protocolVersion, productId: scenario.productId, requestId, ...fields,
    })) as Record<string, unknown>;

    const where = `step "${step.name}"`;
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
    if (typeof confirmFile === 'string' && w.disk.read(FOLDER, confirmFile) !== null) confirmProof = nonce(confirmFile);
  }
  assert.ok(requests >= 50);
  assert.deepEqual(differences, [], 'the fake hub and the hub answer with different fields');
  assert.equal(Object.keys(shapes).length, requests, 'shapes.json has a step the scenario lost');
});

function shape(request: Record<string, unknown>): string {
  const fields = Object.keys(request).filter((key) => !['protocolVersion', 'productId', 'requestId', 'action'].includes(key)).sort();
  return `${String(request.action)}(${fields.join(',')})`;
}

test('the client sends only requests the scenario covers', async () => {
  const covered = new Set(scenario.steps.filter((step) => step.request).map((step) => shape(step.request!)));
  const sent = new Set<string>();
  const collect = (browser: { hub: { calls: Array<{ request: Record<string, unknown> }> } }) => {
    for (const call of browser.hub.calls) {
      sent.add(shape(call.request));
      assert.equal(call.request.protocolVersion, 2);
      assert.equal(call.request.productId, 'binder');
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

  assert.deepEqual([...sent].sort(), [
    'abandon(operationId,proof,reason)', 'apply(operationId,proof,version)', 'bind(proof)', 'check()', 'check(force)',
    'confirm(operationId,proof,version)', 'hello()', 'hub_update(operationId)', 'status()',
  ]);
  for (const request of sent) assert.ok(covered.has(request), `the scenario has no request like ${request}`);
});
