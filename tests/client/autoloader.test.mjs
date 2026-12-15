// The autoloader is served as a plugin page and injected into the web client's HTML.
// Loaded via eval (the way a test can), document.currentScript is null, which is also
// the fallback path a stripped/moved script tag hits.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { JSDOM } from 'jsdom';

const SCRIPT = new URL('../../Jellyfin.Plugin.SleepTimer/Configuration/sleeptimer-autoloader.js', import.meta.url);

test('C7: the autoloader keeps the base path when currentScript is unavailable', () => {
  const dom = new JSDOM('<!doctype html><html><head></head><body></body></html>', {
    url: 'http://jellyfin.local/jellyfin/web/index.html',
    runScripts: 'outside-only',
  });
  dom.window.localStorage.setItem('sleeptimer_installed', 'true');
  dom.window.eval(readFileSync(SCRIPT, 'utf8'));

  const tag = dom.window.document.getElementById('sleepTimerInjectScript');
  assert.ok(tag, 'the inject script tag was appended');
  assert.equal(tag.getAttribute('src'), '/jellyfin/web/ConfigurationPage?name=sleep-timer-inject.js');
});
