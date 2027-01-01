// The page of the hub's test extension: shows the client's state as it is and
// sends the commands a product's page would.

import { readHubState, reportBusyReasons, sendHubCommand, watchHubState } from './hub-client.mjs';

const state = document.getElementById('state');
const answer = document.getElementById('answer');
const busy = document.getElementById('busy');
const auto = document.getElementById('auto');

document.getElementById('version').textContent = chrome.runtime.getManifest().version;

const show = (value) => {
  state.textContent = value ? JSON.stringify(value, null, 2) : 'The worker has not written a state yet.';
  auto.checked = value?.autoUpdate === true;
};
void readHubState().then(show);
watchHubState(show);

// A checked box is a reason not to reload this page: the update waits or asks.
reportBusyReasons(() => (busy.checked ? [{ id: 'test-page', label: 'The test page is busy' }] : []));

async function send(command) {
  answer.textContent = `${command.command}...`;
  try {
    const result = await sendHubCommand(command);
    answer.textContent = `${command.command}: ${JSON.stringify(result)}`;
  } catch (error) {
    answer.textContent = `${command.command} failed: ${error.message}`;
  }
}

document.getElementById('check').addEventListener('click', () => send({ command: 'check' }));
document.getElementById('update').addEventListener('click', () => send({ command: 'update' }));
document.getElementById('updateHub').addEventListener('click', () => send({ command: 'updateHub' }));
auto.addEventListener('change', () => send({ command: 'setAutoUpdate', value: auto.checked }));
