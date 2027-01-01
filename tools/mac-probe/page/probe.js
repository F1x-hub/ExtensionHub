'use strict';

// Checks the bridge the hub page uses, from inside WKWebView.
const bridge = window.chrome && window.chrome.webview;
const field = document.getElementById('field');
const dark = window.matchMedia('(prefers-color-scheme: dark)');

bridge.addEventListener('message', event => {
  const message = event.data;
  if (message.id !== '1') return;
  document.getElementById('state').textContent = message.result.text;
  field.focus();
  field.select();
  bridge.postMessage({ id: '2', action: 'echo', args: { text: message.result.text, focused: document.hasFocus() } });
});
field.addEventListener('input', () => bridge.postMessage({ id: '3', action: 'typed', args: { value: field.value } }));
dark.addEventListener('change', () => bridge.postMessage({ id: '4', action: 'scheme', args: { dark: dark.matches } }));
bridge.postMessage({ id: '1', action: 'hello', args: { dark: dark.matches, origin: location.origin, agent: navigator.userAgent } });
