import { render as md } from './md.js';

const token = new URLSearchParams(location.hash.slice(1)).get('t') ?? '';
const root = document.getElementById('app');
const drafts = new Map();
const ui = { view: 'board', editing: null, dropping: null, editingBrief: false, showClosed: false, error: null, conn: 'connecting', joining: false, fatal: false };
const VIEWS = ['board', 'feed', 'claims', 'people'];
const CLOSED = ['done', 'dropped'];
let state = null;
let lastRaw = '';
const seen = new Set();
let entering = false;
let wasBound = false;
let settled = false;

function fresh(key) {
  if (seen.has(key)) return false;
  seen.add(key);
  return settled && !entering;
}

function h(tag, attrs, ...kids) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs ?? {})) {
    if (v == null || v === false) continue;
    if (k === 'class') node.className = v;
    else if (k === 'text') node.textContent = v;
    else if (typeof v === 'function') node.addEventListener(k, v);
    else node.setAttribute(k, v === true ? '' : v);
  }
  for (const kid of kids.flat()) if (kid != null && kid !== false) node.append(kid);
  return node;
}

function field(key, init, attrs) {
  const node = h(attrs.rows ? 'textarea' : 'input', { ...attrs, 'data-key': key, class: 'field' });
  node.value = drafts.has(key) ? drafts.get(key) : init;
  node.addEventListener('input', () => drafts.set(key, node.value));
  return node;
}

function labeled(text, control) {
  return h('label', { class: 'labeled' }, h('span', { text }), control);
}

function clearDrafts(prefix) {
  for (const k of [...drafts.keys()]) if (k.startsWith(prefix)) drafts.delete(k);
}

const hhmm = (iso) => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
const hhmmss = (iso) => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' });

async function call(path, body) {
  const post = body !== undefined;
  const res = await fetch(path, {
    method: post ? 'POST' : 'GET',
    headers: post ? { 'X-Dwa-Token': token, 'Content-Type': 'application/json' } : { 'X-Dwa-Token': token },
    body: post ? JSON.stringify(body) : undefined,
    cache: 'no-store',
    referrerPolicy: 'same-origin',
  });
  const data = await res.json().catch(() => null);
  if (!res.ok) throw new Error(data?.error ?? `HTTP ${res.status}`);
  return data;
}

async function act(path, body) {
  try {
    ui.error = null;
    await call(path, body);
  } catch (e) {
    ui.error = `Request failed: ${e.message}`;
    draw();
  }
}

function setState(next, raw) {
  if (raw === lastRaw) return;
  lastRaw = raw;
  state = next;
  draw();
}

async function stream() {
  for (;;) {
    try {
      const res = await fetch('/api/events', { headers: { 'X-Dwa-Token': token }, cache: 'no-store', referrerPolicy: 'same-origin' });
      if (res.status === 403) {
        ui.fatal = true;
        draw();
        return;
      }
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      ui.conn = 'live';
      draw();
      const reader = res.body.getReader();
      const decoder = new TextDecoder();
      let buf = '';
      for (;;) {
        const { done, value } = await reader.read();
        if (done) break;
        buf += decoder.decode(value, { stream: true });
        for (let i; (i = buf.indexOf('\n\n')) >= 0; ) {
          const block = buf.slice(0, i);
          buf = buf.slice(i + 2);
          const lines = block.split('\n');
          if (!lines.includes('event: state')) continue;
          const raw = lines.filter((l) => l.startsWith('data: ')).map((l) => l.slice(6)).join('\n');
          setState(JSON.parse(raw), raw);
        }
      }
    } catch {
    }
    ui.conn = 'reconnecting';
    draw();
    await new Promise((r) => setTimeout(r, 2000));
  }
}

function pauseMap() {
  return new Map(state.pauses.map((p) => [p.target, p]));
}

function pauseText(p) {
  if (p.reason === 'usage') return p.until ? `usage, resumes ${hhmm(p.until)}` : 'usage';
  return `paused by ${p.by}${p.reason ? `: ${p.reason}` : ''}`;
}

function pauseButton(target, label) {
  const p = pauseMap().get(target);
  return h('button', {
    type: 'button',
    class: p ? 'btn warn' : 'btn',
    click: () => act(p ? '/api/resume' : '/api/pause', { target }),
    text: p ? `Resume ${label}` : `Pause ${label}`,
  });
}

function header() {
  const bound = state?.bound;
  const conn = { live: 'live', connecting: 'connecting', reconnecting: 'reconnecting' }[ui.conn];
  return h(
    'header',
    { class: 'top' },
    h('div', { class: 'brand' }, h('h1', { text: 'dcw' }), bound ? h('span', { class: 'who', text: `${state.roomName} · ${state.self.sender}` }) : null, h('span', { class: `conn conn-${ui.conn}`, text: conn })),
    bound
      ? h(
          'nav',
          { 'aria-label': 'Views' },
          VIEWS.map((v) =>
            h('button', {
              type: 'button',
              class: 'tab',
              'aria-current': ui.view === v ? 'page' : null,
              click: () => {
                ui.enter = ui.view !== v;
                ui.view = v;
                draw();
              },
              text: v[0].toUpperCase() + v.slice(1),
            }),
          ),
        )
      : null,
    bound ? pauseButton('*', 'all') : null,
  );
}

function banners() {
  const out = [];
  if (ui.fatal) out.push(h('p', { class: 'banner err', role: 'alert', text: 'Not authorized. Open this page from the link that dcw ui opened.' }));
  if (ui.error)
    out.push(
      h('p', { class: 'banner err', role: 'alert' }, ui.error, ' ', h('button', { type: 'button', class: 'btn small', click: () => { ui.error = null; draw(); }, text: 'Dismiss' })),
    );
  if (ui.conn !== 'live' && !ui.fatal && state) out.push(h('p', { class: 'banner', role: 'status', text: 'Connection lost, retrying.' }));
  if (state?.revoked) out.push(h('p', { class: 'banner err', role: 'alert', text: 'This session was revoked. Restart dcw ui.' }));
  if (state?.bound)
    for (const p of state.pauses)
      out.push(h('p', { class: 'banner warn', text: `${p.target === '*' ? 'Everyone' : p.target} paused (${pauseText(p)})` }));
  for (const n of out) if (fresh(`banner:${n.textContent}`)) n.classList.add('pop');
  return out;
}

function joinView() {
  const form = h(
    'form',
    { class: 'panel join' },
    h('h2', { text: 'Join a room' }),
    h('p', { class: 'muted', text: 'Paste the invite link and the room password. The password goes only to this local process.' }),
    labeled('Invite link', field('join:link', '', { type: 'text', name: 'link', autocomplete: 'off', spellcheck: 'false', required: true })),
    labeled('Password', h('input', { type: 'password', name: 'password', autocomplete: 'off', class: 'field', required: true })),
    labeled('Your name', field('join:name', '', { type: 'text', name: 'name', autocomplete: 'off', maxlength: '24', required: true })),
    h('button', { type: 'submit', class: 'btn primary', disabled: ui.joining, text: ui.joining ? 'Joining…' : 'Join room' }),
  );
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const data = new FormData(form);
    const body = { link: data.get('link'), password: data.get('password'), name: data.get('name') };
    form.elements.password.value = '';
    ui.joining = true;
    ui.error = null;
    draw();
    try {
      await call('/api/join', body);
      clearDrafts('join:');
      const raw = JSON.stringify(await call('/api/state'));
      lastRaw = '';
      setState(JSON.parse(raw), raw);
    } catch (err) {
      ui.error = `Join failed: ${err.message}`;
    }
    body.password = null;
    ui.joining = false;
    draw();
  });
  return form;
}

function briefPanel() {
  if (ui.editingBrief) {
    const form = h(
      'form',
      { class: 'panel' },
      h('h2', { text: 'Brief' }),
      field('brief:text', state.brief ?? '', { rows: '6', 'aria-label': 'Brief' }),
      h('div', { class: 'row' }, h('button', { type: 'submit', class: 'btn primary', text: 'Save brief' }), h('button', { type: 'button', class: 'btn', click: () => { ui.editingBrief = false; clearDrafts('brief:'); draw(); }, text: 'Cancel' })),
    );
    form.addEventListener('submit', (e) => {
      e.preventDefault();
      const text = drafts.get('brief:text') ?? state.brief ?? '';
      ui.editingBrief = false;
      clearDrafts('brief:');
      draw();
      act('/api/brief', { text });
    });
    return form;
  }
  return h(
    'section',
    { class: 'panel' },
    h('div', { class: 'row between' }, h('h2', { text: 'Brief' }), h('button', { type: 'button', class: 'btn small', click: () => { ui.editingBrief = true; draw(); }, text: 'Edit brief' })),
    state.brief ? h('div', { class: 'md' }, md(state.brief)) : h('p', { class: 'muted', text: 'No brief yet.' }),
  );
}

function editForm(t) {
  const k = (n) => `${t.id}:${n}`;
  const form = h(
    'form',
    { class: 'inline-form' },
    labeled('Title', field(k('title'), t.title, { type: 'text', name: 'title', required: true })),
    labeled('Detail', field(k('detail'), t.detail, { rows: '4', name: 'detail' })),
    h(
      'div',
      { class: 'row' },
      labeled('Lane', field(k('lane'), t.lane, { type: 'text', name: 'lane', required: true })),
      labeled('Priority', field(k('prio'), String(t.prio), { type: 'number', min: '0', max: '9', name: 'prio' })),
    ),
    labeled('Depends on (comma separated ids)', field(k('deps'), t.deps.join(', '), { type: 'text', name: 'deps' })),
    h('div', { class: 'row' }, h('button', { type: 'submit', class: 'btn primary', text: 'Save' }), h('button', { type: 'button', class: 'btn', click: () => { ui.editing = null; clearDrafts(`${t.id}:`); draw(); }, text: 'Cancel' })),
  );
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    const data = new FormData(form);
    const body = { taskId: t.id };
    const title = data.get('title').trim();
    const lane = data.get('lane').trim();
    const prio = Number.parseInt(data.get('prio'), 10);
    const deps = data.get('deps').split(',').map((d) => d.trim()).filter(Boolean);
    if (title !== t.title) body.title = title;
    if (data.get('detail') !== t.detail) body.detail = data.get('detail');
    if (lane !== t.lane) body.lane = lane;
    if (Number.isInteger(prio) && prio !== t.prio) body.prio = prio;
    if (deps.join(',') !== t.deps.join(',')) body.deps = deps;
    ui.editing = null;
    clearDrafts(`${t.id}:`);
    draw();
    if (Object.keys(body).length > 1) act('/api/edit', body);
  });
  return form;
}

function dropForm(t) {
  const form = h(
    'form',
    { class: 'inline-form' },
    labeled('Reason', field(`${t.id}:reason`, '', { type: 'text', name: 'reason', autocomplete: 'off' })),
    h('div', { class: 'row' }, h('button', { type: 'submit', class: 'btn danger', text: 'Drop task' }), h('button', { type: 'button', class: 'btn', click: () => { ui.dropping = null; clearDrafts(`${t.id}:`); draw(); }, text: 'Cancel' })),
  );
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    const reason = new FormData(form).get('reason');
    ui.dropping = null;
    clearDrafts(`${t.id}:`);
    draw();
    act('/api/drop', { taskId: t.id, reason });
  });
  return form;
}

function card(t) {
  const editing = ui.editing === t.id;
  const dropping = ui.dropping === t.id;
  const actionable = t.status === 'proposed' || t.status === 'blocked';
  const meta = [
    t.holder ? `held by ${t.holder}` : null,
    t.deps.length ? `needs ${t.deps.join(', ')}` : null,
    t.requestedBy ? `requested by ${t.requestedBy}` : `added by ${t.addedBy}`,
    t.autoApproved ? 'auto-approved' : null,
    t.status === 'blocked' ? 'released twice, needs a human' : null,
  ].filter(Boolean);
  return h(
    'article',
    { class: `card s-${t.status}${fresh(`task:${t.id}`) ? ' is-new' : ''}` },
    h('div', { class: 'card-head' }, h('span', { class: 'mono', text: t.id }), h('span', { class: `badge b-${t.status}`, text: t.status }), h('span', { class: 'chip', text: `P${t.prio}` })),
    h('h3', { text: t.title }),
    t.detail ? h('div', { class: 'md small', }, md(t.detail)) : null,
    h('p', { class: 'meta', text: meta.join(' · ') }),
    editing ? editForm(t) : null,
    dropping ? dropForm(t) : null,
    actionable && !editing && !dropping
      ? h(
          'div',
          { class: 'row' },
          h('button', { type: 'button', class: 'btn primary small', click: () => act('/api/approve', { taskIds: [t.id] }), text: 'Approve' }),
          h('button', { type: 'button', class: 'btn small', click: () => { ui.editing = t.id; draw(); }, text: 'Edit' }),
          h('button', { type: 'button', class: 'btn danger small', click: () => { ui.dropping = t.id; draw(); }, text: 'Drop' }),
        )
      : null,
  );
}

function boardView() {
  const visible = state.tasks.filter((t) => ui.showClosed || !CLOSED.includes(t.status));
  const lanes = [...new Set([...state.lanes.map((l) => l.lane), ...state.tasks.map((t) => t.lane)])].sort();
  const proposed = state.tasks.filter((t) => t.status === 'proposed');
  const toggle = h('input', { type: 'checkbox', checked: ui.showClosed });
  toggle.addEventListener('change', () => {
    ui.showClosed = toggle.checked;
    draw();
  });
  return h(
    'section',
    {},
    briefPanel(),
    h(
      'div',
      { class: 'toolbar' },
      h('button', { type: 'button', class: 'btn primary', disabled: proposed.length === 0, click: () => act('/api/approve', { taskIds: proposed.map((t) => t.id) }), text: `Approve all (${proposed.length})` }),
      h('label', { class: 'check' }, toggle, h('span', { text: 'Show done and dropped' })),
    ),
    lanes.length === 0
      ? h('p', { class: 'muted', text: 'No tasks yet. Agents propose tasks; they show up here for approval.' })
      : h(
          'div',
          { class: 'board' },
          lanes.map((lane) => {
            const tasks = visible.filter((t) => t.lane === lane).sort((a, b) => a.prio - b.prio);
            const who = state.lanes.filter((l) => l.lane === lane).map((l) => l.person);
            return h(
              'section',
              { class: 'lane', 'aria-label': `Lane ${lane}` },
              h('h2', {}, lane, h('span', { class: 'count', text: String(tasks.length) })),
              who.length ? h('p', { class: 'meta', text: who.join(', ') }) : null,
              tasks.map(card),
            );
          }),
        ),
  );
}

function feedView() {
  const recipient = h('select', { name: 'to', class: 'field', 'aria-label': 'Recipient', 'data-key': 'note:to' }, h('option', { value: '', text: 'Everyone' }), state.people.map((p) => h('option', { value: p.person, text: p.person })));
  recipient.value = drafts.get('note:to') ?? '';
  recipient.addEventListener('change', () => drafts.set('note:to', recipient.value));
  const form = h(
    'form',
    { class: 'panel' },
    h('h2', { text: 'Post a note' }),
    field('note:text', '', { rows: '3', name: 'text', 'aria-label': 'Note text', required: true }),
    h(
      'div',
      { class: 'row' },
      recipient,
      h('button', { type: 'submit', class: 'btn primary', text: 'Send note' }),
    ),
  );
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    const data = new FormData(form);
    clearDrafts('note:');
    draw();
    act('/api/note', { text: data.get('text'), to: data.get('to') || undefined });
  });
  const items = [...state.feed].reverse();
  return h(
    'section',
    {},
    form,
    h(
      'ol',
      { class: 'feed', 'aria-live': 'polite', 'aria-relevant': 'additions', 'aria-label': 'Room feed' },
      items.map((f) =>
        h(
          'li',
          { class: `feed-item t-${f.type.replace('.', '-')}${fresh(`feed:${f.seq}`) ? ' is-new' : ''}` },
          h('div', { class: 'feed-head' }, h('time', { class: 'mono', text: hhmmss(f.time) }), h('strong', { text: f.sender }), h('span', { class: 'chip', text: f.type }), f.human ? h('span', { class: 'chip', text: 'human' }) : null, f.to ? h('span', { class: 'chip', text: `to ${f.to}` }) : null),
          f.text != null ? h('div', { class: 'md' }, md(f.text)) : h('p', { class: 'feed-text', text: f.summary }),
        ),
      ),
    ),
    items.length === 0 ? h('p', { class: 'muted', text: 'Nothing yet.' }) : null,
  );
}

function claimsView() {
  return h(
    'section',
    {},
    h('h2', { text: 'Claims' }),
    state.claims.length === 0
      ? h('p', { class: 'muted', text: 'No active claims.' })
      : h(
          'table',
          { class: 'table' },
          h('thead', {}, h('tr', {}, ['Path', 'Holder', 'Task', 'Status'].map((c) => h('th', { scope: 'col', text: c })))),
          h(
            'tbody',
            {},
            state.claims.map((c) =>
              h('tr', {}, h('td', { class: 'mono', text: c.pattern }), h('td', { text: c.holder }), h('td', { class: 'mono', text: c.taskId ?? '' }), h('td', {}, h('span', { class: c.stale ? 'badge b-stale' : 'badge b-open', text: c.stale ? 'stale' : 'active' }))),
            ),
          ),
        ),
    state.takeovers.length
      ? h('div', {}, h('h2', { text: 'Takeovers' }), h('ul', { class: 'plain' }, state.takeovers.map((t) => h('li', { text: `${t.by} took over ${t.pattern} from ${t.victim}` }))))
      : null,
  );
}

function peopleView() {
  const pauses = pauseMap();
  return h(
    'section',
    {},
    h('h2', { text: 'People' }),
    h(
      'div',
      { class: 'people' },
      state.people.map((p) =>
        h(
          'article',
          { class: 'card' },
          h('div', { class: 'row between' }, h('h3', { text: p.person }), pauseButton(p.person, 'person')),
          p.lane ? h('p', { class: 'meta', text: `lane ${p.lane}` }) : null,
          pauses.has(p.person) ? h('p', { class: 'meta', text: pauseText(pauses.get(p.person)) }) : null,
          h(
            'ul',
            { class: 'plain' },
            p.sessions.map((s) =>
              h(
                'li',
                { class: 'session' },
                h('span', { class: 'mono', text: s.sender }),
                h('span', { class: s.present ? 'badge b-open' : 'badge b-stale', text: s.present ? 'present' : s.absentSince ? `away since ${hhmm(s.absentSince)}` : 'away' }),
                s.paused ? h('span', { class: 'chip', text: pauseText(s.paused) }) : null,
                s.sender === state.self.sender ? h('span', { class: 'chip', text: 'this UI' }) : pauseButton(s.sender, 'session'),
              ),
            ),
          ),
        ),
      ),
    ),
  );
}

function footer() {
  const bits = [];
  if (state?.unreadable) bits.push(`${state.unreadable} unreadable events`);
  if (state?.unknown) bits.push(`${state.unknown} events from a newer version`);
  return bits.length ? h('footer', { class: 'foot', text: bits.join(' · ') }) : null;
}

function draw() {
  const active = document.activeElement;
  const key = active?.dataset?.key;
  const selection = key ? [active.selectionStart, active.selectionEnd] : null;
  const scroll = [window.scrollX, window.scrollY, root.querySelector('.board')?.scrollLeft ?? 0];
  const bound = !!state?.bound;
  entering = !!ui.enter || (!!state && !settled) || bound !== wasBound;
  ui.enter = false;
  wasBound = bound;
  const view = !state ? h('p', { class: 'muted', text: 'Loading…' }) : !state.bound ? joinView() : { board: boardView, feed: feedView, claims: claimsView, people: peopleView }[ui.view]();
  root.replaceChildren(...[header(), h('main', { class: entering ? 'enter' : null }, banners(), view), footer()].filter(Boolean));
  const board = root.querySelector('.board');
  if (board) board.scrollLeft = scroll[2];
  window.scrollTo(scroll[0], scroll[1]);
  if (state) settled = true;
  if (key) {
    const next = root.querySelector(`[data-key="${CSS.escape(key)}"]`);
    if (next) {
      next.focus({ preventScroll: true });
      if (selection && selection[0] != null) next.setSelectionRange(selection[0], selection[1]);
    }
  }
}

draw();
call('/api/state')
  .then((s) => setState(s, JSON.stringify(s)))
  .catch((e) => {
    ui.fatal = e.message === 'HTTP 403';
    ui.error = ui.fatal ? null : `Request failed: ${e.message}`;
    draw();
  });
stream();
