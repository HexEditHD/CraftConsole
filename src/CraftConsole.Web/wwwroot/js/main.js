// App shell for CYANOTYPE: ruled sidebar, drawing title block carrying
// the readings and server controls in its own cells, hash router.
import { h, icon, toast } from './ui.js';
import { api } from './api.js';
import { connectSse, emit, on } from './bus.js';
import { state, initStore, isAdmin } from './store.js';
import { createServerControls } from './components/server-controls.js';
import { createVitals } from './components/vitals.js';
import { createServerSwitch } from './components/server-switch.js';

import dashboard from './views/dashboard.js';
import consoleView from './views/console.js';
import players from './views/players.js';
import issues from './views/issues.js';
import server from './views/server.js';
import plugins from './views/plugins.js';
import editor from './views/editor.js';
import backups from './views/backups.js';
import scheduler from './views/scheduler.js';
import settings from './views/settings.js';

const ROUTES = [dashboard, consoleView, players, issues, server, plugins, editor, backups, scheduler, settings];

// These views are entirely gated on Admin-only endpoints server-side — every
// action on them would 403 for an Operator, so there's nothing useful to show.
const ADMIN_ONLY_VIEWS = new Set(['server', 'plugins', 'editor', 'scheduler', 'settings']);

// Route ids stay as they always were (dashboard/scheduler/editor); only the
// labels shown to the user differ (Health/Tasks/Files).
const NAV_GROUPS = [
  { label: 'Operate',   ids: ['console', 'dashboard', 'players', 'issues'] },
  { label: 'Configure', ids: ['server', 'plugins', 'editor'] },
  { label: 'Automate',  ids: ['backups', 'scheduler', 'settings'] },
];

// The phone bar can't hold ten destinations: these get a tab and everything else
// the user may open sits behind "More". Operators can't open Server, so Issues
// takes its place.
const PHONE_ADMIN    = ['console', 'dashboard', 'players', 'server'];
const PHONE_OPERATOR = ['console', 'dashboard', 'players', 'issues'];

let activeCleanup = null;
let navBadges = [];
let vitals, controls, serverSwitch;

// ── Sidebar ─────────────────────────────────────────────────────────────
function buildNav() {
  const nav = document.getElementById('nav');
  nav.innerHTML = '';
  navBadges = [];
  const admin = isAdmin();

  for (const group of NAV_GROUPS) {
    const routes = group.ids
      .map(id => ROUTES.find(r => r.id === id))
      .filter(r => r && (!ADMIN_ONLY_VIEWS.has(r.id) || admin));

    if (!routes.length) continue; // Configure is entirely admin-only

    nav.append(h('div', { class: 'nav-group-label' }, group.label));

    for (const route of routes) {
      const item = h('button', {
        class: 'nav-item', id: `nav-${route.id}`,
        onclick: () => { location.hash = `#/${route.id}`; },
      }, icon(route.icon), h('span', {}, route.title));

      if (route.id === 'issues') {
        item.append(issueBadge());
      }
      nav.append(item);
    }
  }
}

function issueBadge() {
  const badge = h('span', { class: 'count', style: { display: 'none' } }, '0');
  navBadges.push(badge);
  return badge;
}

function buildPhoneNav() {
  const nav = document.getElementById('mobile-nav');
  const more = document.getElementById('mobile-more');
  const admin = isAdmin();
  const tabs = admin ? PHONE_ADMIN : PHONE_OPERATOR;
  const rest = NAV_GROUPS.flatMap(g => g.ids)
    .filter(id => !tabs.includes(id) && (admin || !ADMIN_ONLY_VIEWS.has(id)));
  const find = id => ROUTES.find(r => r.id === id);

  const moreBtn = h('button', {
    class: 'mnav-item', id: 'mnav-more', 'aria-expanded': 'false', 'aria-controls': 'mobile-more',
    onclick: () => setOpen(!more.classList.contains('open')),
  }, icon('more'), h('span', { class: 'lbl' }, 'More'), rest.includes('issues') ? issueBadge() : null);

  nav.replaceChildren(
    ...tabs.map(find).map(route => h('button', {
      class: 'mnav-item', id: `mnav-${route.id}`,
      onclick: () => { location.hash = `#/${route.id}`; },
    }, icon(route.icon), h('span', { class: 'lbl' }, route.title), route.id === 'issues' ? issueBadge() : null)),
    moreBtn);

  more.replaceChildren(
    ...rest.map(find).map(route => h('button', {
      class: 'nav-item', id: `more-${route.id}`,
      onclick: () => { setOpen(false); location.hash = `#/${route.id}`; },
    }, icon(route.icon), h('span', {}, route.title), route.id === 'issues' ? issueBadge() : null)),
    h('button', { class: 'nav-item signout', onclick: signOut }, icon('power'), h('span', {}, 'Sign out')));

  function setOpen(open) {
    more.classList.toggle('open', open);
    moreBtn.setAttribute('aria-expanded', String(open));
  }
  document.addEventListener('click', e => {
    if (!more.contains(e.target) && !moreBtn.contains(e.target)) setOpen(false);
  });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape' || !more.classList.contains('open')) return;
    setOpen(false);
    moreBtn.focus();
  });
  window.addEventListener('hashchange', () => setOpen(false));
}

function syncIssueBadges() {
  const count = state.issues.length;
  const text = count > 99 ? '99+' : String(count);
  for (const b of navBadges) {
    b.textContent = text;
    b.style.display = count > 0 ? '' : 'none';
  }
}

// ── Router ──────────────────────────────────────────────────────────────
function currentView() {
  const id = location.hash.replace(/^#\//, '') || 'dashboard';
  return ROUTES.find(r => r.id === id) ?? ROUTES[0];
}

function route() {
  let view = currentView();

  if (ADMIN_ONLY_VIEWS.has(view.id) && !isAdmin()) {
    toast('That page needs an admin account.', 'err');
    location.hash = '#/dashboard';
    view = dashboard;
  }

  activeCleanup?.();
  activeCleanup = null;

  document.querySelectorAll('.nav-item, .mnav-item').forEach(el => el.classList.remove('active'));
  document.getElementById(`nav-${view.id}`)?.classList.add('active');
  (document.getElementById(`mnav-${view.id}`) ?? document.getElementById('mnav-more'))?.classList.add('active');
  document.getElementById(`more-${view.id}`)?.classList.add('active');

  document.getElementById('page-title').textContent = view.title;
  syncSubtitle(view);

  const outlet = document.getElementById('view');
  outlet.innerHTML = '';
  activeCleanup = view.render(outlet) ?? null;

  // Restart the entrance animation on every route change — removing and
  // re-adding with a reflow between restarts it even when the class didn't
  // change from the previous route.
  outlet.classList.remove('view-in');
  void outlet.offsetWidth;
  outlet.classList.add('view-in');
}

function syncSubtitle(view) {
  const el = document.getElementById('page-sub');
  el.textContent = typeof view.subtitle === 'function' ? view.subtitle() : (view.subtitle ?? '');
}

// ── Masthead ────────────────────────────────────────────────────────────
function buildTopbar() {
  document.getElementById('brand-icon').append(icon('cube'));

  serverSwitch = createServerSwitch();
  document.getElementById('server-switch').replaceWith(serverSwitch.el);
  serverSwitch.el.id = 'server-switch';

  vitals = createVitals();
  document.getElementById('readings').replaceWith(vitals.el);
  vitals.el.id = 'readings';

  controls = createServerControls();
  document.getElementById('controls').replaceWith(controls.el);
  controls.el.id = 'controls';

  syncShell();
}

function syncShell() {
  serverSwitch?.sync();
  vitals?.sync();
  controls?.sync();
  syncIssueBadges();
  syncEulaBanner(state.status?.eulaRequired === true);
  syncSubtitle(currentView());
}

// ── Server context switch ──────────────────────────────────────────────
// store.js has already re-hydrated state for the newly current server by the
// time this fires; a full re-render is the simplest way to guarantee every
// view drops whatever it had for the old one rather than trying to patch
// each view's internal state individually.
function onServerSwitched() {
  route();
  syncShell();
}

// ── EULA banner ─────────────────────────────────────────────────────────
let eulaDismissed = false;

function syncEulaBanner(required) {
  const slot = document.getElementById('banner-slot');
  const existing = slot.querySelector('.banner');
  if (!required) { eulaDismissed = false; existing?.remove(); return; }
  if (existing || eulaDismissed) return;

  slot.append(h('div', { class: 'banner' },
    icon('warning'),
    h('span', {}, 'Mojang requires accepting the Minecraft EULA before this server can run.'),
    h('span', { class: 'spacer' }),
    h('button', {
      class: 'btn sm primary',
      onclick: async function () {
        this.disabled = true;
        try {
          await api.post('/api/server/eula/accept');
          toast('EULA accepted — start the server again.');
        } catch (err) { toast(err.message, 'err'); this.disabled = false; }
      },
    }, 'Accept EULA'),
    h('button', {
      class: 'btn sm ghost',
      onclick: () => { eulaDismissed = true; slot.querySelector('.banner')?.remove(); },
    }, 'Later')));
}

// ── Connection ──────────────────────────────────────────────────────────
function syncConn() {
  const dot = document.getElementById('conn');
  const label = document.getElementById('conn-label');
  dot.className = `conn ${state.connected ? 'ok' : 'bad'}`;
  dot.title = state.connected ? 'Live connection to CraftConsole' : 'Reconnecting…';
  label.textContent = state.connected ? 'Live' : 'Reconnecting…';
}

// ── Sign out ────────────────────────────────────────────────────────────
async function signOut() {
  try { await api.post('/api/auth/logout'); } catch { /* clearing the cookie server-side is best-effort */ }
  location.reload();
}

function buildSignOut() {
  const btn = document.getElementById('signout');
  btn.append(icon('power'));
  if (state.session) btn.title = `Signed in as ${state.session.username} (${state.session.role}) — click to sign out`;
  btn.addEventListener('click', signOut);
}

/** A fresh install has no profiles, so a server left running would otherwise go unnoticed. */
async function announceRunningServers() {
  if (!isAdmin()) return;
  let found;
  try { found = (await api.get('/api/running-servers')).servers.filter(s => !s.problem); }
  catch { return; }
  if (!found.length || location.hash.startsWith('#/server')) return;
  toast(found.length === 1
    ? `A Minecraft server is already running in “${found[0].name}”`
    : `${found.length} Minecraft servers are already running`, 'info', undefined,
  { label: 'Show', onClick: () => { location.hash = '#/server'; } });
}

// ── Boot ────────────────────────────────────────────────────────────────
(async function boot() {
  await initStore();
  buildNav();
  buildPhoneNav();
  buildTopbar();
  buildSignOut();
  syncIssueBadges();
  syncConn();

  on('store:status', syncShell);
  on('store:players', syncShell);
  on('store:metrics', () => vitals?.sync());
  on('store:issues', syncIssueBadges);
  on('store:conn', syncConn);
  on('store:servers', () => serverSwitch?.sync());
  on('store:switched', onServerSwitched);
  on('auto-restart', evt => {
    const name = state.servers.find(s => s.id === evt.serverId)?.name ?? 'Server';
    toast(`${name} crashed — restarting in ${evt.delaySeconds}s (attempt ${evt.attempt})`, 'err');
  });
  // Shown for any server, not just the current one: someone waiting at a
  // "not white-listed" screen is waiting whichever server you're looking at.
  on('whitelist-rejected', evt => {
    const other = evt.serverId !== state.currentServerId
      ? ` on ${state.servers.find(s => s.id === evt.serverId)?.name ?? 'another server'}` : '';
    toast(`${evt.username} tried to join${other} but isn’t whitelisted`, 'info', undefined, {
      label: 'Add to whitelist',
      onClick: async () => {
        try {
          await api.post(`/api/servers/${evt.serverId}/players/whitelist/add`, { target: evt.username });
          toast(`Whitelisted ${evt.username} — they can join now`);
          emit('whitelist-changed', { serverId: evt.serverId });
        } catch (err) { toast(err.message, 'err'); }
      },
    });
  });

  connectSse();
  announceRunningServers();

  window.addEventListener('hashchange', route);
  route();
})();
