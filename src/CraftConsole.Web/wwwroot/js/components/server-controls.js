// Start/Stop + Restart for the active server, with capability gating.
// Shared by the strip and the Server view so the gating and post-start
// navigation only live in one place.
import { h, icon, toast, confirmDialog } from '../ui.js';
import { api } from '../api.js';
import { state } from '../store.js';

export async function restartServer() {
  if (!await confirmDialog('Restart server', 'Restart the Minecraft server now? Connected players will be disconnected.', { okLabel: 'Restart' }))
    return;
  try {
    toast('Restarting server…');
    await api.post('/api/server/restart');
  } catch (err) { toast(err.message, 'err'); }
}

/** Starts a server, the active one by default. Resolves false if the user decided against it. */
export async function startServer(body = {}) {
  try {
    await api.post('/api/server/start', body);
  } catch (err) {
    if (err.code !== 'unfinished-restore') throw err;
    if (!await confirmDialog('Unfinished restore',
      `${err.message} If you start anyway, the panel will treat this world as good and won’t ask again.`,
      { danger: true, okLabel: 'Start anyway' })) return false;
    await api.post('/api/server/start', { ...body, acceptUnfinishedRestore: true });
  }
  toast('Server starting…');
  location.hash = '#/console';
  return true;
}

export function createServerControls() {
  const toggleIcon = h('span', {});
  const toggleLabel = h('span', {}, 'Start');
  const toggleBtn = h('button', {
    class: 'btn primary',
    onclick: () => (toggleBtn.dataset.running === 'true' ? stop() : start()),
  }, toggleIcon, toggleLabel);

  const btnRestart = h('button', {
    class: 'btn icon-only', title: 'Restart', 'aria-label': 'Restart server', onclick: restartServer,
  }, icon('restart'));

  const el = h('div', { class: 'controls' }, toggleBtn, btnRestart);

  async function start() {
    toggleBtn.disabled = true;
    try {
      if (!await startServer()) sync();
    } catch (err) {
      toast(err.message, 'err');
      sync();
    }
  }

  async function stop() {
    if (!await confirmDialog('Stop server', 'Stop the Minecraft server? Connected players will be disconnected.', { danger: true, okLabel: 'Stop server' }))
      return;
    try {
      await api.post('/api/server/stop');
      toast('Stopping server…');
    } catch (err) { toast(err.message, 'err'); }
  }

  function sync() {
    const s = state.status;
    const status = s?.status ?? 'Stopped';
    // Defaults match a managed server, so the buttons behave exactly as before
    // until the first /api/status response actually carries capabilities.
    const caps = s?.capabilities ?? { canStart: true, canStop: true, canRestart: true };
    const running = status === 'Running';
    const busy = status === 'Starting' || status === 'Stopping';
    const isRcon = s?.profile?.mode === 'Rcon';

    toggleBtn.dataset.running = String(running);
    toggleBtn.className = running ? 'btn danger' : 'btn primary';
    toggleBtn.disabled = running ? !caps.canStop : (busy || !caps.canStart);
    toggleIcon.replaceChildren(icon(running ? 'stop' : 'play'));
    toggleLabel.textContent = running ? 'Stop' : (isRcon ? 'Connect' : 'Start');

    btnRestart.disabled = !running || !caps.canRestart;
    btnRestart.title = caps.canRestart
      ? 'Restart'
      : s?.attached
        ? 'The panel didn’t start this server and can’t stop it — stop it from where it was started'
        : 'This server is connected over RCON and can’t be restarted from here';
    toggleBtn.title = running && !caps.canStop ? btnRestart.title : '';
  }

  sync();
  return { el, sync };
}
