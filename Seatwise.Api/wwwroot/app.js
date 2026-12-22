import { icon } from './icons.js';
import { $, escape, details, sessionCard, bookingCard, filters, reportOptions, reportRows, pager } from './views.js';

const dialog = $('dialog');
const profiles = { alex: 'Alex Morgan', jamie: 'Jamie Lee', staff: 'Robin Davis' };
let user, contextId;
const changes = new BroadcastChannel('seatwise-session');
changes.onmessage = () => location.reload();
window.addEventListener('pageshow', event => { if (event.persisted) location.reload(); });
let view, bookings = [], subject = '', day = '', page = 1, sessionId, next, cursors = [0];
let version = 0, offset = 0, messageTimer, refreshTimer;
const now = () => Date.now() + offset;

async function api(path, body, requestKey) {
  const headers = {};
  if (body) headers['X-Seatwise'] = contextId || 'sign-in';
  if (requestKey) headers['Idempotency-Key'] = requestKey;
  const options = { headers, signal: AbortSignal.timeout(12000) };
  if (body) {
    headers['Content-Type'] = 'application/json';
    options.method = 'POST';
    options.body = JSON.stringify(body);
  }
  let response;
  try { response = await fetch('/api/' + path, options); }
  catch { throw Object.assign(new Error('Connection interrupted. Check My bookings before retrying.'), { code: 'disconnected' }); }
  const clock = response.headers.get('X-Server-Time');
  if (clock) offset = Number(clock) - Date.now();
  if (response.status === 204) return;
  const data = await response.json().catch(() => null);
  if (response.status === 401 && path !== 'login') {
    if (path === 'me') return null;
    clearSession();
    notify('Session expired. Sign in again to continue.');
    throw new Error('Sign in again to continue.');
  }
  if (!response.ok) {
    const message = data?.detail || (response.status === 403 ? 'Access denied. Refresh your session.' : 'Request failed. Please try again.');
    const retryAfter = Number(response.headers.get('Retry-After')) || 0;
    throw Object.assign(new Error(message), { status: response.status, code: data?.code, retryAfter });
  }
  if (!data) throw Object.assign(new Error('Incomplete response. Check My bookings.'), { code: 'disconnected' });
  return data;
}

function notify(text) {
  clearTimeout(messageTimer);
  $('#toast').textContent = text;
  $('#toast').hidden = false;
  messageTimer = setTimeout(() => $('#toast').hidden = true, 5500);
}

function clearSession() {
  user = contextId = sessionId = null;
  bookings = [];
  dialog.close();
  dialog.replaceChildren();
  history.replaceState(null, '', '#sessions');
  route();
}

function signIn() {
  modal('Sign in', `<p>Enter the one-time code issued by the local operator. Codes expire in ten minutes.</p>
    <label>Access code<input type="password" id="code" maxlength="32" required autocomplete="one-time-code" autofocus></label>
    <details><summary>Running the demo locally?</summary><p>In the project terminal run</p>
      <code>docker compose exec api dotnet Seatwise.Api.dll issue alex</code>
      <p>Use alex or jamie for students, or staff for reports.</p></details>`, 'Sign in', async () => {
    const input = $('#code');
    const code = input.value.trim();
    input.value = '';
    const session = await api('login', { code });
    changes.postMessage('changed');
    start(session);
  });
}

function start(session) {
  user = session?.account;
  contextId = session?.contextId;
  if (!user && location.hash === '#bookings') history.replaceState(null, '', '#sessions');
  route();
}

function route() {
  const staff = user === 'staff';
  view = staff ? 'staff' : user && location.hash === '#bookings' ? 'bookings' : 'sessions';
  page = 1;
  cursors = [0];
  const titles = {
    sessions: ['Exam sessions', 'Browse upcoming exams and reserve your seat.'],
    bookings: ['My bookings', 'Manage your seats, take an exam or retrieve a receipt.'],
    staff: ['Missing submissions', 'Confirmed students who have not yet submitted their answers.']
  };
  $('h1').textContent = titles[view][0];
  $('#intro').textContent = titles[view][1];
  document.title = 'Seatwise · ' + titles[view][0];
  $('.profile').innerHTML = user
    ? `<span id="avatar">${profiles[user].split(' ').map(v => v[0]).join('')}</span>
       <span id="identity">${profiles[user]}<small>${staff ? 'Staff' : 'Student'}</small></span>
       <button class="muted" data-action="logout">Sign out</button>`
    : '<button data-action="login">Sign in</button>';
  $('nav').innerHTML = (staff ? [['staff', 'report', 'Staff report']] :
    [['sessions', 'calendar', 'Exam sessions'], ...(user ? [['bookings', 'ticket', 'My bookings']] : [])])
    .map(([id, glyph, title]) => `<a href="#${id}" ${view === id ? 'aria-current="page"' : ''}>${icon(glyph, 18)}${title}</a>`).join('');
  dialog.close();
  dialog.replaceChildren();
  load();
}

function countdown() {
  for (const label of document.querySelectorAll('[data-until]')) {
    const seconds = Math.max(0, Math.ceil((Date.parse(label.dataset.until) - now()) / 1000));
    label.textContent = Math.floor(seconds/60) + ':' + String(seconds % 60).padStart(2, '0');
    if (!seconds) {
      label.removeAttribute('data-until');
      if (dialog.open && dialog.contains(label)) {
        dialog.close();
        notify('The hold timer ended. Check My bookings for the payment result.');
      }
      load(true);
    }
  }
}

async function load(quiet = false) {
  const current = ++version;
  clearTimeout(refreshTimer);
  if (!quiet) {
    $('#content').innerHTML = '<div class="empty">Loading…</div>';
    $('#pages').replaceChildren();
    $('#filters').replaceChildren();
  }
  try {
    if (view === 'staff') {
      const options = await api('staff/sessions');
      if (current !== version) return;
      if (!options.length) {
        sessionId = null;
        $('#filters').replaceChildren();
        $('#pages').replaceChildren();
        $('#content').innerHTML = '<div class="empty">No sessions to report on yet. <button data-action="refresh">Refresh</button></div>';
        return;
      }
      if (!options.some(option => option.id === sessionId)) {
        sessionId = options[0].id;
        page = 1;
        cursors = [0];
      }
      const data = await api(`staff/sessions/${sessionId}/missing?after=${cursors[page-1]}`);
      if (current !== version) return;
      next = data.next;
      $('#filters').innerHTML = reportOptions(options, sessionId);
      $('#content').innerHTML = reportRows(data.items);
      $('#pages').innerHTML = pager(page, next);
      return;
    }
    const query = new URLSearchParams({ page });
    if (subject) query.set('subject', subject);
    if (day) query.set('date', day);
    const [history, catalog] = await Promise.all([user ? api('bookings') : [], view === 'sessions' && api('sessions?' + query)]);
    if (current !== version) return;
    bookings = history;
    const pending = bookings.some(b => b.status === 'pending');
    const active = b => ['held', 'pending', 'confirmed'].includes(b.status);
    if (catalog) {
      if (!quiet) $('#filters').innerHTML = filters(catalog.subjects, subject, day, catalog.total);
      else if ($('.count')) $('.count').textContent = catalog.total + (catalog.total === 1 ? ' session' : ' sessions');
      const cards = catalog.items.map(s => sessionCard(s, bookings.find(b => b.sessionId === s.id && active(b))));
      $('#content').innerHTML = cards.length ? '<div class="grid">' + cards.join('') + '</div>'
        : '<div class="empty">No matching exams. Try a different subject or date.</div>';
      const total = Math.ceil(catalog.total / catalog.size);
      $('#pages').innerHTML = pager(page, page < total, total);
    } else {
      const cards = bookings.map(b => bookingCard(b, now()));
      $('#content').innerHTML = cards.length ? '<div class="grid">' + cards.join('') + '</div>'
        : '<div class="empty">You have no bookings yet.</div>';
      countdown();
    }
    refreshTimer = setTimeout(() => load(true), pending ? 2000 + Math.random() * 400 : 30000 + Math.random() * 2000);
  } catch (error) {
    if (current !== version) return;
    $('#content').innerHTML = `<div class="empty">${escape(error.message)} <button data-action="refresh">Retry</button></div>`;
    if (error.status !== 403) refreshTimer = setTimeout(() => load(), Math.max(10, error.retryAfter || 0) * 1000 + Math.random() * 2000);
  }
}

function modal(title, content, action, confirm) {
  dialog.innerHTML = `<form><div class="row"><h2 id="title">${title}</h2><button class="link" type="button" aria-label="Close" data-action="close">${icon('close', 22)}</button></div>
    ${content}<div id="error" role="alert"></div><button class="primary">${action}</button></form>`;
  dialog.showModal();
  $('dialog form').onsubmit = async event => {
    event.preventDefault();
    const button = $('dialog .primary');
    if (button.disabled) return;
    button.disabled = true;
    try { await confirm(); }
    catch (error) {
      if (dialog.open) $('#error').textContent = error.message;
      else notify(error.message);
      load(true);
    } finally { button.disabled = false; }
  };
}

function pay(b) {
  const key = crypto.randomUUID();
  modal('Complete payment', `${details(b)}
    <p>Seat held for <strong data-until="${b.expiresAt}"></strong>. No real money is charged.</p>
    <p>The simulated provider will return the payment result. You can check its status under My bookings.</p>`, 'Pay $' + b.fee, async () => {
    const result = await api('bookings/' + b.id + '/pay', { attemptId: key });
    dialog.close();
    notify({ approved: 'Payment approved. Your booking is confirmed.', declined: 'Payment declined. Retry before your hold expires.',
      pending: 'Payment timed out. We will check the result automatically.', voided: 'Hold expired. No charge was made.' }[result.outcome]);
    if (view !== 'bookings') location.hash = 'bookings';
    else load();
  });
  countdown();
}

async function takeExam(booking) {
  const url = 'bookings/' + booking.id;
  const exam = await api(url + '/question');
  const key = crypto.randomUUID();
  let timer, saving = false, submitting = false, dirty = false;
  modal(escape(booking.subject), `<p>${escape(exam.question)}</p>
    <label>Your answer<textarea required maxlength="4000" rows="6" autocomplete="off"></textarea></label>
    <span id="save" role="status"></span>
    <p>Final submission. You cannot edit your answer afterwards.</p>`, 'Submit answer', async () => {
    submitting = true;
    clearTimeout(timer);
    try {
      const result = await api(url + '/submit', { answer: field.value }, key);
      dialog.close();
      receipt(result.receipt);
      load();
    } finally {
      submitting = false;
      if (dirty && field.isConnected) schedule();
    }
  });
  const field = $('textarea');
  const status = $('#save');
  field.value = exam.draft || '';
  status.textContent = exam.revision ? 'Saved draft restored.' : 'Drafts save here while the exam is open.';
  async function sendDraft(answer) {
    const key = crypto.randomUUID();
    const body = { answer, revision: exam.revision };
    try {
      return await api(url + '/draft', body, key);
    } catch (error) {
      // If the response was lost, retry the same revision and key just once.
      if (!['disconnected', 'database_busy', 'service_busy', 'rate_limited'].includes(error.code)) throw error;
      status.textContent = 'Save interrupted. Retrying…';
      await new Promise(resolve => setTimeout(resolve, (error.retryAfter || 2) * 1000 + Math.random() * 500));
      if (!field.isConnected || submitting) throw error;
      return api(url + '/draft', body, key);
    }
  }
  async function save() {
    if (!field.isConnected || submitting || saving) return;
    saving = true;
    const answer = field.value;
    status.textContent = 'Saving draft…';
    try {
      const saved = await sendDraft(answer);
      exam.revision = saved.revision;
      dirty = field.value !== answer;
      status.textContent = 'Draft saved. Not submitted yet.';
    } catch (error) {
      status.textContent = 'Save not confirmed. ' + error.message;
    } finally {
      saving = false;
      if (field.value !== answer) schedule();
    }
  }
  function schedule() {
    dirty = true;
    clearTimeout(timer);
    status.textContent = 'Unsaved changes';
    timer = setTimeout(save, 1800);
  }
  field.addEventListener('input', schedule);
  const warn = event => {
    if (dirty) { event.preventDefault(); event.returnValue = true; }
  };
  window.addEventListener('beforeunload', warn);
  dialog.addEventListener('close', () => {
    clearTimeout(timer);
    window.removeEventListener('beforeunload', warn);
  }, { once: true });
}

function receipt(code) {
  modal('Submission receipt', `<p>Submission recorded. Keep this reference for your records.</p>
    <code>${escape(code)}</code><p>You can retrieve it from My bookings at any time.</p>`, 'Done', () => dialog.close());
}

async function action(name, id) {
  const b = bookings.find(item => item.id === id);
  switch (name) {
    case 'login': signIn(); break;
    case 'logout':
      await api('logout', {});
      changes.postMessage('changed');
      clearSession();
      break;
    case 'hold': {
      if (!user) { signIn(); break; }
      const result = await api('sessions/' + id + '/hold', {}, crypto.randomUUID());
      const history = await api('bookings');
      const held = history.find(item => item.id === result.id);
      if (held?.status === 'held') pay(held);
      load(true);
      break;
    }
    case 'pay': pay(b); break;
    case 'cancel':
      modal('Cancel booking?', `<p>Release your ${escape(b.subject)} seat? ${b.status === 'confirmed' ? 'The simulated fee is non-refundable.' : ''}</p>`,
        'Release seat', async () => {
          await api('bookings/' + id + '/cancel', {});
          dialog.close();
          notify('Booking cancelled. Seat released.');
          load();
        });
      break;
    case 'answer': await takeExam(b); break;
    case 'receipt': receipt(b.receipt); break;
    case 'close': dialog.close(); break;
    case 'clear': subject = day = ''; page = 1; load(); break;
    case 'next':
      if (view === 'staff') cursors[page] = next;
      page++;
      load();
      break;
    case 'prev': page--; load(); break;
    case 'page': page = Number(id); load(); break;
    case 'refresh': load(); break;
  }
}

document.addEventListener('click', async event => {
  const button = event.target.closest('[data-action]');
  if (!button || button.disabled) return;
  button.disabled = true;
  try { await action(button.dataset.action, button.dataset.id); }
  catch (error) { notify(error.message); load(true); }
  finally { button.disabled = false; }
});
document.addEventListener('change', event => {
  const { id, value } = event.target;
  if (id === 'subject') subject = value;
  else if (id === 'date') day = value;
  else if (id === 'session') sessionId = Number(value);
  else return;
  page = 1;
  cursors = [0];
  load();
});
document.addEventListener('click', event => {
  if (event.target.id === 'date' && event.target.showPicker) event.target.showPicker();
});
window.addEventListener('hashchange', route);
setInterval(countdown, 1000);
dialog.addEventListener('close', () => { if (!dialog.open) dialog.replaceChildren(); });
api('me').then(start).catch(error => {
  notify(error.message);
  start(null);
});
