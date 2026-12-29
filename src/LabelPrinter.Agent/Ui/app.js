'use strict';
// Desktop-app behaviour: block browser right-click menu (except inputs/textareas for paste) and web shortcuts.
document.addEventListener('contextmenu', (e) => { if (!e.target.closest('input, textarea')) e.preventDefault(); });
document.addEventListener('keydown', (e) => {
  const k = e.key.toLowerCase();
  if (e.key === 'F12' || ((e.ctrlKey || e.metaKey) && (k === 'u' || k === 'p' || k === 's' || (e.shiftKey && (k === 'i' || k === 'j' || k === 'c'))))) {
    e.preventDefault();
  }
});
const $ = (id) => document.getElementById(id);
const JOB_STATE = {
  accepted_by_agent: ['در انتظار ارسال به چاپگر', 'st-wait'],
  submitting: ['در حال ارسال…', 'st-wait'],
  submitted_to_spooler: ['در صف ویندوز (پایان چاپ هنوز گزارش نشده)', 'st-wait'],
  confirmed_completed: ['چاپ‌شده (گزارش ویندوز)', 'st-ok'],
  failed: ['ناموفق — چیزی چاپ نشد', 'st-bad'],
  cancelled: ['لغو شد — چیزی چاپ نشد', 'st-bad'],
  unknown: ['نتیجه نامعلوم — خودکار دوباره چاپ نمی‌شود', 'st-bad'],
};
const SPOOL_STATUS = {
  offline: 'چاپگر خاموش یا جدا است', paper_out: 'کاغذ تمام شده', error: 'چاپگر خطا دارد', paused: 'صف چاپگر متوقف است',
  printing: 'در حال چاپ', spooling: 'در حال آماده‌سازی', queued: 'در نوبت', deleting: 'در حال حذف از صف', unavailable: 'صف ویندوز الان جواب نمی‌دهد',
};
const PAPER_MM = { a4: [210, 297], a5: [148, 210] };
// Reasons a job was not printed, in plain words. Every one of them means nothing reached the printer.
const ERROR_TEXT = {
  MEDIA_WIDTH_MISMATCH: 'عرض طرح فلو استودیو با عرض لیبل ثابت این چاپگر نمی‌خواند',
  MEDIA_HEIGHT_MISMATCH: 'ارتفاع طرح فلو استودیو با ارتفاع لیبل ثابت این چاپگر نمی‌خواند',
  MEDIA_GAP_MISMATCH: 'فاصله‌ی بین لیبل‌ها در طرح با رول این چاپگر نمی‌خواند',
  MEDIA_MODE_MISMATCH: 'طرح برای رول پیوسته است ولی رول این چاپگر فاصله‌دار است (یا برعکس)',
  MEDIA_SETUP_FAILED: 'ویندوز دستور تنظیم اندازه‌ی کاغذ را نپذیرفت؛ کار فرستاده نشد',
  PRINTER_LANGUAGE_MISMATCH: 'طرح برای زبان چاپگر دیگری ساخته شده (TSPL/ZPL)',
  PRINTER_DPI_MISMATCH: 'طرح برای رزولوشن دیگری ساخته شده؛ برای کیفیت درست باید با رزولوشن چاپگر یکی باشد',
  PRINTER_NOT_SELECTED: 'کار برای چاپگر دیگری است',
  AUTHORIZATION_EXPIRED: 'مهلت چاپ این کار تمام شد (چاپگر مدت زیادی آماده نبود)',
};
const PRINTER_STATE = { Ready: ['چاپگر آماده', 'ok'], Offline: ['چاپگر خاموش / جدا', 'bad'], PaperOut: ['کاغذ تمام شده', 'bad'], Paused: ['صف ویندوز متوقف', 'warn'], Error: ['خطای چاپگر', 'bad'] };
const mm = (v) => Number(v).toLocaleString('fa-IR', { maximumFractionDigits: 1 });
const ACTIVE = new Set(['accepted_by_agent', 'submitting', 'submitted_to_spooler']);
const WORKER = {
  Running: ['در حال کار', 'ok'], Starting: ['در حال اتصال…', 'warn'], Stopped: ['متوقف', 'warn'],
  NotPaired: ['نیاز به اتصال', 'warn'], NoPrinter: ['نیاز به انتخاب چاپگر', 'warn'], PrinterMissing: ['چاپگر پیدا نشد', 'bad'],
  CredentialRejected: ['دسترسی رد شد', 'bad'], ContractUnsupported: ['نیاز به به‌روزرسانی', 'bad'], JournalLocked: ['نمونه‌ی دیگر در حال اجراست', 'bad'],
  JournalProblem: ['مشکل در پرونده‌ی کارها', 'bad'], StorageFailure: ['خطای دیسک', 'bad'], Failed: ['خطا', 'bad'],
};
let current = null;
let formsFilled = false;
let initialTabChosen = false;
let dismissedUpdate = '';
let heldSeen = 0;

// Header clock: local date and time in Persian, every second.
function tick() {
  const d = new Date();
  $('today').textContent = d.toLocaleDateString('fa-IR', { weekday: 'long', year: 'numeric', month: 'long', day: 'numeric' });
  const t = d.toLocaleTimeString('fa-IR', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });
  $('clock').textContent = t;
}
tick(); setInterval(tick, 1000);

function showTab(name) {
  for (const t of document.querySelectorAll('.tab')) {
    const on = t.dataset.tab === name;
    t.setAttribute('aria-selected', on ? 'true' : 'false'); t.tabIndex = on ? 0 : -1;
    $('panel-' + t.dataset.tab).hidden = !on;
  }
}
for (const t of document.querySelectorAll('.tab')) t.addEventListener('click', () => showTab(t.dataset.tab));
document.querySelector('.tabs').addEventListener('keydown', (e) => {
  if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
  const tabs = [...document.querySelectorAll('.tab')], i = tabs.findIndex((t) => t.getAttribute('aria-selected') === 'true');
  const n = tabs[(i + (e.key === 'ArrowLeft' ? 1 : -1) + tabs.length) % tabs.length]; showTab(n.dataset.tab); n.focus(); // RTL: left = next
});
for (const b of document.querySelectorAll('[data-goto]')) b.addEventListener('click', () => showTab(b.dataset.goto));

async function api(path, body) {
  const opt = body === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-LP': '1' }, body: JSON.stringify(body) };
  const r = await fetch(path, opt);
  let j = {};
  try { j = await r.json(); } catch { /* not JSON */ }
  if (r.status === 401) { showBanner('نشست پایان یافته است. پنجره را از آیکن برنامه دوباره باز کنید.', 'bad'); throw new Error('auth'); }
  return { ok: r.ok && j.ok !== false, message: j.message || j.error || '', data: j };
}
function toast(msg, ok = true) {
  const t = $('toast'); t.textContent = msg; t.hidden = false; t.style.background = ok ? '' : 'var(--red)'; t.style.color = ok ? '' : '#fff';
  clearTimeout(toast.t); toast.t = setTimeout(() => { t.hidden = true; }, 7000);
}
function showBanner(msg, kind) { const b = $('banner'); b.textContent = msg; b.className = 'banner ' + (kind || ''); b.hidden = !msg; }
const fmt = (iso) => { if (!iso) return ''; const d = new Date(iso); return isNaN(d) ? '' : d.toLocaleString('fa-IR', { dateStyle: 'short', timeStyle: 'short' }); };

function render(s) {
  current = s;
  { const v = document.createElement('bdi'); v.dir = 'ltr'; v.textContent = s.version; $('version').replaceChildren('نسخه ', v, ''); }
  const [label, kind] = WORKER[s.state] || [s.state, 'warn'];
  const pill = $('pill');
  pill.textContent = s.paused && s.state === 'Running' ? 'متوقف‌شده توسط شما' : label;
  pill.className = 'pill ' + (s.paused && s.state === 'Running' ? 'warn' : kind);

  let banner = '', bk = kind;
  if (s.state !== 'Running') banner = s.message;
  else if (!s.erpReachable) { banner = 'اتصال به سرور برقرار نیست؛ کارهای جدید نمی‌رسند. برنامه خودش دوباره تلاش می‌کند.'; bk = 'warn'; }
  showBanner(banner, bk);

  // Organisation: the name the server gave at pairing (when it sends one), else the server's address.
  const org = s.paired ? (s.paired.tenant || ('فلو پوشاک' + (s.paired.host ? ' — ' + s.paired.host : ''))) : '';
  $('org').hidden = !s.paired; $('org-name').textContent = org; $('org').classList.toggle('off', !s.erpReachable);
  $('connect-org').textContent = org;
  $('erp-line').textContent = s.erpReachable ? 'در دسترس' : 'قطع (خودکار دوباره تلاش می‌شود)';
  const ps = s.printer && !s.printer.paper && s.printerState ? PRINTER_STATE[s.printerState] : null;
  $('printer-pill').hidden = !ps;
  if (ps) { $('printer-pill').textContent = ps[0]; $('printer-pill').className = 'pill ' + ps[1]; $('printer-pill').title = s.printerStateText || ''; }
  if (!initialTabChosen) { initialTabChosen = true; showTab(!s.paired ? 'connect' : !s.printer ? 'printer' : 'control'); }
  $('connect-done').hidden = !s.paired;
  $('connect-form').hidden = !!s.paired;
  if (s.paired) $('agent-name').textContent = s.paired.name;

  const sel = $('in-queue');
  if (document.activeElement !== sel) {
    const old = sel.value || (s.printer && s.printer.queue) || '';
    sel.replaceChildren(...s.queues.map((q) => { const o = document.createElement('option'); o.value = q; o.textContent = q; return o; }));
    if (s.queues.includes(old)) sel.value = old;
  }
  if (!s.printer && !detect.ran && sel.value) { detect.ran = true; detect(); } // first setup: ask the driver right away
  if (s.printer && !formsFilled) {
    $('in-paper').value = s.printer.paper || 'label';
    if (!s.printer.paper) {
      $('in-language').value = s.printer.language; $('in-dpi').value = String(s.printer.dpi);
      $('in-width').value = s.printer.widthMm; $('in-height').value = s.printer.heightMm;
      $('in-source').value = s.printer.source || 'studio';
      $('in-media').value = s.printer.gapMm > 0 ? 'gap' : 'continuous';
      if (s.printer.gapMm > 0) $('in-gap').value = s.printer.gapMm;
      $('in-columns').value = String(s.printer.columns || 1);
      $('in-gapx').value = s.printer.gapXMm != null ? s.printer.gapXMm : 2;
    }
    formsFilled = true; updatePreview();
  }
  // Following Flow Studio, the saved size changes with the jobs: show it while the operator is not editing the form.
  if (s.printer && !s.printer.paper && s.printer.source !== 'fixed' && formsFilled && !$('printer-form').contains(document.activeElement)
      && formMatchesSaved(true)) { $('in-width').value = s.printer.widthMm; $('in-height').value = s.printer.heightMm; if (s.printer.gapMm > 0) $('in-gap').value = s.printer.gapMm; $('in-columns').value = String(s.printer.columns || 1); if (s.printer.gapXMm != null) $('in-gapx').value = s.printer.gapXMm; updatePreview(); }
  $('card-printer').querySelector('h2').lastChild.textContent = ' چاپگر' + (s.printer ? ' — ' + s.printer.queue : ' (انتخاب نشده)');

  const pb = $('btn-pause');
  pb.textContent = s.paused ? '▷ ادامه' : 'Ⅱ توقف صف';
  pb.className = 'btn small' + (s.paused ? '' : ' secondary');
  pb.title = s.paused ? 'کارهای گرفته‌شده می‌مانند و با «ادامه» ارسال می‌شوند' : 'کارهای تازه در فهرست می‌مانند و به چاپگر ارسال نمی‌شوند';
  if (document.activeElement !== $('in-autostart')) $('in-autostart').checked = !!s.autostart;
  if (document.activeElement !== $('in-autoupdate')) $('in-autoupdate').checked = !!s.autoUpdate;
  if (document.activeElement !== $('in-held-policy')) $('in-held-policy').checked = !!s.heldPolicy;
  $('quarantine').hidden = !s.quarantine;
  $('outbox').textContent = (s.outbox.accepts + s.outbox.events) ? `(${s.outbox.accepts + s.outbox.events} گزارش در انتظار ارسال به سرور)` : '';

  renderJobs(s.jobs);
  if (s.update) renderUpdate(s.update);
  $('log').textContent = s.log.join('\n');
}
function renderUpdate(u) {
  const banner = $('update-banner');
  const busy = u.status === 'Downloading' || u.status === 'Installing';
  const offer = u.status === 'Available' && u.version && u.version !== dismissedUpdate;
  banner.hidden = !(busy || offer);
  if (!banner.hidden) {
    $('up-ver').textContent = u.version || '';
    $('up-notes').textContent = u.notes ? '— ' + u.notes : '';
    $('up-busy').textContent = busy ? u.message : '';
    $('btn-up-install').hidden = busy; $('btn-up-later').hidden = busy;
  }
  const lines = {
    Disabled: u.message, Idle: 'هنوز بررسی نشده است.', Checking: 'در حال بررسی…', UpToDate: 'نسخه‌ی شما به‌روز است ✓',
    Available: 'نسخه‌ی \u2066' + (u.version || '') + '\u2069 آماده‌ی نصب است.', Downloading: u.message, Installing: u.message, Failed: u.message,
  };
  const line = $('up-line');
  line.textContent = (lines[u.status] || '') + (u.checkedAt && u.status !== 'Disabled' ? ' — آخرین بررسی: ' + fmt(u.checkedAt) : '');
  $('btn-up-check').disabled = u.status === 'Disabled' || u.status === 'Checking' || busy;
}
const fa = (n) => Number(n).toLocaleString('fa-IR');
const states = {
  accepted_by_agent: 'در انتظار', submitting: 'در حال ارسال', submitted_to_spooler: 'در صف ویندوز',
  confirmed_completed: 'چاپ‌شده', failed: 'ناموفق', unknown: 'نامعلوم', cancelled: 'لغوشده',
};
for (const [key, label] of Object.entries(states)) $('status-filter').add(new Option(label, key));
let expanded = null, lastTable = '';
for (const id of ['search', 'period', 'status-filter']) $(id).addEventListener('input', () => renderTable(current?.jobs || []));
$('reload').addEventListener('click', refresh);

function renderTable(jobs) {
  const q = $('search').value.trim().toLowerCase(), status = $('status-filter').value;
  const period = $('period').value, start = new Date();
  start.setHours(0, 0, 0, 0);
  if (period === 'week') start.setDate(start.getDate() - 6);
  const key = JSON.stringify([q, status, period, start, expanded, jobs]);
  if (lastTable === key) return;
  const body = document.createDocumentFragment();
  let count = 0, printed = 0, failed = 0;
  for (const j of jobs) {
    const title = (j.reprint ? 'چاپ مجدد · ' : '') + ({ test: 'چاپ آزمایشی', label: 'لیبل' }[j.kind] || j.kind || 'چاپ');
    const date = new Date(j.createdAt);
    if ((status && status !== j.state) || (period !== 'all' && date < start)
      || ![title, j.operatorName, j.id, j.spoolerJobRef].join(' ').toLowerCase().includes(q)) continue;
    count++;
    if (j.state === 'confirmed_completed') printed++;
    if (j.state === 'failed') failed++;
    const row = document.createElement('tr');
    const cell = (value) => { const c = row.insertCell(); c.textContent = value; return c; };
    cell(j.id.slice(0, 8)).dir = 'ltr';
    cell(title);
    cell(j.operatorName || '—').dir = 'auto';
    cell(date.toLocaleTimeString('fa-IR', { hour: '2-digit', minute: '2-digit' })).title = fmt(j.createdAt);
    cell(fa(j.copies));
    const state = cell(j.cancelRequested && ACTIVE.has(j.state) ? 'درخواست لغو' : j.held ? 'نگه‌داشته' : states[j.state] || j.state);
    state.className = 'result ' + j.state;
    state.title = JOB_STATE[j.state]?.[0] || '';
    const more = button('•••', 'more', () => {
      expanded = expanded === j.id ? null : j.id;
      renderTable(current.jobs);
      document.getElementById('more-' + j.id)?.focus({ preventScroll: true });
    });
    more.id = 'more-' + j.id;
    more.setAttribute('aria-label', 'جزئیات و عملیات ' + j.id.slice(0, 8));
    more.setAttribute('aria-expanded', String(expanded === j.id));
    cell('').append(more);
    body.append(row);
    if (expanded === j.id) {
      const detail = document.createElement('tr'), info = detail.insertCell();
      info.colSpan = 7;
      info.append(jobItem(j));
      body.append(detail);
    }
  }
  $('jobs').replaceChildren(body);
  $('summary').textContent = fa(count) + ' کار  ·  ' + fa(printed) + ' چاپ‌شده  ·  ' + fa(failed) + ' ناموفق';
  $('no-jobs').hidden = count > 0;
  lastTable = key;
}

function renderJobs(jobs) {
  const active = jobs.filter((j) => ACTIVE.has(j.state));
  const held = active.filter((j) => j.held);
  $('bar-queue').textContent = fa(active.length);
  $('tab-count').hidden = held.length === 0; $('tab-count').textContent = fa(held.length);
  $('btn-clear').disabled = !current.paused && active.length === 0;
  const card = $('held-card');
  card.hidden = held.length === 0;
  if (held.length) {
    const off = current.printerState && current.printerState !== 'Ready';
    $('held-title').textContent = off ? `چاپگر آماده نیست — ${fa(held.length)} کار نگه داشته شد` : `${fa(held.length)} کار منتظر تصمیم شما`;
    $('held-why').textContent = off ? (current.printerStateText || '') + ' کار تازه هم به صف ویندوز نمی‌رود تا گیر نکند.' : 'چاپگر دوباره آماده است.';
    // A job held because the printer is off brings the operator to this list once.
    if (held.length > heldSeen) showTab('control');
  }
  heldSeen = held.length;
  $('report-device').textContent = current.printer?.queue || '';
  renderTable(jobs);
}
function jobItem(j) {
    const li = document.createElement('div'); li.className = 'job';
    const head = document.createElement('div'); head.className = 'head';
    const [text, cls] = JOB_STATE[j.state] || [j.state, ''];
    const st = document.createElement('span'); st.className = 'state ' + cls; st.textContent = text; head.appendChild(st);
    const badge = (t) => { const b = document.createElement('span'); b.className = 'badge'; b.textContent = t; head.appendChild(b); };
    if (j.reprint) badge('چاپ مجدد');
    if (j.held) { badge('نگه‌داشته: چاپگر آماده نبود'); head.lastChild.className = 'badge warn'; li.classList.add('held'); }
    if (j.cancelRequested) badge('درخواست لغو فرستاده شد؛ منتظر ویندوز');
    if (j.spoolerStatus && SPOOL_STATUS[j.spoolerStatus]) badge(SPOOL_STATUS[j.spoolerStatus]);
    const when = document.createElement('span'); when.className = 'when'; when.textContent = fmt(j.updatedAt || j.createdAt); head.appendChild(when);
    li.appendChild(head);

    const acts = document.createElement('div'); acts.className = 'acts';
    if (j.state === 'accepted_by_agent') acts.appendChild(button('لغو', 'btn small danger', () => cancelJob(j)));
    if (j.state === 'submitted_to_spooler' && j.spoolerJobRef && !j.cancelRequested) acts.appendChild(button('لغو از صف ویندوز', 'btn small secondary', () => cancelQueued(j)));
    li.appendChild(acts);

    const meta = document.createElement('div'); meta.className = 'meta';
    const add = (label, value, ltr) => { const s = document.createElement('span'); s.append(label + ': '); const v = document.createElement(ltr ? 'bdi' : 'span'); if (ltr) v.dir = 'ltr'; v.textContent = value; s.appendChild(v); meta.appendChild(s); };
    add('کار', j.id.slice(0, 8), true);
    if (j.kind) add('نوع', j.kind, true);
    add('زمان ثبت', fmt(j.createdAt), false);
    add('تعداد نسخه', fa(j.copies));
    if (j.media && j.media.widthMm && j.media.heightMm)
      add('اندازه‌ی طرح', `${mm(j.media.widthMm)}×${mm(j.media.heightMm)} mm` + (j.media.gapMm === 0 ? '، رول پیوسته' : j.media.gapMm ? `، فاصله ${mm(j.media.gapMm)}` : ''));
    if (j.spoolerJobRef) add('شماره در صف ویندوز', String(j.spoolerJobRef), true);
    if (j.error && ERROR_TEXT[j.error]) add('علت', ERROR_TEXT[j.error] + ' — چیزی چاپ نشد');
    if (j.error) add('کد خطا', j.error, true);
    if (j.blocked) add('گزارش به سرور گیر کرده', fa(j.blocked.count) + ' بار', false);
    li.appendChild(meta);
    return li;
}
function button(text, cls, fn) { const b = document.createElement('button'); b.className = cls; b.textContent = text; b.addEventListener('click', fn); return b; }

async function act(promise) {
  try { const r = await promise; toast(r.message || (r.ok ? 'انجام شد.' : 'انجام نشد.'), r.ok); await refresh(); return r; }
  catch (e) { if (e.message !== 'auth') toast('ارتباط با برنامه برقرار نشد.', false); }
}
function cancelJob(j) { if (confirm('این کار لغو شود؟ چیزی برای چاپ فرستاده نمی‌شود.')) act(api(`/api/jobs/${j.id}/cancel`, {})); }
function cancelQueued(j) {
  if (confirm('از ویندوز خواسته شود همین کار را از صف حذف کند؟\nاگر چاپ پیش‌تر تمام شده باشد «چاپ‌شده» ثبت می‌شود؛ اگر بخشی چاپ شده باشد «نتیجه نامعلوم». کار دوباره ارسال نمی‌شود.'))
    act(api(`/api/jobs/${j.id}/cancel`, { confirm: true }));
}

function updatePreview() {
  const paper = $('in-paper').value, page = paper !== 'label', continuous = $('in-media').value === 'continuous';
  const cols = page ? 1 : Math.max(1, Number($('in-columns').value) || 1);
  const gapX = cols > 1 ? Math.max(0, Number($('in-gapx').value) || 0) : 0;
  const gapY = continuous ? 0 : Math.max(0, Number($('in-gap').value) || 0);
  $('label-fields').hidden = page; $('page-note').hidden = !page;
  for (const id of ['in-width', 'in-height', 'in-gap']) $(id).required = !page && !(id === 'in-gap' && continuous);
  $('gap-field').style.visibility = continuous ? 'hidden' : '';
  $('gapx-field').style.visibility = cols > 1 ? '' : 'hidden';
  const singleW = Number($('in-width').value), singleH = Number($('in-height').value);
  const totalW = Math.round((singleW * cols + gapX * (cols - 1)) * 100) / 100;
  $('media-note').textContent = page ? '' : (cols > 1 ? `عرض کل رول: ${mm(totalW)} میلی‌متر (${fa(cols)} برچسب ${mm(singleW)}×${mm(singleH)} کنار هم). ` : '') + ($('in-source').value === 'fixed'
    ? 'فقط همین اندازه چاپ می‌شود؛ طرح دیگر خطای «عدم تطابق» می‌گیرد و چیزی چاپ نمی‌شود.'
    : 'اندازه از طرح هر کار گرفته می‌شود و با تغییر آن چاپگر خودکار کالیبره می‌شود.');
  const warn = $('paper-warn');
  if (warn) {
    const tooWide = !page && totalW > 104;
    warn.hidden = !tooWide;
    warn.textContent = tooWide ? `⚠ عرض کل رول (${mm(totalW)}mm) از ۱۰۴mm بیشتر است؛ در چاپگرهای ۴ اینچ (مثل 4BARCODE) فاصله‌ی افقی را ۲mm بگذارید تا هر دو ستون چاپ شوند.` : '';
  }
  const box = $('paper');
  const [w, h] = page ? PAPER_MM[paper] : [totalW, singleH];
  const ok = w > 0 && h > 0;
  box.style.visibility = ok ? '' : 'hidden';
  if (!ok) { box.replaceChildren(); return; }
  if (page) {
    const k = Math.min(200 / w, 175 / h);
    box.className = 'roll-preview page-mode';
    box.style.width = Math.max(24, Math.round(w * k)) + 'px';
    box.style.height = Math.max(24, Math.round(h * k)) + 'px';
    const sheet = document.createElement('div');
    sheet.className = 'sticker';
    sheet.style.width = '100%'; sheet.style.height = '100%';
    sheet.textContent = paper.toUpperCase();
    box.replaceChildren(sheet);
    $('paper-size').dir = 'ltr';
    $('paper-size').textContent = `${w} × ${h} mm ${paper.toUpperCase()}`;
    return;
  }
  // Real 2-row thermal roll preview showing the liner, rounded stickers, and proportional horizontal/vertical gaps.
  const rowsToShow = 2;
  const linerPad = 2;
  const totalRollW = totalW + linerPad * 2;
  const totalRollH = singleH * rowsToShow + (continuous ? 0 : gapY) + linerPad * 2;
  const k = Math.min(232 / totalRollW, 180 / totalRollH);
  const sw = Math.max(14, Math.round(singleW * k));
  const sh = Math.max(14, Math.round(singleH * k));
  const gxPx = cols > 1 ? Math.max(gapX > 0 ? 4 : 1, Math.round(gapX * k)) : 0;
  const gyPx = continuous ? 0 : Math.max(gapY > 0 ? 5 : 1, Math.round(gapY * k));
  const padPx = Math.max(4, Math.round(linerPad * k));
  box.className = 'roll-preview' + (continuous ? ' continuous' : '');
  box.style.width = (sw * cols + gxPx * (cols - 1) + padPx * 2) + 'px';
  box.style.height = 'auto';
  box.style.padding = padPx + 'px';
  const frag = document.createDocumentFragment();
  for (let r = 0; r < rowsToShow; r++) {
    if (r > 0) {
      const vg = document.createElement('div');
      vg.className = continuous ? 'v-cut' : 'v-gap';
      if (!continuous) {
        vg.style.height = Math.max(gyPx, 12) + 'px';
        vg.textContent = `↕ ${mm(gapY)}mm`;
      }
      frag.appendChild(vg);
    }
    const rowEl = document.createElement('div');
    rowEl.className = 'roll-row';
    for (let c = 0; c < cols; c++) {
      if (c > 0) {
        const hg = document.createElement('div');
        hg.className = 'h-gap';
        hg.style.width = Math.max(gxPx, 6) + 'px';
        if (r === 0 && c === 1) hg.textContent = '↔ ' + mm(gapX) + ' mm';
        rowEl.appendChild(hg);
      }
      const st = document.createElement('div');
      st.className = 'sticker';
      st.style.width = sw + 'px';
      st.style.height = sh + 'px';
      if (r === 0) {
        const lbl = document.createElement('span');
        lbl.textContent = cols > 1 ? `#${fa(c + 1)}` : `${mm(singleW)}×${mm(singleH)}`;
        st.appendChild(lbl);
      }
      rowEl.appendChild(st);
    }
    frag.appendChild(rowEl);
  }
  box.replaceChildren(frag);
  const size = document.createElement('bdi');
  size.dir = 'ltr';
  size.textContent = cols > 1 ? `${singleW}×${singleH} ×${cols} = ${totalW} mm` : `${singleW} × ${singleH} mm`;
  const gaps = (cols > 1 ? 'افقی ' + mm(gapX) + ' · ' : '') + (continuous ? 'پیوسته' : 'عمودی ' + mm(gapY)) + (!continuous || cols > 1 ? ' میلی‌متر' : '');
  $('paper-size').dir = 'rtl';
  $('paper-size').replaceChildren(size, document.createElement('br'), gaps);
}
for (const id of ['in-width', 'in-height', 'in-gap', 'in-gapx']) $(id).addEventListener('input', updatePreview);
for (const id of ['in-paper', 'in-media', 'in-source', 'in-columns']) $(id).addEventListener('change', updatePreview);
updatePreview();

async function detect() {
  const b = $('btn-detect'), note = $('detect-note');
  if (!$('in-queue').value || $('in-paper').value !== 'label') return;
  b.disabled = true; note.textContent = 'در حال پرسیدن از درایور ویندوز…';
  try {
    const r = await api('/api/printer/detect', { queue: $('in-queue').value });
    const d = r.data || {}, lang = d.language;
    if (lang === 'tspl' || lang === 'zpl') $('in-language').value = lang;
    if ([203, 300, 600].includes(d.dpi)) $('in-dpi').value = String(d.dpi);
    let text = r.message || 'زبان معلوم نشد؛ خودتان انتخاب کنید.';
    if ([203, 300, 600].includes(d.dpi)) text += ` رزولوشن درایور: ${fa(d.dpi)}.`;
    const w = Number($('in-width').value), h = Number($('in-height').value);
    if (d.pageWidthMm && d.pageHeightMm && (Math.abs(d.pageWidthMm - w) > 0.5 || Math.abs(d.pageHeightMm - h) > 0.5))
      text += ` توجه: اندازه‌ی کاغذ در تنظیمات درایور ${mm(d.pageWidthMm)}×${mm(d.pageHeightMm)} است؛ برای کارهای این برنامه اندازه‌ی همین فرم و طرح فلو استودیو به کار می‌رود.`;
    note.textContent = text;
  } catch (e) { note.textContent = 'زبان معلوم نشد؛ خودتان انتخاب کنید.'; }
  finally { b.disabled = false; }
}
$('btn-detect').addEventListener('click', detect);
$('in-queue').addEventListener('change', detect);
function printerFormBody() {
  const paper = $('in-paper').value;
  const columns = Math.max(1, Number($('in-columns').value) || 1);
  return paper !== 'label' ? { queue: $('in-queue').value, paper }
    : { queue: $('in-queue').value, paper, language: $('in-language').value, dpi: Number($('in-dpi').value), widthMm: Number($('in-width').value), heightMm: Number($('in-height').value),
        gapMm: $('in-media').value === 'continuous' ? 0 : Number($('in-gap').value), source: $('in-source').value, columns, gapXMm: columns > 1 ? Number($('in-gapx').value) : 0 };
}
/** @param {boolean} ignoreSize true: everything but the size (which follows Flow Studio) matches the saved printer. */
function formMatchesSaved(ignoreSize) {
  const p = current && current.printer, f = printerFormBody();
  if (!p || p.queue !== f.queue || (p.paper || 'label') !== f.paper) return false;
  return f.paper !== 'label' || (p.language === f.language && p.dpi === f.dpi && (p.source || 'studio') === f.source && (p.gapMm > 0) === (f.gapMm > 0)
    && (ignoreSize || (p.widthMm === f.widthMm && p.heightMm === f.heightMm && p.gapMm === f.gapMm && (p.columns || 1) === f.columns && ((p.columns || 1) === 1 || (p.gapXMm || 0) === f.gapXMm))));
}
$('btn-test').addEventListener('click', async () => {
  if (!formMatchesSaved()) { toast('اول تغییرها را با «ذخیره چاپگر» ذخیره کنید؛ چاپ آزمایشی روی تنظیم ذخیره‌شده انجام می‌شود.', false); return; }
  if (!confirm('یک برگه‌ی آزمایشی روی «' + current.printer.queue + '» چاپ شود؟\nاین کار به سامانه گزارش نمی‌شود.')) return;
  const b = $('btn-test'), out = $('test-result');
  b.disabled = true; out.textContent = 'در حال فرستادن به ویندوز…'; out.className = 'small';
  const r = await act(api('/api/printer/test', { confirm: true }));
  b.disabled = false;
  out.textContent = r ? r.message : ''; out.className = 'small ' + (r && r.ok ? 'st-ok' : 'st-bad');
});

$('btn-calibrate').addEventListener('click', async () => {
  if (!formMatchesSaved()) { toast('اول تغییرها را با «ذخیره چاپگر» ذخیره کنید.', false); return; }
  if (current.printer.paper) { toast('کالیبره فقط برای چاپگر لیبل است.', false); return; }
  if (!confirm('چاپگر «' + current.printer.queue + '» کالیبره شود؟\nچاپگر چند لیبل خالی جلو می‌برد تا اندازه و فاصله را خودش اندازه بگیرد.')) return;
  const b = $('btn-calibrate'), out = $('test-result');
  b.disabled = true; out.textContent = 'در حال فرستادن به ویندوز…'; out.className = 'small';
  const r = await act(api('/api/printer/calibrate', { confirm: true }));
  b.disabled = false;
  out.textContent = r ? r.message : ''; out.className = 'small ' + (r && r.ok ? 'st-ok' : 'st-bad');
});

$('connect-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  const btn = e.submitter; btn.disabled = true;
  const r = await act(api('/api/pair', { code: $('in-code').value, name: $('in-name').value }));
  btn.disabled = false; if (r && r.ok) { $('in-code').value = ''; showTab('printer'); }
});
$('btn-unpair').addEventListener('click', () => { if (confirm('اتصال این کامپیوتر به سرور قطع شود؟\nپرونده‌ی ثبت کارها نگه داشته می‌شود.')) act(api('/api/unpair', { confirm: true })); });
$('printer-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  if (current && current.printer && current.printer.queue !== $('in-queue').value && !confirm('چاپگر عوض شود؟ کارهای در انتظار چاپگر قبلی ناموفق ثبت می‌شوند.')) return;
  const r = await act(api('/api/printer', printerFormBody()));
  formsFilled = false; // the test-print button stays here, next to the saved settings
});
$('btn-up-check').addEventListener('click', () => act(api('/api/update/check', {})));
$('btn-up-later').addEventListener('click', () => { if (current && current.update) dismissedUpdate = current.update.version || ''; $('update-banner').hidden = true; });
$('btn-up-install').addEventListener('click', async () => {
  if (!confirm('نسخه‌ی جدید نصب شود؟\nبرنامه چند ثانیه بسته و دوباره باز می‌شود. کار در حال ارسال کامل می‌شود و کاری از دست نمی‌رود.')) return;
  const r = await act(api('/api/update/install', { confirm: true }));
  if (r && r.ok) setTimeout(() => { try { window.close(); } catch { /* the new window opens by itself */ } }, 8000);
});
$('btn-pause').addEventListener('click', () => act(api('/api/pause', { paused: !(current && current.paused) })));
$('btn-clear').addEventListener('click', () => {
  if (confirm('چاپ‌های صف لغو شوند؟ سابقه می‌ماند و پس از لغو کارهای منتظر، توقف فلو برداشته می‌شود.\nکارهای منتظر لغو می‌شوند و چیزی از آن‌ها چاپ نمی‌شود. برای کارهای داخل صف ویندوز درخواست حذف داده می‌شود. هیچ کاری خودکار دوباره چاپ نمی‌شود.'))
    act(api('/api/queue/clear', { confirm: true, onlyHeld: false }));
});
$('btn-held-print').addEventListener('click', () => act(api('/api/held/release', {})));
$('btn-held-clear').addEventListener('click', () => {
  if (confirm('فهرست کارهای نگه‌داشته پاک شود؟\nاین کارها لغو می‌شوند و چیزی چاپ نمی‌شود. چاپ دوباره فقط از فلو استودیو ممکن است.'))
    act(api('/api/queue/clear', { confirm: true, onlyHeld: true }));
});
$('in-held-policy').addEventListener('change', (e) => act(api('/api/settings/held-policy', { enabled: e.target.checked })));
$('in-autoupdate').addEventListener('change', (e) => act(api('/api/settings/autoupdate', { enabled: e.target.checked })));
$('in-autostart').addEventListener('change', (e) => act(api('/api/autostart', { enabled: e.target.checked })));
$('btn-quarantine').addEventListener('click', () => {
  if (confirm('قرنطینه برداشته شود؟\nکارهای «در انتظار ارسال» بدون چاپ ناموفق ثبت می‌شوند، چون معلوم نیست پیش‌تر چاپ شده‌اند یا نه. چاپ دوباره فقط از سامانه ممکن است.')) act(api('/api/quarantine', { confirm: true }));
});
$('btn-quit').addEventListener('click', async () => {
  if (!confirm('برنامه کاملاً بسته شود؟ تا باز کردن دوباره، کاری دریافت یا چاپ نمی‌شود.')) return;
  try { await api('/api/quit', {}); } catch { /* the app is closing */ }
  document.body.textContent = 'برنامه بسته شد. می‌توانید این پنجره را ببندید.';
});

async function refresh() {
  try { const r = await api('/api/state'); if (r.data && r.data.state) render(r.data); }
  catch (e) { if (e.message !== 'auth') showBanner('ارتباط با برنامه قطع شد. اگر برنامه را بسته‌اید، از آیکن دوباره باز کنید.', 'bad'); }
}
showTab("connect");
refresh();
setInterval(refresh, 2000);
