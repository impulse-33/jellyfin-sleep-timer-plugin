// The dashboard config page authenticates to Jellyfin with its own fetch calls. On
// Jellyfin 12 legacy authorization is disabled, so X-Emby-Token alone is rejected with
// 401; the token has to travel in the MediaBrowser Authorization header.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { JSDOM } from 'jsdom';

const PAGE = new URL('../../Jellyfin.Plugin.SleepTimer/Configuration/configPage.html', import.meta.url);

function loadPage(token = 'page-token') {
  const calls = [];
  const stored = { PopupGracePeriodSeconds: 60, EnablePopup: true, EnableVolumeFade: false };
  const dom = new JSDOM(readFileSync(PAGE, 'utf8'), {
    url: 'http://jellyfin.local/web/ConfigurationPage?name=SleepTimer',
    runScripts: 'dangerously',
    beforeParse(window) {
      window.ApiClient = {
        serverAddress: () => 'http://jellyfin.local',
        accessToken: () => token,
        getCurrentUserId: () => 'user-1',
        clientName: () => 'Jellyfin Web',
        deviceName: () => 'Test Device',
        deviceId: () => 'device-1',
        applicationVersion: () => '12.4.0',
      };
      window.fetch = async (url, init = {}) => {
        const path = String(url).replace('http://jellyfin.local', '');
        const call = {
          method: init.method || 'GET',
          path,
          body: init.body ? JSON.parse(init.body) : null,
          headers: init.headers || {},
        };
        calls.push(call);
        if (call.method === 'POST') {
          return { ok: true, status: 204, json: async () => null };
        }
        return { ok: true, status: 200, json: async () => stored };
      };
    },
  });
  return { dom, calls, stored };
}

const tick = () => new Promise((resolve) => setImmediate(resolve));

test('C9: the config page authenticates with a MediaBrowser Authorization header', async () => {
  const { dom, calls } = loadPage();

  await tick();
  await tick();
  const get = calls.find((c) => c.path.includes('/Plugins/'));

  assert.ok(get, 'the page read its configuration on load');
  const auth = get.headers.Authorization || '';
  assert.match(auth, /^MediaBrowser /);
  assert.match(auth, /Token="page-token"/);
  assert.match(auth, /DeviceId="device-1"/);
  assert.match(auth, /Client="Jellyfin Web"/);
  assert.equal(get.headers['X-Emby-Token'], 'page-token', 'legacy header kept for older servers');
  dom.window.close();
});

test('C10: the config page clamps the grace period against the input max before saving', async () => {
  const { dom, calls } = loadPage();

  await tick();
  await tick();
  const doc = dom.window.document;
  // Change the input's own max so the assertion proves the clamp reads that attribute
  // rather than a literal 300 that happens to match the markup.
  doc.getElementById('popupGracePeriod').max = '120';
  doc.getElementById('popupGracePeriod').value = '999';
  doc.getElementById('saveConfigBtn').click();
  await tick();
  await tick();

  const post = calls.find((c) => c.method === 'POST');
  assert.ok(post, 'save posted the configuration');
  assert.equal(post.body.PopupGracePeriodSeconds, 120);
  dom.window.close();
});
