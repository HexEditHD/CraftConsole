// Minecraft command autocomplete, shared by the console's command bar and the
// scheduler's "Run command" field.
import { h } from '../ui.js';

const COMMANDS = [
  '/advancement', '/attribute', '/ban', '/ban-ip', '/banlist', '/bossbar',
  '/clear', '/clone', '/damage', '/data', '/datapack', '/debug',
  '/defaultgamemode', '/deop', '/difficulty', '/effect', '/enchant',
  '/execute', '/experience', '/fill', '/fillbiome', '/forceload',
  '/function', '/gamemode', '/gamerule', '/give', '/help', '/item',
  '/kick', '/kill', '/list', '/locate', '/loot', '/me', '/msg',
  '/op', '/pardon', '/pardon-ip', '/particle', '/perf', '/place',
  '/playsound', '/recipe', '/reload', '/return', '/ride',
  '/save-all', '/save-off', '/save-on', '/say', '/schedule',
  '/scoreboard', '/seed', '/setblock', '/setworldspawn',
  '/spawnpoint', '/spreadplayers', '/stop', '/stopsound',
  '/summon', '/tag', '/team', '/teleport', '/tell', '/tellraw',
  '/time', '/title', '/tp', '/trigger', '/weather',
  '/whitelist', '/worldborder', '/xp',
];

/**
 * Attaches a suggestion list to a command input. Place `el` in a positioned
 * ancestor and call `handleKey` first in the input's keydown handler: it returns
 * true when the list consumed the key.
 *
 * Suggestions need a leading "/" unless `bare` is set, for inputs where the slash
 * is optional; those complete in whichever style is being typed. `enabled` is
 * checked on each keystroke, for inputs that only sometimes hold a command.
 */
export function commandSuggest(input, { bare = false, enabled = () => true } = {}) {
  let selected = -1;

  const el = h('div', {
    class: 'suggest', style: { display: 'none' },
    // Dragging the list's scrollbar must not blur the input.
    onmousedown: e => { if (e.target === el) e.preventDefault(); },
  });

  const isOpen = () => el.style.display !== 'none';

  function hide() {
    el.style.display = 'none';
    selected = -1;
  }

  function matches(value) {
    if (value.startsWith('/')) return COMMANDS.filter(c => c.startsWith(value));
    if (!bare || !value) return [];
    return COMMANDS.map(c => c.slice(1)).filter(c => c.startsWith(value));
  }

  function refresh() {
    const value = input.value.toLowerCase();
    const found = enabled() ? matches(value) : [];
    if (!found.length || (found.length === 1 && found[0] === value)) { hide(); return; }
    selected = -1;
    el.replaceChildren(...found.map(cmd => h('div', {
      class: 'suggest-item',
      onmousedown: e => { e.preventDefault(); accept(cmd); },
    }, cmd)));
    el.style.display = '';
    el.scrollTop = 0;
  }

  function accept(cmd) {
    input.value = cmd + ' ';
    hide();
    input.focus();
  }

  function handleKey(e) {
    if (!isOpen()) return false;
    const items = [...el.children];
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      selected = e.key === 'ArrowDown'
        ? Math.min(selected + 1, items.length - 1)
        : Math.max(selected - 1, 0);
      items.forEach((it, i) => it.classList.toggle('sel', i === selected));
      items[selected].scrollIntoView({ block: 'nearest' });
    } else if (e.key === 'Tab' && !e.shiftKey) {
      accept(items[Math.max(selected, 0)].textContent);
    } else if (e.key === 'Enter' && selected >= 0) {
      accept(items[selected].textContent);
    } else if (e.key === 'Escape') {
      hide();
      e.stopPropagation(); // dismiss the list, not the dialog around it
    } else {
      return false;
    }
    e.preventDefault();
    return true;
  }

  input.addEventListener('input', refresh);
  input.addEventListener('blur', hide);

  return { el, hide, handleKey };
}
