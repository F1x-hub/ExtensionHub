// Automatic updates are one choice per component, kept by the hub: the window
// of the hub and every browser show it and every client obeys it. Each pair of
// an old and a new hub and client has a test here or, for an old client, in
// tests/Hub.Tests (the hub never depends on the client to understand it).

import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { HubCommandResult } from '../src/types';
import { HOUR, MINUTE, movieWorld, world, type FakeBrowser, type World } from './fake-chrome';

const PLAYER = 'mediaPlayerSuite';

async function command(browser: FakeBrowser, name: string, fields: Record<string, unknown> = {}): Promise<HubCommandResult> {
  const answer = browser.send({ type: 'extension-hub', command: name, ...fields });
  assert.ok(answer, `nobody answered the command ${name}`);
  return (await answer) as HubCommandResult;
}

/** A browser whose client has settled and proved its folder. */
async function started(w: World) {
  const client = w.start();
  client.attach();
  await client.settled();
  return client;
}

const settings = (browser: FakeBrowser) => browser.storage.get('extensionHub.settings') as Record<string, any>;

test('turned off in the window of the hub: the release is offered, started by hand, and installed again once it is on', async () => {
  const w = world();
  await started(w);
  w.product.autoUpdates.extension = false;
  w.hub.publish(w.product, { version: '0.3.0' });
  await w.browser.advance(12 * HOUR);
  const { state } = await command(w.browser, 'check');
  assert.deepEqual([state.autoUpdate, state.updateAvailable, state.latestVersion, w.hub.count('apply')], [false, true, '0.3.0', 0]);
  assert.equal(w.hub.count('auto_update'), 0, 'obeying is not choosing');

  assert.equal((await command(w.browser, 'update')).ok, true);
  assert.equal(w.hub.count('apply'), 1);
  w.hub.swap(w.product);
  await w.browser.advance(2000);
  await started(w);
  assert.equal(w.product.journal?.status, 'succeeded');

  w.hub.publish(w.product, { version: '0.4.0' });
  await command(w.browser, 'check');
  assert.equal(w.hub.count('apply'), 1);
  w.product.autoUpdates.extension = true;
  await command(w.browser, 'check');
  assert.equal(w.hub.count('apply'), 2);
  assert.equal(w.browser.state().autoUpdate, true);
});

test('the switch of one browser is the choice of all', async () => {
  const w = world();
  const second = w.profile();
  const other = w.startIn(second);
  other.attach();
  await other.settled();
  await started(w);
  assert.equal(w.hub.count('auto_update'), 0, 'nobody has chosen: nothing is written');

  await command(w.browser, 'setAutoUpdate', { value: false });
  assert.deepEqual(w.product.autoUpdates, { extension: false });
  w.hub.publish(w.product, { version: '0.3.0' });
  assert.equal((await command(second, 'check')).state.autoUpdate, false);
  assert.equal(w.hub.count('apply'), 0);

  await command(second, 'setAutoUpdate', { value: true });
  assert.deepEqual(w.product.autoUpdates, { extension: true });
  assert.equal(w.hub.count('apply'), 1, 'turning it on installs what was offered');
  assert.equal(w.hub.count('auto_update'), 2);
});

test('"off" from before the hub kept the choice is told to it once', async () => {
  const w = world();
  w.hub.keepsAutoUpdates = false;
  await started(w);
  // What the released client 2.1 left in the storage: no list of unsent choices.
  w.browser.storage.set('extensionHub.settings', { autoUpdate: false, componentAutoUpdate: {} });
  w.hub.keepsAutoUpdates = true;
  await started(w);
  assert.deepEqual(w.product.autoUpdates, { extension: false });

  w.product.autoUpdates.extension = true;
  await started(w);
  assert.equal(w.browser.state().autoUpdate, true, 'from then on the hub decides');
  assert.equal(w.hub.count('auto_update'), 1);
});

test('a browser that loads another folder does not tell its old "off"', async () => {
  const w = world();
  const second = w.profile('C:/Users/someone/Downloads/Binder');
  second.storage.set('extensionHub.settings', { autoUpdate: false, componentAutoUpdate: {} });
  const other = w.startIn(second);
  other.attach();
  await other.settled();
  assert.equal(second.state().folderMismatch, true);
  await command(second, 'check');
  assert.deepEqual(w.product.autoUpdates, {});
});

test('a hub before 2.2: the switch works in its browser as it did, and is told when the hub is new', async () => {
  const w = world();
  w.hub.keepsAutoUpdates = false;
  await started(w);
  const { ok, state } = await command(w.browser, 'setAutoUpdate', { value: false });
  assert.deepEqual([ok, state.autoUpdate, state.error], [true, false, null]);
  w.hub.publish(w.product, { version: '0.3.0' });
  await command(w.browser, 'check');
  await started(w);
  assert.deepEqual([w.hub.count('apply'), w.hub.count('auto_update')], [0, 0], 'an old hub is not asked for what it does not know');

  w.hub.keepsAutoUpdates = true;
  await started(w);
  assert.deepEqual(w.product.autoUpdates, { extension: false });
  assert.deepEqual(settings(w.browser).unsent, []);
});

test('a switch turned while the hub does not answer wins over what the hub kept', async () => {
  const w = world();
  w.product.autoUpdates.extension = true;
  await started(w);
  w.browser.hostCrashes = true;
  assert.equal((await command(w.browser, 'setAutoUpdate', { value: false })).ok, true);
  assert.deepEqual([w.browser.state().autoUpdate, settings(w.browser).unsent], [false, ['extension']]);
  w.browser.hostCrashes = false;
  await started(w);
  assert.deepEqual([w.browser.state().autoUpdate, w.product.autoUpdates.extension], [false, false]);
});

test('turned off while the client prepares an update: the update is not started', async () => {
  const w = world();
  await started(w);
  w.hub.publish(w.product, { version: '0.3.0' });
  w.hub.before.set('hello', () => { w.product.autoUpdates.extension = false; });
  await command(w.browser, 'check');
  assert.deepEqual([w.hub.count('apply'), w.browser.state().updateAvailable, w.browser.state().phase], [0, true, 'idle']);

  w.hub.before.set('hello', () => { w.product.autoUpdates.extension = false; });
  await command(w.browser, 'update');
  assert.equal(w.hub.count('apply'), 1, 'asked by the person it goes on');
});

test('turned off while an update waits for busy pages: nothing waits any more', async () => {
  const w = world();
  w.hub.publish(w.product, { version: '0.3.0' });
  const client = w.start({ busyReasons: () => [{ id: 'scan' }] });
  client.attach();
  await client.settled();
  assert.deepEqual(w.browser.state().waitingFor, [{ id: 'scan' }]);
  w.product.autoUpdates.extension = false;
  await command(w.browser, 'check');
  assert.deepEqual(w.browser.state().waitingFor, []);
  await w.browser.advance(30 * MINUTE);
  assert.equal(w.hub.count('apply'), 0);
});

test('the media player has a choice of its own', async () => {
  const w = movieWorld();
  await started(w);
  w.product.autoUpdates[PLAYER] = false;
  w.hub.publishPlayer(w.player, { version: '0.2.0' });
  w.hub.publish(w.product, { version: '9.0.0' });
  const { state } = await command(w.browser, 'check');
  assert.deepEqual([state.autoUpdate, state.components[PLAYER]!.autoUpdate], [true, false]);
  assert.deepEqual([w.hub.count('apply'), w.hub.count('component_apply')], [1, 0]);

  const other = movieWorld();
  await started(other);
  await command(other.browser, 'setComponentAutoUpdate', { componentId: PLAYER, value: false });
  assert.deepEqual(other.product.autoUpdates, { [PLAYER]: false });
  other.hub.publishPlayer(other.player, { version: '0.2.0' });
  await command(other.browser, 'check');
  assert.equal(other.hub.count('component_apply'), 0);
  await command(other.browser, 'setComponentAutoUpdate', { componentId: PLAYER, value: true });
  assert.equal(other.hub.count('component_apply'), 1);
});

test('only a client that obeys says so', async () => {
  const w = world();
  const reader = w.start({ enabled: false });
  reader.attach();
  await reader.settled();
  await command(w.browser, 'setAutoUpdate', { value: false });
  assert.equal(w.product.obeyedSince, null);
  assert.deepEqual(w.product.autoUpdates, {}, 'a build that only reads changes nothing in the hub');
  await w.start().wake();
  assert.equal(w.product.obeyedSince, '0.2.0');
});
