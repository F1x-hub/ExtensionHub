'use strict';

// The page of the hub window. It knows nothing about files or addresses: it
// asks the host for the state and sends it the user's choices.

const bridge = window.chrome && window.chrome.webview;
const pending = new Map();
let sequence = 0;

function call(action, args) {
  return new Promise(resolve => {
    if (!bridge) { resolve({ success: false, errorCode: 'NO_HOST', error: '' }); return; }
    const id = String(++sequence);
    pending.set(id, resolve);
    bridge.postMessage({ id, action, args: args || {} });
  });
}

if (bridge) {
  bridge.addEventListener('message', event => {
    const message = event.data;
    if (!message || !pending.has(message.id)) return;
    const resolve = pending.get(message.id);
    pending.delete(message.id);
    resolve(message.result || { success: false, errorCode: 'NO_ANSWER' });
  });
}

const ERRORS = {
  HUB_BUSY: 'Хаб ещё выполняет прошлое действие. Подождите немного.',
  UPDATE_IN_PROGRESS: 'Сейчас идёт другое обновление. Повторите, когда оно закончится.',
  HUB_UPDATING: 'Хаб обновляет себя. Повторите через минуту.',
  PRODUCT_BUSY: 'Сейчас обновляется расширение или плеер. Повторите, когда обновление закончится.',
  FEED_UNAVAILABLE: 'Не удалось получить сведения о выпуске. Проверьте интернет и повторите.',
  HUB_FEED_UNAVAILABLE: 'Не удалось получить сведения о новой версии хаба.',
  HUB_TOO_OLD: 'Этой версии расширения нужен более новый хаб. Сначала обновите хаб.',
  HUB_UP_TO_DATE: 'У вас уже последняя версия хаба.',
  HUB_RELEASE_NOT_LISTED: 'Этого файла нет в списке выпусков хаба. Он не установлен.',
  HUB_UPDATE_FAILED: 'Новый файл хаба не прошёл проверку или не записался.',
  HUB_UPDATE_INTERRUPTED: 'Обновление хаба прервалось и не завершилось.',
  HUB_UPDATE_START_FAILED: 'Не удалось запустить обновление хаба.',
  EXECUTION_FAILED: 'Архив не скачался или не прошёл проверку.',
  EXECUTOR_START_FAILED: 'Не удалось запустить обновление.',
  CONFIRMATION_EXPIRED: 'Расширение за сутки не запустилось в браузере с новой версией.',
  ROLLBACK_FAILED: 'Не удалось вернуть прежнюю версию: файлы заняты. Закройте браузер и повторите.',
  UPDATE_NOT_NEWER: 'Установленная версия не старше последнего выпуска.',
  NOT_CONNECTED: 'Расширение не подключено.',
  ROLLBACK_UNAVAILABLE: 'Копии прежней версии нет.',
  RECOVERY_REQUIRED: 'Сначала нужно завершить восстановление папки.',
  CLEANUP_PENDING: 'Хаб ещё убирает временные файлы прошлого обновления. Повторите через минуту.',
  EXTENSION_FOLDER_INVALID: 'В подключённой папке нет расширения. Подключите папку заново.',
  CATALOG_NOT_PUBLISHED: 'Сведения о плеере ещё не опубликованы.',
  BROWSER_NOT_FOUND: 'Браузер не найден. Откройте страницу расширений вручную.',
  FOLDER_UNAVAILABLE: 'Папки нет на диске.',
  CLIPBOARD_BUSY: 'Буфер обмена занят. Повторите.',
  COMPONENT_NOT_NEWER: 'Установленная версия не старше последнего выпуска.',
  SUITE_NOT_INSTALLED: 'Плеер не установлен.',
  ELEVATION_DECLINED: 'Установка отменена: Windows не получила разрешение.',
  SUITE_INSTALL_CANCELLED: 'Установка плеера отменена.',
  NETWORK_UNAVAILABLE: 'нет связи с сервером',
  NETWORK_SLOW: 'сервер отвечает слишком долго',
  FEED_INVALID: 'сервер прислал непонятные сведения о выпуске',
  HUB_KEY_MISSING: ''
};

function describeError(result) {
  const code = result && result.errorCode;
  if (code && Object.prototype.hasOwnProperty.call(ERRORS, code) && ERRORS[code]) return ERRORS[code];
  const text = result && result.error;
  // Folder rules arrive from the host already written for the user.
  if (text && /[а-яё]/i.test(text)) return text;
  return 'Не получилось' + (code ? ' (' + code + ').' : '.');
}

function codeLine(code) {
  if (code && Object.prototype.hasOwnProperty.call(ERRORS, code) && ERRORS[code]) return ERRORS[code];
  return 'Код: ' + (code || 'нет');
}

function feedErrorText(code) {
  if (!code) return '';
  if (Object.prototype.hasOwnProperty.call(ERRORS, code)) return ERRORS[code];
  if (/^HTTP_\d+$/.test(code)) return 'сервер ответил ошибкой ' + code.slice(5);
  return 'ошибка ' + code;
}

function el(tag, attributes, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(attributes || {})) {
    if (value === null || value === undefined || value === false) continue;
    if (name === 'class') node.className = value;
    else if (name === 'onclick') node.addEventListener('click', value);
    else if (name === 'text') node.textContent = value;
    else node.setAttribute(name, value === true ? '' : value);
  }
  for (const child of children.flat()) {
    if (child === null || child === undefined || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

function button(label, onclick, kind) {
  return el('button', { class: 'button' + (kind ? ' ' + kind : ''), type: 'button', onclick }, label);
}

let toastTimer = 0;
function toast(text, bad) {
  const node = document.getElementById('toast');
  node.textContent = text;
  node.className = 'toast' + (bad ? ' bad' : '');
  node.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { node.hidden = true; }, bad ? 9000 : 5000);
}

let acting = false;
async function act(action, args, doneText) {
  if (acting) return null;
  acting = true;
  document.body.classList.add('acting');
  try {
    const result = await call(action, args);
    if (result.success) { if (doneText) toast(doneText); }
    else if (result.errorCode !== 'CANCELLED') toast(describeError(result), true);
    return result;
  } finally {
    acting = false;
    document.body.classList.remove('acting');
    await load(false);
  }
}

async function chooseFolder(title, initial) {
  const result = await call('chooseFolder', { title, initial: initial || '' });
  return result.success ? result.path : null;
}

const RUNNING = ['queued', 'downloading', 'replacing'];

function loadSteps(product) {
  return el('div', { class: 'steps' },
    el('p', { class: 'strong' }, 'Как загрузить расширение в Chrome'),
    el('ol', {},
      el('li', {}, 'Скопируйте путь к папке расширения. ',
        button('Скопировать путь', () => act('copyText', { text: product.path }, 'Путь скопирован.'), 'link')),
      el('li', {}, 'Откройте страницу расширений. ',
        button('Открыть chrome://extensions', () => act('openExtensionsPage', { browser: 'chrome' }), 'link')),
      el('li', {}, 'Включите «Режим разработчика» в правом верхнем углу.'),
      el('li', {}, 'Нажмите «Загрузить распакованное расширение», вставьте путь в строку «Папка» (Ctrl+V) и нажмите «Выбор папки».')),
    el('p', { class: 'muted' }, 'Chrome пишет, что нет файла манифеста? Значит, выбрана другая папка: повторите шаги 1 и 4.'));
}

function operationBlock(product) {
  const operation = product.operation;
  if (!operation) return null;
  const version = operation.version ? ' ' + operation.version : '';
  const rollback = product.canRollback && product.rollbackVersion
    ? button('Откатить на ' + product.rollbackVersion, () => act('rollback', { productId: product.id }, 'Прежняя версия возвращена.'))
    : null;
  switch (operation.status) {
    case 'queued':
    case 'downloading':
      return el('div', { class: 'state working' }, el('span', { class: 'spinner', 'aria-hidden': 'true' }),
        operation.fresh ? 'Скачивается версия' + version + '…' : 'Скачивается обновление' + version + '…');
    case 'replacing':
      return el('div', { class: 'state working' }, el('span', { class: 'spinner', 'aria-hidden': 'true' }), 'Заменяются файлы расширения…');
    case 'awaiting_confirmation':
      return el('div', { class: 'state' },
        el('p', {}, 'Версия' + version + ' записана в папку. Хаб ждёт, пока расширение запустится в браузере с новой версией.'),
        el('p', { class: 'muted' }, 'Если расширение не перезапустилось само, нажмите у него «Обновить» на странице расширений.'),
        el('div', { class: 'actions' },
          button('Открыть chrome://extensions', () => act('openExtensionsPage', { browser: 'chrome' })), rollback));
    case 'recovery_required':
      if (operation.manual) {
        return el('div', { class: 'state bad' },
          el('p', { class: 'strong' }, 'Обновление прервалось'),
          el('p', {}, 'На диске есть и текущая папка расширения, и копия прежней версии. Хаб не знает, какая из них рабочая.'),
          el('div', { class: 'actions' },
            button('Вернуть прежнюю версию', () => act('resolveRecovery', { productId: product.id, restore: true }, 'Прежняя версия возвращена.'), 'primary'),
            button('Оставить текущую папку', () => act('resolveRecovery', { productId: product.id, restore: false }, 'Текущая папка оставлена.'))));
      }
      return el('div', { class: 'state bad' },
        el('p', { class: 'strong' }, 'Обновление прервалось'),
        el('p', {}, 'Хаб вернёт прежнюю версию сам при следующей проверке или при входе в Windows.'),
        el('div', { class: 'actions' },
          button('Восстановить сейчас', () => act('resolveRecovery', { productId: product.id, restore: true }, 'Папка восстановлена.'), 'primary')));
    case 'failed':
      if (operation.errorCode === 'RECOVERY_DISMISSED') return null;
      if (operation.errorCode === 'ROLLED_BACK') {
        return el('div', { class: 'state' },
          el('p', {}, 'Версия ' + (product.skippedVersion || '') + ' откатана. Сама она больше не установится: поставить её можно кнопкой «Обновить».'));
      }
      if (operation.errorCode === 'CONFIRMATION_EXPIRED') {
        // The new files are in the folder; only the browser never reported back.
        return el('div', { class: 'state' },
          el('p', {}, 'Версия' + version + ' записана в папку, но расширение за сутки не запустилось с ней в браузере.'),
          el('p', { class: 'muted' }, 'Нажмите у расширения «Обновить» на странице расширений' + (rollback ? ' или верните прежнюю версию.' : '.')),
          el('div', { class: 'actions' },
            button('Открыть chrome://extensions', () => act('openExtensionsPage', { browser: 'chrome' })), rollback));
      }
      return el('div', { class: 'state bad' },
        el('p', {}, 'Не удалось установить версию' + version + '. Прежняя версия на месте.'),
        el('p', { class: 'muted' }, codeLine(operation.errorCode)),
        rollback ? el('div', { class: 'actions' }, rollback) : null);
    default:
      return rollback ? el('div', { class: 'actions' }, rollback) : null;
  }
}

function playerBlock(player) {
  const operation = player.operation;
  const lines = [];
  if (!player.installed) lines.push(el('p', {}, 'Плеер не установлен.'));
  else if (player.status === 'installation_invalid') lines.push(el('p', {}, 'Установка плеера повреждена.'));
  else if (player.status === 'migration_required') lines.push(el('p', {}, 'Установлена старая сборка плеера без номера версии.'));
  else lines.push(el('p', {}, 'Версия ' + player.version + (player.ready ? ' · работает' : player.running === false ? ' · остановлен' : '')));

  let state = null;
  if (operation) {
    const running = ['queued', 'downloading', 'installing', 'verifying', 'replacing'].includes(operation.status);
    if (running) {
      let text = 'Плеер обновляется…';
      if (operation.status === 'downloading' && operation.totalBytes) {
        text = 'Скачивается плеер: ' + Math.floor(100 * (operation.downloadedBytes || 0) / operation.totalBytes) + '%';
      } else if (operation.status === 'installing') text = 'Плеер устанавливается…';
      else if (operation.status === 'verifying') text = 'Проверяется установленный плеер…';
      state = el('div', { class: 'state working' }, el('span', { class: 'spinner', 'aria-hidden': 'true' }), text);
    } else if (operation.status === 'failed' || operation.status === 'recovery_required') {
      state = el('div', { class: 'state bad' },
        el('p', {}, operation.status === 'failed' ? 'Плеер не обновился.' : 'Обновление плеера не завершилось.'),
        el('p', { class: 'muted' }, codeLine(operation.errorCode)),
        el('div', { class: 'actions' },
          button('Скрыть', () => act('dismissComponent', { operationId: operation.operationId }))));
    }
  }
  const busy = state && state.classList.contains('working');
  const actions = [];
  if (!busy && player.latestVersion) {
    if (player.needsFullSetup) actions.push(button('Установить плеер ' + player.latestVersion, () => act('installPlayer', {}, 'Установка плеера началась.'), 'primary'));
    else if (player.version && compareVersions(player.latestVersion, player.version) > 0) {
      actions.push(button('Обновить плеер до ' + player.latestVersion, () => act('updatePlayer', {}, 'Обновление плеера началось.'), 'primary'));
    }
  }
  if (player.installPath) actions.push(button('Открыть папку', () => act('openFolder', { target: 'player' })));
  const catalogNote = !player.latestVersion && player.catalogError && player.catalogError !== 'CATALOG_NOT_PUBLISHED'
    ? el('p', { class: 'muted' }, 'Не удалось проверить версию плеера: ' + feedErrorText(player.catalogError) + '.') : null;
  return el('div', { class: 'part' }, el('h4', {}, 'Плеер'), lines, state, catalogNote,
    actions.length ? el('div', { class: 'actions' }, actions) : null);
}

function compareVersions(first, second) {
  const a = String(first).split('.').map(Number), b = String(second).split('.').map(Number);
  for (let index = 0; index < 4; index++) {
    const difference = (a[index] || 0) - (b[index] || 0);
    if (difference) return difference;
  }
  return 0;
}

function versionLine(product) {
  if (!product.installedVersion) return 'Версия не определена';
  let line = 'Версия ' + product.installedVersion;
  if (product.updateAvailable) line += ' · есть ' + product.latestVersion;
  else if (product.latestVersion) line += ' · последняя';
  return line;
}

async function changeFolder(product) {
  const folder = await chooseFolder('Папка, из которой Chrome загружает ' + product.name, product.path);
  if (folder) await act('connectFolder', { productId: product.id, folder }, 'Папка подключена.');
}

function connectedCard(product, player) {
  const operation = product.operation;
  const busy = operation && RUNNING.includes(operation.status);
  const waiting = operation && ['awaiting_confirmation', 'recovery_required'].includes(operation.status);
  const notes = [];
  if (!busy && !product.configured && !(operation && operation.fresh)) {
    notes.push(el('p', { class: 'warn' }, 'В этой папке нет расширения ' + product.name + '. Подключите другую папку или установите расширение заново.'));
  }
  if (!product.registered) {
    notes.push(el('p', { class: 'warn' }, 'Браузер не сможет вызвать хаб для этого расширения. ',
      button('Подключить заново', () => act('connectFolder', { productId: product.id, folder: product.path }, 'Подключено.'), 'link')));
  }
  if (product.requiredHubVersion) {
    notes.push(el('p', { class: 'warn' }, 'Новой версии расширения нужен хаб не ниже ' + product.requiredHubVersion + '. Обновите хаб.'));
  }
  if (product.feedError && product.feedError !== 'HUB_TOO_OLD' && !product.latestVersion) {
    notes.push(el('p', { class: 'muted' }, 'Не удалось проверить обновления: ' + feedErrorText(product.feedError) + '.'));
  }
  const showSteps = product.configured && !busy
    && (product.id !== 'movielist' ? !product.bindingVerified : Boolean(operation && operation.fresh && operation.status === 'succeeded'));
  if (showSteps && product.id !== 'movielist') {
    notes.push(el('p', { class: 'muted' }, 'Расширение ещё не подтвердило, что браузер загружает его из этой папки. Обновления начнутся после первого запуска расширения.'));
  }
  const actions = [];
  if (!busy && !waiting && product.configured && product.updateAvailable) {
    actions.push(button('Обновить до ' + product.latestVersion,
      () => act('updateProduct', { productId: product.id }, 'Обновление началось.'), 'primary'));
  }
  if (!busy && !product.configured && product.latestVersion && !waiting) {
    actions.push(button('Установить ' + product.latestVersion + ' в эту папку',
      () => act('installProduct', { productId: product.id, folder: product.path }, 'Установка началась.'), 'primary'));
  }
  actions.push(button('Открыть папку', () => act('openFolder', { target: product.id })));
  if (!busy) actions.push(button('Сменить папку…', () => changeFolder(product)));

  return el('article', { class: 'card' },
    el('div', { class: 'card-head' },
      el('h3', {}, product.name),
      el('p', { class: 'muted' }, versionLine(product))),
    el('p', { class: 'path', title: product.path }, product.path),
    notes,
    operationBlock(product),
    showSteps ? loadSteps(product) : null,
    el('div', { class: 'actions' }, actions),
    product.hasPlayer && player ? playerBlock(player) : null);
}

const opened = new Set();
// Folders picked for a first install and not used yet, by product id.
const picked = new Map();

function availableCard(product) {
  const details = el('details', { class: 'card' });
  if (opened.has(product.id)) details.open = true;
  details.addEventListener('toggle', () => { if (details.open) opened.add(product.id); else opened.delete(product.id); });
  const folder = picked.get(product.id);
  const install = async () => {
    const result = await act('installProduct', { productId: product.id, folder: folder || '' }, 'Установка началась.');
    if (result && result.success) picked.delete(product.id);
  };
  details.append(
    el('summary', {}, el('span', { class: 'summary-name' }, product.name),
      el('span', { class: 'muted' }, product.latestVersion ? 'версия ' + product.latestVersion : 'не установлено')),
    el('div', { class: 'details-body' },
      product.foreignState ? el('p', { class: 'warn' }, 'Старые настройки в папке хаба принадлежали другому расширению. Они отложены и не используются.') : null,
      el('p', {}, 'Хаб скачает последнюю версию, проверит подпись и положит расширение в папку:'),
      el('p', { class: 'path', title: folder || product.defaultPath }, folder || product.defaultPath),
      product.feedError && !product.latestVersion
        ? el('p', { class: 'muted' }, 'Сведения о выпуске пока недоступны: ' + feedErrorText(product.feedError) + '.') : null,
      el('div', { class: 'actions' },
        button('Установить', install, 'primary'),
        button('Выбрать другую папку…', async () => {
          const place = await chooseFolder('Куда положить ' + product.name, '');
          if (!place) return;
          const target = await act('installTarget', { productId: product.id, folder: place });
          if (!target || !target.success) return;
          picked.set(product.id, target.path);
          paint(shown);
        }),
        folder ? button('Вернуть обычную папку', () => { picked.delete(product.id); paint(shown); }, 'link') : null),
      el('p', { class: 'muted' }, 'Расширение уже загружено в Chrome из своей папки? ',
        button('Подключить эту папку…', async () => {
          const folder = await chooseFolder('Папка, из которой Chrome загружает ' + product.name, '');
          if (folder) await act('connectFolder', { productId: product.id, folder }, 'Папка подключена.');
        }, 'link'))));
  return details;
}

function hubCard(hub) {
  const operation = hub.operation;
  const running = operation && ['queued', 'downloading', 'replacing', 'verifying'].includes(operation.status);
  const parts = [el('div', { class: 'card-head' }, el('h3', {}, 'Extension Hub'),
    el('p', { class: 'muted' }, 'Версия ' + hub.installedVersion + (hub.updateAvailable ? ' · есть ' + hub.latestVersion : hub.latestVersion ? ' · последняя' : '')))];
  if (running) {
    parts.push(el('div', { class: 'state working' }, el('span', { class: 'spinner', 'aria-hidden': 'true' }),
      'Хаб обновляется до ' + operation.version + '. Окно закроется и откроется снова.'));
  } else if (hub.restartNeeded) {
    parts.push(el('div', { class: 'state' }, el('p', {}, 'Хаб обновлён до ' + hub.installedVersion + ', а это окно ещё от прежней версии.'),
      el('div', { class: 'actions' }, button('Открыть новое окно', () => act('restartHub', {}), 'primary'))));
  } else if (operation && (operation.status === 'failed' || operation.status === 'recovery_required')) {
    parts.push(el('div', { class: 'state bad' }, el('p', {}, 'Хаб не обновился до ' + operation.version + '. Прежняя версия работает.'),
      el('p', { class: 'muted' }, codeLine(operation.errorCode)),
      el('div', { class: 'actions' }, button('Скрыть', () => act('dismissComponent', { operationId: operation.operationId })))));
  }
  if (!running && hub.updateAvailable) {
    parts.push(el('div', { class: 'actions' }, button('Обновить хаб до ' + hub.latestVersion, () => act('updateHub', {}, 'Обновление хаба началось.'), 'primary')));
  }
  if (hub.feedError && hub.feedError !== 'HUB_KEY_MISSING' && !hub.latestVersion) {
    parts.push(el('p', { class: 'muted' }, 'Не удалось проверить версию хаба: ' + feedErrorText(hub.feedError) + '.'));
  }
  parts.push(el('p', { class: 'muted' }, 'Хаб обновляет расширения по их запросу и сам, когда выходит его новая версия.'));
  return el('article', { class: 'card' }, parts);
}

let shown = null;
let lastPainted = '';
function paint(status) {
  shown = status;
  const text = JSON.stringify([status, [...picked]]);
  if (text === lastPainted) return;
  lastPainted = text;
  const connected = status.products.filter(product => product.connected);
  const others = status.products.filter(product => !product.connected);
  const products = document.getElementById('products');
  products.replaceChildren(...(connected.length
    ? connected.map(product => connectedCard(product, status.player))
    : [el('p', { class: 'empty' }, 'Пока ни одно расширение не подключено. Установите его из списка ниже.')]));
  document.getElementById('available-section').hidden = others.length === 0;
  document.getElementById('available').replaceChildren(...others.map(availableCard));
  document.getElementById('hub-card').replaceChildren(hubCard(status.hub));
  document.getElementById('hub-line').textContent = 'Версия ' + status.hub.version;
}

function isActive(status) {
  const hubOperation = status.hub.operation;
  const playerOperation = status.player && status.player.operation;
  return status.products.some(product => product.operation && RUNNING.includes(product.operation.status))
    || Boolean(hubOperation && ['queued', 'downloading', 'replacing', 'verifying'].includes(hubOperation.status))
    || Boolean(playerOperation && ['queued', 'downloading', 'installing', 'verifying', 'replacing'].includes(playerOperation.status));
}

let timer = 0;
let loading = false;
async function load(refresh) {
  if (loading) return;
  loading = true;
  clearTimeout(timer);
  const refreshButton = document.getElementById('refresh');
  if (refresh) { refreshButton.disabled = true; refreshButton.textContent = 'Проверяю…'; }
  let delay = 15000;
  try {
    const status = await call('status', { refresh });
    if (status.success) {
      paint(status);
      if (isActive(status)) delay = 1500;
    } else if (refresh) toast(describeError(status), true);
  } finally {
    loading = false;
    if (refresh) { refreshButton.disabled = false; refreshButton.textContent = 'Проверить обновления'; }
    timer = setTimeout(() => load(false), delay);
  }
}

document.getElementById('refresh').addEventListener('click', () => load(true));

(async () => {
  const environment = await call('environment', {});
  if (environment.success && environment.installBusy) {
    const notice = document.getElementById('notice');
    notice.textContent = 'Сейчас идёт обновление, поэтому хаб не смог обновить свои файлы. Закройте окно и откройте его снова, когда обновление закончится.';
    notice.hidden = false;
  }
  await load(false);
  await load(true);
})();
