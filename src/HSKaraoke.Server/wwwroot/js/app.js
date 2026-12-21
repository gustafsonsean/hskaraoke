'use strict';
// HS Karaoke guest UI: plain JS, no framework, no inline handlers (the page runs under a strict CSP).

const $ = s => document.querySelector(s);
const $$ = s => [...document.querySelectorAll(s)];

const VIEWS = {
  hot: ['HOT', ''],
  popular: ['POPULAR', 'Ranked by plays here'],
  browse: ['BROWSE', 'Pick a language, provider or genre'],
  all: ['ALL SONGS', ''],
  queue: ['QUEUE', 'Songs waiting to play'],
  artist: ['ARTIST', ''],
};

const state = {
  view: 'hot', prevView: 'hot', hot: null,
  facet: null,            // { type: 'language'|'provider'|'genre', value }
  artistId: null,
  songs: [], queue: [], facets: null,
  yt: null,               // last YouTube search { q, hits }, kept so live refreshes don't wipe it
  me: { isAdmin: false, isLocal: false, adminConfigured: false, canReserveNext: true, canAddYoutube: false, canManageQueue: false },
};

// ---- Identity: nickname + random per-browser token (crypto.randomUUID needs HTTPS, so build one) ----
function guestToken() {
  let t = localStorage.getItem('hskGuestToken');
  if (!t) {
    const bytes = new Uint8Array(16);
    crypto.getRandomValues(bytes);
    t = [...bytes].map(b => b.toString(16).padStart(2, '0')).join('');
    localStorage.setItem('hskGuestToken', t);
  }
  return t;
}
const getName = () => localStorage.getItem('karaokeNickname') || '';
const latinFirst = () => localStorage.getItem('hskLatinFirst') === '1';
function setName(n) { localStorage.setItem('karaokeNickname', n); $('#nickname').textContent = n || 'Guest'; }

async function api(path, { method = 'GET', body } = {}) {
  const headers = { 'X-Guest-Token': guestToken() };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const r = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: 'same-origin' });
  if (r.status === 204) return null;
  const data = await r.json().catch(() => null);
  if (!r.ok) throw new Error((data && (data.detail || data.title)) || (r.status === 429 ? 'Too many tries, wait a minute.' : r.statusText) || 'Request failed');
  return data;
}

// ---- Formatting --------------------------------------------------------------------------------
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const dur = n => n ? `${Math.floor(n / 60)}:${String(n % 60).padStart(2, '0')}` : '';
let langNames = null;
try { langNames = new Intl.DisplayNames(['en'], { type: 'language' }); } catch { /* old browser */ }
const langName = code => { try { return (langNames && langNames.of(code)) || code; } catch { return code; } };

function titleLines(s) {
  const latin = s.titleLatin && s.titleLatin !== s.titleNative ? s.titleLatin : null;
  const first = latinFirst() && latin ? latin : s.titleNative;
  const second = latinFirst() && latin ? s.titleNative : latin;
  return { first, second: [second, s.titleEnglish].filter(Boolean).join(' · ') };
}
function artistName(a) {
  const latin = a.nameLatin && a.nameLatin !== a.nameNative ? a.nameLatin : null;
  if (!latin) return esc(a.nameNative);
  return latinFirst() ? `${esc(latin)} (${esc(a.nameNative)})` : `${esc(a.nameNative)} (${esc(latin)})`;
}
function artistsHtml(s) {
  const link = a => `<a data-action="artist" data-id="${a.id}">${artistName(a)}</a>`;
  const primary = s.artists.filter(a => a.role === 'primary').map(link).join(', ');
  const featured = s.artists.filter(a => a.role === 'featured').map(link).join(', ');
  return primary + (featured ? ` <span class="feat">feat.</span> ${featured}` : '');
}
function songCell(s, extra = '') {
  const t = titleLines(s);
  const tags = [s.provider, s.language && langName(s.language), s.genre, dur(s.durationSeconds)].filter(Boolean).map(esc).join(' · ');
  return `<div class="songtitle">${esc(t.first)}</div>${t.second ? `<div class="sub">${esc(t.second)}</div>` : ''}`
    + `<div class="artist">${artistsHtml(s)}</div><div class="meta">${tags}${extra}</div>`;
}

let toastTimer;
function toast(msg, error = false) {
  const t = $('#toast');
  t.textContent = msg;
  t.classList.toggle('error', error);
  t.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.classList.remove('show'), 3200);
}
const fail = e => toast(e.message || String(e), true);

// ---- Loading -----------------------------------------------------------------------------------
async function loadMe() {
  state.me = await api('/api/me');
  $('#adminTag').hidden = !state.me.isAdmin;
}

async function loadSongs() {
  if (state.view === 'queue') return;
  if (state.view === 'artist') {
    const page = await api(`/api/artists/${state.artistId}`);
    $('#heading').innerHTML = artistName(page);
    state.songs = page.songs;
    return renderSongs();
  }
  const q = $('#search').value.trim();
  if (state.view === 'hot' && !q) {
    state.hot = await api('/api/hot?limit=100');
    return renderHot();
  }
  const p = new URLSearchParams();
  if (q) p.set('q', q);
  if (state.view === 'popular') p.set('sort', q ? 'default' : 'popular');
  if (state.view === 'all') p.set('sort', $('#sort').value);
  if (state.view === 'browse') {
    p.set('sort', q ? 'default' : 'title');
    if (state.facet) p.set(state.facet.type, state.facet.value);
  }
  state.songs = await api(`/api/songs?${p}`);
  renderSongs();
  // Nothing in the library: go straight to YouTube.
  if (q && state.songs.length === 0 && state.me.canAddYoutube && state.view !== 'browse' && !(state.yt && state.yt.q === q)) searchYoutube();
}

async function loadQueue() {
  state.queue = await api('/api/queue');
  $('#qcount').textContent = state.queue.filter(q => q.status === 'queued').length;
  renderNow();
  if (state.view === 'queue') renderQueue();
}

async function loadFacets() {
  state.facets = await api('/api/facets');
  renderFacets();
}

async function refreshAll() {
  try {
    await loadMe();
    await Promise.all([loadQueue(), state.view === 'queue' ? null : loadSongs(), state.view === 'browse' ? loadFacets() : null]);
  } catch (e) { fail(e); }
}

// ---- Rendering ---------------------------------------------------------------------------------
function reserveButtons(s) {
  return s.playable
    ? `<button class="btn small primary" data-action="reserve" data-id="${s.id}">RESERVE</button>`
      + (state.me.canReserveNext ? ` <button class="btn small next" data-action="reserve-next" data-id="${s.id}">NEXT</button>` : '')
    : '<button class="btn small" disabled>NOT READY</button>';
}

const compact = n => Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 1 }).format(n);

/** 7-day sparkline of daily view gains as inline SVG (attributes only: the CSP forbids style attributes). */
function sparkline(daily) {
  const pts = daily.map((v, i) => [i, v]).filter(p => p[1] != null);
  if (pts.length < 2) return '';
  const max = Math.max(...pts.map(p => p[1]), 1);
  const xy = pts.map(([i, v]) => `${(i * 14).toFixed(1)},${(20 - (v / max) * 18).toFixed(1)}`).join(' ');
  return `<svg class="spark" viewBox="-2 0 88 22" width="88" height="22" aria-hidden="true"><polyline points="${xy}" fill="none" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/></svg>`;
}

function movement(e) {
  if (e.prevRank == null) return '<div class="move"><span class="new">NEW</span></div>';
  const d = e.prevRank - e.rank;
  if (d > 0) return `<div class="move up">▲${d}</div>`;
  if (d < 0) return `<div class="move down">▼${-d}</div>`;
  return '<div class="move same">=</div>';
}

function renderHot() {
  const c = state.hot;
  const hint = c.mode === 'views'
    ? 'Ranked by total YouTube views until growth data builds up'
    : c.historyHours < 168
      ? `YouTube growth (estimated from ${c.historyHours < 48 ? Math.round(c.historyHours) + ' hours' : Math.round(c.historyHours / 24) + ' days'} of data) + plays here`
      : 'YouTube views gained this week + plays here';
  $('#hint').textContent = hint;
  const rows = c.entries.map(e => {
    const trend = c.mode === 'views' || e.delta7d == null
      ? (e.views != null ? `${compact(e.views)} views` : '')
      : `${sparkline(e.daily)}<div class="gain">+${compact(e.delta7d)} this week</div>`;
    return `<tr><td class="rank ${e.rank <= 3 ? 'podium' : ''}">${e.rank}${movement(e)}</td><td>${songCell(e.song)}</td>`
      + `<td class="plays trend">${trend}</td><td class="actions">${reserveButtons(e.song)}</td></tr>`;
  }).join('');
  $('#main').innerHTML = rows
    ? `<table class="table"><thead><tr><th>#</th><th>Song</th><th class="num">Trend</th><th></th></tr></thead><tbody>${rows}</tbody></table>`
    : '<div class="empty">No chart yet. It fills in after the first view-count snapshot.</div>';
}

function renderSongs() {
  const ranked = state.view === 'popular' && !$('#search').value.trim();
  const rows = state.songs.map((s, i) => {
    const actions = reserveButtons(s);
    return `<tr><td class="rank ${ranked && i < 3 ? 'podium' : ''}">${i + 1}</td><td>${songCell(s)}</td>`
      + `<td class="plays">${s.plays.toLocaleString()} ${s.plays === 1 ? "play" : "plays"}</td><td class="actions">${actions}</td></tr>`;
  }).join('');
  const q = $('#search').value.trim();
  $('#main').innerHTML = (rows
    ? `<table class="table"><thead><tr><th>#</th><th>Song</th><th class="num">Plays</th><th></th></tr></thead><tbody>${rows}</tbody></table>`
    : `<div class="empty${q && state.me.canAddYoutube ? ' short' : ''}">${state.view === 'browse' && !state.facet ? 'Pick something above.' : q ? 'Not in the library yet.' : 'No songs found.'}</div>`)
    + (q && state.me.canAddYoutube && state.view !== 'artist' ? `<div class="ytbox" id="ytBox">${ytOffer()}</div>` : '');
  if (q && state.yt && state.yt.q === q && $('#ytBox')) renderYoutube(state.yt.hits);
}

// ---- YouTube: songs that aren't in the library yet ---------------------------------------------------
const YT_LINK = /^(https?:\/\/)?([a-z]+\.)?(youtube\.com|youtu\.be)\//i;
const PENDING_KEY = 'hskPendingAdds';
const PENDING_MAX_AGE = 2 * 60 * 60 * 1000;

/** Songs this phone added that should be reserved once downloaded: { songId: { name, at } }. */
function pendingAdds() {
  let map = {};
  try { map = JSON.parse(localStorage.getItem(PENDING_KEY) || '{}') || {}; } catch { /* corrupt: start over */ }
  const now = Date.now();
  for (const [id, p] of Object.entries(map)) if (!p || now - p.at > PENDING_MAX_AGE) delete map[id];
  return map;
}
const savePending = map => localStorage.setItem(PENDING_KEY, JSON.stringify(map));

function ytOffer() {
  return '<div class="yt-offer">Not here, or not the version you want? '
    + '<button class="btn small gold" data-action="yt-search">SEARCH YOUTUBE</button></div>';
}

async function searchYoutube() {
  const q = $('#search').value.trim();
  const box = $('#ytBox');
  if (!box || !q) return;
  box.innerHTML = '<div class="yt-wait">Searching YouTube for karaoke versions… this takes a few seconds.</div>';
  try {
    const hits = await api(`/api/youtube/search?q=${encodeURIComponent(q)}`);
    state.yt = { q, hits };
    if ($('#search').value.trim() === q && $('#ytBox')) renderYoutube(hits);
  } catch (e) {
    if ($('#ytBox')) $('#ytBox').innerHTML = `<div class="yt-wait">${esc(e.message)}</div>${ytOffer()}`;
  }
}

function renderYoutube(hits) {
  const box = $('#ytBox');
  if (!hits.length) { box.innerHTML = '<div class="yt-wait">Nothing suitable on YouTube either. Try other words.</div>'; return; }
  const pending = pendingAdds();
  const rows = hits.map(h => {
    let action;
    if (h.songId && h.playable) action = reserveButtons({ id: h.songId, playable: true });
    else if (h.songId && h.failed) action = '<button class="btn small" disabled>UNAVAILABLE</button>';
    else if (h.songId) action = `<button class="btn small" disabled>${pending[h.songId] ? 'DOWNLOADING…' : 'BEING ADDED…'}</button>`;
    else action = `<button class="btn small primary" data-action="yt-add" data-video="${esc(h.videoId)}">ADD + RESERVE</button>`;
    const meta = [h.channel, dur(h.durationSeconds), h.views != null ? `${compact(h.views)} views` : null].filter(Boolean).map(esc).join(' · ');
    return `<tr><td class="thumb"><img src="${esc(h.thumbnail)}" alt="" loading="lazy" width="120" height="68"></td>`
      + `<td><div class="songtitle">${esc(h.title)}</div><div class="meta">${meta}</div></td><td class="actions">${action}</td></tr>`;
  }).join('');
  box.innerHTML = '<div class="yt-head">FROM YOUTUBE</div>'
    + '<div class="yt-note">Adding downloads the video first (usually under a minute); it joins the queue under your name when it\'s ready.</div>'
    + `<table class="table yt"><tbody>${rows}</tbody></table>`;
}

/** Adds a video (search hit or pasted link) and reserves it now, or as soon as it has downloaded. */
async function addFromYoutube(videoId, button) {
  const name = getName();
  if (!name) { showUser(); return; }
  if (button) { button.disabled = true; button.textContent = 'ADDING…'; }
  try {
    const r = await api('/api/youtube/add', { method: 'POST', body: { videoId, nickname: name } });
    const hit = state.yt && state.yt.hits.find(h => h.videoId === videoId);
    if (hit) Object.assign(hit, { songId: r.songId, playable: r.playable, failed: false });
    if (r.playable) {
      await reserve(r.songId, false);
      if (button) button.textContent = 'RESERVED';
      return;
    }
    const pending = pendingAdds();
    pending[r.songId] = { name, at: Date.now() };
    savePending(pending);
    if (button) button.textContent = 'DOWNLOADING…';
    toast(r.added ? 'Added! It joins the queue as soon as it has downloaded.' : 'Already downloading; it joins the queue when ready.');
  } catch (e) {
    if (button) { button.disabled = false; button.textContent = 'ADD + RESERVE'; }
    throw e;
  }
}

/** A song finished downloading (or failed): reserve it if this phone was waiting for it. */
async function onSongMedia(d) {
  const pending = pendingAdds();
  const p = pending[d.songId];
  if (!p) return;
  delete pending[d.songId];
  savePending(pending);
  if (d.ready) {
    const r = await api('/api/queue', { method: 'POST', body: { songId: d.songId, nickname: p.name, next: false } });
    toast(`✓ Downloaded and reserved for ${p.name}: ${titleLines(r.song).first}`);
    await loadQueue();
  } else {
    toast('Sorry, that video could not be downloaded. Try another version.', true);
  }
  const hit = state.yt && state.yt.hits.find(h => h.songId === d.songId);
  if (hit) Object.assign(hit, { playable: !!d.ready, failed: !d.ready });
  if (state.yt && $('#ytBox') && $('#search').value.trim() === state.yt.q) renderYoutube(state.yt.hits);
}

/** After a reconnect: anything that finished while this page was closed or asleep. */
async function checkPending() {
  for (const id of Object.keys(pendingAdds())) {
    try {
      const song = await api(`/api/songs/${id}`);
      if (song.playable) await onSongMedia({ songId: +id, ready: true });
    } catch {
      const pending = pendingAdds();   // deleted by the host
      delete pending[id];
      savePending(pending);
    }
  }
}

function renderQueue() {
  const admin = state.me.isAdmin || state.me.canManageQueue;   // the host, or everyone when the host allows it
  const waiting = state.queue.filter(q => q.status === 'queued');
  const rows = state.queue.map(q => {
    const playing = q.status === 'playing';
    let actions = '';
    if (playing && (admin || q.isMine)) actions += `<button class="btn small next" data-action="skip">SKIP ▶▶</button>`;
    if (!playing && admin) {
      actions += (q.position > 2 ? `<button class="btn small next" data-action="move" data-id="${q.id}" data-pos="1" title="Play next">⤒</button> ` : '')
        + `<button class="btn small" data-action="move" data-id="${q.id}" data-pos="${q.position - 1}" ${q.position === 1 ? 'disabled' : ''}>↑</button> `
        + `<button class="btn small" data-action="move" data-id="${q.id}" data-pos="${q.position + 1}" ${q.position === waiting.length ? 'disabled' : ''}>↓</button> `;
    }
    if (!playing && (admin || q.isMine)) actions += `<button class="btn small danger" data-action="remove" data-id="${q.id}">✕</button>`;
    const by = ` · reserved by <b>${esc(q.nickname)}</b>${q.isMine ? ' (you)' : ''}`;
    return `<tr class="${playing ? 'playing' : ''} ${q.isMine ? 'mine' : ''}"><td class="rank">${playing ? '▶' : q.position}</td>`
      + `<td>${songCell(q.song, by)}</td><td class="plays">${playing ? 'NOW SINGING' : ''}</td><td class="actions">${actions}</td></tr>`;
  }).join('');
  $('#main').innerHTML = rows
    ? `<table class="table"><thead><tr><th>#</th><th>Song</th><th></th><th></th></tr></thead><tbody>${rows}</tbody></table>`
    : '<div class="empty">The queue is empty. Reserve something!</div>';
}

function renderNow() {
  const p = state.queue.find(q => q.status === 'playing');
  const box = $('#now');
  if (!p || state.view === 'queue') { box.hidden = true; return; }
  const t = titleLines(p.song);
  box.innerHTML = `<div><div class="label">NOW SINGING</div><div class="t">${esc(t.first)}</div><div class="by">${esc(p.nickname)}</div></div>`
    + (state.me.isAdmin || state.me.canManageQueue || p.isMine ? '<button class="btn small next" data-action="skip">SKIP ▶▶</button>' : '');
  box.hidden = false;
}

function renderFacets() {
  const f = state.facets;
  if (!f) return;
  const group = (type, label, items, name = v => v) => items.length
    ? `<div class="facet-group"><span class="lbl">${label}</span>` + items.map(x => {
      const active = state.facet && state.facet.type === type && state.facet.value === x.value;
      return `<button class="chip ${active ? 'active' : ''}" data-action="facet" data-type="${type}" data-value="${esc(x.value)}">${esc(name(x.value))} (${x.count})</button>`;
    }).join('') + '</div>'
    : '';
  $('#facets').innerHTML = group('language', 'Language', f.languages, langName) + group('provider', 'Provider', f.providers) + group('genre', 'Genre', f.genres);
}

function setView(v, { keepSearch = true } = {}) {
  if (v !== 'artist') state.prevView = v;
  state.view = v;
  $$('.tab').forEach(t => t.classList.toggle('active', t.dataset.view === v));
  const [heading, hint] = VIEWS[v];
  $('#heading').textContent = heading;
  $('#hint').textContent = hint;
  $('#hint').hidden = v === 'all' || v === 'artist';
  $('#sort').hidden = v !== 'all';
  $('#facets').hidden = v !== 'browse';
  $('#backBtn').hidden = v !== 'artist';
  if (!keepSearch) $('#search').value = '';
  renderNow();
  if (v === 'queue') { renderQueue(); loadQueue().catch(fail); return; }
  $('#main').innerHTML = '<div class="empty">Loading…</div>';
  if (v === 'browse') loadFacets().catch(fail);
  loadSongs().catch(fail);
}

// ---- Actions -------------------------------------------------------------------------------------
async function reserve(id, next) {
  const name = getName();
  if (!name) { showUser(); return; }
  const r = await api('/api/queue', { method: 'POST', body: { songId: id, nickname: name, next } });
  toast(`✓ ${name} reserved ${titleLines(r.song).first}${next ? ' as NEXT' : ''}`);
  await loadQueue();
}

const actions = {
  'reserve': el => reserve(+el.dataset.id, false),
  'reserve-next': el => reserve(+el.dataset.id, true),
  'yt-search': () => searchYoutube(),
  'yt-add': el => addFromYoutube(el.dataset.video, el),
  'artist': el => { state.artistId = +el.dataset.id; setView('artist'); },
  'facet': el => {
    const f = { type: el.dataset.type, value: el.dataset.value };
    state.facet = state.facet && state.facet.type === f.type && state.facet.value === f.value ? null : f;
    renderFacets();
    return loadSongs();
  },
  'remove': async el => { await api(`/api/queue/${el.dataset.id}`, { method: 'DELETE' }); toast('Removed from the queue'); await loadQueue(); },
  'move': async el => { await api(`/api/queue/${el.dataset.id}/move`, { method: 'POST', body: { position: +el.dataset.pos } }); await loadQueue(); },
  'skip': async () => { await api('/api/queue/skip', { method: 'POST' }); toast('Skipping the current song'); await loadQueue(); },
  'admin-login': () => showAdmin('login'),
  'admin-setup': () => showAdmin('setup'),
  'admin-logout': async () => { await api('/api/admin/logout', { method: 'POST' }); closeModals(); toast('Logged out'); await refreshAll(); },
};

document.addEventListener('click', e => {
  const el = e.target.closest('[data-action]');
  if (!el || el.disabled) return;
  e.preventDefault();
  Promise.resolve(actions[el.dataset.action](el)).catch(fail);
});

// ---- Modals ----------------------------------------------------------------------------------------
function closeModals() { $$('.modalwrap').forEach(m => m.classList.remove('show')); }
$$('[data-close]').forEach(b => b.addEventListener('click', closeModals));

function showUser() {
  $('#nameInput').value = getName();
  $('#latinFirst').checked = latinFirst();
  const me = state.me;
  $('#hostBox').innerHTML = me.isAdmin
    ? 'You are logged in as the host. <a class="btn small gold" href="admin/">ADMIN</a> <button class="btn small" type="button" data-action="admin-logout">LOG OUT</button>'
    : me.adminConfigured
      ? 'Running the party? <button class="btn small gold" type="button" data-action="admin-login">HOST LOGIN</button>'
      : me.isLocal
        ? 'No host password yet. <button class="btn small gold" type="button" data-action="admin-setup">SET HOST PASSWORD</button>'
        : 'No host password yet. Set one from a browser on the karaoke PC.';
  $('#userModal').classList.add('show');
  setTimeout(() => $('#nameInput').focus(), 50);
}

$('#userForm').addEventListener('submit', e => {
  e.preventDefault();
  const n = $('#nameInput').value.trim();
  if (!n) return;
  setName(n);
  localStorage.setItem('hskLatinFirst', $('#latinFirst').checked ? '1' : '0');
  closeModals();
  toast(`Welcome, ${n}`);
  if (state.view === 'queue') renderQueue(); else renderSongs();
  renderNow();
});

let adminMode = 'login';
function showAdmin(mode) {
  adminMode = mode;
  closeModals();
  $('#adminTitle').textContent = mode === 'setup' ? 'Set the host password' : 'Host login';
  $('#adminText').textContent = mode === 'setup'
    ? 'At least 8 characters. Anyone with this password can control the queue and, later, the library.'
    : 'Enter the host password to reorder and skip songs.';
  $('#adminPassword').value = '';
  $('#adminPassword').autocomplete = mode === 'setup' ? 'new-password' : 'current-password';
  $('#adminSubmit').textContent = mode === 'setup' ? 'SAVE PASSWORD' : 'LOG IN';
  $('#adminModal').classList.add('show');
  setTimeout(() => $('#adminPassword').focus(), 50);
}

$('#adminForm').addEventListener('submit', async e => {
  e.preventDefault();
  try {
    await api(`/api/admin/${adminMode}`, { method: 'POST', body: { password: $('#adminPassword').value } });
    closeModals();
    toast(adminMode === 'setup' ? 'Host password saved. You are logged in.' : 'Logged in as host');
    await refreshAll();
  } catch (err) { fail(err); }
});

// ---- Navigation and search -------------------------------------------------------------------------
$$('.tab').forEach(t => t.addEventListener('click', () => setView(t.dataset.view)));
$('#backBtn').addEventListener('click', () => setView(state.prevView));
$('#sort').addEventListener('change', () => loadSongs().catch(fail));
$('#userBtn').addEventListener('click', showUser);
$('#searchForm').addEventListener('submit', e => {
  e.preventDefault();
  $('#search').blur();
  const q = $('#search').value.trim();
  if (YT_LINK.test(q) && state.me.canAddYoutube) {   // a pasted YouTube link: add that video
    $('#search').value = '';
    addFromYoutube(q).catch(fail);
    return;
  }
  if (state.view === 'queue' || state.view === 'artist') setView('all');
  else loadSongs().catch(fail);
});

// ---- Live updates ------------------------------------------------------------------------------------
let refreshTimer;
function scheduleRefresh(songsToo) {
  clearTimeout(refreshTimer);
  refreshTimer = setTimeout(() => {
    loadQueue().catch(fail);
    if (songsToo && state.view !== 'queue') loadSongs().catch(fail);
  }, 100);
}
function setConn(ok) {
  const c = $('#conn');
  c.textContent = ok ? '● live' : '● reconnecting…';
  c.className = `conn ${ok ? 'live' : 'down'}`;
}
function connect() {
  const es = new EventSource('/api/events');
  es.addEventListener('hello', () => { setConn(true); refreshAll(); checkPending().catch(() => { }); });
  es.addEventListener('song-media', e => {
    setConn(true);
    let m = null;
    try { m = JSON.parse(e.data); } catch { return; }
    onSongMedia(m.data ?? m).catch(fail);
  });
  es.addEventListener('ping', () => setConn(true));
  for (const t of ['queue-added', 'queue-removed', 'queue-reordered']) es.addEventListener(t, () => { setConn(true); scheduleRefresh(false); });
  es.addEventListener('current-changed', () => { setConn(true); scheduleRefresh(true); }); // play counts change
  es.addEventListener('settings-changed', () => {   // e.g. the host lets guests manage the queue
    setConn(true);
    loadMe().then(() => { if (state.view === 'queue') renderQueue(); renderNow(); }).catch(fail);
  });
  es.addEventListener('hot-changed', () => { setConn(true); if (state.view === 'hot') scheduleRefresh(true); });
  es.onerror = () => setConn(false);
}
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') refreshAll(); });

// ---- Start ---------------------------------------------------------------------------------------------
setName(getName());
loadMe().catch(() => { }).finally(() => {
  setView('hot');
  if (!getName()) showUser();
});
loadQueue().catch(fail);
connect();
