// Scheduler: recurring / event-driven tasks (commands, broadcasts, restarts).
import { h, icon, toast, confirmDialog, modal } from '../ui.js';
import { api } from '../api.js';
import { on } from '../bus.js';
import { state } from '../store.js';
import { commandSuggest } from '../components/command-suggest.js';

const TRIGGERS = [
  ['Interval', 'Every N seconds', 'Seconds between runs, e.g. 1800'],
  ['TimeCron', 'Daily at time', '24h time, e.g. 04:30'],
  ['PlayerJoin', 'When a player joins', ''],
  ['ServerReady', 'When the server is ready', ''],
];

const ACTIONS = [
  ['SendCommand', 'Run command', 'Console command, e.g. save-all — suggestions appear as you type, Tab to accept'],
  ['BroadcastMessage', 'Broadcast message', 'Message shown to all players'],
  ['RestartServer', 'Restart server', 'Warn players this many seconds before (0–3600, optional)'],
  ['RunBackup', 'Run backup job', ''],
];

const DAYS = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];

function triggerLabel(task) {
  switch (task.triggerType) {
    case 'Interval': return `every ${task.triggerValue}s`;
    case 'TimeCron': {
      const days = task.daysOfWeek ?? [];
      // Empty or all seven means every day.
      if (!days.length || days.length === 7) return `daily at ${task.triggerValue}`;
      const names = DAYS.filter(d => days.includes(d)).map(d => d.slice(0, 3));
      return `${names.join('/')} at ${task.triggerValue}`;
    }
    case 'PlayerJoin': return 'on player join';
    case 'ServerReady': return 'on server ready';
    default: return task.triggerType;
  }
}

function actionLabel(task, backupJobs = []) {
  switch (task.actionType) {
    case 'SendCommand': return `/${task.actionValue}`;
    case 'BroadcastMessage': return `say “${task.actionValue}”`;
    case 'RestartServer': return task.actionValue ? `restart server (${task.actionValue}s warning)` : 'restart server';
    case 'RunBackup': {
      const job = backupJobs.find(j => j.id === task.actionValue);
      return job ? `run backup “${job.name}”` : 'run backup (job no longer exists)';
    }
    default: return task.actionType;
  }
}

/** Why a trigger/action can't fire against the active server, or null if it's fine. */
function unsupportedReason(value, kind) {
  const caps = state.status?.capabilities;
  if (!caps) return null;
  // PlayerJoin still fires over RCON — it's polled and synthesized (see
  // RconMinecraftServer) — but ServerReady needs the literal "Done (…)!" line
  // from a real log stream, which RCON never has.
  if (kind === 'trigger' && value === 'ServerReady' && !caps.hasConsoleStream)
    return 'Needs a console stream — not available over RCON.';
  if (kind === 'action' && value === 'RestartServer' && !caps.canRestart)
    return state.status?.attached
      ? 'The panel didn’t start this server and can’t restart it.'
      : 'This server is connected over RCON and can’t be restarted from here.';
  return null;
}

export default {
  id: 'scheduler',
  title: 'Tasks',
  subtitle: 'Scheduled triggers and actions',
  icon: 'clock',

  render(el) {
    let tasks = [];
    let backupJobs = [];
    let scope = 'this'; // 'this' = current server only, 'all' = every server

    // A task saved without a server follows the active one (see SchedulerService).
    const taskServerId = task => task.serverId ?? state.currentServerId;
    const serverName = task => {
      const id = taskServerId(task);
      return state.servers.find(s => s.id === id)?.name ?? 'unknown server';
    };

    const scopeSelect = h('select', {
      class: 'select', 'aria-label': 'Show tasks for',
      onchange: e => { scope = e.target.value; build(); },
    },
      h('option', { value: 'this' }, 'This server'),
      h('option', { value: 'all' }, 'All servers'));

    const list = h('div');
    el.append(
      h('div', { class: 'view-head' },
        h('span', { class: 'sub' }, 'Tasks fire while the panel is running; command actions need a running server.'),
        h('span', { class: 'spacer' }),
        scopeSelect,
        h('button', { class: 'btn sm primary', onclick: () => openEditor(null) }, icon('plus'), 'New task')),
      list);

    async function load() {
      try { tasks = (await api.get('/api/tasks')).tasks ?? []; }
      catch { tasks = []; }
      try { backupJobs = (await api.get('/api/backups')).jobs ?? []; }
      catch { backupJobs = []; }
      build();
    }

    function build() {
      list.innerHTML = '';
      const shown = scope === 'all' ? tasks : tasks.filter(t => taskServerId(t) === state.currentServerId);
      if (!shown.length) {
        list.append(h('div', { class: 'card' }, h('div', { class: 'empty' },
          icon('clock'),
          h('div', { class: 'empty-title' }, tasks.length ? 'No tasks for this server' : 'No scheduled tasks'),
          h('div', { class: 'empty-sub' }, tasks.length
            ? 'Switch the filter to “All servers” to see tasks on other servers.'
            : 'Automate saves, broadcasts, and restarts — on an interval, at a set time, or on game events.'))));
        return;
      }

      list.append(h('div', { class: 'table-wrap' }, h('table', { class: 'table' },
        h('thead', {}, h('tr', {},
          h('th', { style: { width: '46px' } }, 'On'),
          h('th', {}, 'Task'), h('th', {}, 'Server'), h('th', {}, 'Trigger'), h('th', {}, 'Action'), h('th', {}))),
        h('tbody', {}, shown.map(task => {
          const triggerWarn = unsupportedReason(task.triggerType, 'trigger');
          const actionWarn = unsupportedReason(task.actionType, 'action');
          return h('tr', { style: task.isEnabled ? null : { opacity: .55 } },
            h('td', {},
              h('label', { class: 'switch', title: task.isEnabled ? 'Enabled' : 'Disabled' },
                h('input', {
                  type: 'checkbox', checked: task.isEnabled,
                  role: 'switch', 'aria-checked': String(task.isEnabled),
                  'aria-label': `${task.isEnabled ? 'Disable' : 'Enable'} “${task.name}”`,
                  onchange: e => toggle(task, e.target.checked),
                }),
                h('span', { class: 'track' }))),
            h('td', { style: { fontWeight: 600 } }, task.name,
              task.isEnabled ? null : h('span', { class: 'tag warn', style: { marginLeft: '6px' } }, 'Disabled')),
            h('td', { class: 'small' }, serverName(task)),
            h('td', {}, h('span', { class: 'tag' }, triggerLabel(task)),
              triggerWarn ? h('span', { class: 'tag warn', style: { marginLeft: '6px' }, title: triggerWarn }, '!') : null),
            h('td', { class: 'mono small dim' }, actionLabel(task, backupJobs),
              actionWarn ? h('span', { class: 'tag warn', style: { marginLeft: '6px' }, title: actionWarn }, '!') : null),
            h('td', {}, h('div', { class: 'actions' },
              h('button', {
                class: 'btn sm', title: 'Run once now',
                onclick: async () => {
                  try { await api.post(`/api/tasks/${task.id}/run`); toast(`Ran “${task.name}”`); }
                  catch (err) { toast(err.message, 'err'); }
                },
              }, icon('play'), 'Run'),
              h('button', { class: 'btn sm icon-only', title: 'Edit', 'aria-label': `Edit “${task.name}”`, onclick: () => openEditor(task) }, icon('pencil')),
              h('button', {
                class: 'btn sm icon-only danger', title: 'Delete', 'aria-label': `Delete “${task.name}”`,
                onclick: async () => {
                  if (!await confirmDialog('Delete task', `Delete “${task.name}”?`, { danger: true, okLabel: 'Delete' })) return;
                  await api.del(`/api/tasks/${task.id}`);
                },
              }, icon('trash')))));
        })))));
    }

    async function toggle(task, enabled) {
      try { await api.post(`/api/tasks/${task.id}/enabled`, { enabled }); }
      catch (err) { toast(err.message, 'err'); build(); }
    }

    function openEditor(task) {
      const isNew = !task;
      const f = {
        name: h('input', { class: 'input', value: task?.name ?? '' , placeholder: 'e.g. Autosave'}),
        triggerType: h('select', { class: 'select' },
          TRIGGERS.map(([v, label]) => h('option', {
            value: v, selected: (task?.triggerType ?? 'Interval') === v, disabled: !!unsupportedReason(v, 'trigger'),
          }, unsupportedReason(v, 'trigger') ? `${label} (unavailable)` : label))),
        triggerValue: h('input', { class: 'input', value: task?.triggerValue ?? '' }),
        actionType: h('select', { class: 'select' },
          ACTIONS.map(([v, label]) => h('option', {
            value: v, selected: (task?.actionType ?? 'SendCommand') === v, disabled: !!unsupportedReason(v, 'action'),
          }, unsupportedReason(v, 'action') ? `${label} (unavailable)` : label))),
        actionValue: h('input', { class: 'input', value: task?.actionValue ?? '' }),
        backupJob: h('select', { class: 'select' },
          backupJobs.length
            ? backupJobs.map(j => h('option', {
                value: j.id, selected: task?.actionType === 'RunBackup' && task?.actionValue === j.id,
              }, j.name))
            : h('option', { value: '', disabled: true }, 'No backup jobs exist yet — create one in Backups first')),
        server: h('select', { class: 'select' },
          state.servers.map(s => h('option', {
            value: s.id, selected: s.id === (task ? taskServerId(task) : state.currentServerId),
          }, s.name))),
      };

      // The value field is shared by several actions; only commands autocomplete.
      const isCommand = () => f.actionType.value === 'SendCommand';
      const suggest = commandSuggest(f.actionValue, { bare: true, enabled: isCommand });
      f.actionValue.addEventListener('keydown', suggest.handleKey);
      const actionValueRow = h('div', { class: 'suggest-wrap' }, suggest.el, f.actionValue);

      // Day chips for daily tasks; none selected means every day.
      const pickedDays = new Set(task?.daysOfWeek ?? []);
      const dayRow = h('div', { class: 'quick-chips', style: { marginTop: '6px' } },
        DAYS.map(d => {
          const chip = h('button', {
            type: 'button', class: 'btn sm', 'aria-pressed': String(pickedDays.has(d)),
            onclick: () => {
              if (pickedDays.has(d)) pickedDays.delete(d); else pickedDays.add(d);
              chip.classList.toggle('primary', pickedDays.has(d));
              chip.setAttribute('aria-pressed', String(pickedDays.has(d)));
            },
          }, d.slice(0, 3));
          chip.classList.toggle('primary', pickedDays.has(d));
          return chip;
        }));
      const dayHint = h('span', { class: 'hint' }, 'Days to run on — none selected means every day.');
      const triggerHint = h('span', { class: 'hint' });
      const actionHint = h('span', { class: 'hint' });

      const syncHints = () => {
        const trig = TRIGGERS.find(t => t[0] === f.triggerType.value);
        const act = ACTIONS.find(a => a[0] === f.actionType.value);
        const isBackup = f.actionType.value === 'RunBackup';
        triggerHint.textContent = unsupportedReason(f.triggerType.value, 'trigger') ?? trig?.[2] ?? '';
        f.triggerValue.style.display = trig?.[2] ? '' : 'none';
        const isCron = f.triggerType.value === 'TimeCron';
        dayRow.style.display = isCron ? '' : 'none';
        dayHint.style.display = isCron ? '' : 'none';
        let actHint = unsupportedReason(f.actionType.value, 'action') ?? act?.[2] ?? '';
        if (f.triggerType.value === 'PlayerJoin' && ['SendCommand', 'BroadcastMessage'].includes(f.actionType.value))
          actHint += ' Use {player} for the joining player’s name.';
        actionHint.textContent = actHint;
        actionValueRow.style.display = !isBackup && act?.[2] ? '' : 'none';
        f.backupJob.style.display = isBackup ? '' : 'none';
      };
      f.triggerType.addEventListener('change', syncHints);
      f.actionType.addEventListener('change', syncHints);
      syncHints();

      modal({
        title: isNew ? 'New scheduled task' : `Edit “${task.name}”`,
        body: h('div', {},
          h('div', { class: 'field' }, h('label', {}, 'Name'), f.name),
          h('div', { class: 'field' }, h('label', {}, 'Server'), f.server),
          h('div', { class: 'field' }, h('label', {}, 'Trigger'), f.triggerType, f.triggerValue, triggerHint, dayRow, dayHint),
          h('div', { class: 'field' }, h('label', {}, 'Action'), f.actionType, actionValueRow, f.backupJob, actionHint)),
        actions: [
          { label: 'Cancel', kind: 'ghost' },
          {
            label: isNew ? 'Create task' : 'Save changes',
            kind: 'primary',
            onClick: () => {
              if (!f.name.value.trim()) { toast('A name is required.', 'err'); return false; }
              if (f.triggerType.value === 'Interval' && !(parseInt(f.triggerValue.value, 10) > 0)) {
                toast('Interval must be a positive number of seconds.', 'err');
                return false;
              }
              if (f.actionType.value === 'RunBackup' && !f.backupJob.value) {
                toast('Choose a backup job to run.', 'err');
                return false;
              }
              if (f.actionType.value === 'RestartServer' && f.actionValue.value.trim()) {
                const warn = Number(f.actionValue.value);
                if (!Number.isInteger(warn) || warn < 0 || warn > 3600) {
                  toast('The restart warning must be 0–3600 seconds.', 'err');
                  return false;
                }
              }
              const body = {
                name: f.name.value.trim(),
                serverId: f.server.value || null,
                daysOfWeek: f.triggerType.value === 'TimeCron' ? DAYS.filter(d => pickedDays.has(d)) : [],
                triggerType: f.triggerType.value,
                triggerValue: f.triggerValue.value.trim(),
                actionType: f.actionType.value,
                actionValue: f.actionType.value === 'RunBackup' ? f.backupJob.value : f.actionValue.value.trim(),
                isEnabled: task?.isEnabled ?? true,
              };
              const req = isNew ? api.post('/api/tasks', body) : api.put(`/api/tasks/${task.id}`, body);
              return req.then(() => toast(isNew ? 'Task created' : 'Task saved'))
                 .catch(err => { toast(err.message, 'err'); return false; });
            },
          },
        ],
      });
    }

    const offs = [
      on('tasks', data => { tasks = data.tasks ?? tasks; build(); }),
      on('task-ran', evt => toast(`Task “${evt.name}” executed`)),
      on('task-failed', evt => toast(`Task “${evt.name}” failed: ${evt.message}`, 'err')),
      on('store:status', () => build()),
      on('store:switched', () => build()),
    ];

    load();
    return () => offs.forEach(off => off());
  },
};
