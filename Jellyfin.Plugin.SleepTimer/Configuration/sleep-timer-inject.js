// Jellyfin Sleep Timer — Client-side injection script
//
// Adds a sleep timer button to the video player OSD and a settings panel.
// When the countdown reaches zero, shows an "Are you still watching?" dialog.
// The server is the source of truth — every action (start, extend, cancel,
// popup response) goes through the API. On load, the client syncs from the
// server so a page refresh doesn't lose the timer.
//
// This script is loaded by sleeptimer-autoloader.js (via middleware injection)
// or manually from the config page's Install button.
//
// Jellyfin 12.x compatibility: uses multiple selector strategies to find
// the OSD button container, falling back gracefully if class names change.
//
// Layout of this file, in order — each section starts with a banner comment:
//   API helpers            getApiBase, authHeaders, apiGet/apiPost/apiDelete
//   Server sync            syncFromServer — resume a timer after a page reload
//   Button + OSD           createSleepTimerButton, findOsdInsertionPoint, injectButton
//   Panel UI               showSleepTimerPanel: presets, extend, cancel, auto-close
//   Timer logic            startDurationTimer, extendTimer, cancelTimer, startCountdown
//   Popup                  promptExpiry, showStillWatchingPopup and its two choices
//   Volume fade            startVolumeFade, applyFadeStep, restoreVolume
//   Notices                notify — the transient toast
//   OSD detection          startOsdWatcher, the MutationObserver that keeps the button
//   Lifecycle              cleanup, fullscreen re-parenting, visibility, boot

(function() {
    'use strict';

    // Tuning constants. Kept in one place so the timing and stacking decisions are
    // visible without decoding literals scattered through the DOM code.
    var TICK_MS = 1000;          // countdown tick and fade backstop resolution
    var AUTO_CLOSE_MS = 4000;    // settings panel closes itself once the pointer rests
    var Z_PANEL = 9999;          // below the popup: when both are open, the popup wins
    var Z_POPUP = 10000;         // above the panel
    var Z_TOAST = 10001;         // above everything: a notice must stay readable
    var FALLBACK_GRACE_SECONDS = 60; // dialog length used only when the server cannot be read
    var EXPIRY_RETRY_MS = 500;      // fast poll while the server's state catches up with expiry
    var EXPIRY_RETRY_SLOW_MS = 1000;// later hops: an episode change can take several seconds
    var EXPIRY_WAIT_MS = 20000;     // longer than the server's 15 s resume grace, plus a tick
    var RESTORE_WINDOW_MS = 30000;  // how long a volume restore retries while the player re-renders

    // Clean up any previous instance (re-injection safety)
    if (window.__sleepTimerCleanup) { window.__sleepTimerCleanup(); }

    var sleepTimerInterval = null;       // setInterval handle for the local countdown
    var expiryRetryTimer = null;         // pending retry from promptExpiry; cleared by cancel and cleanup
    var restoreRetryTimer = null;        // pending restore retry while the player has no media element
    var sleepTimerEnd = null;             // epoch ms, synced from server EndTime
    var currentSessionId = null;          // session ID from server
    var currentTimerId = null;            // server TimerId of the timer this page mirrors
    var popupShown = false;               // true while the popup is visible
    var syncedFromServer = false;         // guard so syncFromServer runs once
    var mutationObserver = null;          // MutationObserver for OSD detection
    var fadeInterval = null;              // backstop interval handle for the volume fade
    var popupInterval = null;             // countdown interval of the "still watching?" dialog
    var dialogGeneration = 0;             // bumped when a dialog is dismissed; stale reads compare it
    var fadeStartMs = null;               // wall-clock start of the fade (epoch ms)
    var fadeTotalMs = null;               // total fade length (ms)
    var fadeStartVolume = null;           // volume the fade begins from
    var originalVolume = null;            // volume captured when the fade begins
    var fadeRestored = false;             // guard so we only restore volume once
    var fadeMedia = null;                 // media element the fade is bound to
    var fadeTimeUpdateHandler = null;     // timeupdate listener (cleared on restore)
    var fadeVerifyLogged = false;         // one-shot log if volume gets reverted
    var restoreDeadlineMs = 0;            // wall-clock end of the restore retry window

    // ------------------------------------------------------------------
    // API helpers — thin wrappers around fetch with auth headers
    // ------------------------------------------------------------------

    // Resolves Jellyfin's API client, whichever global currently carries it.
    function getApi() {
        if (window.ApiClient) return window.ApiClient;
        if (window.Connections && window.Connections.currentApiClient) {
            return window.Connections.currentApiClient();
        }
        return null;
    }

    // Resolves the Jellyfin server address from ApiClient or location fallback
    function getApiBase() {
        var api = getApi();
        if (api && api.serverAddress) {
            return api.serverAddress().replace(/\/+$/, '');
        }
        return window.location ? window.location.origin : '';
    }

    // Extracts the auth token from ApiClient
    function getAuthToken() {
        var api = getApi();
        if (api && api.accessToken) return api.accessToken();
        return '';
    }

    // Reads one value from ApiClient without letting a missing or throwing accessor
    // break the header.
    function apiValue(api, name, fallback) {
        try {
            if (api && typeof api[name] === 'function') {
                var value = api[name]();
                if (value) return value;
            }
        } catch (e) { /* fall through to the default */ }
        return fallback;
    }

    // Values are interpolated into a quoted-string; a quote or newline inside a device
    // name would end the value early and get the whole Authorization header rejected.
    function authValue(value) {
        return String(value === null || value === undefined ? '' : value)
            .replace(/"/g, '')
            .replace(/[\r\n]/g, ' ');
    }

    // Builds the auth headers. Jellyfin 12 disables legacy authorization, so
    // X-Emby-Token on its own answers 401: the token has to travel in the MediaBrowser
    // Authorization header. The legacy header stays alongside for 10.x / 12.0-12.3.
    function authHeaders() {
        var api = getApi();
        var token = getAuthToken();
        return {
            'Authorization': 'MediaBrowser ' + [
                'Client="' + authValue(apiValue(api, 'clientName', 'Jellyfin Sleep Timer')) + '"',
                'Device="' + authValue(apiValue(api, 'deviceName', 'Jellyfin Web')) + '"',
                'DeviceId="' + authValue(apiValue(api, 'deviceId', '')) + '"',
                'Version="' + authValue(apiValue(api, 'applicationVersion', '1.0')) + '"',
                'Token="' + authValue(token) + '"'
            ].join(', '),
            'X-Emby-Token': token,
            'Content-Type': 'application/json'
        };
    }

    // Gets the current Jellyfin user ID from ApiClient
    function getCurrentUserId() {
        var api = getApi();
        if (api && api.getCurrentUserId) return api.getCurrentUserId();
        return null;
    }

    // Error carrying the HTTP status, so callers can tell "this resource does not
    // exist" (404) from a network or server failure instead of guessing.
    function apiError(path, status) {
        var err = new Error(path + ' returned ' + status);
        err.status = status;
        return err;
    }

    // POST JSON to the Sleep Timer API, returns parsed response
    function apiPost(path, body) {
        return fetch(getApiBase() + path, {
            method: 'POST',
            headers: authHeaders(),
            body: JSON.stringify(body)
        }).then(function(r) {
            if (!r.ok) throw apiError(path, r.status);
            return r.json();
        });
    }

    // DELETE to the Sleep Timer API, returns parsed response
    function apiDelete(path) {
        return fetch(getApiBase() + path, {
            method: 'DELETE',
            headers: authHeaders()
        }).then(function(r) {
            if (!r.ok) throw apiError(path, r.status);
            return r.json();
        });
    }

    // GET from the Sleep Timer API, returns parsed response
    function apiGet(path) {
        return fetch(getApiBase() + path, {
            headers: authHeaders()
        }).then(function(r) {
            if (!r.ok) throw apiError(path, r.status);
            return r.json();
        });
    }

    // ------------------------------------------------------------------
    // Server sync — resume countdown after page refresh
    // ------------------------------------------------------------------

    // When the server reports the timer's end instant, that is the clock to count
    // against; RemainingSeconds is only a fallback for an answer without EndTime.
    function endFromServer(data) {
        if (data && data.EndTime) {
            var ms = new Date(data.EndTime).getTime();
            if (!isNaN(ms)) return ms;
        }
        return Date.now() + Math.max(0, (data && data.RemainingSeconds) || 0) * 1000;
    }

    // Adopts a running/interrupted timer the server reports: count down to its end,
    // drop anything a previous timer left on screen, and remember which instances the
    // server answers for. One path for page load, an OSD rebuild, and an expiry read
    // that finds the timer alive again (extended elsewhere, or resumed after a stop).
    //
    // Refuses an answer that names a different session: a timer-by-user read falls back
    // to another device's timer when this device has none, and adopting it would aim
    // this page's popup answer at the other player. Returns false in that case.
    function adoptServerTimer(data) {
        if (currentSessionId && data.SessionId && data.SessionId !== currentSessionId) {
            return false;
        }
        sleepTimerEnd = endFromServer(data);
        currentSessionId = currentSessionId || data.SessionId || null;
        currentTimerId = data.TimerId || currentTimerId;
        dismissDialog();
        startCountdown();
        updateOsdCountdown(Math.max(0, Math.ceil((sleepTimerEnd - Date.now()) / 1000)));
        return true;
    }

    // Forgets the timer this page mirrors: interval, OSD text, pending retries, ids.
    // Used wherever the server no longer has the timer — the dialog's countdown ran
    // out, a cancel succeeded (or answered 404), an expiry poll stood down, a cleanup.
    function clearTimerState() {
        sleepTimerEnd = null;
        currentSessionId = null;
        currentTimerId = null;
        popupShown = false;
        if (sleepTimerInterval) {
            clearInterval(sleepTimerInterval);
            sleepTimerInterval = null;
        }
        if (expiryRetryTimer) {
            clearTimeout(expiryRetryTimer);
            expiryRetryTimer = null;
        }
        updateOsdCountdown(0);
    }

    // Sync with the server on load. If a timer is already running (e.g. after
    // page refresh), resume the countdown from the server's EndTime. If the
    // timer already expired and the popup is pending, show it immediately.
    function syncFromServer() {
        if (syncedFromServer) return;
        syncedFromServer = true;

        var userId = getCurrentUserId();
        if (!userId) return;

        apiGet('/SleepTimer/TimerByUser/' + userId)
            .then(function(data) {
                // Interrupted means playback stopped on this session a moment ago and
                // the timer is still armed, waiting for playback to resume. Mirror it
                // like a running timer so the countdown stays on screen. RemainingSeconds
                // is reported in whole seconds rounded up, so a timer with time left is
                // never answered at zero; EndTime is still the authority.
                if (data && (data.State === 'Running' || data.State === 'Interrupted') && (data.EndTime || data.RemainingSeconds > 0)) {
                    if (adoptServerTimer(data)) {
                        console.log('[SleepTimer] Synced from server: ' + data.RemainingSeconds + 's remaining, session ' + data.SessionId);
                    } else {
                        // The answer is about another session's timer: this page's timer is
                        // gone (and was replaced by nothing it can show). Drop the stale
                        // countdown instead of leaving it up while logging a sync.
                        clearTimerState();
                    }
                } else if (data && data.State === 'PopupPending' && data.PopupRemainingSeconds > 0) {
                    // Timer expired while the page was loading — show the popup. A pending
                    // timer the server reports for a different session is another device's
                    // dialog, not this page's: drop this page's stale state and leave it be.
                    if (currentSessionId && data.SessionId && data.SessionId !== currentSessionId) {
                        clearTimerState();
                        return;
                    }
                    sleepTimerEnd = endFromServer(data);
                    currentSessionId = data.SessionId;
                    currentTimerId = data.TimerId || currentTimerId;
                    popupShown = true;
                    // The countdown interval from an OSD rebuild belongs to the timer the
                    // server has now moved to the dialog; it would keep ticking under it.
                    if (sleepTimerInterval) {
                        clearInterval(sleepTimerInterval);
                        sleepTimerInterval = null;
                    }
                    updateOsdCountdown(0);
                    showStillWatchingPopup(data.PopupRemainingSeconds);
                    console.log('[SleepTimer] Synced from server: popup pending, ' + data.PopupRemainingSeconds + 's grace remaining');
                }
            })
            .catch(function(e) {
                // 404 means the server has no timer for this user: that is an answer, not
                // a failure. Anything else is worth a line in the console.
                if (!(e && e.status === 404)) {
                    console.error('[SleepTimer] Sync error:', e);
                }
            });
    }

    // ------------------------------------------------------------------
    // Button creation and OSD injection
    // ------------------------------------------------------------------

    // Creates the bedtime icon button shown in the player OSD
    function createSleepTimerButton() {
        var btn = document.createElement('button');
        // Keep paper-icon-button-light for 10.x compatibility, but also add
        // a plain class for 12.x which may not use the custom element
        btn.setAttribute('is', 'paper-icon-button-light');
        btn.className = 'btnSleepTimer autoSize';
        btn.title = 'Sleep Timer';
        btn.innerHTML = '<span class="xlargePaperIconButton material-icons" aria-hidden="true" style="font-size:1.8em">bedtime</span>';
        btn.addEventListener('click', showSleepTimerPanel);
        return btn;
    }

    // Creates the countdown display that sits next to the button in the OSD
    function createOsdCountdown() {
        var wrapper = document.createElement('div');
        wrapper.className = 'sleepTimerOsdCountdown';
        wrapper.style.cssText = [
            'display:none',
            'align-items:center',
            'margin-left:4px'
        ].join(';');

        var countdown = document.createElement('span');
        countdown.id = 'sleepTimerOsdCountdown';
        countdown.style.cssText = [
            'font-size:0.9rem',
            'color:#0084ff',
            'font-weight:600',
            'font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif',
            'min-width:42px',
            'text-align:center',
            'padding:0 6px',
            'cursor:default'
        ].join(';');

        var clearBtn = document.createElement('button');
        clearBtn.setAttribute('is', 'paper-icon-button-light');
        clearBtn.className = 'sleepTimerClearBtn autoSize';
        clearBtn.title = 'Clear sleep timer';
        clearBtn.style.cssText = 'opacity:0.7';
        clearBtn.innerHTML = '<span class="xlargePaperIconButton material-icons" aria-hidden="true" style="font-size:1.2em">close</span>';
        clearBtn.addEventListener('click', function(e) {
            e.stopPropagation();
            // Only claim the timer was cleared once the server confirms it.
            cancelTimer().then(function(cleared) {
                if (cleared) notify('Sleep timer cleared');
            });
        });

        wrapper.appendChild(countdown);
        wrapper.appendChild(clearBtn);
        return wrapper;
    }

    // Finds the OSD button container using multiple selector strategies.
    // Returns the parent element where the sleep timer button should be
    // inserted, or null if the OSD isn't present yet.
    //
    // Strategy 1: Find the subtitle button and insert next to it (10.x)
    // Strategy 2: Find an .osdButtons container (10.x fallback)
    // Strategy 3: Find any container with .btnSubtitles or [data-action="subtitles"] (12.x)
    // Strategy 4: Find the OSD bottom bar by class or role and append
    function findOsdInsertionPoint() {
        // Strategy 1: Subtitle button (10.x class name)
        var subtitleBtn = document.querySelector('.btnSubtitles');
        if (subtitleBtn && subtitleBtn.parentNode) {
            return { parent: subtitleBtn.parentNode, anchor: subtitleBtn, mode: 'after' };
        }

        // Strategy 3: Subtitle button (12.x — may use different class or data attribute)
        subtitleBtn = document.querySelector('[data-action="subtitles"]') ||
                      document.querySelector('button[title*="Subtitle"]') ||
                      document.querySelector('button[title*="subtitle"]');
        if (subtitleBtn && subtitleBtn.parentNode) {
            return { parent: subtitleBtn.parentNode, anchor: subtitleBtn, mode: 'after' };
        }

        // Strategy 2: osdButtons container (10.x)
        var buttonsRow = document.querySelector('.osdButtons');
        if (buttonsRow) {
            return { parent: buttonsRow, anchor: null, mode: 'append' };
        }

        // Strategy 4: OSD bottom bar — try multiple selectors
        var osdBottom = document.querySelector('.videoOsdBottom') ||
                        document.querySelector('[class*="osdBottom"]') ||
                        document.querySelector('[class*="osd-bottom"]') ||
                        document.querySelector('.videoPlayer')?.querySelector('[class*="buttons"]');
        if (osdBottom) {
            // Try to find a button row inside it
            var innerButtons = osdBottom.querySelector('.osdButtons') ||
                               osdBottom.querySelector('[class*="buttons"]') ||
                               osdBottom.querySelector('[class*="controls"]');
            if (innerButtons) {
                return { parent: innerButtons, anchor: null, mode: 'append' };
            }
            // Just append to the OSD bottom itself
            return { parent: osdBottom, anchor: null, mode: 'append' };
        }

        return null;
    }

    // Injects the button and countdown into the OSD. Returns true on success,
    // false if the OSD isn't present yet (caller polls).
    function injectButton() {
        // Check if button is already present
        if (document.querySelector('.btnSleepTimer')) return true;

        var insertion = findOsdInsertionPoint();
        if (!insertion) return false;

        var sleepBtn = createSleepTimerButton();
        var osdCountdown = createOsdCountdown();

        if (insertion.mode === 'after' && insertion.anchor) {
            insertion.parent.insertBefore(sleepBtn, insertion.anchor.nextSibling);
            insertion.parent.insertBefore(osdCountdown, sleepBtn.nextSibling);
        } else {
            insertion.parent.appendChild(sleepBtn);
            insertion.parent.appendChild(osdCountdown);
        }

        // If a timer is already running (from server sync), show the countdown immediately
        if (sleepTimerEnd) {
            updateOsdCountdown(Math.max(0, Math.ceil((sleepTimerEnd - Date.now()) / 1000)));
        }

        // Try server sync once the button is in the OSD.
        // Reset the guard so each OSD rebuild (e.g. switching shows) re-syncs
        // from the server, picking up any timer that survived the navigation.
        syncedFromServer = false;
        syncFromServer();

        return true;
    }

    // Updates the OSD countdown text. Pass 0 to hide it.
    function updateOsdCountdown(remaining) {
        var el = document.getElementById('sleepTimerOsdCountdown');
        if (el) {
            el.textContent = remaining > 0 ? formatTime(remaining) : '';
        }
        var wrapper = document.querySelector('.sleepTimerOsdCountdown');
        if (wrapper) {
            wrapper.style.display = remaining > 0 ? 'flex' : 'none';
        }
    }

    // ------------------------------------------------------------------
    // Panel UI — the popup settings panel with preset durations
    // ------------------------------------------------------------------

    // Shows the settings panel. If already open, closes it. Auto-closes after
    // 4 seconds of inactivity. Offers preset durations and, if a timer is
    // active, extend/cancel controls.
    function showSleepTimerPanel() {
        var existing = document.getElementById('sleepTimerPanel');
        if (existing) {
            existing.remove();
            return;
        }

        var autoCloseTimer = null;

        // The panel closes itself 4s after the pointer stops moving so it can never
        // sit on top of the player indefinitely; any interaction restarts the clock.
        function startAutoClose() {
            if (autoCloseTimer) clearTimeout(autoCloseTimer);
            autoCloseTimer = setTimeout(function() {
                var p = document.getElementById('sleepTimerPanel');
                if (p) p.remove();
            }, AUTO_CLOSE_MS);
        }

        // Stops the auto-close while the pointer is over the panel.
        function cancelAutoClose() {
            if (autoCloseTimer) {
                clearTimeout(autoCloseTimer);
                autoCloseTimer = null;
            }
        }

        var activeTimer = sleepTimerEnd ? Math.max(0, Math.ceil((sleepTimerEnd - Date.now()) / 1000)) : 0;

        var panel = document.createElement('div');
        panel.id = 'sleepTimerPanel';
        panel.style.cssText = [
            'position:fixed',
            'bottom:120px',
            'right:20px',
            'background:rgba(16,16,16,0.95)',
            'border:1px solid #333',
            'border-radius:8px',
            'padding:20px',
            'z-index:' + Z_PANEL,
            'color:#ddd',
            'font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif',
            'min-width:280px',
            'box-shadow:0 4px 20px rgba(0,0,0,0.5)'
        ].join(';');

        panel.innerHTML = [
            '<div style="font-size:1.2rem;font-weight:600;margin-bottom:16px;color:#fff;display:flex;justify-content:space-between;align-items:center">',
                '<span>Sleep Timer</span>',
                sleepTimerEnd
                    ? '<span id="sleepTimerCountdown" style="font-size:1rem;color:#0084ff">' + formatTime(activeTimer) + '</span>'
                    : '',
            '</div>',

            '<div id="stDurationSection" style="margin-bottom:16px">',
                '<div style="display:grid;grid-template-columns:repeat(3,1fr);gap:6px">',
                    '<button class="stPreset" data-mins="15" style="padding:10px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;font-size:0.95rem">15m</button>',
                    '<button class="stPreset" data-mins="30" style="padding:10px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;font-size:0.95rem">30m</button>',
                    '<button class="stPreset" data-mins="45" style="padding:10px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;font-size:0.95rem">45m</button>',
                    '<button class="stPreset" data-mins="60" style="padding:10px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;font-size:0.95rem">1h</button>',
                    '<button class="stPreset" data-mins="90" style="padding:10px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;font-size:0.95rem">1.5h</button>',
                    '<button class="stPreset" data-mins="120" style="padding:10px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;font-size:0.95rem">2h</button>',
                '</div>',
            '</div>',

            '<div id="stActiveControls" style="display:' + (sleepTimerEnd ? 'block' : 'none') + ';margin-bottom:12px;padding-top:12px;border-top:1px solid #333">',
                '<div style="display:flex">',
                    '<button id="stAdd5" style="flex:1;padding:8px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;margin-right:8px">+5m</button>',
                    '<button id="stAdd15" style="flex:1;padding:8px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;margin-right:8px">+15m</button>',
                    '<button id="stAdd30" style="flex:1;padding:8px;background:#1a1a1a;color:#ddd;border:1px solid #333;border-radius:6px;cursor:pointer;margin-right:8px">+30m</button>',
                    '<button id="stCancel" style="flex:1;padding:8px;background:#d32f2f;color:#fff;border:none;border-radius:6px;cursor:pointer">Cancel</button>',
                '</div>',
            '</div>'
        ].join('');

        // In fullscreen only the player subtree is rendered, so a body-level panel is
        // invisible exactly when the timer matters most.
        (document.fullscreenElement || document.body).appendChild(panel);

        panel.addEventListener('click', startAutoClose);
        panel.addEventListener('mousemove', startAutoClose);
        startAutoClose();

        // Preset duration buttons — call server API to start
        var presetBtns = panel.querySelectorAll('.stPreset');
        for (var i = 0; i < presetBtns.length; i++) {
            presetBtns[i].addEventListener('click', function(e) {
                e.stopPropagation();
                cancelAutoClose();
                startDurationTimer(parseInt(this.dataset.mins, 10));
                panel.remove();
            });
        }

        // Active timer controls — call server API to extend/cancel. Bound whenever a
        // timer exists, including one that has already fired: the dialog covers the
        // player, not the panel, and "+15m" is the natural answer to "still watching?".
        if (sleepTimerEnd) {
            document.getElementById('stAdd5').addEventListener('click', function(e) {
                e.stopPropagation();
                cancelAutoClose();
                extendTimer(5);
                startAutoClose();
            });
            document.getElementById('stAdd15').addEventListener('click', function(e) {
                e.stopPropagation();
                cancelAutoClose();
                extendTimer(15);
                startAutoClose();
            });
            document.getElementById('stAdd30').addEventListener('click', function(e) {
                e.stopPropagation();
                cancelAutoClose();
                extendTimer(30);
                startAutoClose();
            });
            document.getElementById('stCancel').addEventListener('click', function(e) {
                e.stopPropagation();
                cancelAutoClose();
                cancelTimer();
                panel.remove();
            });
        }
    }

    // ------------------------------------------------------------------
    // Timer logic — server is source of truth, client mirrors locally
    // ------------------------------------------------------------------

    // Zero-pad a number to 2 digits
    function pad2(n) {
        n = String(n);
        return n.length < 2 ? '0' + n : n;
    }

    // Formats seconds as H:MM:SS or M:SS
    function formatTime(seconds) {
        var h = Math.floor(seconds / 3600);
        var m = Math.floor((seconds % 3600) / 60);
        var s = seconds % 60;
        if (h > 0) return h + ':' + pad2(m) + ':' + pad2(s);
        return m + ':' + pad2(s);
    }

    // Starts a timer: calls the server API, then begins the local countdown
    function startDurationTimer(minutes) {
        var userId = getCurrentUserId();
        if (!userId) {
            console.error('[SleepTimer] No user ID available');
            return;
        }

        apiPost('/SleepTimer/Start', {
            UserId: userId,
            DurationMinutes: minutes
        })
        .then(function(data) {
            if (data && data.sessionId) currentSessionId = data.sessionId;
            if (data && data.timerId) currentTimerId = data.timerId;
            sleepTimerEnd = data && data.endTime
                ? new Date(data.endTime).getTime()
                : Date.now() + minutes * 60 * 1000;

            // A dialog left over from the timer this one replaces has nothing to say now —
            // and any fade it started has to end with it, or the new timer plays muted.
            // This also drops a pending expiry retry, so the ordering above does not matter.
            dismissDialog();
            startCountdown();
            updateOsdCountdown(minutes * 60);
            notify('Sleep timer set for ' + formatTime(minutes * 60));
        })
        .catch(function(e) {
            console.error('[SleepTimer] Start failed:', e);
            notify('Failed to start sleep timer');
        });
    }

    // Extends the running timer by N minutes via the server API
    function extendTimer(minutes) {
        var userId = getCurrentUserId();
        if (!userId || !currentSessionId) {
            // Fallback: try without session ID, server will look up by user
            if (!userId) {
                console.error('[SleepTimer] No user ID for extend');
                return;
            }
        }

        apiPost('/SleepTimer/Extend', {
            UserId: userId,
            SessionId: currentSessionId || undefined,
            TimerId: currentTimerId || undefined,
            AdditionalMinutes: minutes
        })
        .then(function(data) {
            if (data && data.endTime) {
                // The server caps how far an extend can go, so follow the end time it
                // reports instead of adding the minutes to a countdown that would then
                // disagree with it.
                sleepTimerEnd = new Date(data.endTime).getTime();
            } else if (sleepTimerEnd) {
                sleepTimerEnd += minutes * 60 * 1000;
            }

            if (!sleepTimerEnd) {
                notify('Sleep timer extended');
                syncedFromServer = false;
                syncFromServer();
                return;
            }

            // An extended timer is running again on the server, so a dialog still on
            // screen is describing a timer that no longer exists: dismiss it (which also
            // stops its countdown and undoes any fade) and count down to the new end.
            dismissDialog();

            if (!sleepTimerInterval) {
                startCountdown();
            }

            var remaining = Math.max(0, Math.round((sleepTimerEnd - Date.now()) / 1000));
            updateOsdCountdown(remaining);
            // No computed time in the toast: it would be this device's clock, which can be
            // ahead of the server's, and "extended to 0:00" reads as a failure.
            notify('Sleep timer extended');
        })
        .catch(function(e) {
            console.error('[SleepTimer] Extend failed:', e);
            if (e && e.status === 404) {
                // The server no longer has this timer (dropped, stopped, superseded or a
                // restart): stop advertising a dead timer and ask what it has instead.
                dismissDialog();
                clearTimerState();
                syncedFromServer = false;
                syncFromServer();
                notify('Sleep timer no longer exists');
                return;
            }
            notify('Failed to extend sleep timer');
        });
    }

    // Cancels the running timer via the server API. Resolves to true when the server
    // confirmed there is no timer left for this session — by cancelling it or by
    // answering 404 — so callers can avoid reporting success on a real failure.
    function cancelTimer() {
        if (!currentSessionId) {
            console.warn('[SleepTimer] No session ID for cancel');
            return Promise.resolve(false);
        }

        var url = '/SleepTimer/Cancel/' + encodeURIComponent(currentSessionId);
        if (currentTimerId) url += '?TimerId=' + encodeURIComponent(currentTimerId);

        return apiDelete(url)
        .then(function() {
            // The dialog, its countdown and any fade all belong to the timer that just
            // went away; leaving them up left a cancelled timer still saying "your sleep
            // timer has ended".
            dismissDialog();
            clearTimerState();
            return true;
        })
        .catch(function(e) {
            if (e && e.status === 404) {
                // Nothing to cancel: the server already dropped it (expired with the popup
                // off, interrupted grace elapsed, server restart). Clear the countdown and
                // ask what the server has for this user instead of leaving a dead timer up.
                console.warn('[SleepTimer] Cancel: server has no timer for this session; clearing locally');
                dismissDialog();
                clearTimerState();
                syncedFromServer = false;
                syncFromServer();
                return true;
            }
            console.error('[SleepTimer] Cancel failed:', e);
            return false;
        });
    }

    // Starts the local countdown interval — updates the OSD every second
    function startCountdown() {
        if (sleepTimerInterval) clearInterval(sleepTimerInterval);
        sleepTimerInterval = setInterval(function() {
            if (!sleepTimerEnd) {
                clearInterval(sleepTimerInterval);
                sleepTimerInterval = null;
                updateOsdCountdown(0);
                return;
            }

            var remaining = Math.max(0, Math.ceil((sleepTimerEnd - Date.now()) / 1000));

            // Update OSD countdown
            updateOsdCountdown(remaining);

            // Update panel countdown if the panel is open
            var panelCountdown = document.getElementById('sleepTimerCountdown');
            if (panelCountdown) {
                panelCountdown.textContent = formatTime(remaining);
            }

            // Timer has reached zero — show the popup (if not already shown)
            if (remaining <= 0 && !popupShown) {
                popupShown = true;
                clearInterval(sleepTimerInterval);
                sleepTimerInterval = null;
                // Duration comes from the server so the popup and the volume
                // fade always use the configured grace period.
                promptExpiry();
            }
        }, TICK_MS);
    }

    // Asks the server how long the grace period is, then shows the popup.
    // The server advances the state on its own tick and this device's clock may run
    // ahead of it, so a fresh expiry can read "Running" for a moment. An episode change
    // also puts the timer through "Interrupted" for as long as the server's resume
    // grace, so the wait is sized for that rather than for a single tick.
    // `token` pins the call to the countdown it started for; `until` bounds the wait.
    // Falls back to FALLBACK_GRACE_SECONDS when the server cannot be reached.
    function promptExpiry(token, until, slow) {
        token = (token === undefined) ? sleepTimerEnd : token;
        until = until || Date.now() + EXPIRY_WAIT_MS;
        var generation = dialogGeneration;

        if (expiryRetryTimer) {
            clearTimeout(expiryRetryTimer);
            expiryRetryTimer = null;
        }

        var userId = getCurrentUserId();
        if (!userId) {
            showStillWatchingPopup(FALLBACK_GRACE_SECONDS, null);
            return;
        }

        apiGet('/SleepTimer/TimerByUser/' + userId)
            .then(function(data) {
                // The dialog this read was for has been dismissed while the request was
                // in flight (extend, cancel, new timer): the answer is no longer wanted.
                if (generation !== dialogGeneration) return;

                if (data && data.State === 'PopupPending' && data.PopupRemainingSeconds > 0) {
                    // Keep the session this countdown belongs to. With two devices armed
                    // for one user, adopting whatever TimerByUser answers with would aim
                    // the popup's stop response at the other one. A pending dialog for
                    // another session is that device's dialog, not this page's: stand
                    // down here instead of showing it.
                    if (currentSessionId && data.SessionId && data.SessionId !== currentSessionId) {
                        standDownAfterExpiry(token);
                        return;
                    }
                    if (!currentSessionId) currentSessionId = data.SessionId || null;
                    currentTimerId = data.TimerId || currentTimerId;
                    showStillWatchingPopup(data.PopupRemainingSeconds, data.FadeDurationSeconds);
                } else if (data && data.State === 'PopupPending') {
                    // Grace already nearly over: the server's hard stop is imminent, so
                    // there is nothing left to ask and no countdown worth keeping.
                    standDownAfterExpiry(token);
                } else if (data && (data.State === 'Running' || data.State === 'Interrupted') && (data.EndTime || data.RemainingSeconds > 0)) {
                    // The timer is alive: extended on another client while this one
                    // polled, or resumed after a stop report at an episode end. Mirror it
                    // instead of giving up on a timer the server still intends to fire —
                    // unless the answer describes another session's timer, in which case
                    // this device's timer is gone and the countdown stands down.
                    if (!adoptServerTimer(data)) {
                        standDownAfterExpiry(token);
                    }
                } else if (Date.now() < until) {
                    // Not popup-pending with time left, and not gone: the server has not
                    // moved the timer on yet, or this clock is ahead of it. Interrupted is
                    // not terminal either — a stop report at an episode end is exactly
                    // what an expiry can land on, and the next start report returns the
                    // timer to running and then to the popup.
                    expiryRetryTimer = setTimeout(function() {
                        expiryRetryTimer = null;
                        promptExpiry(token, until, true);
                    }, slow ? EXPIRY_RETRY_SLOW_MS : EXPIRY_RETRY_MS);
                } else {
                    // Waited out the whole window and the server reports no live timer for
                    // this user. Stop driving the countdown from here — leaving
                    // sleepTimerEnd set left the OSD stuck with no interval and no dialog
                    // until the player was rebuilt.
                    standDownAfterExpiry(token);
                }
            })
            .catch(function(e) {
                // The dialog this read was for has been dismissed while the request was in
                // flight (the viewer cancelled, extended or started a new timer): a failure
                // that lands now must not open the fallback dialog or tear down the new
                // countdown.
                if (generation !== dialogGeneration) return;

                if (e && e.status === 404) {
                    // 404 means the server has no timer for this user: cancelled from
                    // another device, expired with the popup disabled, dropped after an
                    // interrupted playback, or the server restarted. Showing the dialog
                    // here would block a dead player for the whole grace period, so stand
                    // down instead.
                    standDownAfterExpiry(token);
                    return;
                }

                // Genuine failure (network, timeout, 5xx): the local countdown is the
                // only information left, so use it.
                console.error('[SleepTimer] Could not read grace period, using fallback:', e);
                showStillWatchingPopup(FALLBACK_GRACE_SECONDS, null);
            });
    }

    // Tears a countdown down without showing a dialog: the server has no live timer
    // for this device, so there is nothing for the viewer to answer. Only the countdown
    // the caller was watching is torn down — if a new timer was started, or the timer
    // was extended, while the request was in flight, the server is asked again instead
    // and that countdown keeps running.
    function standDownAfterExpiry(token) {
        if (sleepTimerEnd !== token) {
            popupShown = false;
            syncedFromServer = false;
            syncFromServer();
            return;
        }

        clearTimerState();
    }

    // ------------------------------------------------------------------
    // "Are you still watching?" popup
    // ------------------------------------------------------------------

    // Tears the dialog down and stops its countdown. Callers decide what happens to the
    // timer itself; this only closes the UI. One owner for the interval, so an extend, a
    // new timer or a re-sync cannot leave a detached dialog's timer running into the next
    // one — the stale interval would clear the *new* dialog's countdown when it expired.
    function closePopupUi() {
        if (popupInterval) {
            clearInterval(popupInterval);
            popupInterval = null;
        }
        var p = document.getElementById('sleepTimerPopup');
        if (p) p.remove();
    }

    // The viewer has moved past the dialog — extended the timer, started a new one, or
    // cancelled: close it, forget it, and put the volume back. The fade runs on its own
    // engine and would otherwise keep ramping to zero with nothing left to stop into.
    function dismissDialog() {
        closePopupUi();
        popupShown = false;
        restoreVolume();

        // A read that is still in flight belongs to the dialog that just went away: bump
        // the generation so its response cannot arm a fresh retry or open a new dialog
        // for whatever the server reports by the time it lands.
        dialogGeneration++;
        if (expiryRetryTimer) {
            clearTimeout(expiryRetryTimer);
            expiryRetryTimer = null;
        }
    }

    // Shows the "Are you still watching?" dialog with a countdown.
    // The user can continue watching or stop now. If they don't respond
    // within the timeout, the server will hard-stop playback as a fallback.
    function showStillWatchingPopup(secondsRemaining, fadeSeconds) {
        // One dialog at a time: this closes an existing node and clears the countdown it
        // was running, so a re-show cannot inherit a stale interval.
        closePopupUi();

        var remaining = (secondsRemaining === null || secondsRemaining === undefined) ? 60 : secondsRemaining;

        var popup = document.createElement('div');
        popup.id = 'sleepTimerPopup';
        popup.style.cssText = [
            'position:fixed',
            'top:50%',
            'left:50%',
            'transform:translate(-50%,-50%)',
            'background:rgba(16,16,16,0.98)',
            'border:1px solid #333',
            'border-radius:12px',
            'padding:32px',
            'z-index:' + Z_POPUP,
            'color:#ddd',
            'font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif',
            'text-align:center',
            'min-width:340px',
            'box-shadow:0 8px 40px rgba(0,0,0,0.7)'
        ].join(';');

        popup.innerHTML = [
            '<div style="font-size:2rem;margin-bottom:8px">🌙</div>',
            '<div style="font-size:1.4rem;font-weight:600;margin-bottom:8px;color:#fff">Are you still watching?</div>',
            '<div style="font-size:0.95rem;color:#888;margin-bottom:20px">Your sleep timer has ended.</div>',
            '<div id="stPopupCountdown" style="font-size:1.8rem;font-weight:700;color:#0084ff;margin-bottom:24px">' + remaining + '</div>',
            '<div style="display:flex;gap:12px;justify-content:center">',
                '<button id="stContinueBtn" style="padding:10px 24px;background:#2a2a2a;color:#ddd;border:1px solid #444;border-radius:8px;cursor:pointer;font-size:1rem">Continue Watching</button>',
                '<button id="stStopBtn" style="padding:10px 24px;background:#d32f2f;color:#fff;border:none;border-radius:8px;cursor:pointer;font-size:1rem">Stop Now</button>',
            '</div>'
        ].join('');

        // Same fullscreen rule as the panel: mount where the viewer can actually see it.
        (document.fullscreenElement || document.body).appendChild(popup);

        // Begin the volume fade (if the server says one is active). Skipped while
        // originalVolume is set: that means a fade is already under way, or has finished
        // and is waiting to be restored, and restarting it would jump the volume back to
        // full for a moment.
        if (fadeSeconds && fadeSeconds > 0 && originalVolume === null) {
            startVolumeFade(fadeSeconds);
        }

        // Tells the server what the viewer chose. UserId is sent for older servers
        // that auto-detected the session by user; the current server ignores it and
        // uses the authenticated caller instead. TimerId names the timer this dialog
        // belongs to, so a dialog left open across a replacement cannot act on the new one.
        function reportResponse(action) {
            var userId = getCurrentUserId();
            if (!userId) return;
            apiPost('/SleepTimer/PopupResponse', {
                UserId: userId,
                SessionId: currentSessionId || undefined,
                TimerId: currentTimerId || undefined,
                Action: action
            }).catch(function(e) {
                console.error('[SleepTimer] Popup response failed:', e);
            });
        }

        document.getElementById('stContinueBtn').addEventListener('click', function() {
            reportResponse('continue');
            restoreVolume();
            clearTimerState();
            closePopupUi();
        });

        document.getElementById('stStopBtn').addEventListener('click', function() {
            // Restore first so the next session is not left muted.
            restoreVolume();
            reportResponse('stop');
            clearTimerState();
            closePopupUi();
        });

        // Escape key dismisses without stopping (accidental press protection)
        popup.addEventListener('keydown', function(e) {
            if (e.key === 'Escape') {
                e.preventDefault();
                reportResponse('continue');
                restoreVolume();
                clearTimerState();
                closePopupUi();
            }
        });
        popup.tabIndex = -1;
        popup.focus();

        // Countdown timer for the popup
        popupInterval = setInterval(function() {
            remaining--;
            var cdEl = document.getElementById('stPopupCountdown');
            if (cdEl) cdEl.textContent = remaining;
            if (remaining <= 0) {
                // The dialog ran out: the server hard-stops, and the timer is over — drop
                // the local mirror too, or the panel keeps offering controls for a timer
                // that no longer exists. No response is sent; the server stops itself.
                restoreVolume();
                closePopupUi();
                clearTimerState();
            }
        }, TICK_MS);
    }

    // ------------------------------------------------------------------
    // Volume fade
    // ------------------------------------------------------------------

    // Resolves the active media element. Jellyfin's web player renders a
    // <video> or <audio> tag; we search the top window to cover the player
    // living outside the config page iframe.
    function getMediaElement() {
        var target = window;
        try { target = window.top; } catch (e) { target = window; }
        if (!target || !target.document) return null;
        return target.document.querySelector('video.htmlvideoplayer') ||
               target.document.querySelector('video') ||
               target.document.querySelector('audio');
    }

    // Fades the media element's volume from its current level to 0 over
    // durationSeconds.
    //
    // The ramp is driven two ways so it survives background-tab throttling:
    //   1. timeupdate — fires from the media pipeline (~4x/sec while audio
    //      plays) and is not subject to the JS timer throttle that setInterval
    //      hits in a background tab. This is the primary driver.
    //   2. A 1s setInterval backstop, in case timeupdate stalls.
    //
    // Both paths compute volume from elapsed wall-clock time rather than a
    // tick counter, so a throttled tab jumps straight to the correct level
    // instead of falling behind. Both paths are idempotent, so double-firing
    // is harmless.
    //
    // No-op if no media element is found, which degrades gracefully to the
    // previous abrupt-stop behavior.
    function startVolumeFade(durationSeconds) {
        var media = getMediaElement();
        if (!media) {
            console.warn('[SleepTimer] Volume fade skipped — no media element found');
            return;
        }

        // Snapshot the user's volume so we can put it back afterwards.
        if (originalVolume === null) {
            originalVolume = typeof media.volume === 'number' ? media.volume : 1;
            fadeRestored = false;
        }
        restoreDeadlineMs = Date.now() + RESTORE_WINDOW_MS;

        // Reset any in-flight fade before starting a new one.
        stopFadeEngine();

        fadeMedia = media;
        fadeStartMs = Date.now();
        fadeTotalMs = Math.max(1, durationSeconds * 1000);
        fadeStartVolume = originalVolume;

        // Primary driver: media-pipeline driven, immune to timer throttling.
        fadeTimeUpdateHandler = function() { applyFadeStep(); };
        try {
            media.addEventListener('timeupdate', fadeTimeUpdateHandler);
        } catch (e) {
            console.warn('[SleepTimer] Could not attach timeupdate listener:', e);
        }

        // Backstop driver: covers the case where timeupdate stalls.
        fadeInterval = setInterval(applyFadeStep, TICK_MS);

        // Apply the first step immediately so the ramp starts without a delay.
        applyFadeStep();
    }

    // Applies one fade step computed from elapsed wall-clock time.
    // Safe to call any number of times; finishes and detaches at the end.
    function applyFadeStep() {
        if (fadeStartMs === null || !fadeMedia) return;

        var elapsed = Date.now() - fadeStartMs;
        var progress = elapsed / fadeTotalMs;
        if (progress > 1) progress = 1;

        var nextVolume = fadeStartVolume * (1 - progress);
        if (nextVolume < 0) nextVolume = 0;

        try {
            fadeMedia.volume = nextVolume;
        } catch (e) {
            console.error('[SleepTimer] Volume fade error:', e);
            stopFadeEngine();
            return;
        }

        // Detect the player silently reverting our value. Log once so it shows
        // up in the console without spamming every tick.
        if (!fadeVerifyLogged && progress > 0.1 && progress < 0.9) {
            var actual = fadeMedia.volume;
            if (Math.abs(actual - nextVolume) > 0.05) {
                fadeVerifyLogged = true;
                console.warn('[SleepTimer] Player is overriding fade volume (wanted ' +
                    nextVolume.toFixed(2) + ', got ' + actual.toFixed(2) + ')');
            }
        }

        if (progress >= 1) {
            stopFadeEngine();
        }
    }

    // Detaches the fade drivers without changing volume.
    function stopFadeEngine() {
        if (fadeInterval) {
            clearInterval(fadeInterval);
            fadeInterval = null;
        }

        if (fadeTimeUpdateHandler && fadeMedia) {
            try {
                fadeMedia.removeEventListener('timeupdate', fadeTimeUpdateHandler);
            } catch (e) { /* element may be gone */ }
        }

        fadeTimeUpdateHandler = null;
        fadeMedia = null;
        fadeStartMs = null;
        fadeTotalMs = null;
        fadeStartVolume = null;
    }

    // Restores the volume captured when the fade started. Safe to call
    // multiple times — only the first successful call does any work. If the player
    // happens to be between media elements right now (a re-render, a route change),
    // the value is kept and the restore is retried for a short window instead of
    // being dropped: the next session would otherwise start at whatever the fade
    // left on the new element.
    function restoreVolume() {
        stopFadeEngine();

        if (restoreRetryTimer) {
            clearTimeout(restoreRetryTimer);
            restoreRetryTimer = null;
        }
        if (originalVolume === null || fadeRestored) return;

        var media = getMediaElement();
        if (!media) {
            if (Date.now() < restoreDeadlineMs) {
                restoreRetryTimer = setTimeout(restoreVolume, TICK_MS);
            } else {
                originalVolume = null;
                fadeRestored = true;
                fadeVerifyLogged = false;
            }
            return;
        }

        try {
            media.volume = originalVolume;
        } catch (e) {
            console.error('[SleepTimer] Volume restore error:', e);
        }

        fadeRestored = true;
        originalVolume = null;
        fadeVerifyLogged = false;
        restoreDeadlineMs = 0;
    }

    // ------------------------------------------------------------------
    // Notification helper — shows a brief toast at the bottom of the screen
    // ------------------------------------------------------------------

    function notify(msg) {
        // Try Jellyfin's built-in toast system first
        if (window.require) {
            try {
                var toast = window.require('toast');
                if (toast) { toast(msg); return; }
            } catch (e) { /* fall through */ }
        }
        // Fallback: simple toast
        var t = document.createElement('div');
        t.className = 'sleepTimerToast';
        t.style.cssText = [
            'position:fixed',
            'bottom:80px',
            'left:50%',
            'transform:translateX(-50%)',
            'background:rgba(0,0,0,0.85)',
            'color:#fff',
            'padding:10px 20px',
            'border-radius:6px',
            'z-index:' + Z_TOAST,
            'font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif',
            'font-size:0.9rem',
            'transition:opacity 0.3s'
        ].join(';');
        t.textContent = msg;
        // Same fullscreen rule as the panel and the dialog: body-level nodes are
        // invisible while the player is fullscreened.
        (document.fullscreenElement || document.body).appendChild(t);
        setTimeout(function() {
            t.style.opacity = '0';
            setTimeout(function() { t.remove(); }, 300);
        }, 2500);
    }

    // ------------------------------------------------------------------
    // OSD detection — MutationObserver watches for the player to appear
    // ------------------------------------------------------------------

    function startOsdWatcher() {
        // Try immediately — the OSD might already be present.
        injectButton();

        // Always install the observer. Returning early when the button already
        // existed (clicking Install mid-playback, or any re-injection) left no observer
        // at all, so the next player rebuild dropped the button until a page reload.
        if (mutationObserver) mutationObserver.disconnect();

        mutationObserver = new MutationObserver(function() {
            // injectButton early-outs when .btnSleepTimer is present, so running it on
            // every batch is cheap and also repairs a rebuild that only removed nodes.
            injectButton();
        });

        // Watch the whole body subtree: the player is deep in the DOM.
        mutationObserver.observe(document.body, {
            childList: true,
            subtree: true
        });
    }

    // ------------------------------------------------------------------
    // Cleanup — called on re-injection or page unload
    // ------------------------------------------------------------------

    window.__sleepTimerCleanup = function() {
        // Put the volume back before tearing anything down, otherwise a
        // mid-fade cleanup would leave the player muted.
        try { restoreVolume(); } catch (e) { /* best effort */ }
        if (restoreRetryTimer) {
            clearTimeout(restoreRetryTimer);
            restoreRetryTimer = null;
        }
        restoreDeadlineMs = 0;

        if (sleepTimerInterval) {
            clearInterval(sleepTimerInterval);
            sleepTimerInterval = null;
        }
        if (expiryRetryTimer) {
            clearTimeout(expiryRetryTimer);
            expiryRetryTimer = null;
        }
        if (mutationObserver) {
            mutationObserver.disconnect();
            mutationObserver = null;
        }
        if (pageHideHandler) {
            try { window.removeEventListener('pagehide', pageHideHandler); } catch (e) { /* noop */ }
            pageHideHandler = null;
        }
        if (visibilityHandler) {
            try { document.removeEventListener('visibilitychange', visibilityHandler); } catch (e) { /* noop */ }
            visibilityHandler = null;
        }
        var btn = document.querySelector('.btnSleepTimer');
        if (btn) btn.remove();
        var countdown = document.querySelector('.sleepTimerOsdCountdown');
        if (countdown) countdown.remove();
        var panel = document.getElementById('sleepTimerPanel');
        if (panel) panel.remove();
        closePopupUi();
        sleepTimerEnd = null;
        currentSessionId = null;
        popupShown = false;
        syncedFromServer = false;
    };

    // ------------------------------------------------------------------
    // Volume restore safety nets
    // ------------------------------------------------------------------

    // Volume restore has to happen client-side — Jellyfin 12 exposes no
    // server-side volume API (PlaystateCommand has no SetVolume member, and
    // ISessionManager offers only SendPlaystateCommand). So we cover every
    // plausible exit path from the browser side.

    // Leaving the page mid-fade: restore synchronously before unload.
    var pageHideHandler = function() {
        try { restoreVolume(); } catch (e) { /* best effort */ }
    };

    // Tab hidden mid-fade: if the fade already completed, the volume is 0 and
    // nothing will tick again until the tab returns. Restore on hide so the
    // viewer never comes back to a silent player.
    var visibilityHandler = function() {
        if (document.visibilityState === 'hidden' && originalVolume !== null) {
            try { restoreVolume(); } catch (e) { /* best effort */ }
        }
    };

    try { window.addEventListener('pagehide', pageHideHandler); } catch (e) { /* noop */ }
    try { document.addEventListener('visibilitychange', visibilityHandler); } catch (e) { /* noop */ }

    // Entering or leaving fullscreen changes which subtree is rendered. Re-parent the
    // panel, the dialog and any live toast so they follow the viewer instead of
    // disappearing while the player is fullscreen, which is the normal way people watch.
    var fullscreenHandler = function() {
        var host = document.fullscreenElement || document.body;
        var ids = ['sleepTimerPopup', 'sleepTimerPanel'];
        for (var i = 0; i < ids.length; i++) {
            var el = document.getElementById(ids[i]);
            if (el && el.parentNode !== host) {
                try { host.appendChild(el); } catch (e) { /* noop */ }
            }
        }

        // Toasts carry a class rather than an id (there can be more than one in flight).
        var toasts = document.querySelectorAll('.sleepTimerToast');
        for (var j = 0; j < toasts.length; j++) {
            if (toasts[j].parentNode !== host) {
                try { host.appendChild(toasts[j]); } catch (e) { /* noop */ }
            }
        }
    };

    try { document.addEventListener('fullscreenchange', fullscreenHandler); } catch (e) { /* noop */ }


    // ------------------------------------------------------------------
    // Boot — start watching for the OSD
    // ------------------------------------------------------------------

    startOsdWatcher();

})();