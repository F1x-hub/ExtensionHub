// The public surface. Everything here is declared with types from ./types
// only, so the build can put hub-client.d.ts together from the two files.

import { CLIENT_VERSION, createClient } from './client';
import { askPages, answerBusyQuestions, readState, sendCommand, watchState } from './pages';
import { STATE_KEY } from './store';
import type {
  BusyReason, HubClient, HubClientOptions, HubCommand, HubCommandResult, HubReport, HubState, PageBusyOptions,
} from './types';
import { compareVersions as compare } from './versions';

export type * from './types';

/** The version of Extension Hub this client was released with. */
export const HUB_CLIENT_VERSION: string = CLIENT_VERSION;

/** The chrome.storage.local key the state is kept under. */
export const HUB_STATE_KEY: string = STATE_KEY;

/**
 * Service worker. Create the client and call `attach()` while the worker
 * script is evaluated, so the browser can wake the worker for its alarms.
 */
export function createHubClient(options: HubClientOptions): HubClient {
  return createClient(options);
}

/**
 * Service worker. A `busyReasons` that asks every open page of the extension;
 * pages answer through `reportBusyReasons`. Create it while the worker script
 * is evaluated.
 */
export function pageBusyReasons(options?: PageBusyOptions): () => Promise<BusyReason[]> {
  return askPages(options);
}

/** Page. Tells the client what this page is doing; returns the function that stops it. */
export function reportBusyReasons(getReasons: () => BusyReason[] | Promise<BusyReason[]>): () => void {
  return answerBusyQuestions(getReasons);
}

/** Page. Asks the client in the service worker to do something. */
export function sendHubCommand(command: HubCommand): Promise<HubCommandResult | HubReport> {
  return sendCommand(command);
}

/** Page. The state the client of this version last saved, or null when it has not run yet. */
export function readHubState(): Promise<HubState | null> {
  return readState();
}

/** Page. Calls the listener on every change of the state made by this version; returns the function that stops it. */
export function watchHubState(listener: (state: HubState) => void): () => void {
  return watchState(listener);
}

/** Negative, zero or positive, like a sort callback. Versions are one to four numbers with dots. */
export function compareVersions(first: string, second: string): number {
  return compare(first, second);
}
