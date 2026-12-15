# Manual testing — Sleep Timer 2.2.0

What the automated tests cover: 109 xUnit tests (timer state machine, authorization,
timer identity and state guards, middleware injection, release metadata) and 21 jsdom
client tests (`tests/client`: the expiry/dialog state machine, the autoloader, the
config page's auth header and clamp, against stubbed servers). Both run in CI.

What they cannot cover is below: the real web client, the real player, a real browser
playing real media, and two devices at once. Every box here is something only a person
at a browser can confirm.

## Install the build under test

```
unzip sleep-timer-2.2.0.zip -d /tmp/st
mkdir -p <config>/plugins/SleepTimer
cp /tmp/st/Jellyfin.Plugin.SleepTimer.dll <config>/plugins/SleepTimer/
systemctl restart jellyfin        # or restart the container
```

- [ ] Dashboard → Plugins shows **Sleep Timer 2.2.0.0** (not an older version, and not
      a second entry — a duplicate means the GUID changed).
- [ ] Server log contains `Loaded plugin: "Sleep Timer" "2.2.0.0"`.

## 0. Setup

- [ ] Jellyfin 12.4.x, web client in Chrome (DevTools console open, filter `SleepTimer`).
- [ ] A series with at least two episodes (for the auto-advance section) and one item
      long enough to watch for a few minutes.
- [ ] Plugin config: popup on, grace 60 s, fade off (turn fade on for section 5).

## 1. Injection, button, OSD

- [ ] Play something. The OSD shows a moon button next to the subtitle button.
- [ ] Network tab: the `/web/` document arrives **without** `Content-Encoding`, and its
      HTML contains `<script src="/web/ConfigurationPage?name=sleeptimer-autoloader.js">`.
      (A compressed document means the middleware cannot inject; the button would be missing.)
- [ ] Reload the page mid-playback. The button returns without re-installing, and a
      running timer's countdown is restored from the server.
- [ ] Reload the page in the last second of a timer (about 0.5 s before zero): the
      countdown appears and the dialog shows at zero, rather than nothing happening.
- [ ] While playing, switch the subtitle (or audio) track to force the player to rebuild
      the OSD. The button and the countdown survive the rebuild.

## 2. Start, extend, cancel

- [ ] The panel offers 15m / 30m / 45m / 1h / 1.5h / 2h. Picking one shows a countdown
      in the OSD and a toast.
- [ ] +5m / +15m / +30m move the countdown forward; the toast says the timer was
      extended (it no longer quotes a time, so a skewed clock cannot make it read 0:00).
- [ ] The X next to the countdown clears the timer; the panel's Cancel does too.
- [ ] After cancelling, no "Are you still watching?" dialog is left on screen.

## 3. Expiry and the dialog

- [ ] Set a 1-minute timer. At zero the dialog appears with a countdown of the
      configured grace period, and it stays on top of the player.
- [ ] **Continue Watching** cancels the timer and playback continues.
- [ ] **Stop Now** stops playback within about a second.
- [ ] **Ignore the dialog**: playback stops when its countdown reaches zero, and no
      second dialog appears afterwards.
- [ ] After that hard stop, click the moon button: the panel shows the presets only — no
      `0:00` header and no +5m/+15m/+30m/Cancel row.
- [ ] **Escape** dismisses it without stopping.
- [ ] Open the panel while the dialog is up and press +15m: the dialog closes, the
      countdown comes back, playback continues.
- [ ] Open the panel while the dialog is up and press Cancel: the dialog closes and the
      countdown is gone.
- [ ] With two tabs on the same player: start a 1-minute timer in one; when its
      countdown reaches zero in the other, extend it from the first tab during the next
      ~20 s. The second tab's countdown returns and the dialog appears at the new end
      (it must not silently disappear).

## 4. Episode auto-advance (the case this release exists for)

- [ ] Start a 2-minute timer on episode 1 of a series, let it run into episode 2: the
      countdown continues on episode 2 and the timer still fires there.
- [ ] Start a timer, stop playback yourself, and start another item within ~15 s: the
      timer continues.
- [ ] Start a timer, stop playback, and wait more than ~15 s: the timer is dropped
      (reload the page; no countdown comes back, and `GET /SleepTimer/TimerByUser/<you>`
      answers 404).

## 5. Volume fade

- [ ] Config: enable the fade with a 60 s grace. Set a 1-minute timer.
- [ ] At expiry the audio ramps down over the grace period and playback stops silent.
- [ ] Press +15m during the fade: the audio comes back to its original level and the
      timer keeps running.
- [ ] Start a new timer while a dialog is up mid-fade: audio comes back to its original
      level (it must not stay muted for the new timer).
- [ ] Play something else after a fade ended: the volume is at the level it was before.

## 6. Fullscreen

- [ ] Fullscreen the player: the dialog and the panel are visible in fullscreen, not
      hidden behind the video.
- [ ] A toast raised while fullscreen is visible.
- [ ] Raise a toast and enter fullscreen while it is on screen: it stays visible.

## 7. Base path

- [ ] Dashboard → Networking → Base URL `/jellyfin`, restart.
- [ ] `http://host:8096/jellyfin/web/` loads, the injected `src` starts with
      `/jellyfin`, and the button works there.
- [ ] Reset the Base URL to empty and restart.

## 8. Two devices, one user

- [ ] Two browsers (or a phone and the TV) playing as the same user.
- [ ] Start 15m on one and 45m on the other: each device's countdown matches its own
      timer (start from the second device and the first must keep its 15m).
- [ ] Extend on one device: the other device's countdown does not change.
- [ ] Cancel on one device: the other keeps its timer.

## 9. Configuration page

- [ ] Dashboard → Plugins → Sleep Timer loads (no blank page): popup grace, popup
      toggle and volume fade are there, with no "Default duration" field.
- [ ] Save shows a toast ("Settings saved") and the values survive a reload.
- [ ] Enter 999 for the grace period and save: reload shows 300. Enter -5: reload shows 0.

## 10. Install / uninstall button

- [ ] Uninstall, reload the player: the button is gone.
- [ ] Install, reload: the button is back and a timer can be started.

## If something fails

Record the section number and, for that moment:

- the browser console lines starting with `[SleepTimer]` (and any uncaught error),
- the server log lines mentioning `Sleep timer`, `Loaded plugin` or an exception
  (Dashboard → Logs, or `<config>/log/`),
- whether a page reload changed the symptom (that separates a stuck client from a
  server-side state).

## Known limitations (not regressions)

- Web client only; native apps (Android TV, iOS, Roku) have no OSD button.
- The button still needs a per-device install from the config page, except that the
  middleware now injects the loader automatically on the web client's index page.
- `POST /SleepTimer/Extend` with no `SessionId` resolves against the caller's own
  playing session; the shipped client always sends one.

## Run log

| Date | Build | Jellyfin | Browser | Result | Notes |
|------|-------|----------|---------|--------|-------|
|      | 2.2.0.0 | 12.4.x | Chrome | | |
