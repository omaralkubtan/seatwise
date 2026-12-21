import { icon } from './icons.js';
import { $, escape, details, sessionCard, bookingCard, filters, reportOptions, reportRows, pager } from './views.js';

const dialog = $('dialog');
const profiles = { alex: 'Alex Morgan', jamie: 'Jamie Lee', staff: 'Robin Davis' };
let user = sessionStorage.getItem('profile') || 'alex';
let view, bookings = [], subject = '', day = '', page = 1, sessionId, next, cursors = [0];
let version = 0, offset = 0, messageTimer, refreshTimer;
const now = () => Date.now() + offset;

async function api(path, body) {
  const headers = { 'X-Demo-User': user };
  const options = { headers, signal: AbortSignal.timeout(12000) };
  if (body) {
    headers['Content-Type'] = 'application/json';
    options.method = 'POST';
    options.body = JSON.stringify(body);
  }
  let response;
  try { response = await fetch('/api/' + path, options); }
  catch { throw new Error('Connection interrupted. Check My bookings before retrying.'); }
  const clock = response.headers.get('X-Server-Time');
  if (clock) offset = Number(clock) - Date.now();
  if (response.status === 204) return;
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.detail || 'Request failed. Please try again.');
  return data;
}

function notify(text) {
  clearTimeout(messageTimer);
  $('#toast').textContent = text;
  $('#toast').hidden = false;
  messageTimer = setTimeout(() => $('#toast').hidden = true, 5500);
}

function route() {
  const staff = user === 'staff';
  view = staff ? 'staff' : location.hash === '#bookings' ? 'bookings' : 'sessions';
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
  $('#user').value = user;
  $('#identity').innerHTML = profiles[user] + '<small>' + (staff ? 'Staff' : 'Student') + ' · Demo</small>';
  $('#avatar').textContent = profiles[user].split(' ').map(v => v[0]).join('');
  $('nav').innerHTML = (staff ? [['staff', 'report', 'Staff report']] :
    [['sessions', 'calendar', 'Exam sessions'], ['bookings', 'ticket', 'My bookings']])
    .map(([id, glyph, title]) => `<a href="#${id}" ${view === id ? 'aria-current="page"' : ''}>${icon(glyph, 18)}${title}</a>`).join('');
  dialog.close();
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
        notify('Your hold expired. No charge was made.');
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
      sessionId ??= options[0].id;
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
    const [history, catalog] = await Promise.all([api('bookings'), view === 'sessions' && api('sessions?' + query)]);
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
    refreshTimer = setTimeout(() => load(true), pending ? 2000 : 30000);
  } catch (error) {
    if (current !== version) return;
    $('#content').innerHTML = `<div class="empty">${escape(error.message)} <button data-action="refresh">Retry</button></div>`;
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
    <label>Simulated payment result<select id="scenario">
      <option value="approve">Approve</option><option value="decline">Decline</option>
      <option value="late-approve">Timeout, then approve</option>
      <option value="late-decline">Timeout, then decline</option></select></label>`, 'Pay $' + b.fee, async () => {
    const result = await api('bookings/' + b.id + '/pay', { attemptId: key, scenario: $('#scenario').value });
    dialog.close();
    notify({ approved: 'Payment approved. Your booking is confirmed.', declined: 'Payment declined. Retry before your hold expires.',
      pending: 'Payment timed out. We will check the result automatically.', voided: 'Hold expired. No charge was made.' }[result.outcome]);
    if (view !== 'bookings') location.hash = 'bookings';
    else load();
  });
  countdown();
}

function receipt(code) {
  modal('Submission receipt', `<p>Submission recorded. Keep this reference for your records.</p>
    <code>${escape(code)}</code><p>You can retrieve it from My bookings at any time.</p>`, 'Done', () => dialog.close());
}

async function action(name, id) {
  const b = bookings.find(item => item.id === id);
  switch (name) {
    case 'hold': {
      const result = await api('sessions/' + id + '/hold', {});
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
    case 'answer':
      modal(escape(b.subject), `<p>${escape(b.question)}</p><label>Your answer<textarea required maxlength="4000" rows="6"></textarea></label>
        <p>Final submission. You cannot edit your answer afterwards.</p>`, 'Submit answer', async () => {
        const result = await api('bookings/' + id + '/submit', { answer: $('textarea').value });
        dialog.close();
        receipt(result.receipt);
        load();
      });
      break;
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
  if (id === 'user') {
    user = value;
    sessionStorage.setItem('profile', user);
    history.replaceState(null, '', user === 'staff' ? '#staff' : '#sessions');
    route();
    return;
  }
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
route();
