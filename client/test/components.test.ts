// Components: MovieList's media player, which the hub installs and updates
// next to the extension.

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { OPERATION_ALARM, RETRY_ALARM } from '../src/client';
import type { BusyReason, HubCommandFailed, HubCommandResult } from '../src/types';
import { MINUTE, movieWorld, world, type FakeBrowser } from './fake-chrome';

const PLAYER = 'mediaPlayerSuite';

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

test('the state describes the media player; a product without components has none', async () => {
  const w = movieWorld();
  const client = w.start();
  client.attach();
  await client.settled();
  const player = w.browser.state().components[PLAYER]!;
  assert.deepEqual(player, {
    installed: true, layoutValid: true, version: '0.1.9', status: 'installed', brokerAvailable: true, running: true, ready: true,
    port: 3000, needsFullSetup: false, latestVersion: '0.1.9', updateAvailable: false, requiredHubVersion: null, catalogError: null,
    checkedAt: w.clock.now, autoUpdate: true, waitingFor: [], operation: null,
  });
  assert.equal(w.hub.count('component_apply'), 0, 'nothing newer to install');

  const binder = world();
  await binder.start().wake();
  assert.deepEqual(binder.browser.state().components, {});
});

test('a newer player is installed on its own and followed until it is done', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  assert.deepEqual(w.hub.actions(), ['status', 'hello', 'bind', 'check', 'hello', 'component_apply']);
  const request = w.hub.calls.at(-1)!.request;
  assert.deepEqual([request.componentId, request.version, request.install], [PLAYER, '0.2.0', false]);
  assert.equal(w.player.journal?.operationId, request.operationId);
  assert.equal(w.browser.state().components[PLAYER]!.operation?.status, 'queued');
  assert.ok(w.browser.alarms.has(OPERATION_ALARM), 'the alarm follows the update when the worker stops');

  w.hub.componentProgress(w.player, 'installing');
  await w.browser.advance(2000);
  assert.equal(w.browser.state().components[PLAYER]!.operation?.status, 'installing');
  assert.equal(w.hub.count('hello'), 2, 'no folder proof is asked for while the worker holds the product');

  w.hub.componentProgress(w.player, 'succeeded');
  await w.browser.advance(2000);
  const player = w.browser.state().components[PLAYER]!;
  assert.equal(player.operation?.status, 'succeeded');
  assert.equal(player.version, '0.2.0');
  assert.equal(player.updateAvailable, false);
  assert.equal(w.browser.alarms.has(OPERATION_ALARM), false);
  assert.equal(w.hub.count('component_apply'), 1);
  assert.equal(w.hub.count('apply'), 0, 'the extension itself was up to date');
});

test('busy pages hold the player update; the component asks its own question', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  let playing: BusyReason[] = [{ id: 'playback', label: 'A film is playing' }];
  const asked: string[] = [];
  const client = w.start({
    busyReasons: () => { asked.push('extension'); return [{ id: 'form' }]; },
    componentBusyReasons: ({ componentId }) => { asked.push(componentId); return playing; },
  });
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('component_apply'), 0);
  assert.deepEqual(asked, [PLAYER], 'the extension question is not asked for the player');
  assert.deepEqual(w.browser.state().components[PLAYER]!.waitingFor, [{ id: 'playback', label: 'A film is playing' }]);
  assert.deepEqual(w.browser.state().waitingFor, [], 'the extension itself does not wait');
  assert.equal(internal(w.browser).waiting.what, 'component');
  assert.equal(w.browser.alarms.get(RETRY_ALARM)!.scheduledTime, w.clock.now + MINUTE);

  await w.browser.advance(MINUTE);
  assert.equal(w.hub.count('component_apply'), 0, 'still playing');
  assert.equal(internal(w.browser).waiting.step, 1);

  playing = [];
  await w.browser.advance(2 * MINUTE);
  assert.equal(w.hub.count('component_apply'), 1, 'the film ended');
  assert.deepEqual(w.browser.state().components[PLAYER]!.waitingFor, []);
  assert.equal(internal(w.browser).waiting, null);
});

test('without its own question the player asks the extension one', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  const client = w.start({ busyReasons: () => [{ id: 'scan' }] });
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('component_apply'), 0);
  assert.deepEqual(w.browser.state().components[PLAYER]!.waitingFor, [{ id: 'scan' }]);
});

test('a manual player update asks about busy pages, and force skips the question', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  // The user turned automatic player updates off earlier.
  w.browser.storage.set('extensionHub.settings', { autoUpdate: true, componentAutoUpdate: { [PLAYER]: false, junk: 'yes' } });
  const client = w.start({ componentBusyReasons: () => [{ id: 'playback' }] });
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('component_apply'), 0);
  assert.equal(w.browser.state().components[PLAYER]!.autoUpdate, false);
  assert.deepEqual(w.browser.state().components[PLAYER]!.waitingFor, [], 'nothing waits when the user updates by hand');

  const busy = refusal(await command(w.browser, 'updateComponent', { componentId: PLAYER }));
  assert.equal(busy.code, 'BUSY');
  assert.deepEqual(busy.reasons, [{ id: 'playback' }]);
  assert.equal(internal(w.browser).waiting, null, 'with automatic updates off the client does not come back by itself');

  const forced = await command(w.browser, 'updateComponent', { componentId: PLAYER, force: true });
  assert.equal(forced.ok, true);
  assert.equal(w.player.journal?.status, 'queued');
  assert.equal(w.browser.log().find((entry) => entry.event === 'component.started')?.manual, true);
});

test('the auto-update setting of a component is kept across workers', async () => {
  const w = movieWorld();
  let client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'setComponentAutoUpdate', { componentId: PLAYER, value: false });
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  client = w.start();
  client.attach();
  await client.settled();
  await command(w.browser, 'check');
  assert.equal(w.browser.state().components[PLAYER]!.autoUpdate, false);
  assert.equal(w.browser.state().components[PLAYER]!.updateAvailable, true);
  assert.equal(w.hub.count('component_apply'), 0);

  await command(w.browser, 'setComponentAutoUpdate', { componentId: PLAYER, value: true });
  assert.equal(w.hub.count('component_apply'), 1, 'turning it on starts the waiting update');
});

test('a failed player update is not hammered and can be closed', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.componentProgress(w.player, 'failed', 'SUITE_UPDATE_FAILED');
  await w.browser.advance(2000);
  const player = w.browser.state().components[PLAYER]!;
  assert.equal(player.operation?.status, 'failed');
  assert.equal(player.operation?.errorCode, 'SUITE_UPDATE_FAILED');
  assert.equal(internal(w.browser).componentFailures[PLAYER].count, 1);

  await w.browser.advance(20 * MINUTE);
  assert.equal(w.hub.count('component_apply'), 1, 'the same version waits 30 minutes');

  const dismissed = await command(w.browser, 'dismissComponent', { componentId: PLAYER });
  assert.equal(dismissed.ok, true);
  assert.equal(w.player.journal?.status, 'dismissed');
  assert.equal(w.browser.state().components[PLAYER]!.operation?.status, 'dismissed');
  assert.equal(refusal(await command(w.browser, 'dismissComponent', { componentId: PLAYER })).code, 'NOTHING_TO_DO');

  await w.browser.advance(11 * MINUTE);
  assert.equal(w.hub.count('component_apply'), 2, 'then it is tried again');
  w.hub.componentProgress(w.player, 'succeeded');
  await w.browser.advance(2000);
  assert.equal(internal(w.browser).componentFailures[PLAYER], undefined);
});

test('the player and the extension do not update at the same time', async () => {
  // The player runs: the extension waits.
  let w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  let client = w.start();
  client.attach();
  await client.settled();
  w.hub.publish(w.product, { version: '1.9.0' });
  await command(w.browser, 'check');
  assert.equal(w.browser.state().updateAvailable, true);
  assert.equal(w.hub.count('apply'), 0);
  assert.equal(refusal(await command(w.browser, 'update')).code, 'UPDATE_IN_PROGRESS');
  w.hub.componentProgress(w.player, 'succeeded');
  await w.browser.advance(2000);
  assert.equal(w.hub.count('apply'), 1, 'the extension goes once the player is done');

  // The extension updates: the player waits.
  w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  w.hub.publish(w.product, { version: '1.9.0' });
  client = w.start();
  client.attach();
  await client.settled();
  assert.equal(w.hub.count('apply'), 1);
  assert.equal(w.hub.count('component_apply'), 0);
  assert.equal(refusal(await command(w.browser, 'updateComponent', { componentId: PLAYER })).code, 'UPDATE_IN_PROGRESS');
});

test('a player that needs the full Setup or a newer hub is left to the user', async () => {
  // Installed by an old Setup that left no version: only the full Setup repairs it.
  let w = movieWorld();
  w.player.version = null;
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  let client = w.start();
  client.attach();
  await client.settled();
  let player = w.browser.state().components[PLAYER]!;
  assert.equal(player.needsFullSetup, true);
  assert.equal(player.status, 'migration_required');
  assert.equal(w.hub.count('component_apply'), 0);
  assert.equal(refusal(await command(w.browser, 'updateComponent', { componentId: PLAYER })).code, 'NOTHING_TO_DO');
  assert.equal((await command(w.browser, 'updateComponent', { componentId: PLAYER, install: true })).ok, true);
  assert.equal(w.player.journal?.install, true);

  // The latest player needs a newer hub.
  w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0', minUpdaterVersion: '9.0.0' });
  client = w.start();
  client.attach();
  await client.settled();
  player = w.browser.state().components[PLAYER]!;
  assert.equal(player.requiredHubVersion, '9.0.0');
  assert.equal(player.updateAvailable, false);
  assert.equal(w.hub.count('component_apply'), 0);
  assert.equal(refusal(await command(w.browser, 'updateComponent', { componentId: PLAYER, install: true })).code, 'HUB_OUTDATED');
});

test('a player update that waits for repair is not started again on its own', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  const client = w.start();
  client.attach();
  await client.settled();
  w.hub.componentProgress(w.player, 'recovery_required', 'SUITE_BROKER_TIMEOUT');
  await w.browser.advance(2000);
  assert.equal(w.browser.state().components[PLAYER]!.operation?.status, 'recovery_required');
  await w.browser.advance(2 * 60 * MINUTE);
  assert.equal(w.hub.count('component_apply'), 1);
  // The user tries again: running the Setup again is the repair.
  assert.equal((await command(w.browser, 'updateComponent', { componentId: PLAYER })).ok, true);
  assert.equal(w.hub.count('component_apply'), 2);
});

test('component commands refuse unknown components and builds that only read', async () => {
  const w = movieWorld();
  const client = w.start();
  client.attach();
  await client.settled();
  for (const componentId of ['__proto__', 'constructor', 'updater', 42]) {
    assert.equal(refusal(await command(w.browser, 'updateComponent', { componentId })).code, 'COMPONENT_UNKNOWN', String(componentId));
    assert.equal(refusal(await command(w.browser, 'dismissComponent', { componentId })).code, 'COMPONENT_UNKNOWN', String(componentId));
  }
  assert.equal(refusal(await command(w.browser, 'setComponentAutoUpdate', { componentId: '__proto__', value: false })).code, 'COMPONENT_UNKNOWN');
  assert.equal(Object.getPrototypeOf(internal(w.browser).componentFailures), Object.prototype);

  const binder = world();
  const binderClient = binder.start();
  binderClient.attach();
  await binderClient.settled();
  assert.equal(refusal(await command(binder.browser, 'updateComponent', { componentId: PLAYER })).code, 'COMPONENT_UNKNOWN');

  const reader = movieWorld();
  reader.hub.publishPlayer(reader.player, { version: '0.2.0' });
  const readerClient = reader.start({ enabled: false });
  readerClient.attach();
  await readerClient.settled();
  await command(reader.browser, 'check');
  assert.equal(reader.browser.state().components[PLAYER]!.updateAvailable, true, 'a build that only reads still shows the player');
  assert.equal(refusal(await command(reader.browser, 'updateComponent', { componentId: PLAYER })).code, 'READ_ONLY');
  assert.equal(reader.hub.count('component_apply'), 0);
});

test('a browser that loads another folder leaves the player to the browser that loads the managed one', async () => {
  const w = movieWorld();
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  w.disk.setVersion('C:/Users/someone/Downloads/MovieList', '1.8.0');
  const other = w.profile('C:/Users/someone/Downloads/MovieList');
  const client = w.startIn(other);
  client.attach();
  await client.settled();
  assert.equal(other.state().folderMismatch, true);
  assert.equal(w.hub.count('component_apply'), 0);
  assert.equal(refusal(await command(other, 'updateComponent', { componentId: PLAYER })).code, 'FOLDER_NOT_LOADED');
});
