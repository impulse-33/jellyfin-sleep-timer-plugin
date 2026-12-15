// Drives the shipped client script through the expiry paths the review kept finding
// holes in. Run with `npm test` in this directory.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createClient, USER_ID } from './harness.mjs';

const MINUTE = 60 * 1000;
const START = Date.parse('2026-12-14T22:00:00Z'); // the harness clock's zero

const isStart = (call) => call.method === 'POST' && call.path === '/SleepTimer/Start';
const isTimerByUser = (call) => call.path === `/SleepTimer/TimerByUser/${USER_ID}`;

/** The Start response: a timer of `minutes` running from `now`. */
function started(now, minutes, sessionId = 's1') {
  return {
    status: 200,
    body: {
      message: 'started',
      sessionId,
      endTime: new Date(now + minutes * MINUTE).toISOString(),
    },
  };
}

test('expiry asks the server and shows the popup when the grace period opens', async () => {
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  assert.equal(client.counts().osdText, '15:00');
  assert.equal(client.counts().popup, 0, 'no dialog while the timer runs');

  await client.advance(15 * MINUTE + 1000);

  assert.equal(client.counts().popup, 1, 'the dialog should be up');
});

test('an episode change during the expiry window still reaches the popup', async () => {
  // The web client reports Stopped for an ended episode and Playing for the next one
  // a few seconds later; the server holds the timer "Interrupted" for 15 s in between.
  // The client used to give up after 4 s of polling and never show the dialog.
  let running = false;
  let gets = 0;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        gets++;
        return gets <= 12
          ? { status: 200, body: { SessionId: 's1', State: 'Interrupted', RemainingSeconds: 0, PopupRemainingSeconds: null } }
          : { status: 200, body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 20 } };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 25000);

  assert.ok(gets > 8, `should keep polling past the old 4 s budget (saw ${gets})`);
  assert.equal(client.counts().popup, 1, 'the dialog should appear once the server opens the grace period');
});

test('a timer the server no longer has is torn down without a dialog', async () => {
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (isTimerByUser(call) && running) return { status: 404 };
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);

  assert.equal(client.counts().popup, 0, 'no dialog for a timer the server has forgotten');
  assert.equal(client.counts().osdText, '', 'the stale countdown is cleared');

  // And it stops asking: the countdown is gone, so nothing should keep polling.
  const before = client.calls.length;
  await client.advance(60 * 1000);
  assert.equal(client.calls.length, before, 'polling stops once the countdown is torn down');
});

test('an extend follows the end time the server returns', async () => {
  // The server caps extends, so the client must adopt the end time from the response
  // instead of adding the requested minutes to its own countdown.
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.method === 'POST' && call.path === '/SleepTimer/Extend') {
        return { status: 200, body: { message: 'extended', endTime: new Date(now + 2 * MINUTE).toISOString() } };
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'Running', RemainingSeconds: 1800, EndTime: new Date(now + 30 * MINUTE).toISOString() },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(30);
  await client.advance(MINUTE);
  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.getElementById('stAdd15').click();
  await client.flush();
  await client.flush();

  assert.match(client.counts().osdText, /2:0\d$/, `countdown follows the server end time (saw ${client.counts().osdText})`);
});

test('a dialog closed by an extend cannot take the next one down with it', async () => {
  // Guards the invariant that one dialog's countdown can never close a later dialog.
  // The leak itself (an interval scheduled by a dialog that was removed by an extend)
  // was invisible while the handle was dialog-local; the module-scope owner is what
  // makes it clearable, and this is the behaviour that must hold either way.
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.method === 'POST' && call.path === '/SleepTimer/Extend') {
        // A short extension, so the next dialog appears while the old one's countdown
        // is still ticking.
        return { status: 200, body: { message: 'extended', endTime: new Date(now + 5 * 1000).toISOString() } };
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  assert.equal(client.counts().popup, 1, 'first dialog is up');

  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.getElementById('stAdd15').click();
  await client.flush();
  await client.flush();
  assert.equal(client.counts().popup, 0, 'extend closes the first dialog');

  // The 5-second extension expires: the second dialog opens while the first dialog's
  // countdown would still have been running.
  await client.advance(6 * 1000);
  assert.equal(client.counts().popup, 1, 'second dialog is up');

  // Past the point where the first dialog's countdown would have expired.
  await client.advance(25 * 1000);
  assert.equal(client.counts().popup, 1, 'the second dialog survives the first one\'s timer');
});

test('the panel can extend a timer that has already fired', async () => {
  // The dialog covers the player, not the panel, and "+15m" is the natural answer to
  // "still watching?". The controls used to be bound only while the countdown was above
  // zero, so on a pending timer they did nothing at all.
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.method === 'POST' && call.path === '/SleepTimer/Extend') {
        return { status: 200, body: { message: 'extended', endTime: new Date(now + 15 * MINUTE).toISOString() } };
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  assert.equal(client.counts().popup, 1, 'dialog is up');

  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.getElementById('stAdd15').click();
  await client.flush();
  await client.flush();

  assert.equal(client.counts().popup, 0, 'the dialog closes once the timer is extended');
  assert.match(client.counts().osdText, /1[45]:\d\d$/, `countdown is back (saw ${client.counts().osdText})`);
});

test('a new timer from the panel restores the volume the dialog faded', async () => {
  // The fade runs on its own engine and has no stop of its own; if starting a new timer
  // only closed the dialog, playback stayed muted for the whole of that timer.
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 60, FadeDurationSeconds: 50 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  await client.advance(20 * 1000); // 20 s into a 50 s fade

  assert.equal(client.counts().popup, 1, 'dialog and fade are up');
  assert.ok(client.counts().volume < 0.9, `volume should be ramping (saw ${client.counts().volume})`);

  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.querySelector('.stPreset[data-mins="30"]').click();
  await client.flush();
  await client.flush();

  assert.equal(client.counts().popup, 0, 'the dialog is gone with the old timer');
  assert.equal(client.counts().volume, 1, 'the volume is back to where the viewer left it');
});

test('cancelling from the panel closes the dialog it belongs to', async () => {
  // The dialog outlived the timer it described: a cancelled timer still told the viewer
  // "your sleep timer has ended" and its buttons posted responses for a dead timer.
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.method === 'DELETE' && call.path.startsWith('/SleepTimer/Cancel/')) {
        running = false;
        return { status: 200, body: { message: 'cancelled' } };
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 60, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  assert.equal(client.counts().popup, 1, 'dialog is up');

  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.getElementById('stCancel').click();
  await client.flush();
  await client.flush();

  assert.equal(client.counts().popup, 0, 'cancelling closes the dialog');
  assert.equal(client.counts().osdText, '', 'and the countdown');

  // And it stays gone: no orphaned countdown can bring anything back.
  await client.advance(30 * 1000);
  assert.equal(client.counts().popup, 0, 'nothing reappears afterwards');
});

test('a response that lands after the dialog was dismissed does not reopen it', async () => {
  // An expiry read in flight when the viewer extends: its answer belongs to the dialog
  // that just went away, so it must not open a new one (the generation guard).
  let running = false;
  let gate = null;

  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.method === 'POST' && call.path === '/SleepTimer/Extend') {
        return { status: 200, body: { message: 'extended', endTime: new Date(now + 15 * MINUTE).toISOString() } };
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        if (gate) {
          const held = gate;
          gate = null;
          return held;
        }
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);

  // Hold the expiry read open.
  let release;
  gate = new Promise((resolve) => { release = resolve; });
  await client.advance(15 * MINUTE + 1000); // countdown zero -> promptExpiry, GET held
  assert.equal(client.counts().popup, 0, 'no dialog until the server answers');

  // Viewer extends while that read is in flight.
  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.getElementById('stAdd15').click();
  await client.flush();
  await client.flush();
  assert.notEqual(client.counts().osdText, '', 'the extend re-armed the countdown');

  // The stale answer arrives: it must be ignored.
  release({ status: 200, body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30 } });
  await client.flush();
  await client.flush();

  assert.equal(client.counts().popup, 0, 'the late answer does not reopen the dialog');
});

test('a timer started while the expiry request is in flight survives', async () => {
  // The old countdown's request lands after the viewer started a new timer. Its
  // verdict belongs to the old countdown and must not tear the new one down.
  let release;
  const gate = new Promise((resolve) => { release = resolve; });
  let hanging = false;
  let newTimerEnd = 0;

  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        const sessionId = call.body.DurationMinutes === 30 ? 's2' : 's1';
        if (sessionId === 's2') {
          newTimerEnd = now + 30 * MINUTE;
        } else {
          hanging = true;
        }
        return started(now, call.body.DurationMinutes, sessionId);
      }
      if (isTimerByUser(call)) {
        if (hanging) {
          hanging = false;
          return gate; // the old countdown's request, held open
        }
        if (!newTimerEnd) return { status: 404 };
        return {
          status: 200,
          body: now >= newTimerEnd
            ? { SessionId: 's2', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30 }
            : { SessionId: 's2', State: 'Running', RemainingSeconds: Math.round((newTimerEnd - now) / 1000), EndTime: new Date(newTimerEnd).toISOString() },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000); // countdown hits zero, its request hangs
  assert.equal(client.counts().popup, 0);

  await client.startTimer(30); // viewer starts a new timer mid-request
  assert.equal(client.counts().osdText, '30:00');

  release({ status: 200, body: { SessionId: 's1', State: 'Running', RemainingSeconds: 0 } });
  await client.flush();

  // The chain re-syncs instead of clobbering, so the new timer keeps a countdown.
  await client.advance(25000);
  assert.notEqual(client.counts().osdText, '', 'the new timer must still be counting down');
  assert.equal(client.counts().popup, 0);

  // And it still expires on its own, rather than being silently lost.
  await client.advance(30 * MINUTE);
  assert.equal(client.counts().popup, 1, 'the new timer still reaches its own popup');
});

test('C1: a dialog that times out leaves no dead timer behind', async () => {
  // The dialog countdown reaching zero is not a viewer decision: the server
  // hard-stops. The client used to keep sleepTimerEnd/currentSessionId, so the panel
  // afterwards offered +5m/Cancel for a timer the server had already stopped.
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  assert.equal(client.counts().popup, 1, 'dialog is up');

  running = false; // the server hard-stopped at the deadline
  await client.advance(31 * 1000);
  assert.equal(client.counts().popup, 0, 'dialog closed itself');

  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  assert.equal(client.document.getElementById('sleepTimerCountdown'), null, 'no stale 0:00 header');
  const active = client.document.getElementById('stActiveControls');
  assert.equal(active.style.display, 'none', 'no extend/cancel controls for a dead timer');
});

test('C2: a cancel the server answers 404 clears the local countdown', async () => {
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) return started(now, call.body.DurationMinutes);
      if (call.method === 'DELETE') return { status: 404 };
      if (isTimerByUser(call)) return { status: 404 };
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  assert.equal(client.counts().osdText, '15:00');

  client.document.querySelector('.sleepTimerClearBtn').click();
  await client.flush();
  await client.flush();

  assert.equal(client.counts().osdText, '', 'countdown cleared when the server has no timer');
  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  assert.equal(client.document.getElementById('sleepTimerCountdown'), null, 'panel shows no dead timer');
});

test('C3: a timer extended elsewhere while this client polls is adopted, not dropped', async () => {
  // The countdown hits zero while another client extends the same session's timer.
  // The server keeps answering Running with a future EndTime; giving up after the
  // poll window left the countdown gone and the hard stop came with no dialog.
  let startedAt = null;
  let pollTime = null;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        startedAt = now;
        return started(now, call.body.DurationMinutes);
      }
      if (isTimerByUser(call)) {
        if (startedAt === null) return { status: 404 };
        if (pollTime === null) pollTime = now;
        const end = pollTime + 15 * MINUTE;
        if (now >= end) {
          return {
            status: 200,
            body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
          };
        }
        return {
          status: 200,
          body: { SessionId: 's1', State: 'Running', RemainingSeconds: Math.round((end - now) / 1000), EndTime: new Date(end).toISOString() },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  await client.advance(3000);

  assert.notEqual(client.counts().osdText, '', 'the countdown follows the extended end time');
  assert.equal(client.counts().popup, 0, 'no dialog while the extended timer runs');

  await client.advance(15 * MINUTE);
  assert.equal(client.counts().popup, 1, 'the dialog appears at the real new end');
});

test('C4: a Running timer with RemainingSeconds 0 is still adopted on load', async () => {
  // The server reports whole seconds truncated, so a timer 0.4 s from its end arrives
  // as Running + 0. The client used to ignore it: no countdown, no dialog at expiry.
  const end = Date.parse('2026-12-14T22:00:00Z') + 400;
  const client = createClient({
    server: (call, now) => {
      if (isTimerByUser(call)) {
        if (now >= end) {
          return {
            status: 200,
            body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
          };
        }
        return {
          status: 200,
          body: { SessionId: 's1', State: 'Running', RemainingSeconds: 0, EndTime: new Date(end).toISOString(), TimerId: 't1' },
        };
      }
      return { status: 404 };
    },
  });

  await client.flush();
  await client.advance(1500);
  assert.equal(client.counts().popup, 1, 'the timer that was about to expire still reaches its dialog');
});

test('C5: timer actions echo the server timer id', async () => {
  // A popup response or cancel names the timer instance it belongs to, so a dialog
  // left open across a replacement cannot stop or cancel the new timer.
  let timerId = 'none';
  let armed = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        armed = true;
        timerId = 't-' + call.body.DurationMinutes;
        return { status: 200, body: { sessionId: 's1', endTime: new Date(now + call.body.DurationMinutes * MINUTE).toISOString(), timerId } };
      }
      if (call.method === 'POST' && call.path === '/SleepTimer/Extend') {
        return { status: 200, body: { message: 'extended', endTime: new Date(now + 30 * MINUTE).toISOString() } };
      }
      if (call.method === 'POST' && call.path === '/SleepTimer/PopupResponse') {
        return { status: 200, body: { message: 'ok' } };
      }
      if (call.method === 'DELETE') {
        return { status: 200, body: { message: 'cancelled' } };
      }
      if (isTimerByUser(call)) {
        if (!armed) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', TimerId: timerId, State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  client.document.querySelector('.btnSleepTimer').click();
  await client.flush();
  client.document.getElementById('stAdd15').click();
  await client.flush();
  await client.flush();

  const ext = client.calls.find((c) => c.method === 'POST' && c.path === '/SleepTimer/Extend');
  assert.equal(ext.body.TimerId, 't-15', 'extend carries the timer id');

  await client.advance(30 * MINUTE + 1000);
  assert.equal(client.counts().popup, 1, 'dialog is up');
  client.document.getElementById('stStopBtn').click();
  await client.flush();
  await client.flush();

  const resp = client.calls.find((c) => c.path === '/SleepTimer/PopupResponse');
  assert.equal(resp.body.TimerId, 't-15', 'popup response carries the timer id');

  await client.startTimer(30);
  client.document.querySelector('.sleepTimerClearBtn').click();
  await client.flush();
  await client.flush();

  const del = client.calls.find((c) => c.method === 'DELETE');
  assert.match(del.path, /TimerId=t-30/, 'cancel names the timer it cancels');
});

test('C6: a volume restore survives the player being re-rendered at that moment', async () => {
  let running = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        running = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.path === '/SleepTimer/PopupResponse') return { status: 200, body: { message: 'ok' } };
      if (isTimerByUser(call)) {
        if (!running) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's1', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 60, FadeDurationSeconds: 50 },
        };
      }
      return { status: 404 };
    },
  });

  const oldVideo = client.document.querySelector('video');
  oldVideo.volume = 0.4;
  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000);
  await client.advance(20 * 1000);
  assert.ok(client.counts().volume < 0.4, `fade is running (saw ${client.counts().volume})`);

  oldVideo.remove();
  client.document.getElementById('stContinueBtn').click();
  await client.flush();
  assert.equal(client.document.querySelectorAll('#sleepTimerPopup').length, 0, 'dialog closed');

  const newVideo = client.document.createElement('video');
  newVideo.className = 'htmlvideoplayer';
  client.document.body.appendChild(newVideo);
  await client.advance(3000);
  assert.equal(newVideo.volume, 0.4, 'the original volume is restored onto the new element');
});

test('C8: API requests carry the MediaBrowser Authorization header Jellyfin 12 accepts', async () => {
  // Jellyfin 12 disables legacy authorization: X-Emby-Token alone answers 401, so the
  // token must also be in the MediaBrowser Authorization header (which the legacy
  // header stays beside for 10.x / 12.0-12.3 servers).
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        return { status: 200, body: { sessionId: 's1', endTime: new Date(now + 15 * MINUTE).toISOString(), timerId: 't1' } };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  const post = client.calls.find((c) => c.method === 'POST' && c.path === '/SleepTimer/Start');
  const auth = post.headers.Authorization || '';

  assert.match(auth, /^MediaBrowser /, 'MediaBrowser Authorization header present');
  assert.match(auth, /Token="token"/);
  assert.match(auth, /DeviceId="device-1"/);
  assert.match(auth, /Client="Jellyfin Web"/);
  assert.match(auth, /Device="Test Device"/);
  assert.match(auth, /Version="12\.4\.0"/);
  assert.equal(post.headers['X-Emby-Token'], 'token', 'legacy header kept for older servers');
});

test('C8b: quotes in ApiClient values cannot break the authorization header', async () => {
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        return { status: 200, body: { sessionId: 's1', endTime: new Date(now + 15 * MINUTE).toISOString(), timerId: 't1' } };
      }
      return { status: 404 };
    },
  });
  client.window.ApiClient.deviceName = () => 'Living "Room" TV';
  client.window.ApiClient.serverAddress = () => 'http://jellyfin.local';

  await client.startTimer(15);
  const post = client.calls.find((c) => c.method === 'POST' && c.path === '/SleepTimer/Start');
  const auth = post.headers.Authorization || '';

  assert.match(auth, /^MediaBrowser /);
  assert.match(auth, /Device="Living Room TV"/, 'quotes stripped from the quoted-string value');
});

test('C11: an expiry answer describing another session\'s timer is not adopted', async () => {
  // This page mirrors the phone's timer on session s1. At expiry the server's
  // timer-by-user answer falls back to the TV's timer on s2 (the phone's timer is gone).
  // Adopting it would aim this page's popup answer at the other player.
  let armed = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        armed = true;
        return started(now, 15, 's1');
      }
      if (isTimerByUser(call)) {
        if (!armed) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's2', TimerId: 'other', State: 'Running', RemainingSeconds: 840, EndTime: new Date(now + 840 * 1000).toISOString() },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  assert.equal(client.counts().osdText, '15:00', 'the page is counting down its own timer');
  await client.advance(15 * MINUTE + 1000);

  assert.equal(client.counts().osdText, '', 'the other session\'s countdown is not adopted');
  await client.advance(840 * 1000 + 2000);
  assert.equal(client.counts().popup, 0, 'no dialog for the other session\'s timer');
});

test('C12: a failed expiry read that lands after a cancel cannot open the dialog', async () => {
  // The expiry GET is in flight; the viewer cancels from the OSD. The read then fails
  // (network/5xx). The fallback dialog must not open for a timer that is gone — its
  // buttons would clear whatever timer is current by then.
  let armed = false;
  let held = false;
  let release;
  const gate = new Promise((resolve) => { release = resolve; });
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        armed = true;
        return started(now, call.body.DurationMinutes);
      }
      if (call.method === 'DELETE') {
        return { status: 200, body: { message: 'cancelled' } };
      }
      if (isTimerByUser(call)) {
        if (!armed) return { status: 404 };
        if (!held) {
          held = true;
          return gate;
        }
        return { status: 404 };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  await client.advance(15 * MINUTE + 1000); // countdown zero -> expiry GET held open
  assert.equal(client.counts().popup, 0, 'no dialog until the read answers');

  client.document.querySelector('.sleepTimerClearBtn').click();
  await client.flush();
  await client.flush();
  assert.equal(client.counts().osdText, '', 'the cancel cleared the countdown');

  release({ status: 500 });
  await client.flush();
  await client.flush();

  assert.equal(client.counts().popup, 0, 'no fallback dialog for a cancelled timer');
  assert.equal(client.counts().osdText, '', 'and no countdown comes back');
});

test('C13: a pending dialog the server reports for another session is not shown here', async () => {
  // At expiry the timer-by-user read falls back to the TV's pending timer on s2 (the
  // phone's timer on s1 is gone). Showing that dialog here would put this page's
  // actions against a session/timer pair it does not own.
  let armed = false;
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) {
        armed = true;
        return started(now, 15, 's1');
      }
      if (isTimerByUser(call)) {
        if (!armed) return { status: 404 };
        return {
          status: 200,
          body: { SessionId: 's2', TimerId: 'other', State: 'PopupPending', RemainingSeconds: 0, PopupRemainingSeconds: 30, FadeDurationSeconds: 0 },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  assert.equal(client.counts().osdText, '15:00', 'the page is counting down its own timer');
  await client.advance(15 * MINUTE + 1000);

  assert.equal(client.counts().popup, 0, 'no dialog for the other session');
  assert.equal(client.counts().osdText, '', 'this page stands down instead');
});

test('C14: an OSD rebuild whose resync only finds another session\'s timer clears this page', async () => {
  // The page mirrors its own timer on s1. The player rebuilds the OSD; the re-injected
  // button re-syncs, and the server now answers with the TV's timer on s2 (ours is
  // gone). The stale countdown and ids must be cleared, not kept while logging a sync.
  let phase = 'own';
  const client = createClient({
    server: (call, now) => {
      if (isStart(call)) return started(now, 15, 's1');
      if (isTimerByUser(call)) {
        const session = phase === 'own' ? 's1' : 's2';
        const id = phase === 'own' ? 'mine' : 'other';
        return {
          status: 200,
          body: { SessionId: session, TimerId: id, State: 'Running', RemainingSeconds: 900, EndTime: new Date(now + 15 * MINUTE).toISOString() },
        };
      }
      return { status: 404 };
    },
  });

  await client.startTimer(15);
  assert.equal(client.counts().osdText, '15:00');
  phase = 'other';

  client.document.querySelector('.btnSleepTimer').remove();
  client.document.querySelector('.osdButtons').appendChild(client.document.createElement('div'));
  await client.advance(200);

  assert.equal(client.counts().osdText, '', 'the stale countdown is cleared');
  assert.equal(client.document.querySelectorAll('#sleepTimerPopup').length, 0);
});
