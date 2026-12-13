// The service worker of the hub's test extension: the smallest product that
// uses the client. It stands in for Binder on the test channel: its manifest
// key gives it the id a test hub knows as Binder, and it talks to the test
// hub's host. make-extension.mjs puts hub-client.mjs next to this file.

import { createHubClient } from './hub-client.mjs';

const hub = createHubClient({
  productId: 'binder',
  hostName: 'com.binder.updater.test',
  enabled: true,
  beforeUpdate: ({ version }) => console.info(`installing ${version}`),
  beforeReload: ({ from, to }) => console.info(`reloading ${from} -> ${to}`),
  afterUpdate: ({ version, previousVersion }) => console.info(`updated ${previousVersion ?? 'unknown'} -> ${version}`),
  // Often, so a release published a minute ago is seen without waiting.
  checkIntervalMinutes: 5,
});

// While the script is evaluated: the browser wakes the worker for the
// client's alarms only when the listeners are registered at this point.
hub.attach();
