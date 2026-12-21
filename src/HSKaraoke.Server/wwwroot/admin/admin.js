'use strict';
// HS Karaoke admin: plain JS, no inline handlers or styles (strict CSP). Actions use data-action.

const $ = s => document.querySelector(s);
const $$ = s => [...document.querySelectorAll(s)];

const state = {
  view: 'dashboard',
  me: null,
  jobId: null, job: null, jobFilter: 'all',
  songs: [], providers: [],
  pipeline: { active: [], counts: {} },
  editSongId: null,
  sheetFile: null,
};

async function api(path, { method = 'GET', body } = {}) {
  const headers = {};
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const r = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: 'same-origin' });
  if (r.status === 401) { showLogin(); throw new Error('Please log in again.'); }
  if (r.status === 204 || r.status === 202) return null;
  const data = await r.json().catch(() => null);
  if (!r.ok) {
    const errors = data && data.errors ? Object.values(data.errors).flat().join(' ') : null;
    throw new Error(errors || (data && (data.detail || data.title)) || (r.status === 429 ? 'Too many tries, wait a minute.' : r.statusText) || 'Request failed');
  }
  return data;
}

// ---- Formatting --------------------------------------------------------------------------------
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const dur = n => n ? `${Math.floor(n / 60)}:${String(n % 60).padStart(2, '0')}` : '';
const when = iso => iso ? new Date(iso).toLocaleString([], { dateStyle: 'short', timeStyle: 'short' }) : '';
const views = n => n == null ? '' : Intl.NumberFormat('en', { notation: 'compact' }).format(n) + ' views';
const tag = (text, cls) => `<span class="tag ${esc(String(cls || text).toLowerCase())}">${esc(text)}</span>`;
const label = s => String(s || '').replace(/([a-z])([A-Z])/g, '$1 $2').toUpperCase();

/** Artists ⇄ text: "Native / Latin" per line (or ';'), "ft. " prefix for featured. */
function artistsToText(list) {
  return (list || []).map(a => `${a.role === 'featured' ? 'ft. ' : ''}${a.nameNative}${a.nameLatin ? ' / ' + a.nameLatin : ''}`).join('\n');
}
function textToArtists(text) {
  return String(text || '').split(/[\n;]/).map(s => s.trim()).filter(Boolean).map(s => {
    let role = 'primary';
    const ft = s.match(/^(ft\.|feat\.|featuring)\s*/i);
    if (ft) { role = 'featured'; s = s.slice(ft[0].length); }
    const [nameNative, nameLatin] = s.split(' / ').map(x => x.trim());
    return { nameNative, nameLatin: nameLatin || null, role };
  }).filter(a => a.nameNative);
}

let toastTimer;
function toast(msg, error = false) {
  const t = $('#toast');
  t.textContent = msg;
  t.className = 'toast show' + (error ? ' error' : '');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { t.className = 'toast'; }, error ? 5000 : 2500);
}
const fail = e => toast(e.message || String(e), true);

/** CSP forbids style attributes, so progress bars get their width through the CSSOM. */
function applyBars(root) {
  root.querySelectorAll('.bar span[data-pct]').forEach(s => { s.style.width = Math.max(0, Math.min(100, +s.dataset.pct)) + '%'; });
}

// ---- Auth --------------------------------------------------------------------------------------
async function boot() {
  state.me = await api('/api/me');
  if (!state.me.isAdmin) { showLogin(); return; }
  $('#login').hidden = true;
  $('#tabs').hidden = false;
  connectEvents();
  setView(location.hash.slice(1) || 'dashboard');
}

function showLogin() {
  $('#tabs').hidden = true;
  $$('.view').forEach(v => { v.hidden = true; });
  $('#login').hidden = false;
  const me = state.me || {};
  const setup = me.adminConfigured === false;
  $('#loginTitle').textContent = setup ? 'Set the admin password' : 'Host login';
  $('#loginText').textContent = setup
    ? (me.isLocal ? 'First run: choose an admin password (8+ characters).' : 'No admin password yet. Open this page on the karaoke PC itself to set one.')
    : 'Enter the admin password.';
  $('#loginPassword').autocomplete = setup ? 'new-password' : 'current-password';
  $('#loginSubmit').textContent = setup ? 'SET PASSWORD' : 'LOG IN';
  $('#loginSubmit').disabled = setup && !me.isLocal;
}

$('#loginForm').addEventListener('submit', async e => {
  e.preventDefault();
  const setup = state.me && state.me.adminConfigured === false;
  try {
    await api(setup ? '/api/admin/setup' : '/api/admin/login', { method: 'POST', body: { password: $('#loginPassword').value } });
    $('#loginPassword').value = '';
    await boot();
  } catch (err) { fail(err); }
});

// ---- Views -------------------------------------------------------------------------------------
const loaders = { dashboard: loadDashboard, imports: loadImports, library: loadLibrary, settings: loadSettings };

function setView(view) {
  if (!loaders[view]) view = 'dashboard';
  state.view = view;
  if (location.hash.slice(1) !== view) history.replaceState(null, '', '#' + view);
  $$('.tab').forEach(t => t.classList.toggle('active', t.dataset.view === view));
  $$('.view').forEach(v => { v.hidden = v.id !== 'view-' + view; });
  loaders[view]().catch(fail);
}
$$('.tab').forEach(t => t.addEventListener('click', () => setView(t.dataset.view)));
window.addEventListener('hashchange', () => { const v = location.hash.slice(1); if (!$('#tabs').hidden && v !== state.view) setView(v); });

// ---- Dashboard ---------------------------------------------------------------------------------
async function loadDashboard() {
  const [player, pipeline, popularity] = await Promise.all([api('/api/player/state'), api('/api/admin/pipeline'), api('/api/admin/popularity')]);
  state.pipeline = pipeline;
  renderPopularity(popularity);
  const p = player.playing;
  $('#now').innerHTML = p
    ? `<div><div class="label">NOW SINGING</div><div class="t">${esc(p.song.titleNative)}</div>
         <div class="by">${esc(p.song.artists.map(a => a.nameNative).join(', '))} · ${esc(p.nickname)}</div></div>
       <button class="btn danger" data-action="skip">SKIP ⏭</button>`
    : '<div><div class="label">NOTHING PLAYING</div><div class="by">The TV shows the join screen.</div></div>';

  const up = player.upcoming;
  $('#queueHint').textContent = up.length ? `${up.length} waiting` : '';
  $('#queue').innerHTML = up.length ? `<table class="table"><thead><tr><th>#</th><th>Song</th><th>Singer</th><th></th></tr></thead><tbody>${
    up.map((q, i) => `<tr>
      <td class="rank">${i + 1}</td>
      <td><div class="songtitle">${esc(q.song.titleNative)}</div><div class="sub">${esc(q.song.artists.map(a => a.nameNative).join(', '))}</div></td>
      <td>${esc(q.nickname)}</td>
      <td class="actions">
        <button class="btn small" data-action="move" data-id="${q.id}" data-pos="${i}" ${i === 0 ? 'disabled' : ''} title="Move up">▲</button>
        <button class="btn small" data-action="move" data-id="${q.id}" data-pos="${i + 2}" ${i === up.length - 1 ? 'disabled' : ''} title="Move down">▼</button>
        <button class="btn small" data-action="move" data-id="${q.id}" data-pos="1" ${i === 0 ? 'disabled' : ''} title="Play next">NEXT</button>
        <button class="btn small danger" data-action="remove" data-id="${q.id}">✕</button>
      </td></tr>`).join('')}</tbody></table>` : '<div class="empty">The queue is empty.</div>';
  renderPipeline();
}

function renderPipeline() {
  const { active, counts } = state.pipeline;
  const c = k => counts[k] || 0;
  $('#pipelineHint').textContent = active.length ? `${active.length} working` : 'idle';
  $('#pipeline').innerHTML = `<div class="counts">
      <span><b>${c('ready')}</b>ready</span><span><b>${c('pending')}</b>waiting</span>
      <span><b>${c('downloading') + c('normalizing')}</b>in progress</span>
      <span><b>${c('failed')}</b>failed</span><span><b>${c('missing')}</b>missing</span>
      ${c('failed') ? `<a class="link" data-action="show-failed">show failed</a> <button class="btn small danger" data-action="delete-failed" data-count="${c('failed')}">REMOVE ${c('failed')} FAILED</button>` : ''}
    </div>` + (active.length ? `<table class="table"><tbody>${active.map(a => `<tr>
      <td><div class="songtitle">${esc(a.title || '#' + a.songId)}</div>
        ${a.percent != null ? `<div class="bar"><span data-pct="${a.percent}"></span></div>` : ''}</td>
      <td>${tag(label(a.stage), a.stage)}</td>
      <td class="plays">${a.percent != null ? a.percent.toFixed(0) + '%' : ''}</td></tr>`).join('')}</tbody></table>` : '');
  applyBars($('#pipeline'));
}

function renderPopularity(p) {
  const r = p.lastRun;
  $('#popHint').textContent = p.running ? 'fetching view counts…'
    : p.nextRunAt ? `next fetch ${when(p.nextRunAt)}` : '';
  $('#popRun').disabled = p.running;
  const source = r ? (r.source === 'youtube-api' ? 'YouTube Data API' : 'yt-dlp') : '';
  $('#popularity').innerHTML = `<div class="counts">
      ${r ? `<span>Last fetch <b>${esc(when(r.at))}</b></span><span><b>${r.updated}</b>of ${r.songs} songs updated</span><span>via ${esc(source)}</span>`
        : '<span>No view counts fetched yet.</span>'}
      <span>${p.apiKeyConfigured ? 'API key set' : 'No API key: using yt-dlp'}</span>
    </div>${[...(r ? r.errors : []), ...(p.lastError ? [p.lastError] : [])].map(e => `<div class="err pad">${esc(e)}</div>`).join('')}`;
}

$('#popRun').addEventListener('click', async () => {
  try {
    await api('/api/admin/popularity/run', { method: 'POST' });
    toast('Fetching view counts…');
    setTimeout(() => { if (state.view === 'dashboard') loadDashboard().catch(() => {}); }, 1500);
  } catch (err) { fail(err); }
});

let pipelineTimer;
function onPipelineProgress(p) {
  const list = state.pipeline.active.filter(a => a.songId !== p.songId);
  if (p.stage !== 'ready' && p.stage !== 'failed') list.push(p);
  state.pipeline.active = list.sort((a, b) => a.songId - b.songId);
  if (state.view === 'dashboard') renderPipeline();
  // Counts change when a song finishes; refresh them shortly after.
  if (p.stage === 'ready' || p.stage === 'failed') {
    clearTimeout(pipelineTimer);
    pipelineTimer = setTimeout(() => { if (state.view === 'dashboard') api('/api/admin/pipeline').then(x => { state.pipeline = x; renderPipeline(); }).catch(() => {}); }, 500);
  }
}

// ---- Imports -----------------------------------------------------------------------------------
async function loadImports() {
  if (state.jobId) return loadJob(state.jobId);
  $('#jobList').hidden = false;
  $('#jobDetail').hidden = true;
  const jobs = await api('/api/admin/imports');
  $('#jobs').innerHTML = jobs.length ? `<table class="table"><thead><tr><th>Started</th><th>Source</th><th>Status</th><th class="num">Videos</th><th></th></tr></thead><tbody>${
    jobs.map(j => `<tr>
      <td>${esc(when(j.createdAt))}</td>
      <td><div class="songtitle">${esc(j.title || label(j.kind))}</div><div class="meta">${esc(j.sourceUrl)}</div>
        ${j.message ? `<div class="err">${esc(j.message)}</div>` : ''}</td>
      <td>${tag(label(j.status), j.status)}</td>
      <td class="plays">${j.total || ''}${j.status === 'done' ? ` · ${j.done} added${j.failed ? `, ${j.failed} failed` : ''}` : ''}</td>
      <td class="actions">
        ${j.total ? `<button class="btn small primary" data-action="open-job" data-id="${j.id}">OPEN</button>` : ''}
        <button class="btn small danger" data-action="delete-job" data-id="${j.id}" ${j.status === 'importing' ? 'disabled' : ''}>${['pending', 'listing', 'awaitingReview'].includes(j.status) ? 'CANCEL' : 'REMOVE'}</button>
      </td></tr>`).join('')}</tbody></table>` : '<div class="empty">No imports yet. Paste a playlist link above.</div>';
}

$('#importForm').addEventListener('submit', async e => {
  e.preventDefault();
  try {
    await api('/api/admin/imports', { method: 'POST', body: { url: $('#importUrl').value } });
    $('#importUrl').value = '';
    toast('Listing videos… this takes a few seconds.');
    state.jobId = null;
    await loadImports();
  } catch (err) { fail(err); }
});

async function loadJob(id) {
  state.jobId = id;
  state.job = await api(`/api/admin/imports/${id}`);
  $('#jobList').hidden = true;
  $('#jobDetail').hidden = false;
  renderJob();
}

const needsReview = it => it.action === 'import' && it.draft && it.draft.reviewReasons && it.draft.reviewReasons.length > 0;

function renderJob() {
  const { job, items } = state.job;
  const reviewing = job.status === 'awaitingReview';
  const toImport = items.filter(i => i.action === 'import').length;
  const dupes = items.filter(i => i.action === 'duplicate').length;
  const review = items.filter(needsReview).length;
  $('#jobTitle').textContent = job.title || label(job.kind);
  $('#jobHint').textContent = reviewing
    ? `${toImport} to import · ${dupes} already in library · ${review} need a look`
    : `${label(job.status)}${job.status === 'done' ? ` · ${job.done} added` : ''}`;
  $('#jobMessage').hidden = !job.message;
  $('#jobMessage').textContent = job.message || '';
  $('#jobCommit').hidden = !reviewing;
  $('#jobCommit').disabled = toImport === 0;
  $('#jobCommit').textContent = `COMMIT ${toImport}`;

  const f = state.jobFilter;
  const shown = items.filter(i => f === 'all' || (f === 'review' && needsReview(i)) || (f === 'import' && i.action === 'import') || (f === 'other' && i.action !== 'import'));
  $('#items').innerHTML = shown.length ? `<table class="table items"><thead><tr><th></th><th>YouTube title</th><th>Song</th><th>Artists</th><th>Lang · Genre</th><th></th></tr></thead><tbody>${
    shown.map(i => itemRow(i, reviewing)).join('')}</tbody></table>` : '<div class="empty">No rows match.</div>';
}

function itemRow(i, editable) {
  const d = i.draft || { titleNative: i.rawTitle, artists: [], reviewReasons: [] };
  const can = editable && i.action !== 'duplicate';
  const dis = can ? '' : 'disabled';
  const reasons = (d.reviewReasons || []).map(r => tag(r, 'reason')).join(' ');
  const status = i.status !== 'pending' ? tag(label(i.status), i.status === 'imported' ? 'ready' : i.status) : '';
  const actionCell = i.action === 'duplicate'
    ? tag('IN LIBRARY', 'verified')
    : `<select class="field tiny" data-field="action" data-item="${i.id}" ${dis}>
         <option value="import" ${i.action === 'import' ? 'selected' : ''}>Import</option>
         <option value="skip" ${i.action === 'skip' ? 'selected' : ''}>Skip</option></select>`;
  return `<tr class="${i.action === 'import' ? '' : 'skip'}">
    <td><img class="thumb" loading="lazy" alt="" src="https://i.ytimg.com/vi/${esc(i.youtubeVideoId)}/mqdefault.jpg"></td>
    <td class="rawtitle">${esc(i.rawTitle)}<div class="meta">${esc(dur(d.durationSeconds))} ${esc(views(d.viewCount))}</div>
      <div class="meta">${esc(d.providerName || '')}</div></td>
    <td><input class="field tiny" data-field="titleNative" data-item="${i.id}" value="${esc(d.titleNative)}" ${dis} placeholder="Title">
      <input class="field tiny" data-field="titleLatin" data-item="${i.id}" value="${esc(d.titleLatin)}" ${dis} placeholder="Romanized">
      <input class="field tiny" data-field="titleEnglish" data-item="${i.id}" value="${esc(d.titleEnglish)}" ${dis} placeholder="English">
      ${reasons}${i.error ? `<div class="err">${esc(i.error)}</div>` : ''}</td>
    <td><textarea class="field tiny" data-field="artists" data-item="${i.id}" ${dis}>${esc(artistsToText(d.artists))}</textarea></td>
    <td><input class="field tiny" data-field="language" data-item="${i.id}" value="${esc(d.language)}" ${dis} placeholder="ko">
      <input class="field tiny" data-field="genre" data-item="${i.id}" value="${esc(d.genre)}" ${dis} placeholder="Genre"></td>
    <td class="actions">${actionCell}${status ? `<div>${status}</div>` : ''}</td></tr>`;
}

// Save an edited cell when it loses focus (inputs) or changes (selects). Saves go out one at a
// time, in order, so leaving one field for another never races two edits of the same row.
let saveChain = Promise.resolve();
$('#items').addEventListener('change', e => {
  const el = e.target.closest('[data-field]');
  if (!el || !state.job) return;
  const jobId = state.jobId;
  const itemId = +el.dataset.item;
  const field = el.dataset.field;
  const body = {};
  if (field === 'artists') body.artists = textToArtists(el.value);
  else body[field] = el.value;
  saveChain = saveChain.then(async () => {
    try {
      const updated = await api(`/api/admin/imports/${jobId}/items/${itemId}`, { method: 'PUT', body });
      if (!state.job || state.jobId !== jobId) return;
      state.job.items = state.job.items.map(i => i.id === itemId ? updated : i);
      if (field === 'action') renderJob();
      else $('#jobHint').textContent = 'Saved.';
    } catch (err) { fail(err); }
  });
});

$('#jobFilter').addEventListener('change', () => { state.jobFilter = $('#jobFilter').value; renderJob(); });
$('#jobBack').addEventListener('click', () => { state.jobId = null; state.job = null; loadImports().catch(fail); });
$('#jobCommit').addEventListener('click', async () => {
  const n = state.job.items.filter(i => i.action === 'import').length;
  if (!confirm(`Add ${n} song(s) to the library and start downloading them?`)) return;
  $('#jobCommit').disabled = true;
  await saveChain;
  try {
    const job = await api(`/api/admin/imports/${state.jobId}/commit`, { method: 'POST' });
    toast(`${job.done} song(s) added. Downloads started.`);
    await loadJob(state.jobId);
  } catch (err) { fail(err); $('#jobCommit').disabled = false; }
});

// ---- Library -----------------------------------------------------------------------------------
async function loadLibrary() {
  const q = new URLSearchParams();
  if ($('#libraryQ').value.trim()) q.set('q', $('#libraryQ').value.trim());
  if ($('#libraryMedia').value) q.set('media', $('#libraryMedia').value);
  if ($('#libraryMeta').value) q.set('metadata', $('#libraryMeta').value);
  if ($('#libraryEnabled').value) q.set('enabled', $('#libraryEnabled').value);
  const [songs, providers] = await Promise.all([api('/api/admin/songs?' + q), api('/api/admin/providers')]);
  state.songs = songs;
  state.providers = providers;
  const failed = songs.filter(s => s.mediaStatus === 'failed').length;
  $('#libraryHint').innerHTML = `${songs.length} song(s)`
    + (failed ? ` <button class="btn small danger" data-action="delete-failed" data-count="${failed}">REMOVE ALL FAILED</button>` : '');
  $('#library').innerHTML = songs.length ? `<table class="table"><thead><tr><th></th><th>Song</th><th>Artists</th><th>Provider · Lang</th><th>Status</th><th></th></tr></thead><tbody>${
    songs.map(s => `<tr class="${s.isEnabled ? '' : 'skip'}">
      <td>${s.thumbnailUrl ? `<img class="thumb" loading="lazy" alt="" src="${esc(s.thumbnailUrl)}">` : ''}</td>
      <td><div class="songtitle">${esc(s.titleNative)}</div><div class="sub">${esc([s.titleLatin, s.titleEnglish].filter(Boolean).join(' · '))}</div>
        <div class="meta">${esc(dur(s.durationSeconds))} ${s.loudnessLufs != null ? esc(s.loudnessLufs + ' LUFS') : ''} ${esc(s.genre || '')}</div></td>
      <td>${esc(s.artists.map(a => (a.role === 'featured' ? 'ft. ' : '') + a.nameNative).join(', '))}</td>
      <td>${esc(s.provider || '')}<div class="meta">${esc(s.language || '')}</div></td>
      <td>${tag(label(s.mediaStatus), s.mediaStatus)} ${s.metadataStatus !== 'auto' ? tag(label(s.metadataStatus), s.metadataStatus) : ''}
        ${s.isEnabled ? '' : tag('HIDDEN', 'disabled')}${s.mediaError ? `<div class="err">${esc(s.mediaError)}</div>` : ''}</td>
      <td class="actions"><button class="btn small primary" data-action="edit-song" data-id="${s.id}">EDIT</button>
        ${s.youtubeVideoId ? `<button class="btn small" data-action="redownload" data-id="${s.id}" title="Download again" ${['pending', 'downloading', 'normalizing'].includes(s.mediaStatus) ? 'disabled' : ''}>↻</button>` : ''}
        <button class="btn small danger" data-action="delete-song" data-id="${s.id}" title="Delete" ${['downloading', 'normalizing'].includes(s.mediaStatus) ? 'disabled' : ''}>✕</button></td>
    </tr>`).join('')}</tbody></table>` : '<div class="empty">No songs match.</div>';
}

$('#libraryForm').addEventListener('submit', e => { e.preventDefault(); loadLibrary().catch(fail); });
['#libraryMedia', '#libraryMeta', '#libraryEnabled'].forEach(s => $(s).addEventListener('change', () => loadLibrary().catch(fail)));

function openSong(id) {
  const s = state.songs.find(x => x.id === id);
  if (!s) return;
  state.editSongId = id;
  $('#songRaw').textContent = s.youtubeTitleRaw || '';
  $('#sTitleNative').value = s.titleNative;
  $('#sTitleLatin').value = s.titleLatin || '';
  $('#sTitleEnglish').value = s.titleEnglish || '';
  $('#sLanguage').value = s.language || '';
  $('#sGenre').value = s.genre || '';
  $('#sYear').value = s.releaseYear || '';
  $('#sProvider').innerHTML = '<option value="">(none)</option>' + state.providers.map(p =>
    `<option value="${p.id}" ${p.id === s.providerId ? 'selected' : ''}>${esc(p.name)}</option>`).join('');
  $('#sArtists').value = artistsToText(s.artists);
  $('#sEnabled').checked = s.isEnabled;
  $('#songModal').classList.add('show');
  $('#sTitleNative').focus();
}

$('#songForm').addEventListener('submit', async e => {
  e.preventDefault();
  const body = {
    titleNative: $('#sTitleNative').value,
    titleLatin: $('#sTitleLatin').value || null,
    titleEnglish: $('#sTitleEnglish').value || null,
    language: $('#sLanguage').value || null,
    genre: $('#sGenre').value || null,
    releaseYear: $('#sYear').value ? +$('#sYear').value : null,
    providerId: $('#sProvider').value ? +$('#sProvider').value : null,
    isEnabled: $('#sEnabled').checked,
    artists: textToArtists($('#sArtists').value),
  };
  try {
    await api(`/api/admin/songs/${state.editSongId}`, { method: 'PUT', body });
    $('#songModal').classList.remove('show');
    toast('Saved.');
    await loadLibrary();
  } catch (err) { fail(err); }
});

// ---- Spreadsheet import -------------------------------------------------------------------------
async function sendSheet(file, apply) {
  const r = await fetch('/api/admin/songs/import' + (apply ? '?apply=true' : ''), {
    method: 'POST', body: file, credentials: 'same-origin',
    headers: { 'Content-Type': file.name.toLowerCase().endsWith('.csv') ? 'text/csv' : 'application/octet-stream' },
  });
  if (r.status === 401) { showLogin(); throw new Error('Please log in again.'); }
  const data = await r.json().catch(() => null);
  if (!r.ok) throw new Error((data && (data.detail || data.title)) || r.statusText || 'Upload failed');
  return data;
}

function renderSheet(res) {
  const n = res.changes.length;
  $('#sheetSummary').textContent = res.applied
    ? `Updated ${res.updated} song(s).` + (res.errors.length ? ` ${res.errors.length} row(s) were skipped.` : '')
    : `${res.rows} row(s) read: ${n} to update, ${res.unchanged} unchanged, ${res.errors.length} with problems.`
      + (res.ignoredColumns.length ? ` Ignored columns: ${res.ignoredColumns.join(', ')}.` : '')
      + (n ? ' Nothing is saved until you press APPLY.' : '');
  $('#sheetErrors').innerHTML = res.errors.length
    ? `<div class="errors">${res.errors.map(e => `<div>Row ${e.row}${e.id != null ? ` (id ${e.id})` : ''}: ${esc(e.message)}</div>`).join('')}</div>` : '';
  $('#sheetChanges').innerHTML = !res.applied && n ? `<table class="table"><thead><tr><th>Row</th><th>Song</th><th>Field</th><th>Was</th><th>Becomes</th></tr></thead><tbody>${
    res.changes.map(c => c.fields.map((f, i) => `<tr>${i === 0 ? `<td rowspan="${c.fields.length}">${c.row}</td><td rowspan="${c.fields.length}">${esc(c.title)}<div class="meta">id ${c.id}</div></td>` : ''}
      <td class="field-name">${esc(f.field)}</td><td class="from">${esc(f.from) || '<span class="muted">(empty)</span>'}</td><td class="to">${esc(f.to) || '<span class="muted">(empty)</span>'}</td></tr>`).join('')).join('')
  }</tbody></table>` : '';
  $('#sheetApply').hidden = res.applied || n === 0;
  $('#sheetApply').textContent = `APPLY ${n} CHANGE(S)`;
}

$('#sheetPick').addEventListener('click', () => { $('#sheetFile').value = ''; $('#sheetFile').click(); });
$('#sheetFile').addEventListener('change', async () => {
  const file = $('#sheetFile').files[0];
  if (!file) return;
  state.sheetFile = file;
  try {
    renderSheet(await sendSheet(file, false));
    $('#sheetModal').classList.add('show');
  } catch (err) { fail(err); }
});
$('#sheetApply').addEventListener('click', async () => {
  const b = $('#sheetApply');
  b.disabled = true;
  try {
    const res = await sendSheet(state.sheetFile, true);
    renderSheet(res);
    toast(`Updated ${res.updated} song(s).`);
    await loadLibrary();
  } catch (err) { fail(err); } finally { b.disabled = false; }
});

// ---- Settings ----------------------------------------------------------------------------------
async function loadSettings() {
  const s = await api('/api/admin/settings');
  $('#setPublicUrl').value = s['server.public_url'] || '';
  $('#setWebhook').value = s['home_assistant.webhook_url'] || '';
  $('#setIdle').value = s['home_assistant.idle_seconds'];
  $('#setReserveNext').checked = !!s['guests.can_reserve_next'];
  $('#setAddYoutube').checked = !!s['guests.can_add_youtube'];
  $('#setManageQueue').checked = !!s['guests.can_manage_queue'];
  $('#setApiKey').value = '';
  $('#setApiKeyRemove').checked = false;
  $('#apiKeyState').textContent = s['youtube.api_key_configured'] ? '(a key is saved)' : '(none: view counts come from yt-dlp)';
  $('#setInterval').value = s['popularity.snapshot_interval_hours'];
  $('#setWGrowth').value = s['popularity.weight_growth'];
  $('#setWRising').value = s['popularity.weight_rising'];
  $('#setWLocal').value = s['popularity.weight_local'];
}

$('#settingsForm').addEventListener('submit', async e => {
  e.preventDefault();
  try {
    await api('/api/admin/settings', {
      method: 'PUT', body: {
        'server.public_url': $('#setPublicUrl').value.trim() || null,
        'home_assistant.webhook_url': $('#setWebhook').value.trim() || null,
        'home_assistant.idle_seconds': $('#setIdle').value === '' ? null : +$('#setIdle').value,
        'guests.can_reserve_next': $('#setReserveNext').checked,
        'guests.can_add_youtube': $('#setAddYoutube').checked,
        'guests.can_manage_queue': $('#setManageQueue').checked,
        'popularity.snapshot_interval_hours': $('#setInterval').value === '' ? null : +$('#setInterval').value,
        'popularity.weight_growth': $('#setWGrowth').value === '' ? null : +$('#setWGrowth').value,
        'popularity.weight_rising': $('#setWRising').value === '' ? null : +$('#setWRising').value,
        'popularity.weight_local': $('#setWLocal').value === '' ? null : +$('#setWLocal').value,
        // The key is write-only: send it only when typed, or null to remove it.
        ...($('#setApiKeyRemove').checked ? { 'youtube.api_key': null } : $('#setApiKey').value.trim() ? { 'youtube.api_key': $('#setApiKey').value.trim() } : {}),
      },
    });
    await loadSettings();
    toast('Settings saved. The TV picks them up right away.');
  } catch (err) { fail(err); }
});

$('#passwordForm').addEventListener('submit', async e => {
  e.preventDefault();
  try {
    await api('/api/admin/password', { method: 'POST', body: { current: $('#pwCurrent').value, password: $('#pwNew').value } });
    $('#pwCurrent').value = ''; $('#pwNew').value = '';
    toast('Password changed.');
  } catch (err) { fail(err); }
});

$('#logout').addEventListener('click', async () => {
  try { await api('/api/admin/logout', { method: 'POST' }); } catch { /* ignore */ }
  location.reload();
});

// ---- Shared click actions ----------------------------------------------------------------------
document.addEventListener('click', async e => {
  const b = e.target.closest('[data-action]');
  if (b) {
    const id = b.dataset.id;
    try {
      switch (b.dataset.action) {
        case 'skip': await api('/api/queue/skip', { method: 'POST' }); break;
        case 'remove': await api(`/api/queue/${id}`, { method: 'DELETE' }); break;
        case 'move': await api(`/api/queue/${id}/move`, { method: 'POST', body: { position: +b.dataset.pos } }); break;
        case 'open-job': state.jobFilter = 'all'; $('#jobFilter').value = 'all'; await loadJob(id); break;
        case 'delete-job': await api(`/api/admin/imports/${id}`, { method: 'DELETE' }); await loadImports(); break;
        case 'edit-song': openSong(+id); break;
        case 'redownload': await api(`/api/admin/songs/${id}/redownload`, { method: 'POST' }); toast('Queued for download.'); await loadLibrary(); break;
        case 'show-failed': $('#libraryMedia').value = 'failed'; setView('library'); break;
        case 'delete-song': {
          const s = state.songs.find(x => x.id === +id);
          if (!confirm(`Delete "${s ? s.titleNative : 'this song'}" for good?\n\nIts downloaded video, play history and any queue entries are removed. This can't be undone.`)) break;
          await api(`/api/admin/songs/${id}`, { method: 'DELETE' });
          toast('Song deleted.');
          await loadLibrary();
          break;
        }
        case 'delete-failed': {
          if (!confirm(`Delete all ${b.dataset.count} song(s) whose download failed?\n\nThis can't be undone. They can be imported again later.`)) break;
          const r = await api('/api/admin/songs/delete-failed', { method: 'POST' });
          toast(`${r.deleted} failed song(s) deleted.`);
          if (state.view === 'library') await loadLibrary(); else await loadDashboard();
          break;
        }
      }
    } catch (err) { fail(err); }
  }
  if (e.target.matches('[data-close]') || e.target.classList.contains('modalwrap')) $$('.modalwrap').forEach(m => m.classList.remove('show'));
});

// ---- Live updates ------------------------------------------------------------------------------
const timers = {};
function debounce(key, fn, ms = 300) { clearTimeout(timers[key]); timers[key] = setTimeout(() => fn().catch(() => {}), ms); }
function setConn(ok) { const c = $('#conn'); c.textContent = ok ? '● live' : '○ reconnecting…'; c.className = 'conn ' + (ok ? 'live' : 'down'); }

/** Events arrive as {type, revision, data}. */
const payload = ev => { try { return (JSON.parse(ev.data || '{}') || {}).data || {}; } catch { return {}; } };

function connectEvents() {
  if (state.es) return;
  const es = state.es = new EventSource('/api/admin/events');
  es.addEventListener('hello', () => { setConn(true); if (loaders[state.view]) debounce('view', loaders[state.view]); });
  es.addEventListener('ping', () => setConn(true));
  for (const t of ['queue-added', 'queue-removed', 'queue-reordered', 'current-changed'])
    es.addEventListener(t, () => { if (state.view === 'dashboard') debounce('dash', loadDashboard); });
  es.addEventListener('import-changed', ev => {
    if (state.view !== 'imports') return;
    const d = payload(ev);
    if (!state.jobId) debounce('imports', loadImports);
    // While reviewing, only reload for status changes (our own edits already updated the row).
    else if (d.id === state.jobId && !d.itemId) debounce('job', () => loadJob(state.jobId), 500);
  });
  es.addEventListener('hot-changed', () => { if (state.view === 'dashboard') debounce('dash', loadDashboard, 500); });
  es.addEventListener('library-changed', () => { if (state.view === 'library') debounce('lib', loadLibrary, 1000); });
  es.addEventListener('pipeline-progress', ev => { const p = payload(ev); if (p.songId) onPipelineProgress(p); });
  es.onerror = () => setConn(false);
}

boot().catch(fail);
