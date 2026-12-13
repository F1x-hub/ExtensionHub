// How a product's service worker uses the client. `npm run verify` compiles
// this file against the built dist/hub-client.d.mts, so the example and the
// published types cannot drift apart.

import { createHubClient, pageBusyReasons, HUB_CLIENT_VERSION } from '../dist/hub-client.mjs';
import type { BusyReason, HubClient, HubState } from '../dist/hub-client.mjs';

// A build that only shows the state and starts nothing sets `enabled: false`.
const AUTO_UPDATE_BUILD = true;

// What the worker itself is busy with; pages add their own reasons.
const uploads = new Set<string>();
const askPages = pageBusyReasons({ timeoutMs: 1500 });

async function busyReasons(): Promise<BusyReason[]> {
  const own: BusyReason[] = uploads.size > 0 ? [{ id: 'upload', label: 'A photo is being uploaded' }] : [];
  return [...own, ...(await askPages())];
}

const hub: HubClient = createHubClient({
  productId: 'binder',
  hostName: 'com.binder.updater',
  enabled: AUTO_UPDATE_BUILD,
  busyReasons,
  // Only a product with components (MovieList's media player) needs this:
  // what a component update would interrupt. Without it busyReasons is asked.
  componentBusyReasons: async ({ componentId }) =>
    componentId === 'mediaPlayerSuite' ? await askPages() : [],
  beforeUpdate: async ({ version }) => {
    console.info(`Extension Hub client ${HUB_CLIENT_VERSION}: installing ${version}`);
  },
  beforeReload: async ({ from, to }) => {
    console.info(`reloading ${from} -> ${to}`);
  },
  afterUpdate: async ({ version, previousVersion }) => {
    console.info(`updated ${previousVersion ?? 'unknown'} -> ${version}`);
  },
  releasesRepository: 'F1x-hub/Binder',
  checkIntervalMinutes: 360,
});

// While the worker script is evaluated: the browser wakes the worker for the
// client's alarms only when the listeners are registered at this point.
hub.attach();

export async function describe(): Promise<string> {
  const state: HubState = await hub.getState();
  if (state.phase === 'needs_hub') return `Extension Hub: ${state.hub.status}`;
  if (state.updateAvailable) return `Version ${state.latestVersion ?? '?'} is available`;
  return `Version ${state.runningVersion}`;
}

// A product without components gets an empty map.
export async function describePlayer(): Promise<string | null> {
  const player = (await hub.getState()).components.mediaPlayerSuite;
  if (!player) return null;
  if (!player.installed) return 'The player is not installed';
  if (player.operation && player.operation.status !== 'succeeded') return `Player update: ${player.operation.status}`;
  if (player.updateAvailable) return `Player ${player.latestVersion ?? '?'} is available`;
  return `Player ${player.version ?? '?'}${player.running ? ` on port ${player.port ?? '?'}` : ''}`;
}
