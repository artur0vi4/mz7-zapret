// MZ-7 Zapret — браузерное расширение (Chrome / Edge, Manifest V3)
const API = 'http://127.0.0.1:47800';
const MENU_PARENT = 'mz7zapret';
const MENU_BLACK = 'mz7zapret-black';
const MENU_WHITE = 'mz7zapret-white';

function createMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: MENU_PARENT,
      title: 'MZ-7 Zapret',
      contexts: ['selection', 'link', 'page']
    });
    chrome.contextMenus.create({
      id: MENU_BLACK,
      parentId: MENU_PARENT,
      title: 'Добавить в чёрный список (обходить)',
      contexts: ['selection', 'link', 'page']
    });
    chrome.contextMenus.create({
      id: MENU_WHITE,
      parentId: MENU_PARENT,
      title: 'Добавить в белый список (не трогать)',
      contexts: ['selection', 'link', 'page']
    });
  });
}

chrome.runtime.onInstalled.addListener(createMenus);
if (chrome.runtime.onStartup) chrome.runtime.onStartup.addListener(createMenus);

function notify(title, message) {
  try {
    chrome.notifications.create('neon-' + Date.now(), {
      type: 'basic',
      iconUrl: chrome.runtime.getURL('icons/icon-128.png'),
      title: title,
      message: message
    }, () => void chrome.runtime.lastError);
  } catch (e) { /* ignore */ }
}

let badgeTimer = null;
function badge(text, color) {
  try {
    chrome.action.setBadgeBackgroundColor({ color: color });
    chrome.action.setBadgeText({ text: text });
    if (badgeTimer) clearTimeout(badgeTimer);
    badgeTimer = setTimeout(() => { try { chrome.action.setBadgeText({ text: '' }); } catch (e) {} }, 6000);
  } catch (e) { /* ignore */ }
}

function pickText(info, tab) {
  if (typeof info.selectionText === 'string' && info.selectionText.trim()) return info.selectionText.trim();
  if (info.linkUrl) return info.linkUrl;
  if (info.pageUrl) return info.pageUrl;
  if (tab && tab.url) return tab.url;
  return '';
}

async function handleAdd(list, text) {
  const isBlack = list === 'black';
  try {
    const res = await fetch(API + '/api/add', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ list: list, text: text })
    });
    const data = await res.json();
    if (data && data.ok) {
      const title = isBlack ? 'Добавлено в чёрный список' : 'Добавлено в белый список';
      notify(title, data.message || (data.domain || text));
      badge('OK', isBlack ? '#FF2BD6' : '#00F0FF');
    } else {
      notify('Не добавлено', (data && data.message) || 'Не удалось распознать домен');
      badge('!', '#FF5C7A');
    }
  } catch (e) {
    notify('MZ-7 Zapret не запущен', 'Запусти оболочку MZ-7 Zapret (значок в трее) и повтори.');
    badge('!', '#FF5C7A');
  }
}

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId !== MENU_BLACK && info.menuItemId !== MENU_WHITE) return;
  const list = info.menuItemId === MENU_BLACK ? 'black' : 'white';
  handleAdd(list, pickText(info, tab));
});

chrome.action.onClicked.addListener(() => {
  notify('MZ-7 Zapret', 'Выдели текст или нажми правой кнопкой на странице/ссылке → MZ-7 Zapret.');
});
