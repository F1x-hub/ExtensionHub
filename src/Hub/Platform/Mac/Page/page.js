'use strict';

// The plain window of the first Mac builds. It is here so that installing,
// connecting, updating and replacing can be tried; the designed window
// (docs/design) takes its place.

const bridge = window.chrome.webview;
const pending = new Map();
let sequence = 0;
let environment = {};
let status = null;
let kit = {};
let working = false;

function call(action, args) {
  return new Promise(resolve => {
    const id = String(++sequence);
    pending.set(id, resolve);
    bridge.postMessage({ id, action, args: args || {} });
  });
}

bridge.addEventListener('message', ({ data }) => {
  const resolve = pending.get(data.id);
  pending.delete(data.id);
  if (resolve) resolve(data.result);
});

const BROWSERS = { chrome: 'Chrome', edge: 'Edge' };
const LINKS = {
  registered: 'связан с хабом',
  missing: 'не знает о хабе. Нажмите «Связать с браузером»',
  never_opened: 'ещё ни разу не открывался. Откройте его один раз и нажмите «Связать с браузером»',
  refused: 'macOS не дала хабу записать файл связи. Разрешите: Системные настройки → Конфиденциальность и безопасность → Файлы и папки → Extension Hub. Потом нажмите «Связать с браузером», а если не помогло, закройте и откройте хаб',
  unknown: 'macOS не даёт проверить связь. Откройте расширение: если оно видит хаб, всё в порядке'
};
const ERRORS = {
  HUB_UP_TO_DATE: 'Новой версии хаба нет.',
  HUB_FEED_UNAVAILABLE: 'Не удалось получить сведения о новой версии хаба.',
  HUB_UPDATING: 'Хаб сейчас обновляет себя.',
  PRODUCT_BUSY: 'Сейчас обновляется расширение. Повторите позже.',
  UPDATE_NOT_NEWER: 'Новой версии расширения нет.',
  CANCELLED: '',
  ROLLED_BACK: 'Возвращена прежняя версия.',
  RECOVERED_AFTER_INTERRUPTION: 'Обновление прервалось, прежняя версия на месте.',
  HUB_REPLACE_DENIED: 'macOS не дала хабу заменить себя. Разрешите: Системные настройки → Конфиденциальность и безопасность → Управление приложениями → Extension Hub. Или нажмите «Показать в Finder», закройте хаб и перетащите новую программу в папку «Программы» своей личной папки.'
};

function errorText(result) {
  const code = result.errorCode || '';
  if (code in ERRORS) return ERRORS[code];
  return /[а-яё]/i.test(result.error || '') ? result.error : `Не получилось (${code}). ${result.error || ''}`;
}

function say(text, bad) {
  const line = document.getElementById('message');
  line.textContent = text;
  line.className = bad ? 'bad' : '';
}

async function act(action, args, done) {
  if (working) return;
  working = true;
  say('Подождите…');
  draw();
  const result = await call(action, args);
  working = false;
  say(result.success ? done || '' : errorText(result), !result.success);
  await refresh(false);
}

function node(tag, text, className) {
  const element = document.createElement(tag);
  element.textContent = text;
  if (className) element.className = className;
  return element;
}

function button(text, id, action) {
  const element = node('button', text);
  element.id = id;
  element.disabled = working;
  element.addEventListener('click', action);
  return element;
}

function section(title, ...children) {
  const element = document.createElement('section');
  element.append(node('h2', title), ...children.filter(Boolean));
  return element;
}

const OPERATIONS = {
  queued: 'готовится', downloading: 'скачивается', replacing: 'заменяется', verifying: 'проверяется',
  awaiting_confirmation: 'файлы заменены, расширение должно перезапуститься в браузере', succeeded: 'готово',
  failed: 'не получилось', rolled_back: 'возвращена прежняя версия', recovery_required: 'нужно восстановление', dismissed: 'закрыто'
};

function operationLine(operation) {
  if (!operation) return null;
  const failed = operation.errorCode && operation.status !== 'succeeded';
  return node('p', `Последнее обновление, ${operation.version}: ${OPERATIONS[operation.status] || operation.status}`
    + (failed ? `. ${ERRORS[operation.errorCode] || operation.errorMessage || operation.errorCode}` : ''), failed ? 'bad' : '');
}

function hubSection() {
  const { hub } = status;
  const refused = hub.operation && hub.operation.errorCode === 'HUB_REPLACE_DENIED';
  return section('Хаб',
    node('p', `Установлена версия ${hub.installedVersion}` + (hub.updateAvailable ? `, есть ${hub.latestVersion}` : '')),
    operationLine(hub.operation),
    hub.restartNeeded && button('Открыть новую версию', 'hub-restart', () => act('restartHub')),
    hub.updateAvailable && button(refused ? 'Попробовать снова' : 'Обновить хаб', 'hub-update', () => act('updateHub', {}, 'Хаб обновляется. Окно закроется и откроется снова.')),
    refused && button('Показать в Finder', 'hub-show', () => act('showRefusedHub')));
}

function productSection(product) {
  const { id } = product;
  const lines = (product.browsers || []).filter(link => link.state !== 'absent')
    .map(link => node('p', `${BROWSERS[link.browser]}: ${LINKS[link.state]}`, link.state === 'registered' ? '' : 'bad'));
  if (product.connected && lines.length === 0) lines.push(node('p', 'Chrome и Edge не найдены в папке «Программы».', 'bad'));
  const choose = async (action, title) => {
    const folder = await call('chooseFolder', { title });
    if (folder.success) await act(action, { productId: id, folder: folder.path }, 'Готово.');
  };
  return section(product.name,
    node('p', product.connected
      ? `Версия ${product.installedVersion || 'не найдена'}` + (product.updateAvailable ? `, есть ${product.latestVersion}` : '')
      : product.latestVersion ? `Не установлено. Есть ${product.latestVersion}` : 'Не установлено, выпуска нет'),
    product.path && node('p', `Папка: ${product.path}`),
    ...lines,
    operationLine(product.operation),
    product.connected && node('p', 'Первый раз: откройте страницу расширений, включите «Режим разработчика», нажмите «Загрузить распакованное расширение» и выберите эту папку.'),
    !product.connected && product.latestVersion && button('Установить', `${id}-install`, () => act('installProduct', { productId: id }, 'Расширение ставится.')),
    !product.connected && button('Подключить папку…', `${id}-connect`, () => choose('connectFolder', 'Папка с расширением')),
    product.updateAvailable && button('Обновить', `${id}-update`, () => act('updateProduct', { productId: id }, 'Расширение обновляется.')),
    product.canRollback && button(`Вернуть ${product.rollbackVersion}`, `${id}-rollback`, () => act('rollback', { productId: id }, 'Прежняя версия возвращена.')),
    product.connected && !product.registered && button('Связать с браузером', `${id}-link`, () => act('connectFolder', { productId: id, folder: product.path }, 'Проверьте строку браузера ниже.')),
    product.connected && button('Показать папку', `${id}-show`, () => act('openFolder', { target: id })),
    product.connected && button('Страница расширений Chrome', `${id}-page`, () => act('openExtensionsPage', { browser: 'chrome' })));
}

function draw() {
  const main = document.getElementById('main');
  if (environment.needsInstall) {
    main.replaceChildren(section('Сначала установите хаб',
      node('p', 'Хаб скопирует себя в папку «Программы» вашей личной папки и откроется оттуда. Скачанный файл потом можно удалить.'),
      button('Установить', 'install', () => act('installHub', {}, 'Открывается установленный хаб.'))));
    return;
  }
  if (!status) return;
  document.getElementById('version').textContent = status.hub.version;
  main.replaceChildren(hubSection(), ...status.products.filter(product => product.connected || product.latestVersion || !kit.selected).map(productSection),
    ...(kit.selected ? [section('Проверка обновлений',
      node('p', kit.selected === '1' ? 'Сейчас хаб видит первый выпуск. Переключите на второй, и появятся обновления хаба и расширения.' : 'Хаб видит второй выпуск: в нём новые версии хаба и расширения.'),
      kit.selected === '1' && button('Показать второй выпуск', 'kit-next', () => call('testKit', { select: '2' }).then(() => act('status', { refresh: true }))))] : []),
    button('Проверить обновления', 'refresh', () => refresh(true)));
}

async function refresh(ask) {
  const answer = await call('status', { refresh: ask });
  if (answer.success) status = answer;
  kit = await call('testKit');
  draw();
}

(async () => {
  environment = await call('environment');
  draw();
  if (environment.needsInstall) return;
  await refresh(false);
  await refresh(true);
  setInterval(() => { if (!working) refresh(false); }, 2000);
})();
