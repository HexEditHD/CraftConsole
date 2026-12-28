// Client event bus + the Server-Sent-Events connection.
import { api } from './api.js';

const target = new EventTarget();

export function emit(type, detail) {
  target.dispatchEvent(new CustomEvent(type, { detail }));
}

/** Subscribe; returns an unsubscribe function. */
export function on(type, handler) {
  const wrapped = e => handler(e.detail);
  target.addEventListener(type, wrapped);
  return () => target.removeEventListener(type, wrapped);
}

const SSE_EVENTS = [
  'console', 'console-cleared', 'console-history', 'status', 'players', 'issue', 'issues-cleared',
  'metrics', 'tasks', 'task-ran', 'task-failed', 'backups', 'backup-run', 'setup', 'auto-restart',
  'whitelist-rejected',
];

export function connectSse() {
  const es = new EventSource('/api/events');

  for (const type of SSE_EVENTS) {
    es.addEventListener(type, e => {
      try { emit(type, JSON.parse(e.data)); }
      catch { /* malformed frame — skip */ }
    });
  }

  es.onopen = () => emit('sse', { connected: true });
  es.onerror = () => {
    emit('sse', { connected: false });
    // It reconnects by itself unless it was refused. If that's because the session ended,
    // this request is refused too, which brings up the sign-in page.
    if (es.readyState === EventSource.CLOSED) api.get('/api/auth/me').catch(() => {});
  };
  return es;
}
