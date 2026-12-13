import assert from 'node:assert/strict';
import { test } from 'node:test';
import { classifyTransportError, createBridge, HubError, readProof } from '../src/bridge';
import { compareVersions, isVersion, sameVersion } from '../src/versions';
import { FOLDER, HOST, world } from './fake-chrome';

async function failure(work: Promise<unknown>): Promise<HubError> {
  try {
    await work;
  } catch (error) {
    assert.ok(error instanceof HubError, `expected a HubError, got ${String(error)}`);
    return error;
  }
  throw new assert.AssertionError({ message: 'expected the call to fail' });
}

test('a request carries the protocol, the product and a request id', async () => {
  const w = world();
  const bridge = createBridge(w.browser.worker(), HOST, 'binder');
  const answer = await bridge.call('check', { force: true });
  assert.equal(answer.ok, true);
  const request = w.hub.calls[0]!.request;
  assert.equal(request.protocolVersion, 2);
  assert.equal(request.productId, 'binder');
  assert.equal(request.action, 'check');
  assert.equal(request.force, true);
  assert.match(String(request.requestId), /^[0-9a-f-]{36}$/);
  assert.equal(answer.requestId, request.requestId);
});

test('a field of the caller cannot replace the protocol fields', async () => {
  const w = world();
  const bridge = createBridge(w.browser.worker(), HOST, 'binder');
  await bridge.call('status', { productId: 'movielist', protocolVersion: 1, action: 'apply' });
  const request = w.hub.calls[0]!.request;
  assert.deepEqual([request.productId, request.protocolVersion, request.action], ['binder', 2, 'status']);
});

test('no hub, a hub that refuses the extension, a hub that dies', async () => {
  const w = world();
  const bridge = createBridge(w.browser.worker(), HOST, 'binder');

  w.browser.hostRegistered = false;
  let error = await failure(bridge.call('status'));
  assert.deepEqual([error.code, error.unreachable], ['HUB_MISSING', 'missing']);

  w.browser.hostRegistered = true;
  w.browser.hostForbidden = true;
  error = await failure(bridge.call('status'));
  assert.deepEqual([error.code, error.unreachable], ['HUB_FORBIDDEN', 'forbidden']);

  w.browser.hostForbidden = false;
  w.browser.hostCrashes = true;
  error = await failure(bridge.call('status'));
  assert.deepEqual([error.code, error.unreachable], ['HUB_FAILING', 'failing']);

  w.browser.hostCrashes = false;
  w.browser.noNativeMessaging = true;
  error = await failure(bridge.call('status'));
  assert.deepEqual([error.code, error.unreachable], ['HUB_FAILING', 'failing']);
  assert.equal(w.hub.calls.length, 0);
});

test('a hub that does not answer is given 20 seconds', async () => {
  const w = world();
  const bridge = createBridge(w.browser.worker(), HOST, 'binder');
  w.browser.hostHangs = true;
  let settled: HubError | null = null;
  const call = failure(bridge.call('status')).then((error) => { settled = error; });
  await w.browser.advance(19_000);
  assert.equal(settled, null);
  await w.browser.advance(1_000);
  await call;
  assert.equal(settled!.unreachable, 'failing');
});

test('a hub 1.x answers in its own shape: it is outdated, not broken', async () => {
  const w = world();
  const bridge = createBridge(w.browser.worker(), HOST, 'binder');
  w.browser.legacyHub = true;
  const error = await failure(bridge.call('status'));
  assert.deepEqual([error.code, error.unreachable], ['HUB_OUTDATED', 'outdated']);
});

test('an answer for another product or another request is not believed', async () => {
  const w = world();
  const platform = w.browser.worker();
  const answers: unknown[] = [
    'text',
    null,
    [],
    { ok: true, protocolVersion: 2, productId: 'movielist' },
    { ok: true, protocolVersion: 2, productId: 'binder', requestId: 'someone-else' },
  ];
  for (const answer of answers) {
    const bridge = createBridge({ ...platform, sendNativeMessage: async () => answer }, HOST, 'binder');
    const error = await failure(bridge.call('status'));
    assert.equal(error.unreachable, 'failing', JSON.stringify(answer));
  }
  // The hub leaves the request id out when it could not read one.
  const bridge = createBridge({ ...platform, sendNativeMessage: async () => ({ ok: true, protocolVersion: 2, productId: 'binder' }) }, HOST, 'binder');
  assert.equal((await bridge.call('status')).ok, true);
});

test('a refusal of the hub keeps its code and is not a broken hub', async () => {
  const w = world();
  const bridge = createBridge(w.browser.worker(), HOST, 'binder');
  const error = await failure(bridge.call('bind', { proof: 'guess' }));
  assert.deepEqual([error.code, error.unreachable], ['FOLDER_NOT_LOADED', null]);
  const unknown = await failure(bridge.call('format_disk'));
  assert.equal(unknown.code, 'ACTION_UNSUPPORTED');
});

test('Chrome error texts', () => {
  assert.equal(classifyTransportError('Specified native messaging host not found.'), 'missing');
  assert.equal(classifyTransportError('Access to the specified native messaging host is forbidden.'), 'forbidden');
  assert.equal(classifyTransportError('Native host has exited.'), 'failing');
  assert.equal(classifyTransportError('Error when communicating with the native messaging host.'), 'failing');
});

test('a proof is read only from a file with a proof name', async () => {
  const w = world();
  const platform = w.browser.worker();
  w.disk.write(FOLDER, 'hub-proof-0123456789abcdef.json', JSON.stringify({ nonce: 'abc' }));
  w.disk.write(FOLDER, 'hub-proof-00000000000000aa.json', 'not json');
  w.disk.write(FOLDER, 'hub-proof-00000000000000bb.json', JSON.stringify({ nonce: 5 }));
  w.disk.write(FOLDER, 'secrets.json', JSON.stringify({ nonce: 'stolen' }));
  assert.equal(await readProof(platform, 'hub-proof-0123456789abcdef.json'), 'abc');
  assert.equal(await readProof(platform, 'hub-proof-00000000000000aa.json'), null);
  assert.equal(await readProof(platform, 'hub-proof-00000000000000bb.json'), null);
  assert.equal(await readProof(platform, 'hub-proof-ffffffffffffffff.json'), null);
  for (const name of ['secrets.json', '../hub-proof-0123456789abcdef.json', 'hub-proof-0123456789ABCDEF.json', null, 7])
    assert.equal(await readProof(platform, name), null, String(name));
});

test('versions compare as Chrome compares them', () => {
  assert.ok(compareVersions('0.10.0', '0.9.9') > 0);
  assert.ok(compareVersions('1.2', '1.2.0.1') < 0);
  assert.equal(compareVersions('1.2', '1.2.0'), 0);
  assert.ok(isVersion('0.2.0') && isVersion('1') && isVersion('1.2.3.4'));
  for (const bad of ['', 'v1.2.0', '1.2.3.4.5', '1..2', '1.2-beta', null, 3]) assert.equal(isVersion(bad), false, String(bad));
  assert.equal(sameVersion('1.2', '1.2.0'), true);
  assert.equal(sameVersion(null, null), false);
  assert.equal(sameVersion('1.2.0', 'latest'), false);
});
