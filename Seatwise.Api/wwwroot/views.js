import { icon } from './icons.js';

export const $ = selector => document.querySelector(selector);
export const escape = value => String(value).replaceAll('&', '&amp;').replaceAll('<', '&lt;')
  .replaceAll('>', '&gt;').replaceAll('"', '&quot;');

const date = value => new Date(value).toLocaleDateString('en-US',
  { weekday: 'short', month: 'short', day: 'numeric', year: 'numeric', timeZone: 'UTC' });
const time = value => new Date(value).toLocaleTimeString('en-GB',
  { hour: '2-digit', minute: '2-digit', timeZone: 'UTC' });
const colors = { Mathematics: 'violet', Physics: 'blue', 'Computer Science': 'mint',
  Chemistry: 'orange', 'English Literature': 'pink', Biology: 'green' };

export function details(s) {
  return `<div class="subject"><span class="symbol ${colors[s.subject] || 'violet'}">${icon(s.subject, 23)}</span>
    <h2>${escape(s.subject)}</h2></div>
    <div class="meta">${icon('calendar')} ${date(s.startsAt)}</div>
    <div class="meta">${icon('clock')} ${time(s.startsAt)} – ${time(s.endsAt)} UTC${date(s.startsAt) !== date(s.endsAt) ? ' (+1 day)' : ''}</div>`;
}

export function sessionCard(s, booking) {
  const full = !s.available;
  const low = s.available <= s.capacity * 0.2;
  const action = booking ? `<a class="btn muted" href="#bookings">View booking ${icon('arrow')}</a>`
    : full ? '<button disabled>Fully booked</button>'
    : `<button data-action="hold" data-id="${s.id}">Hold seat ${icon('arrow')}</button>`;
  return `<article>${details(s)}
    <div class="availability ${full ? 'full' : low ? 'low' : ''}">
      <div class="row"><span><i></i>${full ? 'No seats left' : low ? 'Few seats left' : 'Available'}</span>
      <span><strong>${s.available}</strong> / ${s.capacity} seats left</span></div>
      <div class="meter"><div style="width:${100 * s.available / s.capacity}%"></div></div>
    </div>
    <div class="bottom"><strong>$${s.fee}</strong>${action}</div></article>`;
}

export function bookingCard(b, now) {
  const held = b.status === 'held';
  const pending = b.status === 'pending';
  const confirmed = b.status === 'confirmed';
  const upcoming = Date.parse(b.startsAt) > now;
  const label = b.receipt ? 'Submitted' : pending ? 'Payment pending' : b.status;
  const button = (action, text, cls = '') => `<button class="${cls}" data-action="${action}" data-id="${b.id}">${text}</button>`;
  let note = '';
  let actions = '';
  if (held || (confirmed && upcoming)) actions += button('cancel', 'Cancel', 'muted');
  if (held) {
    note = `${b.payment === 'declined' ? 'Payment declined. ' : ''}Hold expires in <strong data-until="${b.expiresAt}"></strong>`;
    actions += button('pay', 'Pay $' + b.fee);
  } else if (pending) note = 'Payment timed out. Checking automatically…';
  else if (b.receipt) {
    note = 'Your answers have been received.';
    actions = button('receipt', 'View receipt');
  } else if (b.question) {
    note = 'Exam open now. Submit once before it ends.';
    actions = button('answer', 'Take exam ' + icon('arrow'));
  } else if (confirmed) note = upcoming ? 'Your seat is confirmed.' : 'Exam closed. No submission.';
  else if (b.status === 'expired') note = 'Hold expired. No charge was made.';
  else note = 'Your seat was released.';
  return `<article>${details(b)}<div class="note">${note}</div>
    <div class="bottom"><span class="status ${b.status}">${label}</span><div class="actions">${actions}</div></div></article>`;
}

export function filters(subjects, subject, day, total) {
  return `<label class="field">${icon('book')}<select id="subject" aria-label="Filter by subject">
    <option value="">All subjects</option>
    ${subjects.map(s => `<option ${subject === s ? 'selected' : ''}>${escape(s)}</option>`).join('')}
    </select>${icon('down', 15)}</label>
    <label class="field">${icon('calendar')}<span>${day || 'All dates'}</span>${icon('down', 15)}
    <input id="date" type="date" value="${day}" aria-label="Filter by UTC date"></label>
    ${subject || day ? '<button class="link" data-action="clear">Clear filters</button>' : ''}
    <span class="count">${total} session${total === 1 ? '' : 's'}</span>`;
}

export function reportOptions(sessions, selected) {
  return `<label class="field wide">${icon('calendar')}<select id="session" aria-label="Exam session">
    ${sessions.map(s => `<option value="${s.id}" ${s.id === selected ? 'selected' : ''}>
      ${escape(s.subject)} · ${date(s.startsAt)} · ${time(s.startsAt)} UTC</option>`).join('')}
    </select>${icon('down')}</label><button data-action="refresh" class="muted">Refresh</button>`;
}

export function reportRows(rows) {
  if (!rows.length) return '<div class="empty">No confirmed students are awaiting submission.</div>';
  return `<div class="table"><table><thead><tr><th>Student ID</th><th>Name</th><th>Email</th></tr></thead>
    <tbody>${rows.map(s => `<tr><td>#${s.id}</td><td>${escape(s.name)}</td><td>${escape(s.email)}</td></tr>`).join('')}</tbody></table></div>`;
}

export function pager(page, next, total = 0) {
  if (page === 1 && !next) return '';
  const numbered = total && total < 10;
  return `<button aria-label="Previous page" data-action="prev" ${page === 1 ? 'disabled' : ''}>${icon('left')}</button>
    ${numbered ? Array.from({ length: total }, (_, i) =>
      `<button data-action="page" data-id="${i+1}" ${i+1 === page ? 'aria-current="page"' : ''}>${i+1}</button>`).join('') : 'Page ' + page}
    <button aria-label="Next page" data-action="next" ${next ? '' : 'disabled'}>${icon('right')}</button>`;
}
