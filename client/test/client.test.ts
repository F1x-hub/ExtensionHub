import assert from 'node:assert/strict';
import { test } from 'node:test';
import { CHECK_ALARM, OPERATION_ALARM, RETRY_ALARM } from '../src/client';
import type { BusyReason, HubCommandFailed, HubCommandResult, HubReport } from '../src/types';
import { FOLDER, HOUR, MINUTE, world, type FakeBrowser } from './fake-chrome';

const WRITES = ['hello', 'bind', 'apply', 'confirm', 'abandon', 'hub_update'];

async function command(browser: FakeBrowser, name: string, fields: Record<string, unknown> = {}): Promise<HubCommandResult> {
  const answer = browser.send({ type: 'extension-hub', command: name, ...fields });
  assert.ok(answer, `nobody answered the command ${name}`);
  return (await answer) as HubCommandResult;
}

function refusal(result: HubCommandResult): HubCommandFailed {
  assert.equal(result.ok, false, 'expected the command to be refused');
  return result as HubCommandFailed;
}

function internal(browser: FakeBrowser): Record<string, any> {
  return browser.storage.get('extensionHub.internal') as Record<string, any>;
}

// ---- alarms ----

test('the check alarm is created once and never pushed back by a worker start', async () => {
  const w = world();
  await w.start().wake();
  const first = w.browser.alarms.get(CHECK_ALARM)!;
  assert.equal(first.periodInMinutes, 360);
  // Between half an interval and a whole one, so installs do not all ask at once.
  assert.equal(first.scheduledTime, w.clock.now + 270 * MINUTE);

  await w.browser.advance(2 * HOUR);
  await w.start().wake();
  await w.start().wake();
  assert.equal(w.browser.alarms.get(CHECK_ALARM)!.scheduledTime, first.scheduledTime);
  assert.equal(w.browser.alarmCreates.filter((name) => name === CHECK_ALARM).length, 1);
});

test('another interval replaces the alarm', async () => {
  const w = world();
  await w.start().wake();
  await w.start({ checkIntervalMinutes: 60 }).wake();
  assert.equal(w.browser.alarms.get(CHECK_ALARM)!.periodInMinutes, 60);
});

test('startup, install and attach arriving together make one pass', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  w.browser.fireStartup();
  w.browser.fireInstalled();
  await client.settled();
  assert.equal(w.hub.count('status'), 1);
  assert.deepEqual(w.hub.actions(), ['status', 'hello', 'bind', 'check']);
});

test('the check is made when due and when the alarm fires, not at every worker start', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('check'), 1);

  const next = w.start();
  next.attach();
  await next.settled();
  assert.equal(w.hub.count('check'), 1, 'a second worker inside the interval does not check');
  assert.equal(w.hub.count('status'), 2, 'but it does ask the hub for its state');

  await w.browser.advance(270 * MINUTE);
  assert.equal(w.hub.count('check'), 2, 'the alarm checks');
});

// ---- the whole update ----

test('a release is installed, the extension reloads and confirms it', async () => {
  const w = world();
  const hooks: string[] = [];
  const options = {
    beforeUpdate: ({ version }: { version: string }) => { hooks.push(`beforeUpdate ${version}`); },
    beforeReload: ({ from, to }: { from: string; to: string }) => { hooks.push(`beforeReload ${from} ${to}`); },
    afterUpdate: (info: { version: string; previousVersion: string | null }) => { hooks.push(`afterUpdate ${info.previousVersion} ${info.version}`); },
  };
  w.hub.publish(w.product, { version: '0.3.0', notes: 'Новое', size: 123 });
  const client = w.start(options);
  client.attach();
  await client.settled();

  assert.deepEqual(w.hub.actions(), ['status', 'hello', 'bind', 'check', 'hello', 'apply']);
  const apply = w.hub.calls.at(-1)!.request;
  assert.equal(apply.version, '0.3.0');
  assert.match(String(apply.proof), /^folder-/);
  let state = w.browser.state();
  assert.equal(state.phase, 'updating');
  assert.equal(state.operation?.status, 'queued');
  assert.deepEqual([state.latestVersion, state.notes, state.size], ['0.3.0', 'Новое', 123]);
  assert.ok(w.browser.alarms.has(OPERATION_ALARM));
  assert.equal(w.browser.reloads, 0);

  w.hub.progress(w.product, 'downloading');
  await w.browser.advance(2000);
  assert.equal(w.browser.state().operation?.status, 'downloading');
  assert.equal(w.browser.reloads, 0);

  w.hub.swap(w.product);
  await w.browser.advance(2000);
  assert.equal(w.browser.reloads, 1);
  assert.equal(w.hub.count('confirm'), 0, 'the old version cannot confirm the new one');

  // Chrome starts the worker of the new version.
  const after = w.start(options);
  after.attach();
  await after.settled();
  assert.equal(w.browser.runningVersion, '0.3.0');
  assert.equal(w.hub.count('confirm'), 1);
  assert.equal(w.product.journal?.status, 'succeeded');
  state = w.browser.state();
  assert.equal(state.phase, 'idle');
  assert.equal(state.operation?.status, 'succeeded');
  assert.equal(state.updateAvailable, false);
  assert.deepEqual([state.lastUpdate?.version, state.lastUpdate?.previousVersion], ['0.3.0', '0.2.0']);
  assert.equal(state.error, null);
  assert.equal(w.browser.alarms.has(OPERATION_ALARM), false);
  assert.deepEqual(hooks, ['beforeUpdate 0.3.0', 'beforeReload 0.2.0 0.3.0', 'afterUpdate 0.2.0 0.3.0']);
  assert.deepEqual(w.disk.proofFiles(FOLDER), [], 'no proof file is left in the folder');

  // The next worker has nothing to do and does not announce the update again.
  const later = w.start(options);
  later.attach();
  await later.settled();
  assert.equal(w.hub.count('confirm'), 1);
  assert.equal(hooks.length, 3);
  assert.equal(refusal(await command(w.browser, 'update')).code, 'NOTHING_TO_DO');
  assert.equal((await command(w.browser, 'dismissLastUpdate')).state.lastUpdate, null);
});

test('a worker stopped in the middle of an update is replaced by the alarm', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 1);

  // Chrome stops the worker; the next one is woken by the operation alarm.
  const next = w.start();
  next.attach();
  await next.settled();
  assert.equal(w.browser.state().phase, 'updating');
  w.hub.swap(w.product);
  await w.browser.advance(MINUTE);
  assert.equal(w.browser.reloads, 1);
  assert.equal(w.hub.count('apply'), 1);
});

// ---- the folder changes while the client is asking the hub ----

test('a folder replaced between two questions of one pass is not missed', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 1);

  // The executor finishes after the pass has begun and before the hub answers it.
  w.hub.before.set('status', () => w.hub.swap(w.product));
  await w.browser.advance(2000);
  assert.deepEqual([w.browser.state().operation?.status, w.browser.state().phase, w.browser.reloads], ['awaiting_confirmation', 'reload_pending', 1]);

  await w.start().wake();
  assert.equal(w.product.journal?.status, 'succeeded');
  assert.equal(w.browser.state().phase, 'idle');
});

test('a second browser asking while the first one finishes the update is not left on the old version', async () => {
  const w = world();
  const second = w.profile();
  await w.startIn(second).wake();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();

  w.hub.before.set('status', () => {
    w.hub.swap(w.product);
    w.product.journal!.status = 'succeeded';
  });
  await w.startIn(second).wake();
  assert.equal(second.reloads, 1);
});

test('a rollback between two questions of one pass is not missed', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  await w.start().wake();
  assert.equal(w.browser.runningVersion, '0.3.0');

  w.hub.before.set('status', () => w.hub.rollback(w.product, '0.2.0'));
  await w.start().wake();
  assert.equal(w.browser.reloads, 2);
  await w.start().wake();
  assert.deepEqual([w.browser.runningVersion, w.browser.state().operation?.errorCode], ['0.2.0', 'ROLLED_BACK']);
  assert.equal(w.hub.count('apply'), 1, 'the version the person left is not installed again');
});

for (const action of ['hello', 'check'])
  test(`an update made elsewhere while the client waits for "${action}" is picked up by the same pass`, async () => {
    const w = world();
    w.hub.publish(w.product, { version: '0.3.0' });
    w.hub.before.set(action, () => w.hub.updateElsewhere(w.product));
    const client = w.start();
    client.attach();
    await client.settled();
    assert.equal(w.browser.reloads, 1);
    assert.equal(w.hub.count('apply'), 0);
  });

test('an update somebody else started a moment before this one is followed', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'setAutoUpdate', { value: false });
  w.hub.publish(w.product, { version: '0.3.0' });
  await command(w.browser, 'check');
  w.hub.before.set('hello', () => {
    w.hub.updateElsewhere(w.product);
    w.disk.setVersion(FOLDER, '0.2.0');
    w.hub.progress(w.product, 'downloading');
  });
  assert.equal((await command(w.browser, 'update')).state.phase, 'updating');
  assert.equal(w.hub.count('apply'), 0);
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  assert.equal(w.browser.reloads, 1);
});

test('a folder that is gone for a moment is looked at again', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  // Windows moves the old folder away before the other one comes in; a rollback has no running operation to follow.
  const next = w.start();
  w.hub.before.set('status', () => w.disk.remove(FOLDER, 'manifest.json'));
  next.attach();
  await next.settled();
  assert.equal(w.browser.reloads, 0);
  w.disk.setVersion(FOLDER, '0.1.0');
  await w.browser.advance(MINUTE);
  assert.equal(w.browser.reloads, 1);
});

// ---- the convenient moment ----

test('an automatic update waits for busy pages without bothering the hub', async () => {
  const w = world();
  let busy: BusyReason[] = [{ id: 'scan', label: 'Сканер читает фото' }];
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start({ busyReasons: () => busy });
  client.attach();
  await client.settled();

  assert.equal(w.hub.count('apply'), 0);
  assert.deepEqual(w.browser.state().waitingFor, busy);
  assert.equal(w.browser.state().updateAvailable, true);
  assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, w.clock.now + MINUTE);

  // Still busy: asked after 1, 2, 5 and then every 5 minutes, and the hub hears nothing.
  const calls = w.hub.calls.length;
  for (const minutes of [1, 2, 5, 5]) {
    await w.browser.advance(minutes * MINUTE);
    assert.equal(w.hub.calls.length, calls);
  }
  assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, w.clock.now + 5 * MINUTE);

  busy = [];
  await w.browser.advance(5 * MINUTE);
  assert.equal(w.hub.count('apply'), 1);
  assert.deepEqual(w.browser.state().waitingFor, []);
});

test('the pages are asked a second time right before the reload', async () => {
  const w = world();
  let busy: BusyReason[] = [];
  let asked = 0;
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start({ busyReasons: () => { asked += 1; return busy; } });
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 1);
  const before = asked;

  // A scan started while the release was downloading.
  busy = [{ id: 'scan' }];
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  assert.ok(asked > before);
  assert.equal(w.browser.reloads, 0);
  assert.equal(w.browser.state().phase, 'reload_pending');
  assert.deepEqual(w.browser.state().waitingFor, [{ id: 'scan' }]);

  busy = [];
  await w.browser.advance(MINUTE);
  assert.equal(w.browser.reloads, 1);
});

test('a manual update shows the reasons and goes on only when told to', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start({ busyReasons: async () => [{ id: 'battle', label: 'Идёт партия' }, { id: 'battle' }, { id: '' } as BusyReason] });
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 0);

  const asked = refusal(await command(w.browser, 'update'));
  assert.equal(asked.code, 'BUSY');
  assert.deepEqual(asked.reasons, [{ id: 'battle', label: 'Идёт партия' }]);
  assert.equal(w.hub.count('apply'), 0);

  assert.equal((await command(w.browser, 'update', { force: true })).ok, true);
  assert.equal(w.hub.count('apply'), 1);

  // The reload is a second decision of the person.
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  assert.equal(w.browser.reloads, 0);
  assert.equal(refusal(await command(w.browser, 'reload')).code, 'BUSY');
  assert.equal((await command(w.browser, 'reload', { force: true })).ok, true);
  assert.equal(w.browser.reloads, 1);
});

test('a product that cannot tell whether it is busy is busy', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start({ busyReasons: () => { throw new Error('page crashed'); } });
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 0);
  assert.deepEqual(w.browser.state().waitingFor, [{ id: 'busy-check-failed' }]);
});

test('a hook that never returns does not hold the reload for ever', async () => {
  const w = world();
  w.disk.setVersion(FOLDER, '0.3.0');
  const client = w.start({ beforeReload: () => new Promise<void>(() => undefined) });
  const woken = client.wake();
  await w.browser.advance(9_000);
  assert.equal(w.browser.reloads, 0);
  await w.browser.advance(1_000);
  await woken;
  assert.equal(w.browser.reloads, 1);
});

// ---- automatic updates switched off ----

test('with automatic updates off nothing is installed until the person says so', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal((await command(w.browser, 'setAutoUpdate', { value: false })).state.autoUpdate, false);

  w.hub.publish(w.product, { version: '0.3.0' });
  w.hub.hubFeed = { version: '2.1.0' };
  const checked = await command(w.browser, 'check');
  assert.equal(checked.ok, true);
  assert.equal(checked.state.updateAvailable, true);
  assert.equal(checked.state.hub.updateAvailable, true);
  assert.equal(w.hub.calls.at(-1)!.request.force, true, 'a check the person asked for is a fresh one');
  await w.browser.advance(12 * HOUR);
  assert.equal(w.hub.count('apply') + w.hub.count('hub_update'), 0);

  // The setting survives a worker restart.
  const next = w.start();
  next.attach();
  await next.settled();
  assert.equal(w.browser.state().autoUpdate, false);
  assert.equal(w.hub.count('apply'), 0);

  assert.equal((await command(w.browser, 'update')).ok, true);
  assert.equal(w.hub.count('apply'), 1);
});

test('files that are already newer are picked up even with automatic updates off', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'setAutoUpdate', { value: false });
  // The hub window installed the release.
  w.disk.setVersion(FOLDER, '0.3.0');
  const next = w.start();
  await next.wake();
  assert.equal(w.browser.reloads, 1);
});

// ---- confirmation ----

test('an update made in the hub window is confirmed by the worker that starts on it', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'setAutoUpdate', { value: false });

  // The person pressed "update" in the hub window: no install event will say "update" to an unpacked extension.
  w.hub.publish(w.product, { version: '0.3.0' });
  w.product.journal = {
    operationId: '11111111-2222-4333-8444-555555555555', status: 'queued', version: '0.3.0', errorCode: null, errorMessage: null,
    startedAt: w.clock.now, lastProgressAt: w.clock.now, previousVersion: '0.2.0', confirmProofFile: null, confirmNonce: null,
    installPath: FOLDER, lastWorkingVersion: null,
  };
  w.hub.swap(w.product);

  const second = w.start();
  await second.wake();
  assert.equal(w.browser.reloads, 1);
  assert.equal(w.hub.count('confirm'), 0);

  const third = w.start();
  await third.wake();
  assert.equal(w.hub.count('confirm'), 1);
  const confirm = w.hub.calls.find((call) => call.action === 'confirm')!.request;
  assert.deepEqual([confirm.operationId, confirm.version], ['11111111-2222-4333-8444-555555555555', '0.3.0']);
  assert.equal(w.product.journal.status, 'succeeded');
});

test('a browser started a day later still confirms', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);

  // The browser was closed before the worker saw the swap, and opened two days later.
  w.clock.now += 48 * HOUR;
  w.browser.runningVersion = '0.3.0';
  const next = w.start();
  await next.wake();
  assert.equal(w.hub.count('confirm'), 1);
  assert.equal(w.product.journal?.status, 'succeeded');
  assert.equal(w.browser.state().phase, 'idle');
});

test('a browser that loads another folder with the same version confirms nothing', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);

  const copy = 'D:/Dev/binder-build';
  w.disk.setVersion(copy, '0.3.0');
  const other = w.profile(copy);
  await w.startIn(other).wake();
  assert.equal(w.hub.count('confirm'), 0);
  assert.equal(w.product.journal?.status, 'awaiting_confirmation');
  assert.ok(other.log().some((entry) => entry.event === 'confirm.no_proof'));
});

test('a replacement nobody can confirm is closed by the browser that loads the folder', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);
  // The folder was put back by hand before the browser reloaded.
  w.disk.setVersion(FOLDER, '0.2.0');
  await w.browser.advance(2000);

  assert.equal(w.browser.reloads, 0);
  const abandon = w.hub.calls.find((call) => call.action === 'abandon')!;
  assert.equal(abandon.request.reason, 'RELOAD_VERSION_MISMATCH');
  assert.equal(abandon.answer.ok, true);
  assert.deepEqual([w.product.journal?.status, w.product.journal?.errorCode], ['failed', 'RELOAD_VERSION_MISMATCH']);
  assert.equal(w.hub.count('apply'), 1, 'the same release is not started again at once');
  assert.equal(w.browser.state().phase, 'failed');
});

// ---- which folder ----

test('a browser that loads another folder learns it and starts no update', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const copy = 'D:/Dev/binder-build';
  w.disk.setVersion(copy, '0.2.0');
  const other = w.profile(copy);
  const client = w.startIn(other);
  client.attach();
  await client.settled();

  assert.deepEqual(w.hub.actions(), ['status', 'hello', 'check']);
  let state = other.state();
  assert.equal(state.folderMismatch, true);
  assert.equal(state.updateAvailable, true);
  assert.equal(state.bindingVerified, false);
  assert.deepEqual(w.disk.proofFiles(copy), []);

  // Not asked again at every worker start: once a day, or when the person says so.
  const next = w.startIn(other);
  next.attach();
  await next.settled();
  assert.equal(w.hub.count('hello'), 1);
  assert.equal(refusal(await command(other, 'bind')).code, 'FOLDER_NOT_LOADED');
  assert.equal(w.hub.count('hello'), 2);
  assert.equal(refusal(await command(other, 'update')).code, 'FOLDER_NOT_LOADED');
  assert.equal(w.hub.count('apply'), 0);

  // The person connects this folder in the hub window.
  w.hub.connect(w.product, copy);
  await other.advance(11_000);
  const bound = await command(other, 'bind');
  assert.equal(bound.ok, true);
  state = bound.state;
  assert.deepEqual([state.folderMismatch, state.bindingVerified], [false, true]);
  assert.equal(w.product.config?.bindingVerified, true);
  assert.equal((await command(other, 'update')).ok, true);
  assert.equal(w.hub.count('apply'), 1);
});

test('the proof is asked again after a day', async () => {
  const w = world();
  const copy = 'D:/Dev/binder-build';
  w.disk.setVersion(copy, '0.2.0');
  const other = w.profile(copy);
  await w.startIn(other).wake();
  assert.equal(w.hub.count('hello'), 1);
  w.clock.now += 23 * HOUR;
  await w.startIn(other).wake();
  assert.equal(w.hub.count('hello'), 1);
  w.clock.now += 2 * HOUR;
  await w.startIn(other).wake();
  assert.equal(w.hub.count('hello'), 2);
});

test('a second profile on the same folder reloads onto the new files and confirms nothing twice', async () => {
  const w = world();
  const second = w.profile();
  const idle = w.startIn(second);
  idle.attach();
  await idle.settled();

  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  await w.start().wake();
  assert.equal(w.product.journal?.status, 'succeeded');

  // The other profile still runs 0.2.0 from a folder that now holds 0.3.0.
  let announced = 0;
  await w.startIn(second).wake();
  assert.equal(second.reloads, 1);
  await w.startIn(second, { afterUpdate: () => { announced += 1; } }).wake();
  assert.equal(second.runningVersion, '0.3.0');
  assert.equal(announced, 1);
  assert.equal(w.hub.count('confirm'), 1);
  assert.equal(w.hub.count('apply'), 1);
  assert.deepEqual([second.state().phase, second.state().error], ['idle', null]);
});

test('a reload that changes nothing is not repeated for ever', async () => {
  const w = world();
  w.browser.reloadChangesNothing = true;
  w.disk.setVersion(FOLDER, '0.3.0');
  for (let start = 0; start < 5; start += 1) await w.start().wake();
  assert.equal(w.browser.reloads, 2);
  const state = w.browser.state();
  assert.equal(state.phase, 'reload_pending');
  assert.deepEqual([state.error?.action, state.error?.code], ['reload', 'RELOAD_NOT_APPLIED']);

  // The person may still try.
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal((await command(w.browser, 'reload')).ok, true);
  assert.equal(w.browser.reloads, 3);

  // When the browser does pick the files up, the count starts over.
  w.browser.reloadChangesNothing = false;
  await w.start().wake();
  assert.equal(internal(w.browser).reload, null);
  assert.equal(w.browser.state().phase, 'idle');
});

// ---- when things fail ----

test('a hub that crashes is asked again after 1, 2, 5, 10 and then every 30 minutes', async () => {
  const w = world();
  w.browser.hostCrashes = true;
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.browser.state().hub.status, 'failing');
  assert.deepEqual([w.browser.state().error?.action, w.browser.state().error?.code], ['status', 'HUB_FAILING']);

  for (const minutes of [1, 2, 5, 10, 30, 30]) {
    assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, w.clock.now + minutes * MINUTE, `${minutes} minutes`);
    await w.browser.advance(minutes * MINUTE);
  }

  w.browser.hostCrashes = false;
  await w.browser.advance(30 * MINUTE);
  const state = w.browser.state();
  assert.deepEqual([state.hub.status, state.error], ['ok', null]);
  assert.equal(internal(w.browser).retryStep, 0);
  assert.equal(w.browser.alarms.has(RETRY_ALARM), false);
});

test('a feed that cannot be read is retried, and the last known release stays', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.2.0', notes: 'Известный релиз' });
  const client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'setAutoUpdate', { value: false });

  w.product.feedError = 'NETWORK_SLOW';
  w.product.feedStale = true;
  const checked = await command(w.browser, 'check');
  assert.equal(checked.ok, true);
  assert.deepEqual([checked.state.feedError, checked.state.feedStale, checked.state.notes], ['NETWORK_SLOW', true, 'Известный релиз']);
  const planned = w.clock.now + MINUTE;
  assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, planned);

  // Another failure before the retry does not move the retry further away.
  await w.browser.advance(30_000);
  await command(w.browser, 'check');
  assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, planned);

  w.product.feedError = null;
  w.product.feedStale = false;
  await w.browser.advance(30_000);
  assert.equal(w.browser.state().feedError, null);
  assert.equal(w.browser.alarms.has(RETRY_ALARM), false);
});

test('an update that failed is tried again later and later', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 1);

  w.hub.fail(w.product, 'DOWNLOAD_FAILED');
  await w.browser.advance(2000);
  let state = w.browser.state();
  assert.equal(state.phase, 'failed');
  assert.equal(state.operation?.errorCode, 'DOWNLOAD_FAILED');
  assert.equal(w.hub.count('apply'), 1);
  assert.equal(w.browser.alarms.has(OPERATION_ALARM), false);

  await w.browser.advance(29 * MINUTE);
  assert.equal(w.hub.count('apply'), 1);
  await w.browser.advance(MINUTE);
  assert.equal(w.hub.count('apply'), 2, 'half an hour after the first failure');

  w.hub.fail(w.product, 'DOWNLOAD_FAILED');
  await w.browser.advance(119 * MINUTE);
  assert.equal(w.hub.count('apply'), 2);
  await w.browser.advance(2 * MINUTE);
  assert.equal(w.hub.count('apply'), 3, 'two hours after the second');

  // The person does not have to wait.
  w.hub.fail(w.product, 'DOWNLOAD_FAILED');
  await w.browser.advance(2000);
  assert.equal((await command(w.browser, 'update')).ok, true);
  assert.equal(w.hub.count('apply'), 4);
  state = w.browser.state();
  assert.equal(state.phase, 'updating');
});

test('a refusal to start counts as a failure; a busy hub is only asked again', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  w.product.executorFails = true;
  const client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 1);
  assert.deepEqual([w.browser.state().error?.action, w.browser.state().error?.code], ['apply', 'EXECUTOR_START_FAILED']);
  assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, w.clock.now + 30 * MINUTE);

  w.product.executorFails = false;
  w.product.locked = true;
  await w.browser.advance(30 * MINUTE);
  // The hub could not place a proof: another process holds the product.
  assert.equal(w.hub.count('apply'), 1);
  assert.equal(w.browser.state().error?.code, 'PROOF_UNAVAILABLE');
  assert.equal(w.browser.alarms.get(RETRY_ALARM)?.scheduledTime, w.clock.now + MINUTE);

  w.product.locked = false;
  await w.browser.advance(MINUTE);
  assert.equal(w.hub.count('apply'), 2);
  assert.equal(w.browser.state().phase, 'updating');
});

test('an interrupted update is left to the hub window', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.fail(w.product, 'RECOVERY_FAILED', 'recovery_required');
  await w.browser.advance(2000);
  assert.equal(w.browser.state().phase, 'needs_hub');
  await w.browser.advance(24 * HOUR);
  assert.equal(w.hub.count('apply'), 1);
});

test('a version rolled back in the hub window is not installed again', async () => {
  const w = world();
  w.product.config!.skippedVersion = '0.3.0';
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  const state = w.browser.state();
  assert.deepEqual([state.updateAvailable, state.skippedVersion, state.latestVersion], [false, '0.3.0', '0.3.0']);
  assert.equal(w.hub.count('apply'), 0);
  assert.equal(refusal(await command(w.browser, 'update')).code, 'NOTHING_TO_DO');
});

test('nothing new is started while a replacement waits for its confirmation', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);
  // This browser cannot confirm: the proof is gone and it was closed before reloading.
  w.disk.remove(FOLDER, w.product.journal!.confirmProofFile!);
  w.browser.runningVersion = '0.3.0';
  w.hub.publish(w.product, { version: '0.4.0' });

  const next = w.start();
  next.attach();
  await next.settled();
  await command(w.browser, 'check');
  assert.equal(w.browser.state().updateAvailable, true);
  assert.equal(w.hub.count('apply'), 1);

  // A day later the hub closes the replacement itself; the next scheduled check puts the next release in.
  await w.browser.advance(22 * HOUR);
  assert.equal(w.hub.count('apply'), 1);
  await w.browser.advance(8 * HOUR);
  assert.equal(w.hub.count('apply'), 2);
  assert.equal(w.hub.calls.filter((call) => call.action === 'apply').at(-1)!.request.version, '0.4.0');
});

test('the latest release changed between the check and the update', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'setAutoUpdate', { value: false });
  w.hub.publish(w.product, { version: '0.3.0' });
  await command(w.browser, 'check');
  w.hub.publish(w.product, { version: '0.3.1' });

  assert.equal(refusal(await command(w.browser, 'update')).code, 'VERSION_MISMATCH');
  // The next pass checks again instead of waiting six hours.
  await w.start().wake();
  assert.equal(w.browser.state().latestVersion, '0.3.1');
});

// ---- the hub itself ----

test('no hub: the state says so and GitHub is asked once a day whether a release exists', async () => {
  const w = world();
  w.browser.hostRegistered = false;
  w.browser.releases = { tag_name: 'v0.3.0' };
  const options = { releasesRepository: 'F1x-hub/Binder' };
  const client = w.start(options);
  client.attach();
  await client.settled();

  let state = w.browser.state();
  assert.equal(state.hub.status, 'missing');
  assert.equal(state.releaseWithoutHub?.version, '0.3.0');
  assert.deepEqual(w.browser.fetches, ['https://api.github.com/repos/F1x-hub/Binder/releases/latest']);
  assert.equal(w.browser.alarms.has(RETRY_ALARM), false, 'an absent hub is not polled');
  assert.equal(refusal(await command(w.browser, 'update')).code, 'HUB_MISSING');
  assert.equal(refusal(await command(w.browser, 'check')).code, 'HUB_MISSING');

  await w.start(options).wake();
  assert.equal(w.browser.fetches.length, 1);
  w.clock.now += 25 * HOUR;
  await w.start(options).wake();
  assert.equal(w.browser.fetches.length, 2);

  // The hub is installed: the next pass finds it.
  w.browser.hostRegistered = true;
  await w.start(options).wake();
  state = w.browser.state();
  assert.deepEqual([state.hub.status, state.hub.version, state.releaseWithoutHub, state.error], ['ok', '2.0.0', null, null]);
});

test('no hub: an older or unreadable release is not announced, and a failed request is not fatal', async () => {
  const w = world();
  w.browser.hostRegistered = false;
  const options = { releasesRepository: 'F1x-hub/Binder' };
  for (const releases of [{ tag_name: 'v0.2.0' }, { tag_name: 'nightly' }, { message: 'Not Found' }, new Error('offline')]) {
    w.browser.releases = releases;
    w.clock.now += 25 * HOUR;
    await w.start(options).wake();
    assert.equal(w.browser.state().releaseWithoutHub, null);
  }
  w.browser.releases = { tag_name: 'v0.3.0' };
  w.clock.now += 25 * HOUR;
  await w.start({ releasesRepository: 'not a repository' }).wake();
  assert.equal(w.browser.fetches.length, 4);
});

test('a hub that refuses the extension, an old hub, a hub that hangs', async () => {
  const w = world();
  w.browser.hostForbidden = true;
  await w.start().wake();
  assert.equal(w.browser.state().hub.status, 'forbidden');

  w.browser.hostForbidden = false;
  w.browser.legacyHub = true;
  await w.start().wake();
  assert.equal(w.browser.state().hub.status, 'outdated');
  assert.equal(w.browser.alarms.has(RETRY_ALARM), false);

  w.browser.legacyHub = false;
  w.browser.hostHangs = true;
  const woken = w.start().wake();
  await w.browser.advance(20_000);
  assert.equal((await woken).hub.status, 'failing');

  w.browser.hostHangs = false;
  await w.start().wake();
  assert.equal(w.browser.state().hub.status, 'ok');
});

test('the extension is not connected in the hub', async () => {
  const w = world();
  w.product.config = null;
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  const state = w.browser.state();
  assert.deepEqual([state.hub.status, state.connected, state.latestVersion, state.updateAvailable], ['ok', false, '0.3.0', false]);
  assert.deepEqual(w.hub.actions(), ['status', 'check']);
  assert.equal(refusal(await command(w.browser, 'update')).code, 'NOT_CONNECTED');
  assert.equal(refusal(await command(w.browser, 'bind')).code, 'NOT_CONNECTED');
});

test('the hub updates itself first, then the release goes in', async () => {
  const w = world();
  w.hub.hubFeed = { version: '2.1.0' };
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();

  assert.equal(w.hub.count('hub_update'), 1);
  assert.equal(w.hub.count('apply'), 0);
  assert.equal(w.browser.state().hub.update?.status, 'queued');
  assert.ok(w.browser.alarms.has(OPERATION_ALARM));
  await w.browser.advance(10_000);
  assert.equal(w.hub.count('hub_update'), 1, 'not asked twice while it runs');
  assert.equal(w.hub.count('apply'), 0);

  w.hub.finishSelfUpdate();
  await w.browser.advance(2000);
  const state = w.browser.state();
  assert.deepEqual([state.hub.version, state.hub.updateAvailable, state.hub.update?.status], ['2.1.0', false, 'succeeded']);
  assert.equal(w.hub.count('apply'), 1);
});

test('a release that needs a newer hub waits for the hub', async () => {
  const w = world();
  w.product.feed = null;
  w.product.feedError = 'HUB_TOO_OLD';
  w.product.requiredHubVersion = '2.1.0';
  w.hub.hubFeed = { version: '2.1.0' };
  const client = w.start();
  client.attach();
  await client.settled();

  let state = w.browser.state();
  assert.deepEqual([state.hub.status, state.hub.requiredVersion, state.feedError], ['outdated', '2.1.0', 'HUB_TOO_OLD']);
  assert.equal(w.hub.count('hub_update'), 1);
  assert.equal(w.hub.count('apply'), 0);
  assert.equal(w.browser.alarms.has(RETRY_ALARM), false, 'asking the feed again would not help');

  w.hub.finishSelfUpdate();
  w.hub.publish(w.product, { version: '0.3.0' });
  w.product.requiredHubVersion = null;
  await w.browser.advance(2000);
  state = w.browser.state();
  assert.deepEqual([state.hub.status, state.hub.version], ['ok', '2.1.0']);
  assert.equal(w.hub.count('apply'), 1);
});

test('a failed hub update is not hammered', async () => {
  const w = world();
  w.hub.hubFeed = { version: '2.1.0' };
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.finishSelfUpdate(false);
  // The check four and a half hours later does not try again; the one after it does.
  await w.browser.advance(5 * HOUR);
  assert.equal(w.hub.count('hub_update'), 1);
  assert.equal(w.browser.state().hub.update?.errorCode, 'HUB_UPDATE_FAILED');
  await w.browser.advance(6 * HOUR);
  assert.equal(w.hub.count('hub_update'), 2);

  // The person can ask at any time.
  w.hub.finishSelfUpdate(false);
  await w.browser.advance(2000);
  assert.equal((await command(w.browser, 'updateHub')).ok, true);
  assert.equal(w.hub.count('hub_update'), 3);
});

// ---- a build that only reads ----

test('a build without the release channel only reads', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  w.hub.hubFeed = { version: '2.1.0' };
  w.browser.hostRegistered = true;
  // Alarms left by a release build in the same profile.
  for (const name of [CHECK_ALARM, RETRY_ALARM, OPERATION_ALARM]) w.browser.alarms.set(name, { scheduledTime: w.clock.now + HOUR });
  w.disk.setVersion(FOLDER, '0.2.1');
  let announced = 0;
  const client = w.start({ enabled: false, releasesRepository: 'F1x-hub/Binder', afterUpdate: () => { announced += 1; } });
  client.attach();
  await client.settled();

  assert.deepEqual(w.hub.actions(), ['status']);
  assert.equal(w.browser.alarms.size, 0);
  assert.equal(w.browser.reloads, 0);
  let state = w.browser.state();
  assert.deepEqual([state.enabled, state.hub.status, state.phase, state.diskVersion], [false, 'ok', 'reload_pending', '0.2.1']);

  const checked = await command(w.browser, 'check');
  assert.equal(checked.ok, true);
  state = checked.state;
  assert.deepEqual([state.latestVersion, state.updateAvailable, state.hub.updateAvailable], ['0.3.0', true, true]);
  for (const name of ['update', 'reload', 'updateHub', 'bind'])
    assert.equal(refusal(await command(w.browser, name, { force: true })).code, 'READ_ONLY', name);
  await w.browser.advance(24 * HOUR);
  for (const action of WRITES) assert.equal(w.hub.count(action), 0, action);
  assert.equal(w.browser.alarms.size, 0);
  assert.equal(w.browser.reloads, 0);

  // Without a hub it does not ask GitHub either, and a rebuild is not "an update".
  w.browser.hostRegistered = false;
  w.browser.runningVersion = '0.2.1';
  await w.start({ enabled: false, releasesRepository: 'F1x-hub/Binder', afterUpdate: () => { announced += 1; } }).wake();
  assert.equal(w.browser.fetches.length, 0);
  assert.equal(announced, 0);
  assert.equal(w.browser.state().lastUpdate, null);
});

test('a build that only reads starts nothing even when asked directly', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start({ enabled: false });
  client.attach();
  await client.settled();
  await command(w.browser, 'check');
  assert.equal(w.browser.state().updateAvailable, true);
  assert.equal(refusal(await command(w.browser, 'update', { force: true })).code, 'READ_ONLY');
  assert.equal(refusal(await command(w.browser, 'setAutoUpdate', { value: true }).then((result) => command(w.browser, 'update'))).code, 'READ_ONLY');
  assert.deepEqual(w.hub.actions().filter((action) => WRITES.includes(action)), []);
});

// ---- commands and the report ----

test('messages that are not for the client are left alone, unknown commands are refused', async () => {
  const w = world();
  const client = w.start();
  client.attach();
  await client.settled();
  for (const message of [null, 'text', { type: 'something-else', command: 'update' }, { command: 'update' }])
    assert.equal(w.browser.send(message), undefined);
  assert.equal(refusal(await command(w.browser, 'format')).code, 'COMMAND_UNKNOWN');
  const read = await command(w.browser, 'state');
  assert.equal(read.ok, true);
  assert.deepEqual([read.state.schema, read.state.productId, read.state.runningVersion, read.state.clientVersion], [1, 'binder', '0.2.0', '0.0.0-test']);
});

test('the state of another product or another shape is not carried over', async () => {
  const w = world();
  w.browser.storage.set('extensionHub.state', { schema: 1, productId: 'movielist', latestVersion: '9.9.9', updateAvailable: true });
  w.browser.storage.set('extensionHub.settings', 'broken');
  w.browser.storage.set('extensionHub.internal', ['broken']);
  w.browser.storage.set('extensionHub.log', 'broken');
  w.product.config = null;
  w.product.feed = null;
  const state = await w.start().wake();
  assert.deepEqual([state.productId, state.latestVersion, state.updateAvailable, state.autoUpdate], ['binder', null, false, true]);
});

test('the report holds the state and the log, and no proof', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  const next = w.start();
  next.attach();
  await next.settled();

  const answer = (await w.browser.send({ type: 'extension-hub', command: 'report' })) as HubReport;
  assert.equal(answer.ok, true);
  const report = JSON.parse(answer.report) as Record<string, any>;
  assert.deepEqual([report.productId, report.hostName, report.state.runningVersion], ['binder', 'com.binder.updater', '0.3.0']);
  const events = (report.log as Array<{ event: string }>).map((entry) => entry.event);
  for (const event of ['bind.done', 'check.done', 'apply.started', 'reload', 'version.changed', 'confirm.done'])
    assert.ok(events.includes(event), event);

  const nonces = w.hub.calls.map((call) => call.request.proof).filter((proof): proof is string => typeof proof === 'string');
  assert.equal(nonces.length, 3);
  const stored = JSON.stringify([...w.browser.storage.values()]);
  for (const nonce of nonces) {
    assert.equal(answer.report.includes(nonce), false);
    assert.equal(stored.includes(nonce), false);
  }
});

test('the log does not grow without end', async () => {
  const w = world();
  w.browser.hostCrashes = true;
  const client = w.start();
  client.attach();
  await client.settled();
  await w.browser.advance(14 * 24 * HOUR);
  assert.ok(w.browser.log().length <= 200);
  assert.ok(w.browser.log().length > 100);
});
