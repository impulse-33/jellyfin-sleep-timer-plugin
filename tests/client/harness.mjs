// Loads the shipped client script into a jsdom window with a controlled clock,
// controlled timers and a stubbed fetch, so the expiry/popup state machine can be
// driven without a browser. Nothing here ships: tests/client is dev-only.
import { readFileSync } from 'node:fs';
import { JSDOM } from 'jsdom';

const SCRIPT_PATH = new URL('../../Jellyfin.Plugin.SleepTimer/Configuration/sleep-timer-inject.js', import.meta.url);

export const USER_ID = 'user-1';

// Lets every pending promise callback run before the harness looks at the DOM.
async function flush() {
  for (let i = 0; i < 8; i++) {
    await new Promise((resolve) => setImmediate(resolve));
  }
}

/**
 * Builds a page with an OSD button row, loads the plugin script, and returns the
 * handles a test needs.
 * @param {object} [options]
 * @param {(call: {method: string, path: string, body: any}) => {status: number, body?: any} | Promise<any>} [options.server]
 *   Response for each API call. Defaults to 404 for everything.
 */
export function createClient(options = {}) {
  const dom = new JSDOM('<!doctype html><html><body><div class="osdButtons"></div><video class="htmlvideoplayer"></video></body></html>', {
    url: 'http://jellyfin.local/web/index.html',
    runScripts: 'outside-only',
    pretendToBeVisual: true,
  });
  const { window } = dom;
  const document = window.document;

  // Clock: the script decides expiry from Date.now() and from the server's EndTime.
  const clock = { now: Date.parse('2026-12-14T22:00:00Z') };
  window.Date.now = () => clock.now;

  // Timers: a manual queue, so a test can step through 15 minutes in a loop.
  let nextTimerId = 1;
  const timers = new Map();
  window.setTimeout = (fn, ms) => {
    const id = nextTimerId++;
    timers.set(id, { fn, at: clock.now + (ms || 0), every: 0 });
    return id;
  };
  window.setInterval = (fn, ms) => {
    const id = nextTimerId++;
    const every = Math.max(1, ms || 1);
    timers.set(id, { fn, at: clock.now + every, every });
    return id;
  };
  window.clearTimeout = (id) => timers.delete(id);
  window.clearInterval = (id) => timers.delete(id);

  // Jellyfin's ApiClient is where the script reads the server address, the token
  // and the current user.
  window.ApiClient = {
    serverAddress: () => 'http://jellyfin.local',
    accessToken: () => 'token',
    getCurrentUserId: () => USER_ID,
    clientName: () => 'Jellyfin Web',
    deviceName: () => 'Test Device',
    deviceId: () => 'device-1',
    applicationVersion: () => '12.4.0',
  };

  const calls = [];
  let server = options.server || (() => ({ status: 404 }));
  window.fetch = async (url, init = {}) => {
    const path = String(url).replace('http://jellyfin.local', '');
    const call = {
      method: init.method || 'GET',
      path,
      body: init.body ? JSON.parse(init.body) : null,
      headers: init.headers || {},
    };
    calls.push(call);
    const answer = await server(call, clock.now);
    return {
      ok: answer.status >= 200 && answer.status < 300,
      status: answer.status,
      json: async () => answer.body,
    };
  };

  window.eval(readFileSync(SCRIPT_PATH, 'utf8'));

  /** Points the client at a new set of responses. */
  function setServer(next) {
    server = next;
  }

  /** Runs due timers in order until the clock has moved `ms`. */
  async function advance(ms) {
    const target = clock.now + ms;
    for (;;) {
      let next = null;
      for (const [id, timer] of timers) {
        if (timer.at <= target && (!next || timer.at < next.timer.at)) {
          next = { id, timer };
        }
      }
      if (!next) break;
      clock.now = next.timer.at;
      if (next.timer.every) {
        next.timer.at += next.timer.every;
      } else {
        timers.delete(next.id);
      }
      next.timer.fn();
      await flush();
    }
    clock.now = target;
    await flush();
  }

  /** Starts a timer through the panel, the way a viewer does. */
  async function startTimer(mins) {
    document.querySelector('.btnSleepTimer').click();
    await flush();
    const preset = document.querySelector(`.stPreset[data-mins="${mins}"]`);
    if (!preset) throw new Error(`no ${mins}m preset in the panel`);
    preset.click();
    await flush();
    await flush();
  }

  const counts = () => ({
    popup: document.querySelectorAll('#sleepTimerPopup').length,
    // The wrapper also holds the clear button, so read the countdown element itself.
    osdText: (document.getElementById('sleepTimerOsdCountdown') || {}).textContent || '',
    osdVisible: (document.querySelector('.sleepTimerOsdCountdown') || {}).style?.display,
    volume: document.querySelector('video').volume,
  });

  return { window, document, clock, calls, setServer, advance, startTimer, counts, flush, dom };
}

/** ISO timestamp `ms` after the harness clock. */
export function isoAfter(client, ms) {
  return new Date(client.clock.now + ms).toISOString();
}
