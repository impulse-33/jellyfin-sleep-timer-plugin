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
