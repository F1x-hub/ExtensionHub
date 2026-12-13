// How a page of the product (a tab, the popup) uses the client: it shows the
// state, sends commands to the worker and says when it must not be reloaded.

import { readHubState, reportBusyReasons, sendHubCommand, watchHubState } from '../dist/hub-client.mjs';
import type { HubState } from '../dist/hub-client.mjs';

let formIsDirty = false;

export function start(show: (text: string) => void): () => void {
  const stopReporting = reportBusyReasons(() => (formIsDirty ? [{ id: 'form', label: 'Unsaved changes' }] : []));
  const render = (state: HubState | null) => {
    if (!state) show('Checking for updates');
    else if (state.phase === 'updating') show(`Installing ${state.operation?.version ?? ''}`);
    else if (state.waitingFor.length > 0) show(`Waiting: ${state.waitingFor.map((reason) => reason.label ?? reason.id).join(', ')}`);
    else if (state.error) show(`${state.error.code}: ${state.error.message}`);
    else show(`Version ${state.runningVersion}`);
  };
  void readHubState().then(render);
  const stopWatching = watchHubState(render);
  return () => {
    stopReporting();
    stopWatching();
  };
}

export function markDirty(dirty: boolean): void {
  formIsDirty = dirty;
}

export async function updateNow(): Promise<string | null> {
  const result = await sendHubCommand({ command: 'update' });
  if ('report' in result) return null;
  if (result.ok) return null;
  // The pages said no: ask the user, then repeat with force.
  if (result.code === 'BUSY') return (result.reasons ?? []).map((reason) => reason.label ?? reason.id).join(', ');
  return result.message;
}

export function setAutoUpdate(value: boolean): Promise<unknown> {
  return sendHubCommand({ command: 'setAutoUpdate', value });
}
