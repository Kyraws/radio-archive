const byId = id => document.getElementById(id);
const audio = byId('audio');
const form = byId('filters');
const list = byId('recordings');
const player = byId('player');
const seek = byId('seek');
const volume = byId('volume');
const speed = byId('speed');

let page = 1;
let revision = '';
let refreshTimer;
let request;
let track;
let resumeAt = 0;
let scrubbing = false;
let lastSaved = 0;

const audioPath = (item, download = false) =>
  '/api/' + (download ? 'download/' : 'audio/') + item.id + '/' + item.version;
const progressKey = item => 'radio.position.' + item.version;
const number = new Intl.NumberFormat();
const calendar = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeZone: 'UTC' });

function time(seconds) {
  const whole = Math.max(0, Math.floor(seconds || 0));
  const parts = [Math.floor(whole / 60) % 60, whole % 60];
  if (whole >= 3600) parts.unshift(Math.floor(whole / 3600));
  return parts.map((value, index) => index ? String(value).padStart(2, '0') : value).join(':');
}

function size(bytes) {
  const power = bytes >= 1024 ** 3 ? 3 : bytes >= 1024 ** 2 ? 2 : 1;
  return new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 }).format(
    bytes / 1024 ** power
  ) + ' ' + ['B', 'KB', 'MB', 'GB'][power];
}

function element(tag, value, className) {
  const node = document.createElement(tag);
  node.textContent = value;
  if (className) node.className = className;
  return node;
}

function updateOptions(name, labels, all) {
  const select = form.elements[name];
  const selected = select.value;
  const values = selected && !labels.includes(selected) ? [selected, ...labels] : labels;
  if ([...select.options].slice(1).map(option => option.value).join('\u0000') === values.join('\u0000')) return;
  select.replaceChildren(new Option(all, ''), ...values.map(value => new Option(value, value)));
  select.value = selected;
}

function row(item) {
  const li = element('li', '', 'recording');
  const text = document.createElement('div');
  const date = calendar.format(new Date(item.date + 'T12:00:00Z'));
  const details = [item.station, item.show === item.title ? null : item.show,
    date, time(item.seconds), size(item.bytes), item.format.toUpperCase()].filter(Boolean);
  text.append(element('h2', item.title), element('p', details.join(' · '), 'details'));
  const play = element('button', 'Play');
  play.type = 'button';
  play.dataset.version = item.version;
  play.addEventListener('click', () => selectTrack(item));
  const link = element('a', 'Download', 'list-download');
  link.href = audioPath(item, true);
  link.setAttribute('aria-label', 'Download ' + item.title);
  li.append(text, play, link);
  return li;
}

async function loadLibrary() {
  request?.abort();
  const pending = new AbortController();
  request = pending;
  const params = new URLSearchParams();
  for (const [key, value] of new FormData(form)) if (value) params.set(key, value);
  params.set('page', page);
  try {
    const response = await fetch('/api/library?' + params, { signal: pending.signal, cache: 'no-store' });
    if (!response.ok) throw new Error('Library request failed');
    const body = await response.text();
    if (pending.signal.aborted) return;
    const data = JSON.parse(body);
    byId('library-status').textContent = !data.available ? 'The recording drive is unavailable. Checking again shortly.'
      : data.total ? '' : 'No recordings match these filters.';
    if (body === revision) return;
    const focused = document.activeElement?.dataset.version;
    revision = body;
    page = data.page;
    byId('count').textContent = data.available
      ? number.format(data.total) + (data.total === 1 ? ' recording' : ' recordings') : '';
    updateOptions('station', data.stations, 'All stations');
    updateOptions('show', data.shows, 'All shows');
    list.replaceChildren(...data.items.map(row));
    syncControls();
    if (focused) list.querySelector('[data-version="' + focused + '"]')?.focus({ preventScroll: true });
    byId('pagination').hidden = data.pages < 2;
    byId('page-number').textContent = page + ' / ' + data.pages;
    byId('previous').disabled = page <= 1;
    byId('next').disabled = page >= data.pages;
  } catch (error) {
    if (error.name !== 'AbortError') byId('library-status').textContent = 'Could not refresh the library. Trying again shortly.';
  }
}

function filterChanged() {
  page = 1;
  clearTimeout(refreshTimer);
  refreshTimer = setTimeout(loadLibrary, 160);
}
form.addEventListener('input', filterChanged);
form.addEventListener('submit', event => { event.preventDefault(); filterChanged(); });
byId('previous').addEventListener('click', () => { page--; loadLibrary(); });
byId('next').addEventListener('click', () => { page++; loadLibrary(); });
setInterval(() => { if (!document.hidden) loadLibrary(); }, 30_000);
document.addEventListener('visibilitychange', () => { if (!document.hidden) loadLibrary(); });

function savedPosition(item) {
  try { return Number(localStorage.getItem(progressKey(item))) || 0; }
  catch { return 0; }
}

function savePosition() {
  if (!track || !audio.currentTime || audio.readyState < 1 || audio.error) return;
  try {
    if (audio.ended) localStorage.removeItem(progressKey(track));
    else localStorage.setItem(progressKey(track), Math.floor(audio.currentTime));
  } catch { /* Playback continues when storage is disabled. */ }
}

function message(value) {
  const status = byId('player-status');
  status.textContent = value;
  status.hidden = !value;
}

function play() {
  audio.play().catch(error => {
    if (error.name !== 'AbortError' && !audio.error) message('Could not start playback. Try Play again.');
  });
}

function selectTrack(item) {
  if (track?.version === item.version) {
    togglePlayback();
    return;
  }
  savePosition();
  track = item;
  resumeAt = savedPosition(item);
  audio.src = audioPath(item);
  audio.playbackRate = Number(speed.value);
  byId('track-title').textContent = item.title;
  byId('track-station').textContent = [item.station, item.show].filter(Boolean).join(' · ');
  byId('track-download').href = audioPath(item, true);
  player.hidden = false;
  document.body.classList.add('player-open');
  message('');
  syncControls();
  play();
}

function togglePlayback() {
  if (audio.error) {
    audio.load();
    message('');
  }
  if (audio.paused) play();
  else audio.pause();
}

function syncControls() {
  const playing = !audio.paused && !audio.ended;
  const action = playing ? 'Pause' : 'Play';
  byId('toggle').textContent = action;
  for (const button of list.querySelectorAll('button[data-version]')) {
    const current = track?.version === button.dataset.version;
    const label = current ? action : 'Play';
    button.textContent = label;
    button.setAttribute('aria-label', label + ' ' + button.closest('li').querySelector('h2').textContent);
    button.setAttribute('aria-current', String(current));
  }
  const duration = Number.isFinite(audio.duration) && audio.duration > 0 ? audio.duration : 0;
  const seekable = duration > 0 && !audio.error;
  seek.disabled = !seekable;
  byId('rewind').disabled = !seekable;
  byId('forward').disabled = !seekable;
  if (seekable) seek.max = duration;
  if (!scrubbing) seek.value = audio.currentTime;
  byId('elapsed').textContent = time(audio.currentTime);
  byId('duration').textContent = time(duration || track?.seconds);
}

function jump(seconds) {
  if (!seek.disabled) audio.currentTime = Math.min(audio.duration, Math.max(0, seconds));
}

byId('toggle').addEventListener('click', togglePlayback);
byId('rewind').addEventListener('click', () => jump(audio.currentTime - 15));
byId('forward').addEventListener('click', () => jump(audio.currentTime + 30));
seek.addEventListener('input', () => {
  scrubbing = true;
  const label = time(Number(seek.value));
  byId('elapsed').textContent = label;
  seek.setAttribute('aria-valuetext', label);
});
seek.addEventListener('change', () => { scrubbing = false; jump(Number(seek.value)); });
volume.addEventListener('input', () => { audio.volume = Number(volume.value); });
speed.addEventListener('change', () => { audio.playbackRate = Number(speed.value); });

audio.volume = 0.75;
if (audio.volume !== 0.75) byId('volume-control').hidden = true;
else audio.volume = Number(volume.value);

audio.addEventListener('loadedmetadata', () => {
  syncControls();
  if (resumeAt && audio.duration - resumeAt > 2) jump(resumeAt);
  resumeAt = 0;
});
for (const event of ['play', 'pause', 'ended', 'durationchange', 'emptied', 'seeked']) {
  audio.addEventListener(event, () => {
    syncControls();
    if (['pause', 'ended', 'seeked'].includes(event)) savePosition();
  });
}
audio.addEventListener('timeupdate', () => {
  if (!scrubbing) {
    seek.value = audio.currentTime;
    const label = time(audio.currentTime);
    byId('elapsed').textContent = label;
    seek.setAttribute('aria-valuetext', label);
  }
  if (Date.now() - lastSaved >= 3000) {
    lastSaved = Date.now();
    savePosition();
  }
});
audio.addEventListener('error', () => {
  message(track?.format === 'aac'
    ? 'Could not play this AAC recording. Download it to listen in another player.'
    : 'This recording could not be played. Try again after the library refreshes.');
  syncControls();
});
window.addEventListener('pagehide', savePosition);
new ResizeObserver(() => {
  document.body.style.setProperty('--player-height', player.offsetHeight + 'px');
}).observe(player);
loadLibrary();
