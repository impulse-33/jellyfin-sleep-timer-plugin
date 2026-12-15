// Sleep Timer auto-loader
//
// Injected into Jellyfin's main HTML by SleepTimerMiddleware. Checks
// localStorage for the install flag and, if set, loads the full client
// injection script. Served as a plugin page so it can be referenced via
// <script src> (avoids CSP inline-script restrictions).
(function() {
    // Skip iframes (config page, etc.) — only run in the top window
    if (window.top !== window.self) return;

    // Only load if the user has installed the button on this device
    if (localStorage.getItem('sleeptimer_installed') !== 'true') return;

    // Remove any previous inject script
    var old = document.getElementById('sleepTimerInjectScript');
    if (old) old.remove();

    var s = document.createElement('script');
    s.id = 'sleepTimerInjectScript';

    // Resolve the plugin's file endpoint from this script's own URL, so an install
    // served under a base path (/jellyfin/web/...) loads the inject script from the
    // same tree instead of a hardcoded /web/ path.
    var base = '/web/ConfigurationPage';
    var self = document.currentScript;
    if (self && self.src && self.src.indexOf('ConfigurationPage') !== -1) {
        base = self.src.split('?')[0];
    } else if (window.location && window.location.pathname) {
        // currentScript is unavailable (the tag was moved or the script was evaluated):
        // keep the base path the page was served under, the way the config page does.
        var here = window.location.pathname;
        var idx = here.indexOf('/web/');
        if (idx >= 0) base = here.substring(0, idx) + '/web/ConfigurationPage';
    }

    s.src = base + '?name=sleep-timer-inject.js';
    s.onload = function() {
        console.log('[SleepTimer] Inject script loaded via auto-loader');
    };
    s.onerror = function() {
        console.error('[SleepTimer] Failed to load inject script');
    };
    document.head.appendChild(s);
})();