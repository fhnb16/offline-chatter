'use strict';
const $ = id => document.getElementById(id);
const tabs = document.querySelectorAll('.tabs__item');
const memory = new Map();
function readLocal(key) {
  if (memory.has(key)) return memory.get(key);
  try { return localStorage.getItem(key); }
  catch { $('historyWarning').hidden = false; return null; }
}
function saveLocal(key, value) {
  memory.set(key, value);
  try { localStorage.setItem(key, value); memory.delete(key); }
  catch { $('historyWarning').hidden = false; }
}
let owner = readLocal('imageOwner');
if (!owner || !/^[a-f0-9]{32}$/.test(owner)) {
  owner = Array.from(crypto.getRandomValues(new Uint8Array(16)), x => x.toString(16).padStart(2,'0')).join('');
  saveLocal('imageOwner', owner);
}
$('keepRepeatSeed').checked = readLocal('keepRepeatSeed') === 'true';
$('keepRepeatSeed').onchange = e => saveLocal('keepRepeatSeed', String(e.target.checked));
const android = /Android/.test(navigator.userAgent);
let options, state, timer, epoch = 0, installEvent, current, latest, source;
let connecting = false, reconnectDelay = 1500;
let refs = [], maskPainted = false, drawing = false;
let galleryKey = '', jobKey = '', revision = 0;
const urls = new Set();

const darkMode = matchMedia('(prefers-color-scheme: dark)');
function applyAppearance() {
  const dark = $('theme').value === 'dark' || ($('theme').value === 'system' && darkMode.matches);
  document.documentElement.dataset.theme = dark ? 'dark' : 'light';
  document.body.className = 'studio studio--' + $('style').value;
  document.body.classList.toggle('studio--solid', !$('glass').checked);
  document.querySelector('meta[name=theme-color]').content = getComputedStyle(document.body).getPropertyValue('--bg').trim();
  $('recent').style.setProperty('--rows', $('rows').value);
}
for (const id of ['style','theme','rows','glass']) {
  const el = $(id);
  const stored = readLocal(id);
  if (id === 'glass') el.checked = stored !== 'false';
  else if (Array.from(el.options).some(o => o.value === stored)) el.value = stored;
  else if (id === 'style') el.value = android ? 'android' : 'apple';
  el.onchange = () => {
    saveLocal(id, id === 'glass' ? String(el.checked) : el.value);
    applyAppearance();
  };
}
if (darkMode.addEventListener) darkMode.addEventListener('change', applyAppearance);
else darkMode.addListener(applyAppearance);
applyAppearance();
const localHttp = location.protocol === 'http:' && !window.isSecureContext;
$('httpHint').hidden = $('httpLogin').hidden = !localHttp;
if (!localHttp && 'serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => show('{{ImgWeb_Offline}}'));
window.addEventListener('beforeinstallprompt', e => { e.preventDefault(); installEvent = e; });
$('install').onclick = () => {
  if (installEvent) { installEvent.prompt(); installEvent = null; }
  else $('installHint').hidden = !$('installHint').hidden;
};
if (localHttp || matchMedia('(display-mode: standalone)').matches || navigator.standalone) $('install').hidden = true;

function show(message) {
  $('error').textContent = message || '';
  $('error').hidden = !message;
}
function page(name) {
  for (const tab of tabs) {
    const active = name === tab.dataset.page;
    tab.setAttribute('aria-pressed', active);
    $(tab.dataset.page).classList.toggle('page--current', active);
  }
  window.scrollTo(0, 0);
  if (name === 'gallery' && !previousImages.length) loadGallery(false);
}
for (const tab of tabs) tab.onclick = () => page(tab.dataset.page);

function disconnect() {
  clearTimeout(timer);
  epoch++;
  revision++;
  lost = false;
  $('workspace').hidden = $('logout').hidden = true;
  $('login').hidden = false;
  if ($('viewer').open) $('viewer').close();
  $('editor').reset();
  $('upscale').reset();
  resetUpscale();
  $('history').open = false;
  for (const id of ['jobs','grid','strip','recent','historyList']) $(id).replaceChildren();
  for (const id of ['result','full','photo','download']) $(id).removeAttribute(id === 'download' ? 'href' : 'src');
  for (const url of urls) URL.revokeObjectURL(url);
  urls.clear();
  sourceVersion++;
  source = latest = current = state = null;
  $('result').hidden = true;
  $('empty').hidden = false;
  $('caption').textContent = $('status').textContent = $('queueProgress').textContent = '';
  $('feedback').hidden = true;
  $('progress').hidden = true;
  $('count').textContent = '';
  $('mask').width = $('mask').height = 1;
  thumbs.disconnect();
  jobImages.disconnect();
  galleryKey = jobKey = '';
  $('recent').hidden = true;
  previousImages = []; cursor = null; galleryVersion++;
  refs = [];
  $('canvasArea').hidden = true;
  show();
}
async function changeSession(login) {
  const button = login ? $('login').querySelector('button') : $('logout');
  if (button.disabled) return;
  button.disabled = true;
  const headers = { 'X-Image-Web': '1' };
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 15000);
  try {
    if (login) {
      headers.Authorization = 'Bearer ' + btoa(String.fromCharCode(...new TextEncoder().encode($('password').value)));
      headers['X-Image-Remember'] = $('rememberSession').checked ? '1' : '0';
      $('password').value = '';
    }
    const response = await fetch(login ? '/api/session' : '/api/logout', {
      method:'POST', headers, credentials:'same-origin', cache:'no-store', redirect:'error', signal:controller.signal
    });
    if (login && response.status === 401) { show('{{ImgWeb_Incorrect}}'); return; }
    if (response.status !== 204) throw new Error('{{ImgWeb_SessionError}}');
    if (login) await connect(true);
    else disconnect();
  } catch (e) { failure(e); }
  finally { clearTimeout(timeout); button.disabled = false; }
}
$('logout').onclick = () => changeSession(false);
async function api(path, body, binary = false, controller = new AbortController()) {
  const session = epoch;
  const headers = { 'X-Image-Web': '1' };
  if (body) headers['Content-Type'] = body === owner ? 'text/plain' : 'application/json';
  const timeout = setTimeout(() => controller.abort(), body ? 55000 : 20000);
  try {
    const response = await fetch('/api/' + path, { method: body ? 'POST' : 'GET', body, headers,
      credentials: 'same-origin', cache: 'no-store', redirect: 'error', signal: controller.signal });
    if (session !== epoch) return;
    if (response.status === 401) {
      disconnect();
      return;
    }
    if (response.status === 429 && !response.headers.get('Content-Type')) throw new Error('{{ImgWeb_Busy}}');
    if (!response.ok) {
      const data = await response.json().catch(() => ({}));
      const error = new Error(typeof data.error === 'string' ? data.error : '{{ImgWeb_Inputs}}');
      error.status = response.status;
      throw error;
    }
    if (response.status === 204) return;
    const value = binary ? await response.blob() : await response.json();
    if (session === epoch) return value;
  } finally { clearTimeout(timeout); }
}
function failure(e) { show(e instanceof TypeError || e.name === 'AbortError' ? '{{ImgWeb_Offline}}' : e.message); }
function choices(id, list, empty = '{{Img_Preview_auto}}') {
  $(id).replaceChildren(...list.map(v => Array.isArray(v) ? new Option(v[1], v[0]) : new Option(v || empty, v)));
}
function model() { return options.models.find(m => m.Id === $('model').value); }
function modes() {
  const m = model();
  if (!m) return;
  const values = [[0, '{{Enum_ImageMode_TextToImage}}']];
  if (m.SupportsRefImages) values.push([1, '{{Enum_ImageMode_Edit}}']);
  if (m.SupportsImg2Img) values.push([2, '{{Enum_ImageMode_ImageToImage}}']);
  choices('mode', values);
  $('Transparent').parentElement.hidden = !m.SupportsAlpha;
  $('final').hidden = !m.NativeEditSide;
  $('Width').step = $('Height').step = 1;
}
function changeMode() {
  const mode = +$('mode').value;
  $('refsRow').hidden = !mode || !model()?.SupportsRefImages;
  $('strip').hidden = $('refsRow').hidden || !refs.length;
  $('tags').hidden = $('strip').hidden || !model()?.SupportsPromptImages;
  $('source').hidden = mode !== 2;
  $('source').querySelectorAll('input,select').forEach(el => { el.disabled = mode !== 2; });
  updateSize();
}
function apply(p, preset = false) {
  if (!p) return;
  modes();
  for (const id of ['Width','Height','Steps','Cfg','FlowShift','Sampler','Scheduler','Sigmas','CacheMode','ClipSkip','BatchCount','Strength','LongSide']) {
    $(id).value = p[id] ?? '';
  }
  $('lock').checked = options.KeepAspect;
  $('Seed').value = p.Seed == null || p.Seed === -1 ? '' : p.Seed;
  for (const id of ['Transparent','MaskInvert','InitCanny']) $(id).checked = !!p[id];
  $('InitFit').selectedIndex = p.InitFit;
  $('mode').value = p.Mode;
  if (!$('mode').value) $('mode').value = '0';
  ratio = dimensions();
  locked = p.Height/p.Width;
  const match = model().aspects.find(a => a.width === p.Width && a.height === p.Height);
  aspectOptions(p.LongSide ? 'long' : p.SizeFromRef && p.Mode ? 'source' : match ? match.w+':'+match.h : 'custom');
  if (!preset) {
    $('Prompt').value = p.Prompt;
    $('NegativePrompt').value = p.NegativePrompt;
  }
  $('lora').value = p.Loras?.[0]?.Path || '';
  $('multiplier').value = p.Loras?.[0]?.Multiplier ?? 1;
  $('force').checked = false;
  renderRefs();
}
$('model').onchange = $('defaults').onclick = () => apply(model()?.defaults, true);
let ratio = [1,1], locked = 1;
const dimensions = () => [+$('Width').value, +$('Height').value];
function inputImage() {
  return $('mode').value === '2' ? source : $('mode').value === '1' ? refs[0] : null;
}
function aspectOptions(selected) {
  const values = model().aspects.map(a => [a.w+':'+a.h, a.w+':'+a.h]);
  if ($('mode').value !== '0') values.unshift(['source', '{{Img_SizeFromRef}}']);
  values.push(['custom','{{Img_SizeCustom}}'], ['long','{{Img_SizeLongSide}}']);
  choices('aspect', values);
  $('aspect').value = values.some(([key]) => key === selected) ? selected : 'custom';
}
// ImageInputPolicy.Align uses .NET midpoint-to-even rounding.
function align(value) {
  const step = model().RoundTo;
  const n = value/step;
  const rounded = n % 1 === 0.5 ? Math.round(n/2)*2 : Math.round(n);
  return Math.max(step, rounded*step);
}
function setSize(w,h) {
  $('Width').value = w;
  $('Height').value = h;
  locked = h/w;
}
function updateSize() {
  if (!model()) return;
  const mode = $('aspect').value;
  const img = inputImage();
  const custom = mode === 'custom';
  const long = mode === 'long';
  $('customSize').hidden = !custom;
  $('Width').disabled = $('Height').disabled = !custom;
  $('longSize').hidden = !long;
  $('LongSide').disabled = !long;
  $('LongSide').required = long;
  $('swap').hidden = mode === 'source' || (long && !!img);
  if (mode === 'source' && img) {
    const {Width,Height} = model().defaults;
    const area = Math.round(Math.sqrt(Width*Height))**2;
    const w = Math.sqrt(area*img.width/img.height);
    ratio = [img.width,img.height];
    setSize(align(w),align(area/w));
  } else if (long) {
    if (img) ratio = [img.width,img.height];
    const [x,y] = ratio;
    const value = +$('LongSide').value;
    for (const button of $('sizes').children) button.setAttribute('aria-pressed',+button.textContent === value);
    if (!$('LongSide').validity.valid) { $('size').value = '256 – 4096'; return; }
    const a = align(value);
    const b = align(a * Math.min(x,y)/Math.max(x,y));
    setSize(x >= y ? a : b, x >= y ? b : a);
  } else if (!custom && mode !== 'source') {
    const preset = model().aspects.find(a => a.w+':'+a.h === mode);
    ratio = [preset.w,preset.h];
    setSize(preset.width,preset.height);
  }
  const [w,h] = dimensions().map(n => Math.floor(n/model().SizeMultiple)*model().SizeMultiple);
  $('size').value = mode === 'source' && !img ? '—' : w+' × '+h;
  const scale = +$('autoScale').value;
  $('autoSize').textContent = $('size').value === '—' ? '' : w+' × '+h+' → '+(w*scale)+' × '+(h*scale);
}
$('final').onclick = () => {
  const [x,y] = dimensions();
  if (!model()?.NativeEditSide || !x || !y) return;
  const factor = options.esrgan && $('autoUpscale').checked ? +$('autoScale').value : 1;
  const area = (model().NativeEditSide / factor) ** 2;
  const width = Math.sqrt(area*x/y);
  setSize(align(width),align(area/width));
  $('aspect').value = 'custom';
  $('aspect').onchange();
  $('fit').checked = true;
  $('force').checked = false;
  const last = state?.jobs.slice().reverse().find(j => j.Finished && j.state === '{{Enum_ImageJobState_Completed}}' &&
    j.Prompt === $('Prompt').value.trim() && j.DisplayName === model().DisplayName);
  if (last && !$('Seed').value) $('Seed').value = last.seed;
  $('send').click();
};
$('mode').onchange = () => {
  const prev = $('aspect').value;
  aspectOptions(prev === 'long' || $('mode').value === '0' ? prev : 'source');
  changeMode();
};
$('aspect').onchange = () => {
  if ($('aspect').value === 'long') $('LongSide').value = Math.max(256,Math.min(4096,Math.max(...dimensions())));
  if ($('aspect').value === 'custom') ratio = dimensions();
  updateSize();
};
$('LongSide').oninput = updateSize;
$('lock').onchange = () => { locked = +$('Height').value / +$('Width').value; };
$('Width').oninput = $('Height').oninput = e => {
  const n = +e.target.value;
  if (n >= 64 && n <= 4096) {
    if ($('lock').checked) {
      if (e.target.id === 'Width') $('Height').value = align(n * locked);
      else $('Width').value = align(n / locked);
    }
    ratio = dimensions();
  }
  updateSize();
};
$('swap').onclick = () => {
  ratio.reverse();
  if ($('aspect').value === 'custom') setSize(...dimensions().reverse());
  else if ($('aspect').value !== 'long') $('aspect').value = ratio.join(':');
  updateSize();
};
function setLongSideOptions(values) {
  $('sizes').replaceChildren(...values.map(n => {
    const button = node('button','strip__size',String(n));
    button.type = 'button';
    button.onclick = () => { $('LongSide').value = n; updateSize(); };
    return button;
  }));
}
async function connect(signedIn = false) {
  if (connecting) return;
  connecting = true;
  clearTimeout(timer);
  show();
  try {
    const data = await api('options');
    if (!data) {
      if (signedIn) show('{{ImgWeb_Cookies}}');
      return;
    }
    reconnectDelay = 1500;
    options = data;
    setUpscaler(data.esrgan);
    selectWorkspace(!!data.esrgan && (!data.models.length || !data.engine));
    setLongSideOptions(data.LongSidePresets);
    choices('model', data.models.map(m => [m.Id, m.DisplayName]));
    if (data.models.some(m => m.Id === data.ActiveModelId)) $('model').value = data.ActiveModelId;
    choices('Sampler', data.Samplers);
    choices('Scheduler', data.Schedulers);
    choices('CacheMode', data.caches, '{{Img_CacheOff}}');
    choices('lora', data.loras, '{{Img_LoraNone}}');
    $('previewMode').value = readLocal('previewMode') || data.PreviewMode;
    if (!$('previewMode').value) $('previewMode').value = data.PreviewMode;
    $('interval').value = readLocal('interval') || data.PreviewInterval;
    if (!$('interval').validity.valid) $('interval').value = data.PreviewInterval;
    for (const id of ['previewMode','interval']) $(id).onchange = () => {
      if (!$(id).validity.valid) $(id).value = data.PreviewInterval;
      $('interval').disabled = $('previewMode').value === 'none';
      saveLocal(id, $(id).value);
    };
    $('interval').disabled = $('previewMode').value === 'none';
    $('tile').value = data.VaeTileSize;
    $('limit').checked = data.LimitInputSize;
    $('tiling').checked = data.AutoVaeTiling;
    apply(model()?.defaults, true);
    $('login').hidden = true;
    $('workspace').hidden = false;
    $('logout').hidden = !data.privateAccess;
    $('session').hidden = !data.privateAccess && $('install').hidden && !localHttp;
    renderHistory();
    $('send').disabled = $('retry').disabled = !model() || !data.engine;
    if (!data.esrgan && (!model() || !data.engine)) show(!data.engine ? '{{Img_NoEngine}}' : '{{Img_NoModel}}');
    page('create');
    poll();
  } catch (e) {
    // Network failures are not sign-outs. Retry only the initial read, never a submission.
    $('login').hidden = true;
    failure(e);
    timer = setTimeout(() => connect(), reconnectDelay);
    reconnectDelay = Math.min(15000, reconnectDelay * 2);
  } finally { connecting = false; }
}
$('login').onsubmit = e => { e.preventDefault(); changeSession(true); };
function clearBlob(img) {
  if (urls.delete(img.src)) URL.revokeObjectURL(img.src);
  img.removeAttribute('src');
}
function setBlob(img, blob) {
  clearBlob(img);
  img.src = URL.createObjectURL(blob);
  urls.add(img.src);
}
function node(tag, name, text) {
  const el = document.createElement(tag);
  el.className = name;
  el.textContent = text || '';
  return el;
}
$('saveHistory').checked = readLocal('saveHistory') !== 'false';
$('saveHistory').onchange = () => saveLocal('saveHistory', String($('saveHistory').checked));
function entries() {
  try {
    const data = JSON.parse(readLocal('promptHistory') || '[]');
    return data.filter(p => typeof p?.Prompt === 'string' && typeof p.NegativePrompt === 'string').slice(0,40);
  } catch { return []; }
}
function saveEntries(list) {
  saveLocal('promptHistory', JSON.stringify(list));
  renderHistory();
}
function remember({Prompt, NegativePrompt}) {
  if (!$('saveHistory').checked || !Prompt) return;
  const rest = entries().filter(p => p.Prompt !== Prompt || p.NegativePrompt !== NegativePrompt);
  saveEntries([{Prompt, NegativePrompt}, ...rest.slice(0,39)]);
}
function renderHistory() {
  const list = entries();
  $('historyCount').textContent = list.length || '';
  $('clearHistory').disabled = !list.length;
  const rows = list.map(p => {
    const row = node('div','history__row');
    const use = node('button','history__use');
    use.type = 'button';
    use.append(node('span','',p.Prompt));
    if (p.NegativePrompt) use.append(node('small','',p.NegativePrompt));
    use.onclick = () => {
      $('Prompt').value = p.Prompt;
      $('NegativePrompt').value = p.NegativePrompt;
      $('history').open = false;
      $('Prompt').scrollIntoView({block:'center'});
    };
    const remove = node('button','history__remove','{{Common_Remove}}');
    remove.type = 'button';
    remove.onclick = () => saveEntries(entries().filter(x => x.Prompt !== p.Prompt || x.NegativePrompt !== p.NegativePrompt));
    row.append(use, remove);
    return row;
  });
  $('historyList').replaceChildren(...(rows.length ? rows : [node('p','','{{Img_PromptHistoryEmpty}}')]));
}
$('clearHistory').onclick = () => saveEntries([]);
window.addEventListener('storage', e => {
  if (e.key === 'promptHistory' && !$('workspace').hidden) renderHistory();
});
const jobIcons = {
  image:'M4 4h16v16H4z M4 17l5-5 4 4 3-3 4 4 M15 9h.1',
  again:'M4 10a8 8 0 1 1 1 7 M4 4v6h6',
  cancel:'M6 6l12 12M18 6L6 18',
  stop:'M6 6h12v12H6z',
  done:'M4 12l5 5L20 6',
  error:'M12 3a9 9 0 1 0 .01 0M12 8v5m0 3v.1',
  more:'M7 10l5 5 5-5'
};
function jobIcon(name) {
  const icon = document.createElementNS('http://www.w3.org/2000/svg','svg');
  icon.setAttribute('viewBox','0 0 24 24');
  icon.setAttribute('aria-hidden','true');
  const path = document.createElementNS(icon.namespaceURI,'path');
  path.setAttribute('d', jobIcons[name]);
  icon.append(path);
  return icon;
}
// Only request small thumbnails while a row is visible. Inputs require the submitting browser's identifier.
const jobImages = new IntersectionObserver(entries => {
  for (const {target, isIntersecting} of entries) if (isIntersecting) {
    jobImages.unobserve(target);
    api(target.dataset.url, target.dataset.url.startsWith('job-thumb/') ? owner : null, true)
      .then(blob => { if (blob && target.isConnected) setBlob(target, blob); })
      .catch(() => { target.hidden = true; });
  }
});
function jobThumb(url) {
  const img = new Image();
  img.className = 'job__thumb';
  img.alt = '';
  img.dataset.url = url;
  jobImages.observe(img);
  return img;
}
function jobRow(job, expanded) {
  const row = node('article','job');
  row.dataset.id = job.Id;
  row.classList.toggle('job--active',!!job.active);
  const title = job.Prompt || '{{ImgWeb_JobTitle}}';
  const cover = node('button','job__cover');
  cover.setAttribute('aria-label',job.output?.Caption || title);
  cover.append(jobIcon('image'));
  const input = i => jobThumb('job-thumb/'+job.Id+'/'+i);
  if (job.output) cover.append(jobThumb('thumb/'+job.output.id));
  else if (job.attachments) {
    cover.append(input(0));
    if (job.attachments > 1) cover.append(node('span','job__number','+'+(job.attachments-1)));
  }
  const main = node('button','job__body');
  const prompt = node('span','job__prompt',title);
  const status = node('span','job__state');
  if (job.kind === 'Completed') status.append(jobIcon('done'));
  if (job.kind === 'Failed') {
    status.classList.add('job__state--failed');
    status.append(jobIcon('error'));
  }
  const size = job.Width && job.Height ? job.Width+' × '+job.Height : '';
  const label = job.kind === 'Waiting' && size ? size + (job.upscale ? ' · '+job.upscale+'×' : '') : job.state;
  status.append(node('span','',label + (job.mine ? '' : ' · '+job.origin)));
  if (job.active) status.append(node('span','job__percent'));
  status.append(jobIcon('more'));
  main.append(prompt,status);
  if (job.active) {
    const bar = node('progress','job__progress');
    bar.setAttribute('aria-label', job.state);
    bar.max = 100;
    main.append(bar);
  }
  row.append(cover,main);
  if (job.mine) {
    const action = node('button','job__button');
    const text = job.Finished ? '{{Common_Retry}}' : job.active ? '{{Img_StopActive}}' : '{{Common_Cancel}}';
    action.title = text;
    action.setAttribute('aria-label',text);
    action.append(jobIcon(job.Finished ? 'again' : job.active ? 'stop' : 'cancel'));
    action.onclick = async () => {
      action.disabled = true;
      show();
      const repeat = $('keepRepeatSeed').checked ? 'repeat-same/' : 'repeat/';
      try { await api((job.Finished ? repeat : 'cancel/') + job.Id, owner); poll(); }
      catch (e) { failure(e); }
      finally { action.disabled = false; }
    };
    row.append(action);
  }
  const details = node('div','job__details');
  if (job.error) details.append(node('p','job__error',job.error));
  if (job.attachments) {
    const strip = node('div','job__inputs');
    for (let i=0; i<job.attachments; i++) strip.append(input(i));
    details.append(strip);
  }
  const meta = [job.DisplayName,job.kind === 'Waiting' ? '' : size];
  if (job.seed && job.seed !== '-1') meta.push('{{Img_Seed}}'+' '+job.seed);
  if (job.MaxAttempts > 1 && job.Attempt) meta.push('{{ImgWeb_Attempt}}'+' '+job.Attempt+'/'+job.MaxAttempts);
  details.append(node('p','job__meta',meta.filter(Boolean).join(' · ')));
  row.append(details);
  function toggle(open) {
    details.hidden = !open;
    main.setAttribute('aria-expanded',String(open));
  }
  toggle(expanded);
  main.onclick = () => toggle(details.hidden);
  cover.onclick = () => {
    if (job.output) view(job.output);
    else if (job.active && latest?.jobId === job.Id) view(latest.item, latest.blob);
    else toggle(details.hidden);
  };
  return row;
}
function renderJobs(jobs) {
  const key = JSON.stringify(jobs);
  if (key === jobKey) return;
  jobKey = key;
  const pending = jobs.filter(j => !j.Finished);
  $('count').textContent = pending.length || '';
  const old = new Map(Array.from($('jobs').querySelectorAll('.job'), row => [row.dataset.id,row]));
  const groups = [];
  function group(title, list) {
    if (!list.length) return;
    const section = node('section','queue__group');
    if (title) section.append(node('h2','queue__title',title));
    const rows = node('div','queue__rows');
    for (const job of list) {
      const row = old.get(job.Id);
      const signature = JSON.stringify(job);
      if (row && row.jobSignature === signature) {
        rows.append(row);
        old.delete(job.Id);
      } else {
        const next = jobRow(job, row?.querySelector('.job__body').getAttribute('aria-expanded') === 'true');
        next.jobSignature = signature;
        rows.append(next);
      }
    }
    section.append(rows);
    groups.push(section);
  }
  group('',pending.filter(j=>j.active));
  group('{{ImgWeb_UpNext}}',pending.filter(j=>!j.active));
  group('{{ImgWeb_RecentJobs}}',jobs.filter(j=>j.Finished).reverse());
  for (const row of old.values()) for (const img of row.querySelectorAll('.job__thumb')) {
    jobImages.unobserve(img);
    clearBlob(img);
  }
  $('jobs').replaceChildren(...(groups.length ? groups : [node('p','queue__empty','{{ImgWeb_Empty}}')]));
}
function updateActiveJob(data) {
  const row = $('jobs').querySelector('.job--active');
  if (!row) return;
  const bar = row.querySelector('progress');
  if (data.progress > 0) bar.value = data.progress;
  else bar.removeAttribute('value');
  row.querySelector('.job__percent').textContent = data.progress > 0 ? Math.round(data.progress)+'%' : '';
  const cover = row.querySelector('.job__cover');
  if (data.preview && latest?.jobId === row.dataset.id) {
    const img = cover.querySelector('.job__live') || node('img','job__live');
    img.alt = '';
    img.src = $('result').src;
    if (!img.isConnected) cover.append(img);
  } else cover.querySelector('.job__live')?.remove();
}
const thumbs = new IntersectionObserver(entries => {
  for (const {target, isIntersecting} of entries) if (isIntersecting) {
    thumbs.unobserve(target);
    api('thumb/' + target.dataset.id, null, true).then(blob => {
      if (blob && target.isConnected) setBlob(target, blob);
    }).catch(failure);
  }
});
let previousImages = [], cursor, galleryVersion = 0;
async function loadGallery(more) {
  const version = ++galleryVersion;
  $('earlier').disabled = true;
  try {
    const data = await api('gallery' + (more && cursor ? '/' + cursor : ''));
    if (!data || version !== galleryVersion) return;
    if (!more) previousImages = [];
    previousImages.push(...data.items);
    cursor = data.next;
    $('earlier').hidden = !cursor;
    renderGallery(previousImages);
  } catch (e) {
    if (more && e.status === 404 && version === galleryVersion) return loadGallery(false);
    failure(e);
  }
  finally { if (version === galleryVersion) $('earlier').disabled = false; }
}
$('earlier').onclick = () => loadGallery(true);
function renderGallery(images) {
  const key = JSON.stringify(images);
  if (key === galleryKey) return;
  galleryKey = key;
  renderTiles($('grid'), images);
}
function renderTiles(container, images) {
  const existing = new Map(Array.from(container.querySelectorAll('img'), img => [img.dataset.id,img]));
  const items = images.map(item => {
    const old = existing.get(item.id);
    if (old) { existing.delete(item.id); return old.parentElement; }
    const button = node('button','gallery__tile');
    const img = new Image();
    img.alt = item.Caption;
    img.dataset.id = item.id;
    thumbs.observe(img);
    button.append(img);
    button.onclick = () => view(item, latest?.item.id === item.id ? latest.blob : null);
    return button;
  });
  for (const img of existing.values()) {
    thumbs.unobserve(img);
    if (urls.delete(img.src)) URL.revokeObjectURL(img.src);
  }
  container.replaceChildren(...(items.length ? items : [node('p','','{{Img_NoResults}}')]));
}
const viewer = $('viewer');
const canCopyPng = !!(navigator.clipboard?.write && window.ClipboardItem &&
  (!ClipboardItem.supports || ClipboardItem.supports('image/png')));
if (!canCopyPng) {
  $('copyImage').textContent = $('copyImage').title = '{{ImgWeb_CopyHelp}}';
}
function viewerImages() {
  const list = [...(state?.gallery || []), ...previousImages];
  return Array.from(new Map(list.map(item => [item.id,item])).values());
}
function updateViewerNav() {
  const id = current?.item.id;
  $('viewerNav').hidden = !id;
  if (!id) return;
  const items = viewerImages();
  const index = items.findIndex(item => item.id === id);
  $('previousImage').disabled = index <= 0;
  $('nextImage').disabled = index < 0 || (index + 1 >= items.length && previousImages.length > 0 && !cursor);
}
async function moveViewer(delta) {
  const request = current;
  if (!request?.item.id || !viewer.open) return;
  function adjacent() {
    const items = viewerImages();
    const index = items.findIndex(item => item.id === request.item.id);
    return index >= 0 ? items[index + delta] : null;
  }
  let item = adjacent();
  if (!item && delta > 0 && (!previousImages.length || cursor)) {
    $('nextImage').disabled = true;
    if (!previousImages.length) await loadGallery(false);
    if (request !== current || !viewer.open) return;
    if (!adjacent() && cursor) await loadGallery(true);
    if (request !== current || !viewer.open) return;
    item = adjacent();
    updateViewerNav();
  }
  if (item) view(item, latest?.item.id === item.id ? latest.blob : null);
}
$('previousImage').onclick = () => moveViewer(-1);
$('nextImage').onclick = () => moveViewer(1);
// Chromium moves focus to the document when the last navigation button becomes disabled.
document.addEventListener('keydown', e => {
  if (!viewer.open || e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || !current?.item.id) return;
  if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
    e.preventDefault();
    $(e.key === 'ArrowLeft' ? 'previousImage' : 'nextImage').click();
  }
});
let swipeStart;
$('full').addEventListener('touchstart', e => {
  swipeStart = e.touches.length === 1 ? e.touches[0] : null;
}, {passive:true});
$('full').addEventListener('touchend', e => {
  if (!swipeStart || !current?.item.id || window.visualViewport?.scale > 1) return;
  const x = e.changedTouches[0].clientX - swipeStart.clientX;
  const y = e.changedTouches[0].clientY - swipeStart.clientY;
  swipeStart = null;
  if (Math.abs(x) > Math.max(56,Math.abs(y)*2)) $(x > 0 ? 'previousImage' : 'nextImage').click();
}, {passive:true});
function clearViewer() {
  current?.controller.abort();
  current = null;
  clearBlob($('full'));
  $('full').hidden = $('imageActions').hidden = $('reloadImage').hidden = true;
  $('download').removeAttribute('href');
  $('viewerStatus').textContent = '';
}
viewer.onclose = () => { if (!viewer.open) clearViewer(); };
$('close').onclick = () => viewer.close();
async function view(item, cached) {
  if (!item) return;
  clearViewer();
  const request = current = { item, controller: new AbortController() };
  updateViewerNav();
  $('caption').textContent = item.Caption;
  $('viewerStatus').textContent = '{{ImgWeb_ImageLoading}}';
  if (!viewer.open) viewer.showModal();
  viewer.scrollTop = 0;
  try {
    const blob = cached || await api('image/' + item.id, null, true, request.controller);
    if (!viewer.open || current !== request) return;
    if (!blob?.size) throw new Error();
    setBlob($('full'), blob);
    await $('full').decode();
    if (!viewer.open || current !== request) return;
    request.blob = blob;
    $('download').href = $('full').src;
    $('download').download = item.Caption + '.png';
    $('reuse').hidden = !item.id || !model();
    $('asSource').hidden = !model()?.SupportsImg2Img;
    $('copyImage').disabled = false;
    $('viewerStatus').textContent = '';
    $('full').hidden = $('imageActions').hidden = false;
  } catch (e) {
    if (!viewer.open || current !== request) return;
    $('viewerStatus').textContent = e.status === 404 ? '{{ImgWeb_Gone}}' : '{{ImgWeb_ImageFailed}}';
    $('reloadImage').hidden = !item.id;
  }
}
$('reloadImage').onclick = () => view(current.item);
$('result').onclick = () => { if (latest) view(latest.item, latest.blob); };
$('result').onkeydown = e => {
  if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); $('result').click(); }
};

// Copying a DOM selection can put the alt text on the clipboard instead of PNG data.
$('copyImage').onclick = async () => {
  const selected = current;
  if (!selected?.blob) return;
  if (!canCopyPng) {
    $('viewerStatus').textContent = '{{ImgWeb_CopyManual}}';
    return;
  }
  $('copyImage').disabled = true;
  try {
    // Keep Safari's user activation by writing the already loaded PNG in the click handler.
    const item = new ClipboardItem({'image/png': selected.blob});
    await navigator.clipboard.write([item]);
    if (selected === current) $('viewerStatus').textContent = '{{Preview_Copied}}';
  } catch {
    if (selected === current) $('viewerStatus').textContent = '{{ImgWeb_CopyManual}}';
  } finally {
    if (selected === current) $('copyImage').disabled = false;
  }
};
$('reuse').onclick = async () => {
  $('viewer').close();
  try {
    const p = await api('params/' + current.item.id);
    if (!p) return;
    const m = options.models.find(m => m.DisplayName === p.ModelName);
    if (m) $('model').value = m.Id;
    if (!$('keepRepeatSeed').checked) p.Seed = null;
    apply(p);
    selectWorkspace(false);
    page('create');
  } catch (e) { failure(e); }
};
let lost = false;
async function poll() {
  clearTimeout(timer);
  if ($('workspace').hidden) return;
  const seq = ++revision;
  try {
    const data = await api('state',owner);
    if (!data || seq !== revision) return;
    if (lost) { show(); lost = false; }
    const old = state?.gallery || [];
    state = data;
    if (typeof data.esrgan === 'boolean' && options.esrgan !== data.esrgan) setUpscaler(data.esrgan);
    renderJobs(data.jobs);
    if (JSON.stringify(old) !== JSON.stringify(data.gallery)) {
      $('recent').hidden = !data.gallery.length;
      renderTiles($('recent'), data.gallery);
      if (old[0]?.id !== data.gallery[0]?.id) $('recent').scrollTop = 0;
    }
    if (previousImages.length && old[0]?.id !== data.gallery[0]?.id) {
      const known = new Set(previousImages.map(i => i.id));
      previousImages.unshift(...data.gallery.filter(i => !known.has(i.id)));
      renderGallery(previousImages);
    }
    if (viewer.open && current?.item.id) {
      const id = current.item.id;
      if (!previousImages.length && old.some(item => item.id === id) &&
          !data.gallery.some(item => item.id === id) && !$('earlier').disabled) {
        loadGallery(false).then(updateViewerNav);
      }
      updateViewerNav();
    }
    const active = data.jobs.find(j => j.active);
    $('progress').hidden = !active;
    $('progress').value = data.progress;
    $('status').textContent = active ? (data.ProgressText || data.Status || active.state) : (data.jobs.at(-1)?.error || data.jobs.at(-1)?.state || '');
    $('queueProgress').textContent = data.paused ? '{{Img_Paused}}' : '';
    updateActiveJob(data);
    $('stageTitle').textContent = data.preview ? '{{Img_PreviewMode}}' : '{{ImgWeb_Output}}';
    const first = data.gallery[0];
    if (!data.preview && !first) {
      latest = null;
      clearBlob($('result'));
      $('result').hidden = true;
      $('empty').hidden = false;
    } else if (data.preview || first.id !== latest?.item.id) {
      const blob = await api(data.preview ? 'preview' : 'image/' + first.id, null, true);
      // The engine can finish between the state request and the live frame request.
      if (seq !== revision || !blob) return;
      const frame = new Image();
      setBlob(frame, blob);
      try {
        await frame.decode();
        if (seq !== revision) return;
        clearBlob($('result'));
        $('result').src = frame.src;
        latest = {item: data.preview ? {Caption: '{{Img_PreviewMode}}'} : first, blob, jobId:data.preview ? active?.Id : null};
        updateActiveJob(data);
        $('result').hidden = false;
        $('empty').hidden = true;
      } finally {
        if (frame.src !== $('result').src) clearBlob(frame);
      }
    }
  } catch (e) { if (seq === revision) { lost = true; failure(e); } }
  finally {
    if (seq === revision && !$('workspace').hidden) timer = setTimeout(poll, document.hidden ? 15000 : state?.jobs.some(j => !j.Finished) ? 1600 : 5000);
  }
}
function resume() {
  if (document.hidden || connecting) return;
  if (!$('workspace').hidden) poll();
  else if ($('login').hidden) connect();
}
document.addEventListener('visibilitychange', resume);
window.addEventListener('online', resume);
window.addEventListener('pageshow', event => { if (event.persisted) resume(); });
async function picture(file) {
  const img = new Image();
  const url = URL.createObjectURL(file);
  try {
    img.src = url;
    await img.decode();
    const canvas = node('canvas','');
    canvas.width = img.naturalWidth;
    canvas.height = img.naturalHeight;
    if (canvas.width * canvas.height > 40000000 || Math.max(canvas.width,canvas.height) > 8192) throw Error();
    canvas.getContext('2d').drawImage(img,0,0);
    const src = canvas.toDataURL(file.type === 'image/jpeg' ? 'image/jpeg' : 'image/png', .96);
    if (!src.startsWith('data:image/')) throw Error();
    return { src, width: canvas.width, height: canvas.height };
  } catch { throw new Error('{{ImgWeb_Inputs}}'); }
  finally { URL.revokeObjectURL(url); }
}
let sourceVersion = 0;
async function setSource(file) {
  const version = ++sourceVersion;
  source = null;
  $('canvasArea').hidden = true;
  try {
    const pictureData = await picture(file);
    if (version !== sourceVersion) return;
    source = pictureData;
    $('photo').src = source.src;
    $('mask').width = source.width;
    $('mask').height = source.height;
    maskPainted = false;
    $('canvasArea').hidden = false;
    updateSize();
  } catch (e) { failure(e); }
}
$('asSource').onclick = () => {
  $('viewer').close();
  selectWorkspace(false);
  $('init').value = '';
  $('mode').value = 2;
  changeMode();
  setSource(current.blob);
  page('create');
};
$('init').onchange = e => { if (e.target.files[0]) setSource(e.target.files[0]); };
function renderRefs() {
  $('strip').replaceChildren(...refs.map((ref,i) => {
    const item = node('div','strip__item');
    const remove = node('button','strip__remove','×');
    remove.setAttribute('aria-label','{{Common_Remove}}');
    remove.type = 'button';
    const img = new Image();
    img.src = ref.src;
    img.alt = '';
    const first = node('button','strip__first');
    first.type = 'button';
    first.title = '{{Img_MakeFirst}}';
    first.append(img);
    first.onclick = () => { refs.unshift(...refs.splice(i,1)); renderRefs(); };
    item.append(first);
    if (model()?.SupportsPromptImages) {
      const tag = node('button','strip__tag',String(i+1));
      tag.type = 'button';
      tag.title = '{{Img_InsertTag}}';
      tag.onclick = () => { $('Prompt').value += ' <image:'+(i+1)+'> '; };
      item.append(tag);
    }
    item.append(remove);
    remove.onclick = () => { refs.splice(i,1); renderRefs(); };
    return item;
  }));
  changeMode();
}
$('refs').onchange = async e => {
  const files = Array.from(e.target.files);
  e.target.value = '';
  const session = epoch;
  if (refs.length + files.length > 10) return show('{{ImgWeb_Inputs}}');
  try {
    for (const file of files) {
      const decoded = await picture(file);
      if (session !== epoch) return;
      refs.push(decoded);
    }
  } catch (error) { failure(error); }
  renderRefs();
};
const mask = $('mask');
const ctx = mask.getContext('2d');
$('clear').onclick = () => { ctx.clearRect(0,0,mask.width,mask.height); maskPainted = false; };
mask.onpointerdown = e => {
  mask.setPointerCapture(e.pointerId);
  drawing = true;
  ctx.beginPath();
  paint(e);
};
mask.onlostpointercapture = () => { drawing = false; };
mask.onpointermove = paint;
function paint(e) {
  if (!drawing) return;
  const r = mask.getBoundingClientRect();
  const x = (e.clientX - r.left) * mask.width / r.width;
  const y = (e.clientY - r.top) * mask.height / r.height;
  ctx.lineWidth = Math.min(mask.width, mask.height) * $('brush').value / 100;
  ctx.lineCap = ctx.lineJoin = 'round';
  ctx.strokeStyle = '#fff';
  ctx.lineTo(x,y);
  ctx.lineTo(x+.01,y);
  ctx.stroke();
  maskPainted = true;
}
let upscaleSource, upscaleRevision = 0;
function resetUpscale() {
  upscaleSource = null;
  upscaleRevision++;
  $('upscaleInput').removeAttribute('src');
  $('upscaleInput').hidden = true;
  $('dropHint').hidden = false;
  $('upscaleSize').textContent = $('upscaleFeedback').textContent = '';
  $('upscaleSend').disabled = true;
}
function setUpscaler(available) {
  options.esrgan = !!available;
  $('autoRow').hidden = !available;
  $('moduleHint').hidden = !!available;
  $('autoOptions').hidden = !available || !$('autoUpscale').checked;
  updateUpscale();
}
function selectWorkspace(upscale) {
  $('upscale').hidden = !upscale;
  $('editor').hidden = upscale;
  $('generateTab').setAttribute('aria-pressed',String(!upscale));
  $('upscaleTab').setAttribute('aria-pressed',String(upscale));
}
function scaleOptions(prefix) {
  return {Scale:+$(prefix+'Scale').value, Illustration:$(prefix+'Fast').checked};
}
function updateUpscale() {
  $('upscaleSend').disabled = !options.esrgan || !upscaleSource;
  if (!upscaleSource) return;
  const {width:w,height:h} = upscaleSource, {Scale:s} = scaleOptions('up');
  $('upscaleSize').textContent = w+' × '+h+' → '+(w*s)+' × '+(h*s);
}
async function loadUpscale(file) {
  resetUpscale();
  const version = upscaleRevision;
  if (!file) return;
  try {
    const input = await picture(file);
    if (version !== upscaleRevision) return;
    upscaleSource = input;
    $('upscaleInput').src = input.src;
    $('upscaleInput').hidden = false;
    $('dropHint').hidden = true;
    updateUpscale();
  } catch (e) { if (version === upscaleRevision) failure(e); }
}
$('autoUpscale').onchange = () => { $('autoOptions').hidden = !$('autoUpscale').checked; updateSize(); };
$('autoScale').onchange = updateSize;
$('upScale').onchange = updateUpscale;
$('generateTab').onclick = () => {
  selectWorkspace(false);
  if (!model() || !options.engine) show(!options.engine ? '{{Img_NoEngine}}' : '{{Img_NoModel}}');
};
$('upscaleTab').onclick = () => { show(); selectWorkspace(true); };
$('upscaleFile').onchange = e => loadUpscale(e.target.files[0]);
$('upscale').ondragover = e => e.preventDefault();
$('upscale').ondrop = e => {
  e.preventDefault();
  $('upscaleFile').value = '';
  loadUpscale(e.dataTransfer.files[0]);
};
$('upscaleResult').onclick = () => {
  if (!current?.blob) return;
  const blob = current.blob;
  viewer.close();
  page('create');
  $('upscaleTab').click();
  $('upscaleFile').value = '';
  loadUpscale(blob);
};
$('upscale').onsubmit = async e => {
  e.preventDefault();
  if (!upscaleSource || !options.esrgan) return;
  const version = upscaleRevision;
  show();
  $('upscaleSend').disabled = true;
  $('upscaleFeedback').textContent = '{{ImgWeb_Sending}}';
  try {
    const body = JSON.stringify({Owner:owner, UpscaleOnly:true, Upscale:scaleOptions('up'), Init:upscaleSource.src.split(',')[1]});
    if (body.length > 32*1024*1024) throw new Error('{{ImgWeb_Inputs}}');
    if (await api('jobs',body)) {
      if (version === upscaleRevision) $('upscaleFeedback').textContent = '{{ImgWeb_Added}}';
      poll();
    }
  } catch (e) { $('upscaleFeedback').textContent = ''; failure(e); }
  finally { updateUpscale(); }
};
function request(retry) {
  const p = { Mode: +$('mode').value, InitFit: $('InitFit').selectedIndex, Seed: $('Seed').value || '-1', Loras: [] };
  for (const id of ['Prompt','NegativePrompt','Sampler','Scheduler','CacheMode','Sigmas']) p[id] = $(id).value.trim();
  for (const id of ['Width','Height','Steps','Cfg','BatchCount','FlowShift','ClipSkip','Strength','LongSide'])
    p[id] = $(id).value === '' ? null : +$(id).value;
  for (const id of ['InitCanny','MaskInvert','Transparent']) p[id] = $(id).checked;
  if ($('aspect').value !== 'long') p.LongSide = null;
  p.SizeFromRef = $('aspect').value === 'source';
  p.Width -= p.Width % model().SizeMultiple;
  p.Height -= p.Height % model().SizeMultiple;
  if ($('lora').value) p.Loras.push({ Path: $('lora').value, Multiplier: +$('multiplier').value });
  const result = {
    Owner: owner, Model: model().Id, Params: p, Retry: retry, FitToVram: $('fit').checked, Force: $('force').checked,
    Preview: $('previewMode').value, Interval: +$('interval').value, TileSize: +$('tile').value,
    Upscale: options.esrgan && $('autoUpscale').checked ? scaleOptions('auto') : null,
    AutoTiling: $('tiling').checked, LimitSize: $('limit').checked,
    Refs: $('refsRow').hidden ? [] : refs.map(ref => ref.src.split(',')[1])
  };
  if (p.Mode === 2 && source) {
    result.Init = source.src.split(',')[1];
    if (maskPainted) result.Mask = mask.toDataURL().split(',')[1];
  }
  const body = JSON.stringify(result);
  if (new Blob([body]).size > 32*1024*1024) throw new Error('{{ImgWeb_Inputs}}');
  return body;
}
$('editor').onsubmit = async e => {
  e.preventDefault();
  show();
  $('send').disabled = $('retry').disabled = $('final').disabled = true;
  $('feedback').hidden = false;
  $('feedback').textContent = '{{ImgWeb_Sending}}';
  try {
    const prompts = {Prompt:$('Prompt').value.trim(), NegativePrompt:$('NegativePrompt').value.trim()};
    const result = await api('jobs', request(e.submitter === $('retry')));
    if (result) {
      remember(prompts);
      $('force').checked = false;
      $('feedback').textContent = '{{ImgWeb_Added}}';
      poll();
    }
  } catch (error) { $('feedback').hidden = true; failure(error); }
  finally { $('send').disabled = $('retry').disabled = $('final').disabled = false; }
};
connect();
