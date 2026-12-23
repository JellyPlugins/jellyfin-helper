// Jellyfin Helper - Discovery home tab and sidebar script.
// Injected into index.html per request by the plugin and rendered into a native
// Home tab registered through native-tabs.js.
(function () {
    'use strict';

    // Guard against double initialization when the script tag is served twice.
    if (window.__jfhDiscoverySidebarInitialized) {
        return;
    }
    window.__jfhDiscoverySidebarInitialized = true;

    var TAB_ID = 'discovery';
    var TAB_ICON = 'explore';
    var SECTION_CLASS = 'jellyfinHelperSection';
    var NAV_ITEM_CLASS = 'jfhelper-nav-discovery';
    // Discovery has no standalone page, so the sidebar link activates the native Home tab.
    var API_URL = '/JellyfinHelper/Discovery/My';
    var _reportedImpressions = new WeakMap();
    var _pendingImpressions = new WeakMap();
    var _invalidDiscoveryDeliveries = new Set();
    var MAX_INVALID_DISCOVERY_DELIVERIES = 128;

    var TOAST_DURATION_MS = 5000;
    var POSTER_RETRY_DELAY_MS = 30000;

    var _seerrBaseUrl = '';
    var EXTERNAL_LINKS_URL = '/JellyfinHelper/Discovery/My/ExternalLinks';

    // Remounts render instantly from the last good payload for the same user; mutations
    // and denials clear it. Delivery expiry and the short empty backoff still apply.
    var _discoveryResultCache = null;
    var _backgroundRefreshInFlight = null;
    // Bumped on every mutation and on user change; a fetch captures it at start
    // and its result is discarded if the generation moved on while it was away.
    var _discoveryGeneration = 0;
    // Numbers captured requests, so a late answer can be told from a newer one.
    var _discoveryRequestOrder = 0;
    // Source requests can supersede each other without invalidating another tab's cache.
    var _sourceRequests = {};
    var _foregroundServiceRequests = {};
    var _discoveryViewGeneration = 0;
    var _discoverySourceVisit = 0;
    var _consumedDiscoveryItems = new Set();
    var _acceptedDiscoveryRefills = new Map();
    var _discoveryContainers = new WeakSet();
    var _deferredDiscoveryRechecks = {};

    function currentDiscoveryUserId() {
        return (typeof ApiClient !== 'undefined' && ApiClient.getCurrentUserId?.()) || '';
    }

    function isLoginPage() {
        var route = window.location.hash.replace(/^#!?\/?/, '').split(/[/?]/)[0].toLowerCase();
        if (route.endsWith('.html')) route = route.slice(0, -5);
        return route === 'login' || route === 'selectserver' || route === 'addserver';
    }

    function captureDiscoveryRequest() {
        var client = typeof ApiClient === 'undefined' ? null : ApiClient;
        return {
            order: ++_discoveryRequestOrder,
            generation: _discoveryGeneration,
            userId: currentDiscoveryUserId(),
            client: client,
            server: client?.getUrl?.(API_URL) || '',
            token: client?.accessToken?.() || ''
        };
    }

    function isCurrentDiscoveryRequest(request) {
        return request.generation === _discoveryGeneration && isSameDiscoverySession(request);
    }

    function isSameDiscoverySession(request) {
        if (!request) return false;
        var current = captureDiscoveryRequest();
        return request.userId === current.userId
            && request.client === current.client && request.server === current.server && request.token === current.token
            && !isLoginPage() && _hostSessionChanges === 0;
    }

    function beginDiscoverySourceRequest(source) {
        _sourceRequests[source]?.projectionObserver?.disconnect();
        var request = captureDiscoveryRequest();
        request.source = source;
        _sourceRequests[source] = request;
        return request;
    }

    function isCurrentDiscoverySourceRequest(request) {
        return isCurrentDiscoveryRequest(request) && _sourceRequests[request.source] === request;
    }

    // Fetches a service tab's list; concurrent callers for the same tab share one request.
    function fetchForegroundService(source, view) {
        var pending = _foregroundServiceRequests[source];
        if (pending?.promise && isCurrentDiscoverySourceRequest(pending)) return pending;
        var request = beginDiscoverySourceRequest(source);
        request.view = view;
        _foregroundServiceRequests[source] = request;
        request.promise = request.client.ajax({ type: 'GET', url: request.client.getUrl(SERVICE_TABS[source].url), dataType: 'json' });
        function settled() {
            if (_foregroundServiceRequests[source] === request) delete _foregroundServiceRequests[source];
        }
        request.promise.then(settled, settled);
        return request;
    }

    function captureDiscoveryView(container) {
        return { source: container._jfhDiscoverySource || _activeTab, version: container._jfhDiscoveryViewVersion || 0,
            ...captureDiscoveryVisit() };
    }

    function captureDiscoveryVisit() {
        return { route: window.location.hash, generation: _discoveryViewGeneration, visit: _discoverySourceVisit };
    }

    function isCurrentDiscoveryView(container, view) {
        return container.isConnected && !container.querySelector('.jfh-discovery-tabs')
            && isCurrentDiscoveryVisit(view)
            && (container._jfhDiscoverySource || _activeTab) === view.source && (container._jfhDiscoveryViewVersion || 0) === view.version;
    }

    function isCurrentDiscoveryVisit(view) {
        return window.location.hash === view.route && _discoveryViewGeneration === view.generation
            && _discoverySourceVisit === view.visit;
    }

    function selectDiscoverySource(source) {
        if (_activeTab !== source) {
            cancelDeferredDiscoveryRechecks();
            _discoverySourceVisit++;
        }
        _activeTab = source;
    }

    function fetchOwnDiscovery(view) {
        var request = _sourceRequests[TAB_OWN];
        if (request?.promise && !request.settled && isCurrentDiscoverySourceRequest(request)) {
            return request;
        }
        request = beginDiscoverySourceRequest(TAB_OWN);
        request.view = view;
        request.promise = request.client.ajax({ type: 'GET', url: request.client.getUrl(API_URL), dataType: 'json' });
        function settled() { request.settled = true; }
        request.promise.then(settled, settled);
        return request;
    }


    /** * Returns the URL only if it uses a safe http(s) scheme, otherwise ''. */
    function safeHttpUrl(url) {
        if (typeof url !== 'string') return '';
        var trimmed = url.trim();
        // Leading-scheme check is case-insensitive; reject anything that is not http(s)://.
        return /^https?:\/\//i.test(trimmed) ? trimmed : '';
    }

    var MAX_FAST_RETRIES = 60;  // 30 seconds at 500ms intervals (fast polling)
    var MAX_SLOW_RETRIES = 40;  // 2 minutes at 3s intervals (slow polling); total cap ~150s
    var SLOW_POLL_INTERVAL = 3000;

    // Retry budget is local to each call so concurrent/sequential waits never share a counter:
    // a previous attempt's accrued retries must not shorten a later one's wait.
    function waitForApi(callback, onTimeout) {
        var retries = 0;
        function attempt() {
            if (typeof ApiClient === 'undefined' || !ApiClient.getCurrentUserId || !ApiClient.getCurrentUserId()) {
                retries++;
                if (retries > MAX_FAST_RETRIES + MAX_SLOW_RETRIES) {
                    // ApiClient did not become available within ~150 seconds - bail out to
                    // prevent an indefinite timer leak on unauthenticated/guest sessions.
                    if (typeof onTimeout === 'function') onTimeout();
                    return;
                }
                var delay = retries <= MAX_FAST_RETRIES ? 500 : SLOW_POLL_INTERVAL;
                setTimeout(attempt, delay);
                return;
            }
            callback();
        }
        attempt();
    }

    var _strings = null;

    function loadStrings(callback, request) {
        request = request || captureDiscoveryRequest();
        // No lang parameter - the server returns the language configured in plugin settings
        return ApiClient.ajax({
            type: 'GET',
            url: ApiClient.getUrl('/JellyfinHelper/Translations'),
            dataType: 'json'
        }).then(function (data) {
            if (!isCurrentDiscoveryRequest(request)) return;
            _strings = data || {};
            callback();
        }).catch(function () {
            if (!isCurrentDiscoveryRequest(request)) return;
            _strings = {};
            callback();
        });
    }

    function t(key, fallback) {
        if (_strings?.[key]) return _strings[key];
        return fallback || key;
    }

    function getDiscoveryScoreClass(p) {
        if (p >= 80) return 'jfh-discovery-score-high';
        if (p >= 50) return 'jfh-discovery-score-mid';
        return 'jfh-discovery-score-low';
    }

    /**
     * Fetches the external links configuration (Seerr base URL) from the backend.
     * Best-effort: if the fetch fails, external link icons will still render but
     * the Seerr option in the popup will be hidden when _seerrBaseUrl is empty.
     */
    function loadExternalLinksConfig() {
        var request = captureDiscoveryRequest();
        return ApiClient.ajax({
            type: 'GET',
            url: ApiClient.getUrl(EXTERNAL_LINKS_URL),
            dataType: 'json'
        }).then(function (data) {
            if (!isCurrentDiscoveryRequest(request)) return;
            var url = safeHttpUrl(data?.SeerrUrl);
            var end = url.length;
            while (end > 0 && url[end - 1] === '/') end--;
            _seerrBaseUrl = url.slice(0, end);
        }).catch(function () {
            // Non-critical - Seerr link option will be hidden in the popup
        });
    }


    /** * Shows a temporary toast notification at the bottom-center of the viewport. * Used to surface error details from non-200 API responses without blocking the UI. */
    function showToast(message, duration) {
        window.JellyfinHelperUi.showToast(message, {
            className: 'jfh-discovery-toast',
            duration: duration || TOAST_DURATION_MS,
            closeLabel: t('close', 'Close')
        });
    }

    /** * Extracts a human-readable error message from an API error response. * Handles both XHR-style objects (responseText/responseJSON) and plain error objects. */
    function extractErrorMessage(err) {
        if (!err) return '';
        try {
            // ApiClient.ajax may expose responseJSON directly
            if (err.responseJSON?.Message) {
                return err.responseJSON.Message;
            }
            // Fall back to parsing responseText
            if (err.responseText) {
                var parsed = JSON.parse(err.responseText);
                if (parsed?.Message) return parsed.Message;
            }
        } catch (e) {
            // JSON parse failure - fall through to empty string
        }
        return '';
    }

    /** * Maps a raw server error message to a short, user-friendly i18n toast message. * Inspects the message text for HTTP status codes and returns an appropriate translation. */
    function getUserFriendlyErrorMessage(serverMessage) {
        var msg = (serverMessage || '').toLowerCase();
        if (msg.includes('http 403') || msg.includes('not linked') || msg.includes('no permission')) {
            return t('discoveryErrNoPermission', 'No permission. Contact your admin.');
        }
        if (msg.includes('http 5') || msg.includes('unreachable')) {
            return t('discoveryErrServerUnavailable', 'Server unreachable. Try again later.');
        }
        if (msg.includes('timed out') || msg.includes('timeout')) {
            return t('discoveryErrTimeout', 'Timed out. Try again later.');
        }
        return t('discoveryErrGeneric', 'Request failed. Try again later.');
    }

    function injectStyles() {
        if (document.getElementById('jfhelper-discovery-styles')) return;
        var style = document.createElement('style');
        style.id = 'jfhelper-discovery-styles';
        style.textContent =
            '@keyframes dspin { to { transform: rotate(360deg); } }' +
            '.jellyfinHelperSection .jfh-discovery-sidebar-heading { box-sizing:border-box;margin:0;padding:0.45em 0.8em;overflow:hidden;text-overflow:ellipsis;white-space:nowrap; }' +
            '.jellyfinHelperSection .jfh-discovery-modern-link { box-sizing:border-box;display:grid;grid-template-columns:1.25em minmax(0,1fr);align-items:center;column-gap:0.5em;width:100%;min-width:0;max-width:100%;min-height:2.75em;padding:0.5em 0.8em;color:inherit;text-decoration:none;border-radius:0.25em; }' +
            '.jellyfinHelperSection .jfh-discovery-modern-link .jfh-discovery-navigation-icon { width:1em;font-size:1.25em;line-height:1;text-align:center; }' +
            '.jellyfinHelperSection .jfh-discovery-modern-link .jfh-discovery-navigation-text { min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap; }' +
            '@media (hover:hover) and (pointer:fine) { .jellyfinHelperSection .jfh-discovery-modern-link:hover { background:rgba(255,255,255,0.08); } }' +
            '.jfh-discovery-container { max-width: 1920px; margin: 0 auto; padding: 1em clamp(0.5em, 3vw, 2em); container-type: inline-size; }' +
            // Tab content renders its own container inside the shell container: the inner one must not
            // add padding again or the grid/headers indent against the tab bar.
            '.jfh-discovery-container .jfh-discovery-container { max-width: none; margin: 0; padding: 0; }' +
            '.jfh-discovery-spinner { display:flex;justify-content:center;padding:2em; }' +
            '.jfh-discovery-spinner::after { content:"";width:24px;height:24px;border:3px solid rgba(255,255,255,0.2);border-top-color:#00a4dc;border-radius:50%;animation:dspin 0.8s linear infinite; }' +
            '.jfh-discovery-grid { display: grid; grid-template-columns: repeat(2, 1fr); gap: clamp(0.5em, 1.2vw, 1.2em); }' +
            '@media (min-width: 480px) { .jfh-discovery-grid { grid-template-columns: repeat(3, 1fr); } }' +
            '@media (min-width: 768px) { .jfh-discovery-grid { grid-template-columns: repeat(4, 1fr); } }' +
            '@media (min-width: 1024px) { .jfh-discovery-grid { grid-template-columns: repeat(5, 1fr); } }' +
            '@media (min-width: 1400px) { .jfh-discovery-grid { grid-template-columns: repeat(6, 1fr); } }' +
            '@media (min-width: 1920px) { .jfh-discovery-grid { grid-template-columns: repeat(7, 1fr); } }' +
            '@media (min-width: 2560px) { .jfh-discovery-grid { grid-template-columns: repeat(8, 1fr); } }' +
            // Container queries mirror the breakpoints above but key off the panel width instead of the
            // viewport, so a capped panel on an ultrawide screen gets columns it can actually fit. They come
            // last so they win where supported; older clients without @container keep the media rules above.
            '@container (min-width: 480px) { .jfh-discovery-grid { grid-template-columns: repeat(3, 1fr); } }' +
            '@container (min-width: 768px) { .jfh-discovery-grid { grid-template-columns: repeat(4, 1fr); } }' +
            '@container (min-width: 1024px) { .jfh-discovery-grid { grid-template-columns: repeat(5, 1fr); } }' +
            '@container (min-width: 1400px) { .jfh-discovery-grid { grid-template-columns: repeat(6, 1fr); } }' +
            '@container (min-width: 1920px) { .jfh-discovery-grid { grid-template-columns: repeat(7, 1fr); } }' +
            '@container (min-width: 2560px) { .jfh-discovery-grid { grid-template-columns: repeat(8, 1fr); } }' +
            '.jfh-discovery-card { background: rgba(255,255,255,0.05); border-radius: 8px; overflow: hidden; display: flex; flex-direction: column; }' +
            // Poster flip container
            '.jfh-discovery-card-poster { position: relative; perspective: 800px; cursor: pointer; overflow: hidden; }' +
            '.jfh-discovery-flip-inner { position: relative; width: 100%; aspect-ratio: 2/3; transition: transform 280ms cubic-bezier(0.45,0,0.55,1); transform-style: preserve-3d; }' +
            '.jfh-discovery-card-poster.flipped .jfh-discovery-flip-inner { transform: rotateY(180deg); }' +
            '.jfh-discovery-flip-front, .jfh-discovery-flip-back { position: absolute; top: 0; left: 0; width: 100%; height: 100%; backface-visibility: hidden; -webkit-backface-visibility: hidden; box-sizing: border-box; }' +
            '.jfh-discovery-flip-front img { width: 100%; height: 100%; object-fit: cover; display: block; }' +
            '.jfh-discovery-flip-back { transform: rotateY(180deg); background: rgba(20,20,30,0.95); padding: 1.2em; overflow-y: auto; box-sizing: border-box; overscroll-behavior:contain; scrollbar-width:thin; scrollbar-color:var(--color-primary-scrollbar) transparent; }' +
            '.jfh-discovery-flip-back::-webkit-scrollbar { width:6px;height:6px; }' +
            '.jfh-discovery-flip-back::-webkit-scrollbar-track,.jfh-discovery-flip-back::-webkit-scrollbar-corner { background:transparent; }' +
            '.jfh-discovery-flip-back::-webkit-scrollbar-thumb { background:var(--color-primary-scrollbar);border-radius:3px; }' +
            '.jfh-discovery-flip-back::-webkit-scrollbar-button { display:none;width:0;height:0; }' +
            '@media(hover:hover) and (pointer:fine){.jfh-discovery-flip-back::-webkit-scrollbar-thumb:hover{background:var(--color-primary-scrollbar-hover)}}' +
            '.jfh-discovery-flip-back-text { font-size: 0.92em; line-height: 1.5; opacity: 0.9; color: #eee; word-break: break-word; overflow-wrap: break-word; }' +
            '.jfh-discovery-no-poster { width: 100%; aspect-ratio: 2/3; display: flex; align-items: center; justify-content: center; background: rgba(255,255,255,0.02); }' +
            // Card body
            '.jfh-discovery-card-body { padding: 0.8em; flex: 1; display: flex; flex-direction: column; gap: 0.4em; }' +
            '.jfh-discovery-card-title { font-weight: 600; font-size: 0.95em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }' +
            // Wrap, never clip or scroll: on a narrow 2-column mobile card year+type+rating overflowed the
            // nowrap row and the rating tag was cut off at the edge. Wrapping drops it to the next line instead.
            '.jfh-discovery-card-meta { display: flex; flex-wrap: wrap; gap: 0.3em; }' +
            // Genres wrap too. A per-card horizontal scrollbar here was the unwanted "second scrollbar"; with at
            // most two genres a single wrap is clean and needs no scroll affordance.
            '.jfh-discovery-card-genres { display: flex; flex-wrap: wrap; gap: 0.3em; }' +
            '.jfh-discovery-tag { background: rgba(255,255,255,0.1); border-radius: 4px; padding: 0.15em 0.5em; font-size: 0.75em; white-space: nowrap; flex-shrink: 0; }' +
            '.jfh-discovery-flip-links { display: flex; gap: 0.6em; margin-bottom: 0.8em; padding-bottom: 0.6em; border-bottom: 1px solid rgba(255,255,255,0.1); flex-wrap: wrap; }' +
            '.jfh-discovery-flip-link { display: inline-flex; align-items: center; gap: 0.3em; color: #00a4dc; text-decoration: none; font-size: 0.85em; font-weight: 500; padding: 0.3em 0.5em; border-radius: 4px; transition: background 0.2s, opacity 0.2s; opacity: 0.9; }' +
            '@media (hover:hover) and (pointer:fine) { .jfh-discovery-flip-link:hover { background: rgba(0,164,220,0.15); opacity: 1; text-decoration: none; } }' +
            '.jfh-discovery-score { height: 4px; background: rgba(255,255,255,0.1); border-radius: 2px; overflow: hidden; margin: 0.3em 0; }' +
            '.jfh-discovery-score-bar { height: 100%; border-radius: 2px; }' +
            '.jfh-discovery-score-high .jfh-discovery-score-bar { background: #2ecc71; }' +
            '.jfh-discovery-score-mid .jfh-discovery-score-bar { background: #f39c12; }' +
            '.jfh-discovery-score-low .jfh-discovery-score-bar { background: #e74c3c; }' +
            '.jfh-discovery-score-text { font-size: 0.7em; opacity: 0.6; }' +
            '.jfh-discovery-local-score { display: inline-block; margin-left: 0.4em; padding: 0 0.4em; border-radius: 3px; background: rgba(255,255,255,0.1); font-size: 0.9em; opacity: 0.85; white-space: nowrap; vertical-align: baseline; }' +
            '.jfh-discovery-btn-row { margin-top: auto; display: flex; flex-wrap: wrap; gap: 0.4em; align-items: stretch; }' +
            // box-sizing + a fixed min-height keep every button state (Request / Requesting… / ✓ Requested /
            // Failed) exactly the same size, so swapping the label never changes the button's height or width
            // and the state transition doesn't flicker. The request button spans the full row (its dismiss
            // sibling is hidden for the duration), so these labels stay single-line.
            '.jfh-discovery-btn { flex: 1; box-sizing: border-box; min-height: 2.6em; padding: 0.5em; border: none; border-radius: 4px; background: #00a4dc; color: #fff; cursor: pointer; font-size: 0.85em; display: flex; align-items: center; justify-content: center; gap: 0.3em; transition: background 0.2s; white-space: normal; overflow-wrap: anywhere; text-align: center; min-width: 0; }' +
            '@media (hover:hover) and (pointer:fine) { .jfh-discovery-btn:hover:not(:disabled):not(.jfh-discovery-btn-dismiss) { background: #006487; } }' +
            '.jfh-discovery-btn:disabled { opacity: 0.6; cursor: not-allowed; }' +
            '.jfh-discovery-btn-done { background: #2ecc71 !important; }' +
            '.jfh-discovery-btn-failed { background: #e74c3c !important; }' +
            '.jfh-discovery-btn-dismiss { background: rgba(255,255,255,0.08); color: #ccc; overflow-wrap: anywhere; }' +
            '@media (hover:hover) and (pointer:fine) { .jfh-discovery-btn-dismiss:hover { background: rgba(231,76,60,0.2); color: var(--color-danger); } }' +
            '.jfh-discovery-msg { text-align: center; padding: 2em; opacity: 0.6; }' +
            '.jfh-discovery-reason { font-size: 0.78em; opacity: 0.7; margin: 0.2em 0; font-style: italic; overflow-wrap: anywhere; }' +
            // Toast notification
            '.jfh-discovery-toast { position: fixed; bottom: 2em; left: 50%; transform: translateX(-50%) translateY(20px); z-index: 999999; max-width: 480px; width: calc(100% - 2em); padding: 0.9em 1.4em; background: rgba(30,30,40,0.95); color: #fff; font-size: 0.88em; line-height: 1.4; border-radius: 8px; border-left: 4px solid #e74c3c; box-shadow: 0 4px 24px rgba(0,0,0,0.4); opacity: 0; pointer-events: none; transition: opacity 0.3s ease, transform 0.3s ease; cursor: pointer; }' +
            '.jfh-discovery-toast-visible { opacity: 1; pointer-events: auto; transform: translateX(-50%) translateY(0); }' +
            '.jfh-discovery-toast-hidden { opacity: 0; pointer-events: none; transform: translateX(-50%) translateY(20px); }' +
            // Sub-tab bar: one full-width segmented tray with equal-width tabs, so the row is
            // always symmetric (centered by construction) on desktop and mobile. A tab is never
            // narrower than its label: five of them scroll sideways on a narrow viewport.
            '.jfh-discovery-tabs { display: flex; align-items: stretch; gap: 4px; max-width: 100%; margin: 0 0 1em 0; padding: 4px; overflow-x: auto; overflow-y: hidden; -webkit-overflow-scrolling: touch; scrollbar-width: thin; scrollbar-color: var(--color-primary-scrollbar, rgba(0,164,220,0.4)) transparent; background: rgba(255,255,255,0.04); border: 1px solid rgba(255,255,255,0.07); border-radius: 10px; }' +
            '.jfh-discovery-tabs::-webkit-scrollbar { height: 4px; }' +
            '.jfh-discovery-tabs::-webkit-scrollbar-track { background: transparent; }' +
            '.jfh-discovery-tabs::-webkit-scrollbar-thumb { background: var(--color-primary-scrollbar, rgba(0,164,220,0.4)); border-radius: 3px; }' +
            '.jfh-discovery-tab { flex: 1 1 0; min-width: max-content; display: inline-flex; align-items: center; justify-content: center; text-align: center; padding: 0.5em 1.1em; border: none; border-radius: 7px; background: transparent; color: #bbb; cursor: pointer; font-size: 0.9em; font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; transition: background 0.2s, color 0.2s, box-shadow 0.2s; }' +
            '@media (hover:hover) and (pointer:fine) { .jfh-discovery-tab:hover { color: var(--color-text); } }' +
            '.jfh-discovery-tab:focus-visible { outline: 2px solid #00a4dc; outline-offset: 1px; }' +
            '.jfh-discovery-tab-active { background: #00a4dc; color: #fff; box-shadow: 0 2px 8px rgba(0,164,220,0.35); }' +
            // Narrow panels: slightly smaller tab labels so more of them fit without scrolling.
            '@container (max-width: 479px) { .jfh-discovery-tab { font-size: 0.8em; padding: 0.5em 0.4em; } }' +
            // Service pending slot: uncommented mini-spinner reserving roughly the tab bar's
            // height while the silent probe runs. The tab bar replaces it on success, a
            // 403/timeout removes it without a trace.
            '.jfh-trakt-pending { display: flex; justify-content: center; align-items: center; min-height: 40px; margin: 0 0 1em 0; }' +
            '.jfh-trakt-pending-dot { width: 12px; height: 12px; border: 2px solid rgba(255,255,255,0.2); border-top-color: #00a4dc; border-radius: 50%; animation: dspin 0.8s linear infinite; }' +
            '.jfh-discovery-card { position:relative;color:var(--color-text);background:var(--color-surface-card); }' +
            '.jfh-discovery-card::after { content:"";position:absolute;inset:0;border:1px solid var(--color-border);border-radius:inherit;pointer-events:none;z-index:1; }' +
            '.jfh-discovery-flip-back { background:var(--color-surface-card); }' +
            '.jfh-discovery-flip-back-text { color:var(--color-text);max-width:65ch; }' +
            '.jfh-discovery-poster-toggle { position:absolute;inset:0;width:100%;height:100%;padding:0;border:0;background:transparent;cursor:pointer;z-index:1; }' +
            '.jfh-discovery-card-poster.flipped .jfh-discovery-poster-toggle { pointer-events:none; }' +
            '.jfh-ui-surface .jfh-discovery-poster-toggle:focus-visible { outline:2px solid var(--color-primary);outline-offset:-3px; }' +
            '.jfh-discovery-btn { background:var(--color-button-primary);transition:background var(--motion-feedback) ease,transform var(--motion-press) var(--ease-out); }' +
            '.jfh-discovery-btn:active:not(:disabled) { transform:scale(.97); }' +
            '.jfh-discovery-btn-done { background:var(--color-button-success)!important; }' +
            '.jfh-discovery-btn-failed { background:var(--color-button-danger)!important; }' +
            '.jfh-discovery-btn-dismiss { background:transparent;box-shadow:inset 0 0 0 1px var(--color-border);color:var(--color-text-muted); }' +
            '.jfh-discovery-tab { color:var(--color-text-muted); }' +
            '.jfh-discovery-tabs { background:var(--color-surface-card);border-color:var(--color-border); }' +
            '.jfh-discovery-tab-active { background:var(--color-button-primary);color:#fff; }' +
            '.jfh-discovery-score-text { font-variant-numeric:tabular-nums;opacity:.85; }' +
            '.jfh-discovery-toast { position:relative;bottom:auto;left:auto;box-sizing:border-box;width:100%;max-width:none;padding-right:2.8rem;background:var(--color-surface-card);color:var(--color-text);transform:translateY(8px);transition:opacity var(--motion-feedback) var(--ease-out),transform var(--motion-feedback) var(--ease-out); }' +
            '.jfh-discovery-toast-visible { transform:none; }' +
            '.jfh-discovery-toast-hidden { transform:translateY(8px); }' +
            '@media(prefers-reduced-motion:reduce){.jfh-discovery-flip-inner,.jfh-discovery-toast,.jfh-discovery-btn{transition:none}.jfh-discovery-spinner::after,.jfh-trakt-pending-dot{animation:none}.jfh-discovery-card-poster.flipped .jfh-discovery-flip-inner,.jfh-discovery-flip-back{transform:none}.jfh-discovery-card-poster.flipped .jfh-discovery-flip-front,.jfh-discovery-card-poster:not(.flipped) .jfh-discovery-flip-back{display:none}.jfh-discovery-toast,.jfh-discovery-btn:active:not(:disabled){transform:none}}';
        document.head.appendChild(style);
    }

    function getCachedDiscoveryResult() {
        // Never serve one user's recommendations to another after an in-tab
        // account switch.
        if (_discoveryResultCache && _discoveryResultCache.userId === currentDiscoveryUserId()
            && isSameDiscoverySession(_discoveryResultCache.session) && discoveryDeliveryFresh(_discoveryResultCache.data)) {
            if (!_discoveryResultCache.data?.Recommendations?.length
                && Date.now() - _discoveryResultCache.storedAt >= SERVICE_EMPTY_CACHE_MS) return null;
            return _discoveryResultCache.data;
        }
        return null;
    }

    function setCachedDiscoveryResult(data) {
        var previous = _discoveryResultCache && isSameDiscoverySession(_discoveryResultCache.session) ? _discoveryResultCache.data : null;
        if (_discoveryResultCache?.data === data && isSameDiscoverySession(_discoveryResultCache.session)) return;
        _discoveryResultCache = { data: data, userId: currentDiscoveryUserId(), session: captureDiscoveryRequest(), storedAt: Date.now() };
        if (!SERVICE_TABS[_activeTab]) return;
        // Compare membership, not recommendation rank: reordered own cards change no exclusions.
        var before = ownDiscoveryItemKeys(previous);
        var after = ownDiscoveryItemKeys(data);
        if (before.size === after.size && Array.from(before).every(function (key) { return after.has(key); })) return;
        var host = _tabPanel?.querySelector('.jfh-discovery-tab-host');
        var cached = getServiceCache(_activeTab);
        if (host?.isConnected && host._jfhDiscoverySource === _activeTab && cached?.userId === currentDiscoveryUserId()
            && isSameDiscoverySession(cached.session) && discoveryDeliveryFresh(cached.data)) {
            renderCards(host, cached.data);
        }
    }

    function ownDiscoveryItemKeys(data) {
        var keys = new Set((Array.isArray(data?.Recommendations) ? data.Recommendations : []).map(function (item) {
            return discoveryCardKey(item.TmdbId, String(item.MediaType || '').trim() || 'movie');
        }));
        if (Array.isArray(data?.OwnPoolItemKeys)) data.OwnPoolItemKeys.forEach(function (key) {
            if (typeof key === 'string' && /^(movie|tv)-[1-9]\d*$/.test(key)) keys.add(key);
        });
        return keys;
    }

    function invalidateDiscoveryResult() {
        cancelDeferredDiscoveryRechecks();
        _deferredDiscoveryRechecks = {};
        // A request/dismiss mutates the shared candidate pool, so every tab's
        // cache is stale - not just the own-tab one. Nulling the service caches
        // keeps a pre-mutation card from reappearing if the user switches tabs
        // before the delayed refresh runs. The generation bump below invalidates
        // in-flight service GETs via their startedGeneration guard.
        _discoveryResultCache = null;
        for (var source of Object.keys(SERVICE_TABS)) setServiceCache(source, null);
        _ownFetchPromise = null;
        _backgroundRefreshInFlight = null;
        // Any GET already in flight predates this invalidation and must not
        // commit its (now stale) result.
        _discoveryGeneration++;
        for (var request of Object.values(_sourceRequests)) request.projectionObserver?.disconnect();
        _sourceRequests = {};
        _foregroundServiceRequests = {};
    }

    // Normalized timestamp used to decide whether a background fetch returned
    // newer data than what is already rendered.
    function discoveryGeneratedAt(data) {
        var raw = data?.GeneratedAt;
        if (!raw) { return 0; }
        var ms = Date.parse(raw);
        return Number.isNaN(ms) ? 0 : ms;
    }

    // Card details can change without a new pool timestamp, so compare the complete visible payload.
    function discoveryVisibleKey(data) {
        var recs = data?.Recommendations;
        return Array.isArray(recs) && recs.length ? JSON.stringify(recs) : '';
    }

    // After a cache-first render, silently refetch once to pick up a scheduler
    // run or an out-of-band Seerr reconcile. Only re-renders when the payload is
    // genuinely newer or its visible set changed, and never shows a spinner, so
    // the visible grid updates in place without a loading flash. A 403 (feature
    // toggled off) clears the cache and leaves the current view untouched.
    function maybeRefreshInBackground(container) {
        var viewContainer = container.querySelector('.jfh-discovery-tab-host') || container;
        var view = captureDiscoveryView(viewContainer);
        var request;
        if (_backgroundRefreshInFlight && isCurrentDiscoverySourceRequest(_backgroundRefreshInFlight)) {
            request = _backgroundRefreshInFlight;
        } else request = fetchOwnDiscovery(view);
        request.target = viewContainer;
        _backgroundRefreshInFlight = request;
        var previous = getCachedDiscoveryResult();
        request.promise
            .then(function (data) {
                // Discard if a mutation happened, or the user switched, while the
                // request was in flight: committing it would clobber newer data
                // or leak another user's recommendations.
                if (!isCurrentDiscoverySourceRequest(request)) {
                    return;
                }
                setCachedDiscoveryResult(data);
                var changed = !previous
                    || discoveryGeneratedAt(data) > discoveryGeneratedAt(previous)
                    || data?.DeliveryId !== previous?.DeliveryId
                    || discoveryVisibleKey(data) !== discoveryVisibleKey(previous);
                // Render into the panel that is live now, not the one captured at
                // call time, because Jellyfin may have rebuilt it while we were away.
                // With service tabs on, the shell owns _tabPanel: only refresh the
                // own-tab host, and only while it is still the active tab.
                var target = null;
                if (anyServiceEnabled()) {
                    var liveHost = _tabPanel?.querySelector('.jfh-discovery-tab-host');
                    if (_activeTab === TAB_OWN && liveHost && document.contains(liveHost)) {
                        target = liveHost;
                    }
                } else if (_tabPanel && document.contains(_tabPanel)) {
                    target = _tabPanel;
                }
                if (!target && document.contains(request.target)) target = request.target;
                if (changed && target?.isConnected && !target.querySelector('.jfh-discovery-tabs')
                    && (target._jfhDiscoverySource || _activeTab) === TAB_OWN && view.source === TAB_OWN
                    && _activeTab === TAB_OWN && isCurrentDiscoveryVisit(view)) {
                    renderCards(target, data, request);
                }
            })
            .catch(function (err) {
                if (isCurrentDiscoverySourceRequest(request) && (err?.status === 401 || err?.status === 403)) {
                    disableDiscoveryUi();
                }
            })
            .finally(function () {
                if (_backgroundRefreshInFlight === request) {
                    _backgroundRefreshInFlight = null;
                }
            });
    }

    // The panel native-tabs.js created for us. It is replaced when Jellyfin
    // rebuilds the Home page, and onMount hands us the new one.
    var _tabPanel = null;
    var _tabRegistered = false;

    function isOnHomePage() {
        var hash = window.location.hash;
        return hash === '' || hash === '#/home' || hash === '#/home.html'
            || hash.includes('#/home?') || hash.includes('#/home.html?');
    }

    // Registers the Discovery tab once the availability probe succeeded. The
    // registry only mounts the panel while the user is on the Home page and
    // calls this render callback again for every new panel.
    function registerDiscoveryTab() {
        if (_tabRegistered || !window.JellyfinHelperTabs) {
            return;
        }
        _tabRegistered = true;
        var session = captureDiscoveryRequest();
        window.JellyfinHelperTabs.register(TAB_ID, t('discoveryTabTitle', '\u2728 Discover'), function (panel) {
            if (!isSameDiscoverySession(session)) return;
            _tabPanel = panel;
            renderDiscovery(panel);
        }, TAB_ICON, function (panel) {
            if (!isSameDiscoverySession(session)) {
                bootstrapDiscovery();
                return;
            }
            if (!_discoveryDisabled && currentDiscoveryUserId() && !isLoginPage()) {
                _tabPanel = panel;
                renderDiscovery(panel);
            }
        });
    }

    // Returns true when the tab was activated or the pending focus will be
    // applied once the tab strip exists. False means the caller must navigate
    // to the Home page first.
    function focusDiscoveryTab() {
        return !!window.JellyfinHelperTabs && window.JellyfinHelperTabs.focus(TAB_ID);
    }

    function notifyTabUnavailable() {
        showToast(t('discoveryTabUnavailable', 'Discovery is not available right now. Please try again later.'));
    }

    // The active tab persists across remounts; each tab keeps its own cache
    // so switching tabs is instant and never shows another tab's data.
    var _activeTab = 'own';
    // Delayed pending-slot reveal: fast probes (e.g. instant local 403s) never flash
    // a spinner; only a genuinely slow probe shows one.
    var SERVICE_PENDING_REVEAL_MS = 300;
    // Silent probe budget: past this the tab stays single-grid and the next mount re-probes.
    var SERVICE_PROBE_TIMEOUT_MS = 12000;
    // A null/empty service result is cached only this long, mirroring the server-side empty backoff: enough to
    // absorb duplicate tab loads, short enough that a genuine first result is not hidden behind an empty entry.
    var SERVICE_EMPTY_CACHE_MS = 15000;
    // Shared own-grid fetch: concurrent mounts attach to one request instead of
    // firing duplicate GETs (shell-first render + probe-finally re-render).
    var _ownFetchPromise = null;
    var _ownFetchUserId = null;
    var _ownFetchGeneration = -1;
    var _ownFetchRequest = null;

    var TAB_OWN = 'own';
    var TAB_TRAKT = 'trakt';
    var TAB_TRENDING = 'trending';
    var TAB_SIMKL = 'simkl';
    var TAB_SIMKL_TRENDING = 'simkl-trending';

    function createServiceState() {
        return {
            // The global feature switch as this session's last probe saw it; null until a probe has answered.
            enabled: null,
            // Whether THIS user is linked to the service. An unlinked user still gets the trending tab but not
            // the personal one.
            linked: false,
            probeUserId: null,
            probeCheckedAt: 0,
            // Guards a second probe while one is in flight for the same user (re-mounts
            // and late resolvers otherwise fan out duplicate probes).
            probeInFlight: false,
            // Sequence per fired probe so a stale timeout/finally can never clobber a newer probe's state.
            probeSeq: 0,
            personalCache: null,
            trendingCache: null,
            // Running background preloads by tab, so the first tab click usually hits the cache.
            preloads: {}
        };
    }

    // The external services Discovery can show. Each keeps its own state, so one never decides about the other.
    var SERVICES = {
        trakt: {
            state: createServiceState(),
            statusUrl: API_URL + '/Trakt?statusOnly=true',
            disabledMessage: ['discoveryTraktDisabled', 'Trakt is not enabled. Ask your server administrator to enable it in Jellyfin Helper settings.']
        },
        simkl: {
            state: createServiceState(),
            statusUrl: API_URL + '/Simkl?statusOnly=true',
            disabledMessage: ['discoverySimklDisabled', 'SIMKL is not enabled. Ask your server administrator to enable it in Jellyfin Helper settings.']
        }
    };

    // Every service tab in display order. Personal tabs need a linked account; messages are [key, fallback].
    var SERVICE_TABS = {
        [TAB_TRAKT]: {
            service: SERVICES.trakt, personal: true, url: API_URL + '/Trakt',
            label: ['discoveryTabTraktForYou', 'Trakt for you'],
            emptyMessage: ['discoveryTraktNoResults', 'No Trakt recommendations are currently available. Try again later.']
        },
        [TAB_TRENDING]: {
            service: SERVICES.trakt, personal: false, url: API_URL + '/Trakt/Trending',
            label: ['discoveryTabTraktTrending', 'Trakt trending'],
            emptyMessage: ['discoveryTraktNoResults', 'No Trakt recommendations are currently available. Try again later.']
        },
        [TAB_SIMKL]: {
            service: SERVICES.simkl, personal: true, url: API_URL + '/Simkl',
            label: ['discoveryTabSimklForYou', 'SIMKL for you'],
            emptyMessage: ['discoverySimklEmpty', 'No SIMKL suggestions yet. Finish or rate a few titles on SIMKL.']
        },
        [TAB_SIMKL_TRENDING]: {
            service: SERVICES.simkl, personal: false, url: API_URL + '/Simkl/Trending',
            label: ['discoveryTabSimklTrending', 'SIMKL trending'],
            emptyMessage: ['discoveryNoResults', 'No suggestions available yet. Results will appear after the next scheduled task run.']
        }
    };

    // What the SIMKL personal tab says in every state that has no list.
    var SIMKL_STATE_MESSAGES = {
        importing: ['discoverySimklImporting', 'Importing your SIMKL history. This can take a few minutes.'],
        signInAgain: ['discoverySimklSignInAgain', 'Your SIMKL login has ended. Ask your server administrator to link your account again in the official SIMKL plugin.'],
        unavailable: ['discoverySimklUnavailable', 'SIMKL is not responding. Please try again later.']
    };
    var SIMKL_SYNC_INTERVAL_MS = 30 * 60 * 1000;
    // Sooner in these states: a lost request, a restarted server or a failed import leaves nothing running. The
    // server keeps to every wait SIMKL asks for, whatever the page sends.
    var SIMKL_SYNC_REPEAT_MS = { importing: 60 * 1000, unavailable: 5 * 60 * 1000 };
    // While SIMKL is importing: a status check every 10 seconds, for at most 5 minutes until the history is saved
    // and as long again while the server looks up missing ids.
    var SIMKL_IMPORT_CHECK_MS = 10000;
    var SIMKL_MAX_IMPORT_CHECKS = 30;
    // After asking for a check of a known history: when to look whether it changed.
    var SIMKL_SYNC_CHECKS_MS = [5000, 15000, 40000];
    // The last sync each user asked each server for: { at, loginEnded }. Outlives account switches and rebuilds of
    // the page, so it limits them too. loginEnded: the user could not be synced since, and may sign in again.
    var _simklSyncs = new Map();
    var _simklHistory = createSimklHistory();
    // Set while a changed history still has to be shown: { request, personalOnly, cleared }.
    var _pendingDiscoveryReload = null;

    // What this session knows about the user's SIMKL history, and the check that follows it.
    function createSimklHistory() {
        return { status: null, revision: null, order: 0, timer: null, check: null, checkedAt: 0, checksDueAt: [], importChecks: 0 };
    }

    function anyServiceEnabled() {
        return Object.values(SERVICES).some(function (service) { return service.state.enabled === true; });
    }

    function isServiceTabAvailable(source) {
        var tab = SERVICE_TABS[source];
        return tab.service.state.enabled === true && (!tab.personal || tab.service.state.linked);
    }

    function serviceTabsOf(service) {
        return Object.keys(SERVICE_TABS).filter(function (source) { return SERVICE_TABS[source].service === service; });
    }

    function getServiceCache(source) {
        var tab = SERVICE_TABS[source];
        return tab.personal ? tab.service.state.personalCache : tab.service.state.trendingCache;
    }

    function setServiceCache(source, entry) {
        var tab = SERVICE_TABS[source];
        if (tab.personal) tab.service.state.personalCache = entry;
        else tab.service.state.trendingCache = entry;
    }

    // Clears all client-side state of one service so the next mount re-probes it from scratch.
    // Used when the feature is toggled off mid-session (403) or the account changes.
    function resetServiceState(service) {
        var probeSeq = service.state.probeSeq + 1;
        service.state = createServiceState();
        service.state.enabled = false;
        service.state.probeSeq = probeSeq;
        if (service === SERVICES.simkl) resetSimklHistory();
        for (var source of serviceTabsOf(service)) {
            _sourceRequests[source]?.projectionObserver?.disconnect();
            delete _sourceRequests[source];
            delete _foregroundServiceRequests[source];
            var recheck = _deferredDiscoveryRechecks[source];
            if (recheck) cancelDeferredDiscoveryRecheck(recheck);
            delete _deferredDiscoveryRechecks[source];
        }
    }

    function denyServiceAccess(service, container) {
        resetServiceState(service);
        // The reset supersedes the status check that was refused, so that one no longer removes its mark.
        hideServicePending(_tabPanel?.isConnected ? _tabPanel : container);
        var panel = null;
        if (_tabPanel?.isConnected) panel = _tabPanel;
        else if (container?.querySelector('.jfh-discovery-tabs')) panel = container;
        if (!panel?.isConnected || !isOnHomePage()) return;
        if (anyServiceEnabled()) {
            refreshShellForService(service, panel, false);
            return;
        }
        var host = panel.querySelector('.jfh-discovery-tab-host');
        var retainOwn = host?._jfhDiscoverySource === TAB_OWN;
        cancelDeferredDiscoveryRechecks();
        selectDiscoverySource(TAB_OWN);
        if (retainOwn) {
            panel.querySelector('.jfh-discovery-tabs')?.remove();
            host.removeAttribute('aria-labelledby');
            if (host._jfhDeferredDiscoveryEmpty) scheduleDeferredDiscoveryRecheck(host);
        } else renderShell(panel, false);
    }

    function renderDiscovery(container, forceRefresh) {
        container.classList.add('jfh-ui-surface');
        probeServices(container, forceRefresh);
    }

    // Probes each service once per account so one user's result never gates another user's tabs.
    // With every service off the panel stays the single ensemble grid, without layout shift.
    function probeServices(container, forceRefresh) {
        var probes = Object.values(SERVICES).map(prepareServiceProbe).filter(Boolean);
        // Cold/account probes render the own grid immediately; a link recheck keeps the selected global tab.
        if (container) {
            renderShell(container, forceRefresh);
            if (probes.length) scheduleServicePending(container, currentDiscoveryUserId());
        }
        for (var probe of probes) {
            if (!probe.alreadyRunning) sendServiceProbe(probe, container, forceRefresh);
        }
    }

    // Returns the probe a service needs now, with its state already prepared for it, or null when its status is known.
    function prepareServiceProbe(service) {
        var state = service.state;
        var userId = currentDiscoveryUserId();
        var sameUser = state.probeUserId === userId;
        var settled = state.linked && (service !== SERVICES.simkl || _simklHistory.status === 'ready');
        if (state.enabled !== null && sameUser
            && (!state.enabled || settled || Date.now() - state.probeCheckedAt < SERVICE_EMPTY_CACHE_MS)) return null;
        // Read before resetting: a probe still in flight for THIS user must not
        // fire twice, but an account switch always needs a fresh probe even while
        // the previous user's request is away (its finally self-discards).
        var alreadyRunning = state.probeInFlight && sameUser;
        if (service === SERVICES.simkl && !sameUser) resetSimklHistory();
        // A personal-link recheck does not revoke this account's known global Trending access.
        var linkRecheck = state.enabled === true && sameUser;
        state.probeUserId = userId;
        // Clear the per-user link flag on an account switch too: leaving a prior user's linked=true
        // would let the next (possibly unlinked) account briefly see the personal tab until its probe returns.
        if (!linkRecheck) {
            state.enabled = null;
            state.linked = false;
        }
        return { service: service, userId: userId, linkRecheck: linkRecheck, alreadyRunning: alreadyRunning };
    }

    function sendServiceProbe(probe, container, forceRefresh) {
        var service = probe.service;
        var linkRecheck = probe.linkRecheck;
        service.state.probeInFlight = true;
        var probeSeq = ++service.state.probeSeq;
        var probeRequest = captureDiscoveryRequest();
        var probeSettled = false;
        function isStale() {
            return probeSettled || probeSeq !== service.state.probeSeq || !isSameDiscoverySession(probeRequest);
        }
        function statusUnknown() {
            if (linkRecheck) {
                // Retry unknown status on the next mount without borrowing another
                // account's access or discarding this session's selected global tab.
                service.state.probeCheckedAt = 0;
            } else {
                service.state.enabled = false;
                service.state.probeUserId = null;
            }
        }
        var probeTimer = setTimeout(function () {
            // Unknown status must not revoke this session's known global access.
            if (isStale()) { return; }
            probeSettled = true;
            service.state.probeInFlight = false;
            statusUnknown();
            container = container?.isConnected ? container : _tabPanel;
            if (!container?.isConnected) return;
            hideServicePending(container);
            if (linkRecheck) refreshShellForService(service, container, false);
        }, SERVICE_PROBE_TIMEOUT_MS);
        ApiClient.ajax({ type: 'GET', url: ApiClient.getUrl(service.statusUrl), dataType: 'json' })
            .then(function (resp) {
                // Superseded probes never own shared state; only the newest
                // status response can decide this session's tab availability.
                if (isStale()) { return; }
                if (service === SERVICES.simkl) {
                    if (typeof resp?.State !== 'string') { statusUnknown(); return; }
                    // A list that belongs to another state is no longer true.
                    if (_simklHistory.status !== resp.State) dropPersonalResult(service);
                }
                service.state.enabled = true;
                // Record link state so renderShell can hide the personal tab for an unlinked user while
                // still offering Trending (which needs no link).
                service.state.linked = resp?.Linked === true;
                service.state.probeCheckedAt = Date.now();
                if (!service.state.linked) dropPersonalResult(service);
                if (service === SERVICES.simkl) noteSimklStatus(resp, probeRequest);
            })
            .catch(function (err) {
                if (isStale()) { return; }
                if (err?.status === 401 || err?.status === 403) denyServiceAccess(service, container);
                else statusUnknown();
            })
            .finally(function () {
                probeSettled = true;
                clearTimeout(probeTimer);
                // Only the newest probe owns the in-flight flag and the UI; a stale finally must
                // not clear it while the replacement request is away.
                if (probeSeq !== service.state.probeSeq) return;
                service.state.probeInFlight = false;
                // Only the current account's mounted panel can upgrade its shell.
                if (!isSameDiscoverySession(probeRequest)) return;
                container = container?.isConnected ? container : _tabPanel;
                if (!container?.isConnected) {
                    preloadServiceTabs(service);
                    return;
                }
                // Cold probes only upgrade the shell; an explicit denial also retires old tabs.
                // Once no other service can add tabs, the pending slot is done: the tab bar
                // replaces it, or the off path removes it without a trace.
                hideServicePending(container);
                if (service.state.enabled || linkRecheck) {
                    refreshShellForService(service, container, forceRefresh);
                }
            });
    }

    // Forgets the personal list and any request for it that is still away.
    function dropPersonalResult(service) {
        var source = serviceTabsOf(service).find(function (tab) { return SERVICE_TABS[tab].personal; });
        service.state.personalCache = null;
        delete _sourceRequests[source];
        delete _foregroundServiceRequests[source];
    }

    // Schedules the uncommented pending slot reserving the tab bar's place while the
    // silent probe runs. Delayed so fast probes never flash it; guarded so it only ever
    // appears while a probe is genuinely outstanding and no tab bar exists yet.
    function scheduleServicePending(container, probeUserId) {
        setTimeout(function () {
            if (probeUserId !== currentDiscoveryUserId()) { return; }
            if (!document.contains(container)) { return; }
            if (!anyServiceProbeInFlight() || anyServiceEnabled()) { return; }
            if (container.querySelector('.jfh-trakt-pending') || container.querySelector('.jfh-discovery-tabs')) { return; }
            var row = document.createElement('div');
            row.className = 'jfh-trakt-pending';
            row.setAttribute('role', 'status');
            row.innerHTML = '<span class="jfh-trakt-pending-dot" aria-hidden="true"></span>';
            container.insertBefore(row, container.firstChild);
        }, SERVICE_PENDING_REVEAL_MS);
    }

    function anyServiceProbeInFlight() {
        return Object.values(SERVICES).some(function (service) { return service.state.probeInFlight; });
    }

    function hideServicePending(container) {
        // While another service may still add the tab bar, its place stays reserved.
        if (!document.contains(container) || (anyServiceProbeInFlight() && !anyServiceEnabled())) { return; }
        var row = container.querySelector('.jfh-trakt-pending');
        if (row) { row.remove(); }
    }

    // Builds the tab bar (when a service is on) plus a content host, then renders the active tab into the host.
    // With every service off there is no tab bar and the host fills with the own-grid directly.
    function renderShell(container, forceRefresh) {
        container.classList.add('jfh-ui-surface');
        var host = container.querySelector('.jfh-discovery-tab-host');
        if (!anyServiceEnabled()) {
            renderShellWithoutTabs(container, host, forceRefresh);
            return;
        }

        // A full render loads the visible list anew, so nothing is left to reload.
        if (_pendingDiscoveryReload?.cleared) _pendingDiscoveryReload = null;
        host = renderTabBar(container);
        // Preloads share the foreground flights, so switching tabs cannot duplicate provider work.
        for (var service of Object.values(SERVICES)) preloadServiceTabs(service);
        if (SERVICE_TABS[_activeTab]) {
            renderServiceTab(_activeTab, host, forceRefresh);
        } else {
            renderRetainedOwnHost(host, forceRefresh);
        }
        updateSimklChecks();
    }

    // Shows what one service's answer changed. While another service keeps the tab bar and the open tab is
    // not this service's, only the bar changes.
    function refreshShellForService(service, container, forceRefresh) {
        var others = Object.values(SERVICES).some(function (other) { return other !== service && other.state.enabled === true; });
        if (!others || SERVICE_TABS[_activeTab]?.service === service || !container.querySelector('.jfh-discovery-tabs')) {
            renderShell(container, forceRefresh);
            return;
        }
        renderTabBar(container);
        preloadServiceTabs(service);
        updateSimklChecks();
    }

    // Brings the tab bar in line with the available tabs and returns the host of the active one.
    function renderTabBar(container) {
        var host = container.querySelector('.jfh-discovery-tab-host');
        // An unlinked user cannot have a personal tab; if it was the active tab (e.g. after an account switch),
        // fall back to the own grid so the host never shows a tab whose button is absent.
        if (SERVICE_TABS[_activeTab] && !isServiceTabAvailable(_activeTab)) {
            selectDiscoverySource(TAB_OWN);
        }

        var available = Object.keys(SERVICE_TABS).filter(isServiceTabAvailable);
        var tabs =
            '<div class="jfh-discovery-container"><div class="jfh-discovery-tabs" role="tablist">' +
            tabButton(TAB_OWN, t('discoveryTabForYou', 'For you')) +
            available.map(function (source) { return tabButton(source, t(...SERVICE_TABS[source].label)); }).join('') +
            '</div><div class="jfh-discovery-tab-host"></div></div>';
        var list = ensureDiscoveryTabLayout(container, host, tabs, available.join(' '));

        bindDiscoveryTabHandlers(container);

        host = container.querySelector('.jfh-discovery-tab-host');
        setDiscoverySource(host);
        host.id = 'jfh-discovery-subtab-panel';
        window.JellyfinHelperUi.syncTabs(list, '.jfh-discovery-tab', list.querySelector('.jfh-discovery-tab-active'), function () { return host; });
        host.hidden = false;
        host.setAttribute('aria-labelledby', 'jfh-discovery-subtab-' + _activeTab);
        revealDiscoveryTab(list.querySelector('.jfh-discovery-tab-active'));
        return host;
    }

    // Scrolls only the bar itself, never the page.
    function revealDiscoveryTab(tab) {
        var list = tab.parentElement;
        var outer = list.getBoundingClientRect();
        var inner = tab.getBoundingClientRect();
        if (inner.left < outer.left) list.scrollLeft -= outer.left - inner.left;
        else if (inner.right > outer.right) list.scrollLeft += inner.right - outer.right;
    }

    function renderShellWithoutTabs(container, host, forceRefresh) {
        selectDiscoverySource(TAB_OWN);
        if (host) {
            container.querySelector('.jfh-discovery-tabs')?.remove();
            setDiscoverySource(host);
            host.removeAttribute('aria-labelledby');
            renderRetainedOwnHost(host, forceRefresh);
            return;
        }
        if (container.querySelector('.jfh-discovery-tabs')) {
            var ownedFocus = container.contains(document.activeElement);
            container.innerHTML = '';
            if (ownedFocus) {
                container.tabIndex = -1;
                container.focus({ preventScroll: true });
            }
        }
        renderOwnTab(container, forceRefresh);
    }

    function ensureDiscoveryTabLayout(container, host, tabs, shape) {
        var list = container.querySelector('.jfh-discovery-tabs');
        if (list?.dataset.shape !== shape) {
            if (host) {
                var template = document.createElement('template');
                template.innerHTML = tabs;
                var replacement = template.content.querySelector('.jfh-discovery-tabs');
                if (list) {
                    var focusedTab = list.contains(document.activeElement) ? document.activeElement.dataset.tab : null;
                    var scrollLeft = list.scrollLeft;
                    list.replaceWith(replacement);
                    replacement.scrollLeft = scrollLeft;
                    if (focusedTab) replacement.querySelector('[data-tab="' + focusedTab + '"]')?.focus({ preventScroll: true });
                } else host.before(replacement);
                list = replacement;
            } else {
                container.innerHTML = tabs;
                list = container.querySelector('.jfh-discovery-tabs');
            }
            list.dataset.shape = shape;
        }
        return list;
    }

    function renderRetainedOwnHost(host, forceRefresh) {
        // Shell-only changes must preserve owned actions and observers, even after cache expiry.
        var cached = getCachedDiscoveryResult();
        if (!forceRefresh && host.querySelector('.jfh-discovery-card') && (!cached || host._jfhLatestProjection?.data === cached)) {
            maybeRefreshInBackground(host);
        } else renderOwnTab(host, forceRefresh);
    }

    function bindDiscoveryTabHandlers(container) {
        var buttons = container.querySelectorAll('.jfh-discovery-tab');
        for (const button of buttons) {
            button.classList.toggle('jfh-discovery-tab-active', button.dataset.tab === _activeTab);
            if (button.dataset.jfhClickBound) continue;
            button.dataset.jfhClickBound = '1';
            // The arrow keys move the focus without scrolling.
            button.addEventListener('focus', function () { revealDiscoveryTab(this); });
            button.addEventListener('click', function () {
                var tab = this.dataset.tab;
                if (tab === _activeTab) { return; }
                selectDiscoverySource(tab);
                renderShell(container, false);
            });
        }
    }

    function preloadServiceTabs(service) {
        // Trending first: it needs no linked account.
        for (var source of serviceTabsOf(service).reverse()) preloadServiceTab(source);
    }

    function preloadServiceTab(source) {
        var tab = SERVICE_TABS[source];
        var preloads = tab.service.state.preloads;
        if (!isServiceTabAvailable(source) || !currentDiscoveryUserId() || serviceCacheFresh(getServiceCache(source))) return;
        if (preloads[source] && isCurrentDiscoverySourceRequest(preloads[source])) return;
        // In every other state the server has no list to send.
        if (source === TAB_SIMKL && _simklHistory.status !== 'ready') return;
        var request = fetchForegroundService(source, captureDiscoveryVisit());
        preloads[source] = request;
        request.promise.then(function (resp) {
            if (!acceptServiceAnswer(tab, resp, request)) return;
            if (tab.personal && resp?.Linked !== true) {
                markServiceUnlinked(tab.service);
                return;
            }
            cacheServiceResult(source, tab.personal ? normalizePersonalResult(resp) : resp, request.userId, request);
        }).catch(function (err) {
            if (isCurrentDiscoverySourceRequest(request) && (err?.status === 401 || err?.status === 403)) denyServiceAccess(tab.service);
            // Transient failures stay silent; a later interaction can retry without a polling loop.
        }).finally(function () {
            if (preloads[source] === request) delete preloads[source];
        });
    }

    function markServiceUnlinked(service) {
        service.state.personalCache = null;
        service.state.linked = false;
        service.state.probeCheckedAt = 0;
    }

    function tabButton(tab, label) {
        var cls = 'jfh-discovery-tab' + (tab === _activeTab ? ' jfh-discovery-tab-active' : '');
        return '<button type="button" id="jfh-discovery-subtab-' + tab + '" class="' + cls + '" role="tab"'
            + (tab === _activeTab ? ' aria-selected="true"' : ' aria-selected="false"')
            + ' data-tab="' + tab + '">' + esc(label) + '</button>';
    }

    function renderOwnTab(container, forceRefresh) {
        var view = captureDiscoveryView(container);
        // Remounts render instantly from the last good payload, then a silent
        // background refetch swaps in newer data if the scheduler has run.
        // Only the first mount (or an explicit refresh after a mutation) shows
        // the spinner and blocks on the network.
        if (!forceRefresh) {
            var cached = getCachedDiscoveryResult();
            if (cached) {
                renderCards(container, cached);
                if (cached?.Recommendations?.length) maybeRefreshInBackground(container);
                return;
            }
        }
        stopDiscoveryImpressions(container);
        container.innerHTML = '<div class="jfh-discovery-container"><div class="jfh-discovery-spinner" role="status" aria-live="polite" aria-busy="true"><span style="position:absolute;width:1px;height:1px;padding:0;margin:-1px;overflow:hidden;clip:rect(0,0,0,0);white-space:nowrap;border:0;">' + esc(t('loadingRecommendations', 'Loading recommendations\u2026')) + '</span></div></div>';
        var startedGeneration = _discoveryGeneration;
        var startedUserId = currentDiscoveryUserId();
        var request = captureDiscoveryRequest();
        // A shell-first render plus the probe-finally upgrade can reach this path
        // twice for the same user/generation. Attach to the in-flight request
        // instead of firing a duplicate GET; each caller renders into its own host.
        if (_ownFetchPromise && _ownFetchUserId === startedUserId && _ownFetchGeneration === startedGeneration
            && isCurrentDiscoverySourceRequest(_ownFetchRequest)) {
            var sharedRequest = _ownFetchRequest;
            _ownFetchPromise.then(function (data) {
                if (!isCurrentDiscoverySourceRequest(sharedRequest)) {
                    return;
                }
                setCachedDiscoveryResult(data);
                if (!document.contains(container)) {
                    return;
                }
                // The probe upgrade may have turned this container into a tab shell
                // meanwhile; the fresh tab-host render owns the UI, so a stale
                // own-grid result must not overwrite the tab bar.
                if (container.querySelector('.jfh-discovery-tabs')) {
                    return;
                }
                if (!isCurrentDiscoveryView(container, view)) return;
                renderCards(container, data, sharedRequest);
                // An own render replaces the container content and may have wiped a
                // shown pending slot; re-schedule it (no-op unless a probe is still out).
                scheduleServicePending(container, startedUserId);
            }).catch(function (err) {
                // Same staleness contract as the success path: a mutation or account
                // switch during the fetch makes this failure another render's problem.
                // Without the generation check a stale 403 would re-invalidate (bumping
                // the generation) and discard the newer in-flight result.
                if (!isCurrentDiscoverySourceRequest(sharedRequest)) {
                    return;
                }
                if (!document.contains(container)) {
                    return;
                }
                if (isCurrentDiscoveryView(container, view)) renderOwnError(container, err);
            });
            return;
        }
        _ownFetchUserId = startedUserId;
        _ownFetchGeneration = startedGeneration;
        request = fetchOwnDiscovery(view);
        _ownFetchRequest = request;
        _ownFetchPromise = request.promise;
        _ownFetchPromise
            .then(function (data) {
                // A mutation or account switch during the fetch makes this result
                // stale; drop it rather than cache/render outdated or cross-user data.
                if (!isCurrentDiscoverySourceRequest(request)) {
                    return;
                }
                setCachedDiscoveryResult(data);
                if (!document.contains(container)) {
                    return;
                }
                // Same upgrade race as the shared-fetch path above: never let a stale
                // own-grid overwrite a tab shell built while this request was away.
                if (container.querySelector('.jfh-discovery-tabs')) {
                    return;
                }
                if (!isCurrentDiscoveryView(container, view)) return;
                renderCards(container, data, request);
                // Same pending-slot re-schedule as the shared-fetch path above.
                scheduleServicePending(container, startedUserId);
            })
            .catch(function (err) {
                // Same staleness contract as above: drop the failure when a mutation
                // or account switch moved the generation on while it was in flight.
                if (!isCurrentDiscoverySourceRequest(request)) {
                    return;
                }
                if (isCurrentDiscoveryView(container, view)) renderOwnError(container, err);
            })
            .finally(function () {
                if (_ownFetchRequest === request) {
                    _ownFetchPromise = null;
                }
            });
    }

    function renderOwnError(container, err) {
        if (!document.contains(container)) {
            return;
        }
        var fallback = getCachedDiscoveryResult();
        if (err?.status === 401 || err?.status === 403) {
            disableDiscoveryUi();
        } else if (fallback) {
            // Transient failure: rather show the last known cards than a blank page.
            // A tab shell built meanwhile owns the UI; do not overwrite it.
            if (!container.querySelector('.jfh-discovery-tabs')) {
                renderCards(container, fallback);
                scheduleServicePending(container, currentDiscoveryUserId());
            }
            return;
        }
        // Same upgrade race as the success path: state above is still cleaned,
        // but the message must not wipe a freshly built tab bar.
        if (container.querySelector('.jfh-discovery-tabs')) {
            return;
        }
        var msg = t('discoveryLoadError', 'Could not load discovery suggestions.');
        if (err?.status === 403) {
            msg = t('discoveryDisabled', 'Discovery is not enabled. Ask your server administrator to enable this feature in Jellyfin Helper settings.');
        }
        // The error marker lets tests and styles tell a failed load apart from the no-results state.
        stopDiscoveryImpressions(container);
        container.innerHTML = '<div class="jfh-discovery-container"><div class="jfh-discovery-msg jfh-discovery-error"><p>' + esc(msg) + '</p></div></div>';
        // Surface a user-friendly toast for non-200 responses (never raw backend details)
        var serverMessage = extractErrorMessage(err);
        if (serverMessage) {
            showToast(getUserFriendlyErrorMessage(serverMessage));
        }
        // Error renders replace the container content too; re-schedule the pending
        // slot (no-op unless a probe is still genuinely outstanding).
        scheduleServicePending(container, currentDiscoveryUserId());
    }

    // Unlike the ensemble "own" tab, the service tabs serve purely from the instant cache and do not
    // self-refresh in the background: the scheduled task warms both server-side pools, so a tab load
    // reflects the latest warmed data without a client-side refetch loop. A card mutation still bumps
    // _discoveryGeneration and nulls these caches, so the next render re-fetches fresh data.
    //
    // A null or empty Result is cached only briefly (mirroring the server-side empty backoff) so duplicate
    // tab loads coalesce, but a genuine first result that the server produced moments later is not hidden
    // behind a long-lived empty entry. A non-empty result stays cached for the session as before.
    // A service result is the DiscoveryResult object renderCards consumes; empty means no Recommendations to show.
    function isEmptyServiceResult(data) {
        return !data?.Recommendations?.length;
    }

    function serviceCacheFresh(entry) {
        if (!entry || entry.needsRefill || entry.userId !== currentDiscoveryUserId() || !isSameDiscoverySession(entry.session)) {
            return false;
        }
        if (!discoveryDeliveryFresh(entry.data)) return false;
        if (isEmptyServiceResult(entry.data)) {
            return (Date.now() - entry.storedAt) < SERVICE_EMPTY_CACHE_MS;
        }
        return true;
    }

    function discoveryDeliveryFresh(data) {
        return !_invalidDiscoveryDeliveries.has(data?.DeliveryId)
            && (!data?.DeliveryExpiresAtUtc || Date.parse(data.DeliveryExpiresAtUtc) > Date.now());
    }

    function makeServiceCacheEntry(data, userId) {
        return { data: data, userId: userId, storedAt: Date.now(), session: captureDiscoveryRequest() };
    }

    function normalizePersonalResult(response) {
        return response.Result == null ? { Recommendations: [] } : response.Result;
    }

    function cacheServiceResult(source, data, userId, request) {
        var previous = getServiceCache(source);
        if (request && previous?.request === request && isSameDiscoverySession(previous.session)) return previous.data;
        var entry = makeServiceCacheEntry(data, userId);
        entry.request = request;
        setServiceCache(source, entry);
        return data;
    }

    function renderServiceTab(source, host, forceRefresh) {
        var tab = SERVICE_TABS[source];
        var cached = getServiceCache(source);
        if (!forceRefresh && serviceCacheFresh(cached)) {
            renderCards(host, cached.data);
            return;
        }
        stopDiscoveryImpressions(host);
        host.innerHTML = spinnerHtml();
        var startedUserId = currentDiscoveryUserId();
        var view = captureDiscoveryView(host);
        var request = fetchForegroundService(source, view);
        request.promise
            .then(function (resp) {
                // Drop results that raced an account switch or a mutation:
                // never cache or render cross-user data.
                if (!acceptServiceAnswer(tab, resp, request)) {
                    return;
                }
                if (tab.personal && resp?.Linked !== true) {
                    if (isCurrentDiscoveryView(host, view)) renderServiceNotLinked(tab.service, host);
                    return;
                }
                var data = cacheServiceResult(source, tab.personal ? normalizePersonalResult(resp) : resp, startedUserId, request);
                if (isCurrentDiscoveryView(host, view)) renderCards(host, data, request);
            })
            .catch(function (err) {
                // Same stale-response guard as the success path: a 403 from the
                // previous account must not reset the new user's service state.
                if (!isCurrentDiscoverySourceRequest(request)) return;
                if (err?.status === 401 || err?.status === 403) { denyServiceAccess(tab.service, host); return; }
                if (!isCurrentDiscoveryView(host, view)) {
                    return;
                }
                renderServiceError(tab.service, host, err);
            });
    }

    function renderServiceError(service, host, err) {
        stopDiscoveryImpressions(host);
        if (err?.status === 401 || err?.status === 403) {
            // Feature toggled off mid-session: hide the tabs on the next mount.
            resetServiceState(service);
        }
        var msg = (err?.status === 403)
            ? t(...service.disabledMessage)
            : t('discoveryLoadError', 'Could not load discovery suggestions.');
        host.innerHTML = '<div class="jfh-discovery-container"><div class="jfh-discovery-msg jfh-discovery-error"><p>' + esc(msg) + '</p></div></div>';
    }

    function spinnerHtml() {
        return '<div class="jfh-discovery-container"><div class="jfh-discovery-spinner" role="status" aria-live="polite" aria-busy="true"><span style="position:absolute;width:1px;height:1px;padding:0;margin:-1px;overflow:hidden;clip:rect(0,0,0,0);white-space:nowrap;border:0;">' + esc(t('loadingRecommendations', 'Loading recommendations…')) + '</span></div></div>';
    }

    // Trakt is sourced only through the official Trakt plugin, so there is no in-app connect flow; a not-linked
    // user is told to link in that plugin, after which recommendations appear here automatically.
    function renderServiceNotLinked(service, host) {
        markServiceUnlinked(service);
        stopDiscoveryImpressions(host);
        var msg = t('discoveryTraktNotLinkedOfficial', 'Trakt is not linked for your account. Connect your Trakt account in the official Trakt plugin; recommendations will appear here automatically.');
        host.innerHTML = '<div class="jfh-discovery-container"><div class="jfh-discovery-msg"><p>' + esc(msg) + '</p></div></div>';
    }

    // Whether a service answer may still be used, after taking over the history status a SIMKL answer carries.
    function acceptServiceAnswer(tab, response, request) {
        if (!isCurrentDiscoverySourceRequest(request)) return false;
        if (tab === SERVICE_TABS[TAB_SIMKL]) noteSimklStatus(response, request);
        // A changed history or a lost link has just superseded this request.
        return isCurrentDiscoverySourceRequest(request);
    }

    function resetSimklHistory() {
        clearTimeout(_simklHistory.timer);
        _simklHistory = createSimklHistory();
        _pendingDiscoveryReload = null;
    }

    // Remembers the newest known status. A changed revision means other titles may be hidden now, in every tab;
    // an account that is no longer linked loses its personal tab. Returns whether the revision changed.
    function noteSimklStatus(response, request) {
        var history = _simklHistory;
        // A list is answered long after it was asked for, so a lost link in it counts even when a check overtook it.
        if (request.order < history.order && response?.Linked === true) return false;
        history.order = Math.max(history.order, request.order);
        var service = SERVICES.simkl;
        var wasLinked = service.state.linked;
        var knownRevision = history.revision;
        service.state.linked = response?.Linked === true;
        service.state.probeCheckedAt = Date.now();
        history.revision = Number(response?.Revision) || 0;
        if (history.status !== response?.State) {
            history.status = response?.State;
            history.importChecks = 0;
            clearTimeout(history.timer);
            history.timer = null;
        }
        if (!service.state.linked) dropPersonalResult(service);
        noteSimklLogin(history.status, request);
        var revisionChanged = knownRevision !== null && knownRevision !== history.revision;
        if (revisionChanged) {
            history.importChecks = 0;
            requestDiscoveryReload(false);
        }
        if (wasLinked !== service.state.linked && _tabPanel?.isConnected) refreshShellForService(service, _tabPanel, false);
        updateSimklChecks();
        return revisionChanged;
    }

    // Takes over the answer to a sync request or a status check, which no tab is waiting for.
    function applySimklStatus(response, request) {
        if (typeof response?.State !== 'string' || request.order < _simklHistory.order) return;
        // The answer to a sync request already describes the login that sync used.
        if (request.sync) request.sync.loginEnded = false;
        var statusChanged = _simklHistory.status !== response.State;
        var revisionChanged = noteSimklStatus(response, request);
        if (statusChanged && !revisionChanged) requestDiscoveryReload(true);
    }

    function simklSyncKey(request) {
        return request.userId + ' ' + request.server;
    }

    function isSimklSyncDue(request) {
        var sync = _simklSyncs.get(simklSyncKey(request));
        return !sync || Date.now() - sync.at >= (SIMKL_SYNC_REPEAT_MS[_simklHistory.status] ?? SIMKL_SYNC_INTERVAL_MS);
    }

    // The last sync could do nothing without a login. Once the user has signed in again, one more may be asked for
    // before the interval is over.
    function noteSimklLogin(status, request) {
        var sync = _simklSyncs.get(simklSyncKey(request));
        if (!sync) return;
        if (status === 'signInAgain' || status === 'notLinked') sync.loginEnded = true;
        else if (sync.loginEnded && (status === 'importing' || status === 'ready')) _simklSyncs.delete(simklSyncKey(request));
    }

    function nextSimklCheckDelay() {
        var history = _simklHistory;
        if (history.status === 'importing') return history.importChecks < SIMKL_MAX_IMPORT_CHECKS ? SIMKL_IMPORT_CHECK_MS : null;
        return history.status === 'ready' && history.checksDueAt.length ? Math.max(0, history.checksDueAt[0] - Date.now()) : null;
    }

    // Asks for a sync and follows it, but only while the user is really looking at Discovery.
    function updateSimklChecks() {
        var history = _simklHistory;
        var state = SERVICES.simkl.state;
        var active = state.enabled === true && state.linked;
        var syncDue = active && isSimklSyncDue(captureDiscoveryRequest());
        if (!history.timer && !syncDue && (!active || nextSimklCheckDelay() === null)) return;
        if (!active || !isDiscoveryVisible()) {
            clearTimeout(history.timer);
            history.timer = null;
            return;
        }
        if (syncDue) requestSimklSync();
        var delay = history.timer ? null : nextSimklCheckDelay();
        if (delay === null) return;
        history.timer = setTimeout(function () {
            history.timer = null;
            if (history === _simklHistory && isDiscoveryVisible()) checkSimklStatus();
        }, delay);
    }

    function isDiscoveryVisible() {
        var host = _tabPanel?.querySelector('.jfh-discovery-tab-host');
        return !!host && _hostSessionChanges === 0 && isVisibleDeferredDiscoveryView(host, captureDiscoveryView(host));
    }

    function requestSimklSync() {
        var request = captureDiscoveryRequest();
        var now = Date.now();
        var last = _simklSyncs.get(simklSyncKey(request));
        // An early repeat does not extend the polling, which would otherwise never end.
        if (!last || now - last.at >= SIMKL_SYNC_INTERVAL_MS) _simklHistory.importChecks = 0;
        request.sync = { at: now, loginEnded: _simklHistory.status === 'signInAgain' };
        _simklSyncs.set(simklSyncKey(request), request.sync);
        _simklHistory.checkedAt = now;
        _simklHistory.checksDueAt = SIMKL_SYNC_CHECKS_MS.map(function (delay) { return now + delay; });
        sendSimklStatusRequest('POST', API_URL + '/Simkl/Sync', request);
    }

    function checkSimklStatus() {
        if (_simklHistory.status === 'importing') _simklHistory.importChecks++;
        sendSimklCheck();
        updateSimklChecks();
    }

    function sendSimklCheck() {
        var history = _simklHistory;
        var now = Date.now();
        // Checks that were missed while Discovery was hidden are made up for with this one.
        history.checksDueAt = history.checksDueAt.filter(function (dueAt) { return dueAt > now; });
        // One check at a time; one that hangs is given up like a probe.
        if (history.check && now - history.check.sentAt < SERVICE_PROBE_TIMEOUT_MS) return;
        var check = { sentAt: now };
        history.check = check;
        history.checkedAt = now;
        sendSimklStatusRequest('GET', SERVICES.simkl.statusUrl, captureDiscoveryRequest()).finally(function () {
            if (history.check === check) history.check = null;
        });
    }

    // Nothing is polled while the user has to act or SIMKL is down, so a return to the browser tab looks once.
    function handleDiscoveryVisibilityChange() {
        syncDiscoveryLifecycle();
        var history = _simklHistory;
        var state = SERVICES.simkl.state;
        if ((history.status !== 'signInAgain' && history.status !== 'unavailable')
            || Date.now() - Math.max(state.probeCheckedAt, history.checkedAt) <= SERVICE_EMPTY_CACHE_MS
            || !isDiscoveryVisible()) return;
        sendSimklCheck();
    }

    function sendSimklStatusRequest(type, url, request) {
        var history = _simklHistory;
        function isStale() { return history !== _simklHistory || !isSameDiscoverySession(request); }
        return request.client.ajax({ type: type, url: request.client.getUrl(url), dataType: 'json' }).then(function (response) {
            if (!isStale()) applySimklStatus(response, request);
        }, function (error) {
            // Any other failure says nothing about the account; the next check or visit tries again.
            if (!isStale() && (error?.status === 401 || error?.status === 403)) denyServiceAccess(SERVICES.simkl);
        });
    }

    // Forgets outdated lists and loads the visible one again: all of them, or only the SIMKL personal one.
    function requestDiscoveryReload(personalOnly) {
        _pendingDiscoveryReload = {
            request: captureDiscoveryRequest(),
            personalOnly: personalOnly && _pendingDiscoveryReload?.personalOnly !== false,
            cleared: false
        };
        runDiscoveryReload();
    }

    // Runs a requested reload as soon as it neither disturbs a request in progress nor happens out of sight.
    function runDiscoveryReload() {
        var reload = _pendingDiscoveryReload;
        if (!reload || isDiscoveryActionPending()) return;
        if (!isSameDiscoverySession(reload.request)) {
            _pendingDiscoveryReload = null;
            return;
        }
        if (!reload.cleared) {
            if (reload.personalOnly) dropPersonalResult(SERVICES.simkl);
            else invalidateDiscoveryResult();
            reload.cleared = true;
        }
        if (reload.personalOnly && _activeTab !== TAB_SIMKL) {
            _pendingDiscoveryReload = null;
            return;
        }
        if (!isDiscoveryVisible()) return;
        _pendingDiscoveryReload = null;
        reloadVisibleDiscoveryList();
    }

    function isDiscoveryActionPending() {
        return !!document.getElementById('jfhDiscoveryPopup')
            || Array.from(document.querySelectorAll('.jfh-discovery-card [data-jfh-action="request"]')).some(function (button) {
                return !!button._jfhPermissionRequest;
            });
    }

    function reloadVisibleDiscoveryList() {
        var host = _tabPanel.querySelector('.jfh-discovery-tab-host');
        if (_activeTab === TAB_SIMKL && _simklHistory.status !== 'ready') {
            // Only the message of the new state is left to show.
            renderCards(host, cacheServiceResult(TAB_SIMKL, { Recommendations: [] }, currentDiscoveryUserId()));
        } else if (host.querySelector('.jfh-discovery-card')) {
            // Cards are updated in place. A refresh that is still away belongs to the outdated lists.
            host._jfhDeliveryRefreshInFlight = null;
            host._jfhActiveRefill = null;
            host._jfhPendingRefill = null;
            refreshDiscoveryDelivery(host, captureDiscoveryRequest());
        } else renderShell(_tabPanel, false);
    }

    // Trakt under its established names: thin wrappers around the per-service functions above.
    function resetTraktState() { resetServiceState(SERVICES.trakt); }
    function isEmptyTraktResult(data) { return isEmptyServiceResult(data); }
    function traktCacheFresh(entry) { return serviceCacheFresh(entry); }
    function makeTraktCacheEntry(data, userId) { return makeServiceCacheEntry(data, userId); }
    function renderTraktPersonal(host, forceRefresh) { renderServiceTab(TAB_TRAKT, host, forceRefresh); }
    function renderTraktTrending(host, forceRefresh) { renderServiceTab(TAB_TRENDING, host, forceRefresh); }
    function renderTraktError(host, err) { renderServiceError(SERVICES.trakt, host, err); }
    function renderTraktNotLinked(host) { renderServiceNotLinked(SERVICES.trakt, host); }

    // Cards and their interaction/animation state belong to one source. Same-source refreshes
    // reconcile in place; source changes must not transplant a pending or completed request.
    function setDiscoverySource(container) {
        _discoveryContainers.add(container);
        if (container._jfhDiscoverySource && container._jfhDiscoverySource !== _activeTab) {
            container._jfhDiscoveryViewVersion = (container._jfhDiscoveryViewVersion || 0) + 1;
            stopDiscoveryImpressions(container);
            container._jfhDeliveryRefreshInFlight = null;
            container._jfhActiveRefill = null;
            container._jfhPendingRefill = null;
            container._jfhSuspendedRefills = null;
            container._jfhRefreshDeferred = false;
            container._jfhPendingProjection = null;
            container._jfhLatestProjection = null;
            for (var card of container.querySelectorAll('.jfh-discovery-card')) {
                if (card._jfhConsumeTimer) clearTimeout(card._jfhConsumeTimer);
                card._jfhConsumeTimer = null;
            }
            container.innerHTML = '';
        }
        container._jfhDiscoverySource = _activeTab;
    }

    function stopDiscoveryImpressions(container) {
        container._jfhImpressionObserver?.disconnect();
        container._jfhImpressionObserver = null;
        container._jfhImpressionContext = null;
        if (container._jfhImpressionTimer) clearTimeout(container._jfhImpressionTimer);
        container._jfhImpressionTimer = null;
    }

    function queueDiscoveryProjection(container, data, request, view) {
        container._jfhPendingProjection?.request.projectionObserver?.disconnect();
        var projection = { data: data, request: request || captureDiscoveryRequest(), view: view || captureDiscoveryView(container) };
        container._jfhLatestProjection = projection;
        container._jfhPendingProjection = projection;
        return projection;
    }

    function resumeDiscoveryProjection(container) {
        var pending = container._jfhPendingProjection;
        if (!pending) return;
        if (pending !== container._jfhLatestProjection || !isCurrentDiscoveryRequest(pending.request)
            || (pending.request.source && !isCurrentDiscoverySourceRequest(pending.request))
            || !isCurrentDiscoveryView(container, pending.view) || !discoveryDeliveryFresh(pending.data)) {
            pending.request.projectionObserver?.disconnect();
            container._jfhPendingProjection = null;
            return;
        }
        if (!isVisibleDeferredDiscoveryView(container, pending.view) || hasProtectedDiscoveryCards(container)) return;
        pending.request.projectionObserver?.disconnect();
        container._jfhPendingProjection = null;
        renderCards(container, pending.data, pending.request);
    }

    function observePendingDiscoveryProjection(container, request) {
        if (typeof window.IntersectionObserver !== 'function') return;
        request.projectionObserver?.disconnect();
        request.projectionObserver = new window.IntersectionObserver(function () { resumeDiscoveryProjection(container); });
        request.projectionObserver.observe(container);
    }

    function hasProtectedDiscoveryCards(container) {
        return Array.from(container.querySelectorAll('.jfh-discovery-card')).some(function (card) {
            return card._jfhConsuming || window.JellyfinHelperUi.ownsDialogTrigger(card);
        });
    }

    function updateDiscoveryRecheckEpisode(container, data) {
        container._jfhDeferredDiscoveryEmpty = data?.RefreshDeferred === true
            && Array.isArray(data.Recommendations) && data.Recommendations.length === 0;
        if (data?.Recommendations?.length || (Array.isArray(data?.Recommendations) && data.RefreshDeferred !== true)) {
            var source = container._jfhDiscoverySource;
            var state = _deferredDiscoveryRechecks[source];
            if (state) cancelDeferredDiscoveryRecheck(state);
            delete _deferredDiscoveryRechecks[source];
        }
    }

    function projectedDiscoveryRecommendations(data) {
        // Exclusion membership outlives cache freshness; cached service payloads remain unmodified.
        var ownPool = _discoveryResultCache && isSameDiscoverySession(_discoveryResultCache.session) ? _discoveryResultCache.data : null;
        var ownKeys = SERVICE_TABS[_activeTab] ? ownDiscoveryItemKeys(ownPool) : null;
        return (Array.isArray(data?.Recommendations) ? data.Recommendations : []).filter(function (item) {
            return !_consumedDiscoveryItems.has(discoveryCardKey(item.TmdbId, item.MediaType))
                && !ownKeys?.has(discoveryCardKey(item.TmdbId, String(item.MediaType || '').trim() || 'movie'));
        });
    }

    function renderCards(container, userDiscovery, request) {
        setDiscoverySource(container);
        settleStaleDiscoveryConsumption(container);
        container.classList.add('jfh-ui-surface');
        queueDiscoveryProjection(container, userDiscovery, request);
        if (!hasProtectedDiscoveryCards(container)) container._jfhPendingProjection = null;
        updateDiscoveryRecheckEpisode(container, userDiscovery);
        var recommendations = projectedDiscoveryRecommendations(userDiscovery);
        if (recommendations.length === 0) {
            renderEmptySidebarCards(container, userDiscovery?.RefreshDeferred === true);
            scheduleDeferredDiscoveryRecheck(container);
            return;
        }
        var grid = container.querySelector('.jfh-discovery-grid');
        if (!grid) {
            container.innerHTML = '<div class="jfh-discovery-container"><div class="jfh-discovery-grid"></div></div>';
            grid = container.querySelector('.jfh-discovery-grid');
        }
        var existing = new Map(Array.from(grid.children).filter(function (card) {
            return !card.classList.contains('jfh-card-exiting');
        }).map(function (card) { return [card.dataset.cardKey, card]; }));
        var preserveOrder = grid.contains(document.activeElement) || Array.from(existing.values()).some(function (card) {
            return card._jfhConsuming || window.JellyfinHelperUi.ownsDialogTrigger(card) || card.querySelector('button:disabled:not(.jfh-discovery-btn-done)');
        });
        var wanted = new Set();
        var reference = grid.firstElementChild;
        for (const recommendation of recommendations) {
            while (reference?._jfhConsuming) reference = reference.nextElementSibling;
            var key = discoveryCardKey(recommendation.TmdbId, recommendation.MediaType);
            wanted.add(key);
            var markup = renderSidebarCardHtml(recommendation);
            var card = existing.get(key) || createSidebarCard(markup, key);
            updateSidebarCard(card, markup, userDiscovery.DeliveryId, userDiscovery.DeliveryExpiresAtUtc);
            placeSidebarCard(grid, card, reference, preserveOrder);
            reference = card.nextElementSibling;
        }
        for (var old of existing.values()) {
            if (!wanted.has(old.dataset.cardKey) && !old._jfhConsuming && !window.JellyfinHelperUi.ownsDialogTrigger(old)) window.JellyfinHelperUi.removeCard(old);
        }
        updateDiscoveryRefreshNotice(container, userDiscovery?.RefreshDeferred === true);
        bindSidebarCardHandlers(container);
        observeVisibleDiscoveryCards(container);
        resumeAcceptedDiscoveryRefills();
    }

    function observeVisibleDiscoveryCards(container) {
        resumeDiscoveryProjection(container);
        settleStaleDiscoveryConsumption(container);
        stopDiscoveryImpressions(container);
        if (typeof window.IntersectionObserver !== 'function') return;
        var grid = container.querySelector('.jfh-discovery-grid');
        if (!grid || grid.closest('.jfh-ui-surface') !== container) return;
        if (!grid.children.length) {
            checkEmptyDiscoveryState(grid.parentElement);
            return;
        }
        var request = captureDiscoveryRequest();
        var view = captureDiscoveryView(container);
        function ownsObservation() {
            return container._jfhImpressionObserver === observer && isCurrentDiscoveryView(container, view)
                && isOnHomePage() && isCurrentDiscoveryRequest(request) && !_discoveryDisabled;
        }
        var pending = new Map();
        var observer = new window.IntersectionObserver(function (entries) {
            if (!ownsObservation() || document.visibilityState !== 'visible') return;
            for (var entry of entries) {
                var card = entry.target;
                if (!card.isConnected || !grid.contains(card)) continue;
                var candidate = discoveryImpressionItem(card);
                if (!entry.isIntersecting || entry.intersectionRatio < 0.5 || !candidate || !card._jfhDeliveryId || _consumedDiscoveryItems.has(card.dataset.cardKey)
                    || _reportedImpressions.get(card) === card._jfhDeliveryId) continue;
                pending.set(card.dataset.cardKey, card);
            }
            if (!pending.size || container._jfhImpressionTimer) return;
            container._jfhImpressionTimer = setTimeout(function () {
                if (!ownsObservation()) { pending.clear(); return; }
                container._jfhImpressionTimer = null;
                if (document.visibilityState !== 'visible'
                    || document.getElementById('jfhDiscoveryPopup')) { pending.clear(); return; }
                var batch = collectVisibleDiscoveryImpressions(grid, pending);
                pending.clear();
                if (!batch) {
                    refreshDiscoveryDelivery(container, request);
                    return;
                }
                if (!batch.length) return;
                // A protected dialog card can retain an older delivery while its siblings are refreshed.
                // Never send those cards under the new response's token.
                var deliveries = new Map();
                for (var item of batch) {
                    if (!deliveries.has(item.deliveryId)) deliveries.set(item.deliveryId, []);
                    deliveries.get(item.deliveryId).push(item);
                }
                for (const [deliveryId, items] of deliveries) {
                    postDiscoveryImpressionBatch(container, grid, request, deliveryId, items);
                }
            }, 0);
        }, { threshold: 0.5 });
        container._jfhImpressionObserver = observer;
        container._jfhImpressionContext = { owner: container, grid: grid, request: request, view: view, observer: observer };
        for (var card of container.querySelectorAll('.jfh-discovery-card')) {
            if (!card.hasAttribute('inert') && !card.classList.contains('jfh-card-exiting')) observer.observe(card);
        }
    }

    function resumeDiscoveryImpressions() {
        if (_discoveryDisabled || _hostSessionChanges !== 0 || !currentDiscoveryUserId() || !isOnHomePage()) return;
        var owners = new Set();
        for (const grid of document.querySelectorAll('.jfh-discovery-grid')) {
            const owner = grid.closest('.jfh-ui-surface');
            if (owner) owners.add(owner);
        }
        for (const owner of owners) observeVisibleDiscoveryCards(owner);
    }

    function postDiscoveryImpressionBatch(container, grid, request, deliveryId, items) {
        var flight = { deliveryId: deliveryId, request: request, context: container._jfhImpressionContext, interests: new Map() };
        for (var item of items) _pendingImpressions.set(item.card, flight);
        Promise.resolve().then(function () {
            if (!isCurrentDiscoveryRequest(request)) return { Success: false };
            return request.client.ajax({
            type: 'POST', url: request.client.getUrl(API_URL + '/Impressions'),
            contentType: 'application/json',
            data: JSON.stringify({ DeliveryId: deliveryId, Items: items.map(function (item) { return { TmdbId: item.id, MediaType: item.type }; }) })
            });
        }).then(function (result) {
            settleImpressionFlight(items, flight);
            if (result?.Success === false || !isCurrentDiscoveryRequest(request)) return;
            for (var item of items) {
                if (item.card.isConnected && grid.contains(item.card) && item.card._jfhDeliveryId === deliveryId) _reportedImpressions.set(item.card, deliveryId);
            }
        }, function (error) {
            settleImpressionFlight(items, flight);
            if (!isSameDiscoverySession(request)) return;
            if (error?.status !== 400) {
                retryInterestedImpression(items, flight);
                return;
            }
            rememberInvalidDiscoveryDelivery(deliveryId);
            renewObservedRejectedDelivery(items, flight);
            // Failed feedback writes do not claim an impression; a later render can retry.
        });
    }

    function settleImpressionFlight(items, flight) {
        for (var item of items) {
            if (_pendingImpressions.get(item.card) === flight) _pendingImpressions.delete(item.card);
        }
    }

    function hasPendingImpression(card) {
        var flight = _pendingImpressions.get(card);
        if (!flight || flight.deliveryId !== card._jfhDeliveryId || !isSameDiscoverySession(flight.request)) return false;
        var context = card.closest('.jfh-ui-surface')?._jfhImpressionContext;
        if (context && context.observer !== flight.context?.observer) flight.interests.set(card, context);
        return true;
    }

    function currentInterestedImpression(card, flight) {
        var context = card.closest('.jfh-ui-surface')?._jfhImpressionContext;
        return context && context.owner._jfhImpressionObserver === context.observer
            && isCurrentDiscoveryView(context.owner, context.view) && isCurrentDiscoveryRequest(context.request)
            && context.view.source === flight.context?.view.source
            && card.isConnected && context.grid.contains(card) && card._jfhDeliveryId === flight.deliveryId
            && discoveryImpressionItem(card) && isDiscoveryCardHalfVisible(card) ? context : null;
    }

    function renewObservedRejectedDelivery(items, flight) {
        for (var item of items) {
            var context = currentInterestedImpression(item.card, flight);
            if (!context) continue;
            refreshDiscoveryDelivery(context.owner, context.request);
            return;
        }
    }

    function retryInterestedImpression(items, flight) {
        for (var item of items) {
            if (!flight.interests.has(item.card) || item.card._jfhRetriedImpression === flight.deliveryId) continue;
            var context = currentInterestedImpression(item.card, flight);
            if (!context) continue;
            for (var retryItem of items) {
                if (currentInterestedImpression(retryItem.card, flight)?.owner === context.owner) {
                    retryItem.card._jfhRetriedImpression = flight.deliveryId;
                }
            }
            observeVisibleDiscoveryCards(context.owner);
            return;
        }
    }

    function collectVisibleDiscoveryImpressions(grid, pending) {
        var batch = [];
        for (var card of pending.values()) {
            if (!card.isConnected || !grid.contains(card)) continue;
            var candidate = discoveryImpressionItem(card);
            if (!candidate) continue;
            if (deliveryExpired(card)) return null;
            if (!card._jfhDeliveryId || _consumedDiscoveryItems.has(card.dataset.cardKey)
                || _reportedImpressions.get(card) === card._jfhDeliveryId || hasPendingImpression(card)
                || !isDiscoveryCardHalfVisible(card)) continue;
            batch.push({ card: card, deliveryId: card._jfhDeliveryId, id: candidate.TmdbId, type: candidate.MediaType });
            if (batch.length === 20) break;
        }
        return batch;
    }

    function isDiscoveryCardHalfVisible(card) {
        var rect = card.getBoundingClientRect();
        if (!rect.width || !rect.height || rect.bottom <= 0 || rect.top >= window.innerHeight
            || rect.right <= 0 || rect.left >= window.innerWidth) return false;
        var visibleWidth = Math.max(0, Math.min(rect.right, window.innerWidth) - Math.max(rect.left, 0));
        var visibleHeight = Math.max(0, Math.min(rect.bottom, window.innerHeight) - Math.max(rect.top, 0));
        return visibleWidth * visibleHeight >= rect.width * rect.height * 0.5;
    }

    function settleStaleDiscoveryConsumption(container) {
        for (var card of container.querySelectorAll('.jfh-discovery-card')) {
            if (!card._jfhConsuming || !card._jfhConsumeView || isCurrentDiscoveryView(container, card._jfhConsumeView)) continue;
            if (deferProtectedDiscoveryConsumption(card)) continue;
            if (card._jfhConsumeTimer) clearTimeout(card._jfhConsumeTimer);
            card._jfhConsumeTimer = null;
            removeDiscoveryCardImmediately(card);
        }
    }

    function removeDiscoveryCardImmediately(card) {
        window.JellyfinHelperUi.focusBeforeCardRemoval(card);
        card.remove();
    }

    function discoveryImpressionItem(card) {
        // Status checks never gate visibility feedback; recommendations carry their own delivery evidence.
        // Read identity from the card, not from optional action buttons.
        var id = Number.parseInt(card.dataset.tmdb, 10);
        var type = card.dataset.type;
        if (!Number.isInteger(id) || id <= 0 || (type !== 'movie' && type !== 'tv') || card._jfhConsuming
            || card.hasAttribute('inert') || card.classList.contains('jfh-card-exiting')
            || card.querySelector('.jfh-discovery-btn-done, [data-jfh-action="request"]:disabled')) return null;
        return { TmdbId: id, MediaType: type };
    }

    function updateDiscoveryRefreshNotice(container, deferred) {
        // Keep the latest source status for empty-state reconciliation after protected cards are removed.
        container._jfhRefreshDeferred = deferred === true;
        var notice = container.querySelector('.jfh-discovery-refresh-deferred');
        if (!deferred) {
            notice?.remove();
            return;
        }
        var host = container.querySelector('.jfh-discovery-container');
        if (!host) return;
        if (!notice) {
            notice = document.createElement('div');
            notice.className = 'jfh-discovery-msg jfh-discovery-refresh-deferred';
            notice.setAttribute('role', 'status');
            host.insertBefore(notice, host.firstChild);
        }
        notice.textContent = t('discoveryRefreshDeferredWithResults', 'Refresh temporarily deferred. Showing the last available recommendations.');
    }

    function renderEmptySidebarCards(container, deferred) {
        container._jfhRefreshDeferred = deferred === true;
        if (Array.from(container.querySelectorAll('.jfh-discovery-card')).some(function (card) {
            return card._jfhConsuming || window.JellyfinHelperUi.ownsDialogTrigger(card);
        })) {
            updateDiscoveryRefreshNotice(container, deferred);
            return;
        }
        stopDiscoveryImpressions(container);
        var ownedFocus = container.contains(document.activeElement);
        var messageText = discoveryEmptyMessage(container, deferred);
        container.innerHTML = '<div class="jfh-discovery-container"><div class="jfh-discovery-msg' + (deferred ? ' jfh-discovery-refresh-deferred' : '') + '" role="status"><p>' + esc(messageText) + '</p></div></div>';
        if (ownedFocus) {
            const messageElement = container.querySelector('.jfh-discovery-msg');
            messageElement.tabIndex = -1;
            messageElement.focus({ preventScroll: true });
        }
    }

    function discoveryEmptyMessage(container, deferred) {
        var source = container._jfhDiscoverySource || _activeTab;
        var state = _deferredDiscoveryRechecks[source];
        if (source === TAB_SIMKL && SIMKL_STATE_MESSAGES[_simklHistory.status]) return t(...SIMKL_STATE_MESSAGES[_simklHistory.status]);
        if (deferred) {
            if (container._jfhDeferredDiscoveryEmpty && state && (state.timer || state.inFlight)
                && state.container === container && isCurrentDiscoveryRequest(state.request)
                && !document.getElementById('jfhDiscoveryPopup') && isVisibleDeferredDiscoveryView(container, state.view)) {
                return t('discoveryRefreshRetryPending', 'Recommendation refresh is temporarily deferred. We will check again automatically shortly.');
            }
            return t('discoveryRefreshDeferred', 'Recommendation refresh is temporarily deferred. Please try again shortly.');
        }
        return SERVICE_TABS[source]
            ? t(...SERVICE_TABS[source].emptyMessage)
            : t('discoveryNoResults', 'No suggestions available yet. Results will appear after the next scheduled task run.');
    }

    function updateDeferredDiscoveryMessage(state) {
        if (!state.container?._jfhDeferredDiscoveryEmpty || state.container.querySelector('.jfh-discovery-card') || !isCurrentDiscoveryRequest(state.request)
            || !isCurrentDiscoveryView(state.container, state.view)) return;
        var notice = state.container.querySelector('.jfh-discovery-refresh-deferred');
        if (notice) (notice.querySelector('p') || notice).textContent = discoveryEmptyMessage(state.container, true);
    }

    function isVisibleDeferredDiscoveryView(container, view) {
        if (_discoveryDisabled || !isOnHomePage() || document.visibilityState !== 'visible'
            || _activeTab !== view.source || !isCurrentDiscoveryView(container, view)) return false;
        if (SERVICE_TABS[view.source] && !isServiceTabAvailable(view.source)) return false;
        for (var node = container; node; node = node.parentElement) {
            var style = window.getComputedStyle(node);
            if (node.hidden || node.classList.contains('hide') || node.getAttribute('aria-hidden') === 'true'
                || (node.classList.contains('tabContent') && !node.classList.contains('is-active'))
                || style.display === 'none' || style.visibility === 'hidden') return false;
        }
        var rect = container.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0 && rect.bottom > 0 && rect.top < window.innerHeight
            && rect.right > 0 && rect.left < window.innerWidth;
    }

    function cancelDeferredDiscoveryRechecks() {
        for (var request of Object.values(_sourceRequests)) request.projectionObserver?.disconnect();
        for (var state of Object.values(_deferredDiscoveryRechecks)) {
            cancelDeferredDiscoveryRecheck(state);
        }
    }

    function cancelDeferredDiscoveryRecheck(state) {
        if (state.timer) clearTimeout(state.timer);
        state.timer = null;
        state.observer?.disconnect();
        state.observer = null;
        updateDeferredDiscoveryMessage(state);
    }

    function deferredDiscoveryDeadline(source) {
        var entry = SERVICE_TABS[source] ? getServiceCache(source) : _discoveryResultCache;
        var knownAt = Date.now();
        if (entry && isSameDiscoverySession(entry.session) && entry.data?.RefreshDeferred === true
            && Array.isArray(entry.data.Recommendations) && entry.data.Recommendations.length === 0) knownAt = entry.storedAt;
        return knownAt + SERVICE_EMPTY_CACHE_MS;
    }

    function canRecheckDeferredDiscovery(container, view, request) {
        return container._jfhDeferredDiscoveryEmpty && !container.querySelector('.jfh-discovery-card')
            && !!currentDiscoveryUserId() && !document.getElementById('jfhDiscoveryPopup')
            && isCurrentDiscoveryRequest(request) && isVisibleDeferredDiscoveryView(container, view);
    }

    function shouldCancelDeferredDiscoveryRecheck(state, container) {
        return !!state?.timer && (!container._jfhDeferredDiscoveryEmpty || container.querySelector('.jfh-discovery-card')
            || !canRecheckDeferredDiscovery(state.container, state.view, state.request));
    }

    function settleDeferredDiscoveryRecheck(state, source) {
        state.inFlight = false;
        if (_deferredDiscoveryRechecks[source] === state) updateDeferredDiscoveryMessage(state);
    }

    function fireDeferredDiscoveryRecheck(state, container, view) {
        state.timer = null;
        if (_deferredDiscoveryRechecks[view.source] !== state || !canRecheckDeferredDiscovery(container, view, state.request)) {
            if (!isCurrentDiscoveryRequest(state.request) || !isCurrentDiscoveryView(container, view)) cancelDeferredDiscoveryRecheck(state);
            updateDeferredDiscoveryMessage(state);
            return;
        }
        var request = refreshDiscoveryDelivery(container, state.request, false, true);
        if (!request || !isCurrentDiscoverySourceRequest(request)) {
            updateDeferredDiscoveryMessage(state);
            return;
        }
        state.used = true;
        state.observer?.disconnect();
        state.observer = null;
        state.inFlight = true;
        function settled() { settleDeferredDiscoveryRecheck(state, view.source); }
        request.promise.then(settled, settled);
        updateDeferredDiscoveryMessage(state);
    }

    function scheduleDeferredDiscoveryRecheck(container) {
        var view = captureDiscoveryView(container);
        if (view.source !== TAB_OWN && !SERVICE_TABS[view.source]) return;
        var state = _deferredDiscoveryRechecks[view.source];
        if (shouldCancelDeferredDiscoveryRecheck(state, container)) cancelDeferredDiscoveryRecheck(state);
        if (!container._jfhDeferredDiscoveryEmpty || !currentDiscoveryUserId()) return;
        if (!state || !isCurrentDiscoveryRequest(state.request)) {
            state = { request: captureDiscoveryRequest(), used: false, timer: null, inFlight: false, dueAt: deferredDiscoveryDeadline(view.source) };
            _deferredDiscoveryRechecks[view.source] = state;
        }
        if (state.container !== container || !isCurrentDiscoveryView(container, state.view || view)) cancelDeferredDiscoveryRecheck(state);
        state.container = container;
        state.view = view;
        observeDeferredDiscoveryViewport(state);
        if (!canRecheckDeferredDiscovery(container, view, state.request)) return;
        if (state.used || state.timer) return;
        state.timer = setTimeout(function () { fireDeferredDiscoveryRecheck(state, container, view); }, Math.max(0, state.dueAt - Date.now()));
        updateDeferredDiscoveryMessage(state);
    }

    function observeDeferredDiscoveryViewport(state) {
        if (state.used || state.observer || typeof window.IntersectionObserver !== 'function') return;
        state.observer = new window.IntersectionObserver(function () {
            if (_deferredDiscoveryRechecks[state.view.source] !== state || !isCurrentDiscoveryRequest(state.request)
                || !isCurrentDiscoveryView(state.container, state.view)) { cancelDeferredDiscoveryRecheck(state); return; }
            scheduleDeferredDiscoveryRecheck(state.container);
        });
        state.observer.observe(state.container);
    }

    function createSidebarCard(markup, key) {
        var template = document.createElement('template');
        template.innerHTML = markup;
        var card = template.content.firstElementChild;
        card.dataset.cardKey = key;
        card._jfhMarkup = markup;
        return card;
    }

    function updateSidebarCard(card, markup, deliveryId, expiresAt) {
        if (card._jfhConsuming || window.JellyfinHelperUi.ownsDialogTrigger(card)
            || card.querySelector('button:disabled:not(.jfh-discovery-btn-done), .jfh-discovery-btn-failed')) return;
        card._jfhDeliveryId = deliveryId;
        if (card._jfhInvalidDeliveryId !== deliveryId) card._jfhInvalidDeliveryId = null;
        card._jfhDeliveryExpiresAt = expiresAt ? Date.parse(expiresAt) : 0;
        var replacement = createSidebarCard(markup, card.dataset.cardKey);
        var image = replacement.querySelector('.jfh-discovery-flip-front img');
        var sameFailedUrl = image && image.getAttribute('src') === card._jfhFailedPosterUrl;
        var retryPoster = sameFailedUrl && Date.now() - card._jfhFailedPosterAt >= POSTER_RETRY_DELAY_MS;
        if (card._jfhMarkup === markup && !retryPoster) return;
        if (sameFailedUrl && !retryPoster) {
            image.replaceWith(createFailedPosterPlaceholder(card._jfhFailedPosterUrl));
        } else {
            card._jfhFailedPosterUrl = null;
        }
        var focused = card.contains(document.activeElement) ? document.activeElement.dataset.jfhAction : null;
        var flipped = card.querySelector('.flipped') != null;
        card.innerHTML = replacement.innerHTML;
        card._jfhMarkup = markup;
        if (flipped) toggleSidebarDetails(card.querySelector('.jfh-discovery-card-poster'), true);
        if (focused) card.querySelector('[data-jfh-action="' + focused + '"]')?.focus({ preventScroll: true });
    }

    function deliveryExpired(card) {
        return _invalidDiscoveryDeliveries.has(card?._jfhDeliveryId)
            || !!(card?._jfhInvalidDeliveryId && card._jfhInvalidDeliveryId === card._jfhDeliveryId)
            || (card?._jfhDeliveryExpiresAt > 0 && card._jfhDeliveryExpiresAt <= Date.now());
    }

    function rememberInvalidDiscoveryDelivery(deliveryId) {
        if (!deliveryId) return;
        _invalidDiscoveryDeliveries.delete(deliveryId);
        _invalidDiscoveryDeliveries.add(deliveryId);
        while (_invalidDiscoveryDeliveries.size > MAX_INVALID_DISCOVERY_DELIVERIES) {
            _invalidDiscoveryDeliveries.delete(_invalidDiscoveryDeliveries.values().next().value);
        }
        // Bound receipt history without reviving rejected evidence retained by a cache or dialog card.
        function expired(data) {
            return data?.DeliveryId === deliveryId ? { ...data, DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString() } : data;
        }
        for (var entry of [_discoveryResultCache, ...Object.keys(SERVICE_TABS).map(getServiceCache)]) {
            if (entry) entry.data = expired(entry.data);
        }
        for (var card of document.querySelectorAll('.jfh-discovery-card')) {
            if (card._jfhDeliveryId === deliveryId) card._jfhInvalidDeliveryId = deliveryId;
        }
    }

    function handleUnlinkedDiscoveryRefresh(service, container, view, visibleOnly) {
        var ownsVisibleView = !visibleOnly || isVisibleDeferredDiscoveryView(container, view);
        markServiceUnlinked(service);
        if (isCurrentDiscoveryView(container, view) && ownsVisibleView) renderServiceNotLinked(service, container);
    }

    function cacheRefreshedDiscoveryResult(source, data, userId, request) {
        if (SERVICE_TABS[source]) return cacheServiceResult(source, data, userId, request);
        setCachedDiscoveryResult(data);
        return data;
    }

    // Refresh the visible server response, never re-sign stale client features under a new delivery id.
    function refreshDiscoveryDelivery(container, request, refill, visibleOnly) {
        if (!container.isConnected || !isCurrentDiscoveryRequest(request) || _discoveryDisabled
            || (!refill && document.getElementById('jfhDiscoveryPopup'))) return;
        if (container._jfhDeliveryRefreshInFlight) {
            if (refill) container._jfhPendingRefill = { request: request, view: captureDiscoveryView(container) };
            return container._jfhDeliveryRefreshInFlight;
        }
        var source = container._jfhDiscoverySource;
        var view = captureDiscoveryView(container);
        var tab = SERVICE_TABS[source];
        request = tab ? fetchForegroundService(source, view) : fetchOwnDiscovery(view);
        container._jfhDeliveryRefreshInFlight = request;
        container._jfhActiveRefill = refill ? { request: request, view: view } : null;
        var responsePromise = request.promise;
        responsePromise.then(function (response) {
            if (!(tab ? acceptServiceAnswer(tab, response, request) : isCurrentDiscoverySourceRequest(request)) || _discoveryDisabled) return;
            if (tab?.personal && response?.Linked !== true) {
                handleUnlinkedDiscoveryRefresh(tab.service, container, view, visibleOnly);
                return;
            }
            var data = tab?.personal ? normalizePersonalResult(response) : response;
            if (!data || !Array.isArray(data.Recommendations)) {
                if (refill && isCurrentDiscoveryView(container, view) && !container.querySelector('.jfh-discovery-card')) renderEmptySidebarCards(container);
                return;
            }
            data = cacheRefreshedDiscoveryResult(source, data, request.userId, request);
            if (!isCurrentDiscoveryView(container, view)) return;
            updateDiscoveryRecheckEpisode(container, data);
            if (visibleOnly && !isVisibleDeferredDiscoveryView(container, view)) {
                queueDiscoveryProjection(container, data, request, view);
                observePendingDiscoveryProjection(container, request);
                return;
            }
            renderCards(container, data, request);
        }).catch(function (error) {
            if (!isCurrentDiscoverySourceRequest(request)) return;
            if ((error?.status === 401 || error?.status === 403) && (visibleOnly || tab)) {
                if (tab) denyServiceAccess(tab.service, container);
                else disableDiscoveryUi();
                return;
            }
            if (!isCurrentDiscoveryView(container, view)) return;
            if (error?.status === 403 && !tab) disableDiscoveryUi();
            else if (refill) checkEmptyDiscoveryState(container.querySelector('.jfh-discovery-container'));
        }).finally(function () {
            if (container._jfhDeliveryRefreshInFlight !== request) return;
            container._jfhDeliveryRefreshInFlight = null;
            container._jfhActiveRefill = null;
            var pending = container._jfhPendingRefill;
            container._jfhPendingRefill = null;
            if (pending && isSameDiscoverySession(pending.request) && isCurrentDiscoveryView(container, pending.view)) {
                refreshDiscoveryDelivery(container, captureDiscoveryRequest(), true);
            }
        });
        return request;
    }

    function placeSidebarCard(grid, card, reference, preserveOrder) {
        if (preserveOrder) {
            if (card.parentElement !== grid) grid.appendChild(card);
        } else if (card !== reference) {
            if (reference) reference.before(card);
            else grid.appendChild(card);
        }
    }

    function discoveryCardKey(tmdbId, mediaType) {
        return String(mediaType || '').trim().toLowerCase() + '-' + (Number.parseInt(tmdbId, 10) || 0);
    }

    function consumeDiscoveryItem(tmdbId, mediaType) {
        var key = discoveryCardKey(tmdbId, mediaType);
        _consumedDiscoveryItems.add(key);
        function filtered(data) {
            return data ? { ...data, Recommendations: (data.Recommendations || []).filter(function (item) {
                return discoveryCardKey(item.TmdbId, item.MediaType) !== key;
            }) } : data;
        }
        var own = _discoveryResultCache;
        var serviceEntries = Object.keys(SERVICE_TABS).map(function (source) { return { source: source, entry: getServiceCache(source) }; });
        invalidateDiscoveryResult();
        if (own) _discoveryResultCache = { ...own, data: filtered(own.data) };
        for (var { source, entry } of serviceEntries) {
            if (!entry) continue;
            var before = entry.data?.Recommendations?.length || 0;
            var data = filtered(entry.data);
            var after = data?.Recommendations?.length || 0;
            // A list this title emptied is loaded again; a shortened one is topped up on its next render.
            if (before && !after) continue;
            setServiceCache(source, before > after ? { ...entry, data: data, needsRefill: true } : { ...entry, data: data });
        }
        // Mutations invalidate the captured generation. Fresh observers receive an initial
        // visibility check from the browser for remaining cards without weakening session guards.
        resumeDiscoveryImpressions();
    }

    function reconcileConsumedDiscoveryCards(tmdbId, mediaType, origin, originView, dismissed) {
        if (!isOnHomePage()) return;
        var key = discoveryCardKey(tmdbId, mediaType);
        var owners = new Set();
        for (var card of document.querySelectorAll('.jfh-discovery-card')) {
            if (card.dataset.cardKey !== key) continue;
            if (deferProtectedDiscoveryConsumption(card)) continue;
            if (card !== origin && !dismissed) continue;
            var owner = card.closest('.jfh-ui-surface');
            if (!owner || (card === origin && originView && isCurrentDiscoveryView(owner, originView))) continue;
            removeDiscoveryCardImmediately(card);
            owners.add(owner);
        }
        for (var surface of owners) observeVisibleDiscoveryCards(surface);
    }

    function settleDeferredDiscoveryConsumption() {
        for (var card of document.querySelectorAll('.jfh-discovery-card')) {
            var deferred = card._jfhDeferredConsumption;
            if (!deferred || window.JellyfinHelperUi.ownsDialogTrigger(card)) continue;
            card._jfhDeferredConsumption = null;
            if (isSameDiscoverySession(deferred.request) && _consumedDiscoveryItems.has(card.dataset.cardKey)) {
                removeDeferredDiscoveryCard(card, deferred);
            }
        }
    }

    function deferProtectedDiscoveryConsumption(card, view, refill) {
        if (!window.JellyfinHelperUi.ownsDialogTrigger(card)) return false;
        var deferred = card._jfhDeferredConsumption;
        if (!deferred || !isSameDiscoverySession(deferred.request)) deferred = { request: captureDiscoveryRequest() };
        if (refill) {
            deferred.view = view;
            deferred.refill = true;
        }
        card._jfhDeferredConsumption = deferred;
        return true;
    }

    function removeDeferredDiscoveryCard(card, deferred) {
        var owner = card.closest('.jfh-ui-surface');
        if (!owner) return;
        var view = captureDiscoveryView(owner);
        card._jfhConsuming = true;
        card._jfhConsumeView = view;
        window.JellyfinHelperUi.removeCard(card, function () {
            if (!isSameDiscoverySession(deferred.request) || !isCurrentDiscoveryView(owner, view)) return;
            var scheduled = card._jfhRemovalRefill;
            card._jfhRemovalRefill = null;
            if ((scheduled && isSameDiscoverySession(scheduled.request) && isCurrentDiscoveryView(owner, scheduled.view))
                || (deferred.refill && isCurrentDiscoveryView(owner, deferred.view))) refreshDiscoveryDelivery(owner, captureDiscoveryRequest(), true);
            else observeVisibleDiscoveryCards(owner);
            resumeAcceptedDiscoveryRefills();
        });
    }

    function rememberDiscoveryRemovalRefill(card, view, request) {
        var owner = card?.closest('.jfh-ui-surface');
        if (owner && isCurrentDiscoveryView(owner, view)) {
            card._jfhRemovalRefill = { request: captureDiscoveryRequest(), view: view };
            return;
        }
        if (!view || !card?.dataset.cardKey || !request || !isSameDiscoverySession(request)
            || view.source !== _activeTab || view.visit !== _discoverySourceVisit) return;
        var pending = _acceptedDiscoveryRefills.get(view.source);
        if (!pending || !isSameDiscoverySession(pending.request) || pending.visit !== view.visit) {
            pending = { request: request, visit: view.visit, keys: new Set() };
            _acceptedDiscoveryRefills.set(view.source, pending);
        }
        pending.keys.add(card.dataset.cardKey);
    }

    function isAcceptedRefillIntentCurrent(source, pending) {
        return isSameDiscoverySession(pending.request) && source === _activeTab
            && pending.visit === _discoverySourceVisit && !_discoveryDisabled;
    }

    function collectAcceptedRefillOwners(source) {
        return Array.from(document.querySelectorAll('.jfh-ui-surface')).filter(function (surface) {
            if (!_discoveryContainers.has(surface) || surface._jfhDiscoverySource !== source) return false;
            var view = captureDiscoveryView(surface);
            return view.source === source && isCurrentDiscoveryView(surface, view);
        });
    }

    function consumePendingDiscoveryCards(surface, keys) {
        var protectedCards = false;
        for (var card of surface.querySelectorAll('.jfh-discovery-card')) {
            if (!keys.has(card.dataset.cardKey)) continue;
            if (window.JellyfinHelperUi.ownsDialogTrigger(card) || (card._jfhConsuming && card._jfhConsumeView && isCurrentDiscoveryView(surface, card._jfhConsumeView))) {
                protectedCards = true;
                continue;
            }
            removeDiscoveryCardImmediately(card);
        }
        return protectedCards;
    }

    function resumeAcceptedDiscoveryRefills() {
        for (var [source, pending] of _acceptedDiscoveryRefills) {
            if (!isAcceptedRefillIntentCurrent(source, pending)) {
                _acceptedDiscoveryRefills.delete(source);
                continue;
            }
            if (!isOnHomePage()) continue;
            var owners = collectAcceptedRefillOwners(source);
            if (!owners.length) continue;
            var protectedCards = owners.map(function (surface) { return consumePendingDiscoveryCards(surface, pending.keys); }).some(Boolean);
            if (protectedCards) continue;
            _acceptedDiscoveryRefills.delete(source);
            for (var refillOwner of owners) refreshDiscoveryDelivery(refillOwner, captureDiscoveryRequest(), true);
        }
    }

    function renderSidebarExternalLinksHtml(r, mediaType) {
        var tmdbPath = mediaType === 'tv' ? 'tv' : 'movie';
        var tmdbId = Number.parseInt(r.TmdbId, 10) || 0;
        var tmdbExtUrl = 'https://www.themoviedb.org/' + tmdbPath + '/' + tmdbId;
        var html = '<div class="jfh-discovery-flip-links">' +
            '<a class="jfh-discovery-flip-link" href="' + esc(tmdbExtUrl) + '" data-href="' + esc(tmdbExtUrl) + '" target="_blank" rel="noopener noreferrer">' +
            '<span class="material-icons" aria-hidden="true" style="font-size:0.95em;">open_in_new</span> TMDB</a>';
        if (_seerrBaseUrl) {
            var seerrExtUrl = _seerrBaseUrl + '/' + tmdbPath + '/' + tmdbId;
            html += '<a class="jfh-discovery-flip-link" href="' + esc(seerrExtUrl) + '" data-href="' + esc(seerrExtUrl) + '" target="_blank" rel="noopener noreferrer">' +
                '<span class="material-icons" aria-hidden="true" style="font-size:0.95em;">open_in_new</span> Seerr</a>';
        }
        // Use only canonical, validated API slugs; never guess one from a title.
        if (SERVICES.trakt.state.enabled && typeof r.TraktSlug === 'string' && /^[a-z0-9-]{1,100}$/.test(r.TraktSlug)) {
            var traktPath = mediaType === 'tv' ? 'shows' : 'movies';
            var traktExtUrl = 'https://trakt.tv/' + traktPath + '/' + r.TraktSlug;
            html += '<a class="jfh-discovery-flip-link" href="' + esc(traktExtUrl) + '" data-href="' + esc(traktExtUrl) + '" target="_blank" rel="noopener noreferrer">' +
                '<span class="material-icons" aria-hidden="true" style="font-size:0.95em;">open_in_new</span> Trakt</a>';
        }
        // Same for SIMKL: only a path of the known shape is ever linked.
        if (SERVICES.simkl.state.enabled && typeof r.SimklPath === 'string' && /^(movies|tv|anime)\/\d+(\/[a-z0-9-]*)?$/.test(r.SimklPath)) {
            var simklExtUrl = 'https://simkl.com/' + r.SimklPath;
            html += '<a class="jfh-discovery-flip-link" href="' + esc(simklExtUrl) + '" data-href="' + esc(simklExtUrl) + '" target="_blank" rel="noopener noreferrer">' +
                '<span class="material-icons" aria-hidden="true" style="font-size:0.95em;">open_in_new</span> SIMKL</a>';
        }
        return html + '</div>';
    }

    function renderSidebarPosterHtml(r, mediaType) {
        var posterUrl = 'https://image.tmdb.org/t/p/w500' + r.PosterPath;
        var front = r.PosterPath ? '<img src="' + esc(posterUrl) + '" alt="' + esc(r.Title || '') + '" loading="lazy" data-jfh-poster-state="loading">'
            : '<div class="jfh-discovery-no-poster" data-jfh-poster-state="missing"><span aria-hidden="true" style="opacity:0.3;font-size:2em;">\uD83C\uDFAC</span></div>';
        return '<div class="jfh-discovery-card-poster">' +
            '<button type="button" class="jfh-discovery-poster-toggle" data-jfh-action="poster" aria-label="' + esc(r.Title || t('recsUnknownTitle', 'Unknown')) + '" aria-expanded="false" aria-controls="jfh-details-' + esc(discoveryCardKey(r.TmdbId, mediaType)) + '"></button>' +
            '<div class="jfh-discovery-flip-inner">' +
            '<div class="jfh-discovery-flip-front">' + front + '</div>' +
            '<div class="jfh-discovery-flip-back" id="jfh-details-' + esc(discoveryCardKey(r.TmdbId, mediaType)) + '" aria-hidden="true" inert><h3 style="font-size:1em;overflow-wrap:anywhere;">' + esc(r.Title || '') + '</h3>' + renderSidebarExternalLinksHtml(r, mediaType) + '<div class="jfh-discovery-flip-back-text">' + esc(r.Overview || t('discoveryNoDescription', 'No description available.')) + '</div></div>' +
            '</div></div>';
    }

    function renderSidebarMetadataHtml(r, mediaType) {
        var year = r.Year ? '<span class="jfh-discovery-tag">' + esc(String(r.Year)) + '</span>' : '';
        var mediaLabel = mediaType === 'movie' ? t('movies', 'Movie') : t('tvShows', 'TV');
        var type = r.MediaType ? '<span class="jfh-discovery-tag">' + esc(mediaLabel) + '</span>' : '';
        var ratingNum = Number(r.TmdbRating);
        var rating = (Number.isFinite(ratingNum) && (r.HasRatingMetadata === true || (r.HasRatingMetadata == null && ratingNum > 0))) ? '<span class="jfh-discovery-tag">\u2B50 ' + ratingNum.toFixed(1) + '</span>' : '';
        var genres = (r.Genres && r.Genres.length > 0) ? r.Genres.slice(0, 2).map(function(g) { return '<span class="jfh-discovery-tag">' + esc(g) + '</span>'; }).join('') : '';
        var genresHtml = genres ? '<div class="jfh-discovery-card-genres">' + genres + '</div>' : '';
        return '<div class="jfh-discovery-card-meta">' + year + type + rating + '</div>' + genresHtml;
    }

    function renderSidebarScoreHtml(r) {
        if (r.IsPersonalized === false) {
            return '<div class="jfh-discovery-score-text">' + esc(t('discoveryColdStart', 'Not personalized')) + '</div>';
        }
        var scorePercent = Math.max(0, Math.min(100, Math.round((Number(r.Score) || 0) * 100)));
        var scoreClass = getDiscoveryScoreClass(scorePercent);
        // A service's ranking is independent of our local match percentage.
        var localScoreTag = SERVICE_TABS[_activeTab] ? ' <span class="jfh-discovery-local-score">' + esc(t('discoveryLocalScore', 'Local score')) + '</span>' : '';
        return '<div class="jfh-discovery-score ' + scoreClass + '"><div class="jfh-discovery-score-bar" style="width:' + scorePercent + '%"></div></div><div class="jfh-discovery-score-text">' + scorePercent + '% ' + t('recsMatch', 'match') + localScoreTag + '</div>';
    }

    function renderSidebarCardHtml(r) {
        var mediaType = (r.MediaType || '').trim().toLowerCase();
        var reasonText = formatReason(r.ReasonKey, r.Reason, r.RelatedInfo);
        // Slash breaks are inserted only after escaping the reason.
        var reason = reasonText ? '<div class="jfh-discovery-reason">' + insertSlashBreaks(esc(reasonText)) + '</div>' : '';
        return '<div class="jfh-discovery-card" data-tmdb="' + (Number.parseInt(r.TmdbId, 10) || 0) + '" data-type="' + esc(mediaType) + '">' + renderSidebarPosterHtml(r, mediaType) +
            '<div class="jfh-discovery-card-body">' +
            '<div class="jfh-discovery-card-title" title="' + esc(r.Title || '') + '">' + esc(r.Title || t('recsUnknownTitle', 'Unknown')) + '</div>' +
            renderSidebarMetadataHtml(r, mediaType) + renderSidebarScoreHtml(r) + reason +
            '<div class="jfh-discovery-btn-row">' + renderSidebarActionsHtml(r, mediaType) + '</div></div></div>';
    }

    function renderSidebarActionsHtml(r, mediaType) {
        var request;
        if (mediaType === 'movie' || mediaType === 'tv') {
            var text = r.AlreadyRequested ? '\u2713 ' + t('discoveryRequested', 'Requested') : t('discoveryRequest', 'Request');
            var cls = r.AlreadyRequested ? 'jfh-discovery-btn jfh-discovery-btn-done' : 'jfh-discovery-btn';
            request = '<button type="button" class="' + cls + '" data-jfh-action="request" data-tmdb="' + (Number.parseInt(r.TmdbId, 10) || 0) + '" data-type="' + esc(mediaType) + '"' + (r.AlreadyRequested ? ' disabled' : '') + '>' + esc(text) + '</button>';
        } else {
            request = '';
        }
        var dismiss = r.AlreadyRequested ? '' : '<button type="button" class="jfh-discovery-btn jfh-discovery-btn-dismiss" data-jfh-action="dismiss" data-tmdb="' + (Number.parseInt(r.TmdbId, 10) || 0) + '" data-type="' + esc(mediaType) + '" data-title="' + esc(r.Title || '') + '">' + esc(t('discoveryDismiss', 'Not interested')) + '</button>';
        return request + dismiss;
    }

    function bindSidebarCardHandlers(container) {
        var buttons = container.querySelectorAll('.jfh-discovery-btn:not([disabled]):not(.jfh-discovery-btn-dismiss)');
        for (const button of buttons) {
            if (button.dataset.jfhRequestBound) continue;
            button.dataset.jfhRequestBound = '1';
            button.addEventListener('click', handleRequest);
        }
        // Attach dismiss button handlers
        var dismissBtns = container.querySelectorAll('.jfh-discovery-btn-dismiss');
        for (const button of dismissBtns) {
            if (button.dataset.jfhDismissBound) continue;
            button.dataset.jfhDismissBound = '1';
            button.addEventListener('click', handleDismissClick);
        }
        bindSidebarPosterHandlers(container);
        // Attach external link handlers on the flip back side.
        // Opens URLs in a new tab. stopPropagation prevents the poster flip from triggering.
        var flipLinks = container.querySelectorAll('.jfh-discovery-flip-link[data-href]');
        for (const link of flipLinks) {
            if (link.dataset.jfhLinkBound) continue;
            link.dataset.jfhLinkBound = '1';
            link.addEventListener('click', function (e) {
                e.preventDefault();
                e.stopPropagation();
                var url = this.dataset.href;
                // Re-validate the scheme at the sink: even though data-href is HTML-escaped and
                // the source is filtered, never hand a non-http(s) URL to window.open().
                var safeUrl = safeHttpUrl(url);
                if (safeUrl) window.open(safeUrl, '_blank', 'noopener,noreferrer');
            });
        }
        bindSidebarImageHandlers(container);
    }

    function bindSidebarPosterHandlers(container) {
        var posters = container.querySelectorAll('.jfh-discovery-card-poster .jfh-discovery-flip-inner');
        for (const poster of posters) {
            if (poster.dataset.jfhFlipBound) continue;
            poster.dataset.jfhFlipBound = '1';
            poster.parentElement.addEventListener('click', function () {
                toggleSidebarDetails(this, !this.classList.contains('flipped'));
            });
            poster.parentElement.addEventListener('keydown', function (event) {
                if (event.key !== 'Escape' || !this.classList.contains('flipped')) return;
                event.preventDefault();
                event.stopPropagation();
                toggleSidebarDetails(this, false);
            });
        }
    }

    function bindSidebarImageHandlers(container) {
        for (var image of container.querySelectorAll('.jfh-discovery-flip-front img')) {
            if (image.dataset.jfhImageBound) continue;
            image.dataset.jfhImageBound = '1';
            image.addEventListener('load', function () {
                if (this.isConnected) this.dataset.jfhPosterState = 'loaded';
            });
            image.addEventListener('error', function () {
                if (!this.isConnected) return;
                var card = this.closest('.jfh-discovery-card');
                if (card) {
                    card._jfhFailedPosterUrl = this.getAttribute('src');
                    card._jfhFailedPosterAt = Date.now();
                }
                this.replaceWith(createFailedPosterPlaceholder(this.currentSrc || this.src));
            });
        }
    }

    function createFailedPosterPlaceholder(url) {
        var placeholder = document.createElement('div');
        placeholder.className = 'jfh-discovery-no-poster';
        placeholder.setAttribute('aria-hidden', 'true');
        placeholder.dataset.jfhPosterState = 'failed';
        placeholder.dataset.jfhPosterUrl = url;
        placeholder.textContent = '\uD83C\uDFAC';
        return placeholder;
    }

    function toggleSidebarDetails(poster, expanded) {
        if (!poster) return;
        var button = poster.querySelector('.jfh-discovery-poster-toggle');
        var back = poster.querySelector('.jfh-discovery-flip-back');
        if (!expanded && back?.contains(document.activeElement)) button?.focus({ preventScroll: true });
        poster.classList.toggle('flipped', expanded);
        poster.querySelector('.jfh-discovery-flip-front')?.setAttribute('aria-hidden', String(expanded));
        if (back) {
            back.toggleAttribute('inert', !expanded);
            back.setAttribute('aria-hidden', String(!expanded));
        }
        button?.setAttribute('aria-expanded', String(expanded));
    }

    var _permCache = {};
    var PERM_CACHE_TTL_MS = 300000; // 5 minutes

    function handleRequest(e) {
        var btn = e.currentTarget;
        if (_consumedDiscoveryItems.has(discoveryCardKey(btn.dataset.tmdb, btn.dataset.type))) {
            markDiscoveryRequestDone(btn);
            return;
        }
        if (btn.disabled) return;
        if (refreshExpiredActionCard(btn)) return;
        var tmdbId = Number.parseInt(btn.dataset.tmdb, 10);
        var mediaType = btn.dataset.type;
        if (!tmdbId || !mediaType) return;
        // Collapse the sibling "Not interested" button for the duration of the request so the busy
        // "Requesting…" label gets the full row width (matching the final "Requested" state) instead of
        // being squeezed into half the row where its text would clip.
        setDismissSiblingHidden(btn, true);
        fetchPermissionsAndRequest(tmdbId, mediaType, btn);
    }

    // Shows/hides the dismiss button that shares a button row with the given request button.
    function setDismissSiblingHidden(requestBtn, hidden) {
        var row = requestBtn.parentElement;
        if (!row) return;
        var dismiss = row.querySelector('.jfh-discovery-btn-dismiss');
        if (dismiss) dismiss.style.display = hidden ? 'none' : '';
    }

    function fetchPermissionsAndRequest(tmdbId, mediaType, btn) {
        var request = captureDiscoveryRequest();
        var container = btn.closest('.jfh-ui-surface');
        var view = container && captureDiscoveryView(container);
        btn._jfhPermissionRequest = request;
        // Clear any pending reset timer from a previous denial/error to prevent
        // stale callbacks from overwriting the new request's button state.
        if (btn._resetTimer) {
            clearTimeout(btn._resetTimer);
            btn._resetTimer = null;
        }
        btn.classList.remove('jfh-discovery-btn-failed');
        var serviceType = (mediaType === 'tv') ? 'sonarr' : 'radarr';
        var userId = currentDiscoveryUserId();
        var cacheKey = serviceType + ':' + mediaType + ':' + userId;
        var cached = _permCache[cacheKey];
        if (cached && (Date.now() - cached._ts) < PERM_CACHE_TTL_MS) {
            btn._jfhPermissionRequest = null;
            decideAndSubmit(tmdbId, mediaType, btn, cached);
            return;
        }
        btn.disabled = true;
        btn.textContent = t('discoveryRequesting', 'Requesting...');
        ApiClient.ajax({
            type: 'GET',
            url: ApiClient.getUrl(API_URL + '/RequestPermissions/' + serviceType + '?mediaType=' + mediaType),
            dataType: 'json'
        }).then(function (permResult) {
            if (!isSameDiscoverySession(request) || btn._jfhPermissionRequest !== request) return;
            var result = permResult || { CanRequest: false };
            // Only cache definitive responses - transient upstream failures (IsTransient)
            // should allow immediate retry on the next click instead of being sticky for 5 min.
            if (!result.IsTransient) {
                result._ts = Date.now();
                _permCache[cacheKey] = result;
            }
            finishDiscoveryPermissionRequest(btn, request);
            if (!isCurrentDiscoveryRequest(request) || !container || !isCurrentDiscoveryView(container, view) || !container.contains(btn)) return;
            setDismissSiblingHidden(btn, true);
            decideAndSubmit(tmdbId, mediaType, btn, result);
        }).catch(function () {
            if (!isSameDiscoverySession(request) || btn._jfhPermissionRequest !== request) return;
            // On network error, try submitting with defaults (server will validate).
            // Do NOT cache the fallback - a transient failure should allow retry on next click.
            finishDiscoveryPermissionRequest(btn, request);
            if (!isCurrentDiscoveryRequest(request) || !container || !isCurrentDiscoveryView(container, view) || !container.contains(btn)) return;
            setDismissSiblingHidden(btn, true);
            submitRequest(tmdbId, mediaType, null, null, null, btn);
        }).finally(runDiscoveryReload);
    }

    function finishDiscoveryPermissionRequest(button, request) {
        if (button._jfhPermissionRequest !== request) return;
        button._jfhPermissionRequest = null;
        if (_consumedDiscoveryItems.has(discoveryCardKey(button.dataset.tmdb, button.dataset.type))) {
            markDiscoveryRequestDone(button);
            return;
        }
        button.disabled = false;
        button.textContent = t('discoveryRequest', 'Request');
        setDismissSiblingHidden(button, false);
    }

    function decideAndSubmit(tmdbId, mediaType, btn, permResult) {
        if (!permResult.CanRequest) {
            btn.textContent = t('discoveryRequestFailed', 'Failed');
            btn.classList.add('jfh-discovery-btn-failed');
            showToast(permResult.DeniedReason || permResult.Message || t('discoveryNoPermission', 'You do not have permission to submit requests. Please contact your server administrator.'));
            btn._resetTimer = setTimeout(function () {
                btn._resetTimer = null;
                btn.textContent = t('discoveryRequest', 'Request');
                btn.classList.remove('jfh-discovery-btn-failed');
                btn.disabled = false;
                setDismissSiblingHidden(btn, false);
            }, 3000);
            return;
        }
        var profiles = permResult.Profiles || [];
        if (profiles.length === 0) {
            submitRequest(tmdbId, mediaType, null, null, null, btn);
        } else if (profiles.length === 1) {
            var p = profiles[0];
            submitRequest(tmdbId, mediaType, p.ServerId, p.ProfileId, p.RootFolder, btn);
        } else {
            showProfilePopup(tmdbId, mediaType, btn, profiles);
        }
    }

    function showProfilePopup(tmdbId, mediaType, btn, profiles) {
        var request = captureDiscoveryRequest();
        var existing = document.getElementById('jfhDiscoveryPopup');
        if (existing) {
            if (existing._onEsc) {
                document.removeEventListener('keydown', existing._onEsc);
            }
            window.JellyfinHelperUi.closeDialog(existing, false);
        }
        injectPopupStyles();

        var serverIds = {};
        for (const profile of profiles) { serverIds[profile.ServerId] = true; }
        var multiServer = Object.keys(serverIds).length > 1;

        var overlay = document.createElement('div');
        overlay.id = 'jfhDiscoveryPopup';
        overlay.className = 'jfh-discovery-popup-overlay';
        var popup = document.createElement('div');
        popup.className = 'jfh-discovery-popup';
        popup.setAttribute('role', 'dialog');
        popup.setAttribute('aria-modal', 'true');
        popup.setAttribute('aria-labelledby', 'jfhPopupTitle');

        var title = document.createElement('div');
        title.className = 'jfh-discovery-popup-title';
        title.id = 'jfhPopupTitle';
        title.textContent = t('discoverySelectQualityProfile', 'Select Quality Profile');
        popup.appendChild(title);

        var subtitle = document.createElement('div');
        subtitle.className = 'jfh-discovery-popup-subtitle';
        subtitle.textContent = t('discoverySelectQualityProfileDesc', 'Choose which quality profile to use for the download:');
        popup.appendChild(subtitle);

        var list = document.createElement('div');
        list.className = 'jfh-discovery-popup-list';
        for (const prof of profiles) {
            var item = document.createElement('button');
            item.className = 'jfh-discovery-popup-item' + (prof.IsDefault ? ' jfh-discovery-popup-item-default' : '');
            // Build the button label using safe DOM operations instead of innerHTML to prevent XSS if ProfileName/ServerName originates from a compromised Arr/Seerr instance.
            item.appendChild(document.createTextNode(prof.ProfileName));
            if (multiServer) {
                item.appendChild(document.createTextNode(' '));
                var serverSpan = document.createElement('span');
                serverSpan.style.opacity = '0.6';
                serverSpan.textContent = '(' + prof.ServerName + ')';
                item.appendChild(serverSpan);
            }
            if (prof.IsDefault) {
                item.appendChild(document.createTextNode(' '));
                var defaultSpan = document.createElement('span');
                defaultSpan.style.opacity = '0.5';
                defaultSpan.style.fontSize = '0.8em';
                defaultSpan.textContent = '\u2605 ' + t('discoveryProfileDefault', 'default');
                item.appendChild(defaultSpan);
            }
            item.addEventListener('click', (function (sid, pid, rf) {
                return function () {
                    if (!isCurrentDiscoveryPopup(overlay, request)) return;
                    closeDiscoveryPopup(btn, false);
                    submitRequest(tmdbId, mediaType, sid, pid, rf, btn);
                };
            })(prof.ServerId, prof.ProfileId, prof.RootFolder));
            list.appendChild(item);
        }
        finalizeDiscoveryPopup(overlay, popup, list, btn);
    }

    function injectPopupStyles() {
        if (document.getElementById('jfhelper-popup-styles')) return;
        var s = document.createElement('style');
        s.id = 'jfhelper-popup-styles';
        s.textContent =
            '.jfh-discovery-popup-overlay{position:fixed;top:0;left:0;width:100%;height:100%;background:rgba(0,0,0,.7);z-index:99999;display:flex;align-items:center;justify-content:center}' +
            '.jfh-discovery-popup{background:var(--color-surface-card);color:var(--color-text);box-sizing:border-box;border-radius:12px;padding:1.5em;max-width:400px;width:calc(100% - 2rem);max-height:80vh;max-height:80dvh;overflow-y:auto;overscroll-behavior:contain;box-shadow:0 8px 32px rgba(0,0,0,.5)}' +
            '.jfh-discovery-popup-title{font-size:1.1em;font-weight:600;margin-bottom:.3em;color:inherit}' +
            '.jfh-discovery-popup-subtitle{font-size:.85em;margin-bottom:1em;color:var(--color-text-muted)}' +
            '.jfh-discovery-popup-list{display:flex;flex-direction:column;gap:.5em}' +
            '.jfh-discovery-popup-item{display:flex;flex-wrap:wrap;align-items:center;gap:.6em;padding:.7em 1em;border:1px solid var(--color-border);border-radius:8px;background:transparent;cursor:pointer;color:inherit;font-size:.9em;transition:background .2s,border-color .2s;text-align:left;width:100%;overflow-wrap:anywhere}' +
            '@media(hover:hover) and (pointer:fine){.jfh-discovery-popup-item:hover{background:rgba(0,164,220,.15);border-color:var(--color-primary)}}' +
            '.jfh-discovery-popup-item-default{border-color:rgba(0,164,220,.4);background:rgba(0,164,220,.08)}' +
            '.jfh-discovery-popup-cancel{display:block;width:100%;margin-top:1em;padding:.6em;border:1px solid var(--color-border);border-radius:6px;background:transparent;color:inherit;cursor:pointer;font-size:.85em;text-align:center;transition:background .2s}' +
            '@media(hover:hover) and (pointer:fine){.jfh-discovery-popup-cancel:hover{background:rgba(0,164,220,.1)}}';
        document.head.appendChild(s);
    }

    // Closes the quality-profile picker. When cancelled (cancel button, Escape, or overlay click) the
    // sibling "Not interested" button is restored, since handleRequest hid it in anticipation of a request
    // that is no longer happening. On profile selection cancelled is false: submitRequest re-hides it, so
    // restoring here would only flicker.
    function closeDiscoveryPopup(triggerBtn, cancelled) {
        var el = document.getElementById('jfhDiscoveryPopup');
        if (el?._onEsc) {
            document.removeEventListener('keydown', el._onEsc);
        }
        if (el) window.JellyfinHelperUi.closeDialog(el);
        if (cancelled !== false && triggerBtn) setDismissSiblingHidden(triggerBtn, false);
        var focusTarget = triggerBtn?.disabled ? triggerBtn.closest('.jfh-discovery-card')?.querySelector('[data-jfh-action="poster"]') : triggerBtn;
        focusTarget?.focus();
        settleDeferredDiscoveryConsumption();
        for (var container of document.querySelectorAll('.jfh-ui-surface')) resumeDiscoveryProjection(container);
        resumeAcceptedDiscoveryRefills();
        resumeDiscoveryImpressions();
        runDiscoveryReload();
    }

    function isCurrentDiscoveryPopup(overlay, request) {
        // A queued dialog event must not act on a replacement session or another dialog.
        return overlay.isConnected && document.getElementById('jfhDiscoveryPopup') === overlay && isSameDiscoverySession(request);
    }

    function finalizeDiscoveryPopup(overlay, popup, list, btn) {
        var request = captureDiscoveryRequest();
        function closeCurrentPopup() {
            if (isCurrentDiscoveryPopup(overlay, request)) closeDiscoveryPopup(btn);
        }
        popup.appendChild(list);
        var cancelBtn = document.createElement('button');
        cancelBtn.className = 'jfh-discovery-popup-cancel';
        cancelBtn.textContent = t('discoveryCancel', 'Cancel');
        cancelBtn.addEventListener('click', closeCurrentPopup);
        popup.appendChild(cancelBtn);
        overlay.appendChild(popup);
        window.JellyfinHelperUi.openDialog(overlay, popup, btn, closeCurrentPopup);
        cancelBtn.focus();
        overlay.addEventListener('click', function (ev) { if (ev.target === overlay) closeCurrentPopup(); });
        function onEsc(ev) { if (ev.key === 'Escape') closeCurrentPopup(); }
        document.addEventListener('keydown', onEsc);
        overlay._onEsc = onEsc;
    }

    function submitRequest(tmdbId, mediaType, serverId, profileId, rootFolder, btn) {
        // A pending request can consume a replacement card while its profile picker is still open.
        if (_consumedDiscoveryItems.has(discoveryCardKey(tmdbId, mediaType))) {
            markDiscoveryRequestDone(btn);
            return;
        }
        var request = captureDiscoveryRequest();
        var card = btn.closest('.jfh-discovery-card');
        var deliveryContainer = card?.closest('.jfh-ui-surface');
        var deliveryView = deliveryContainer && captureDiscoveryView(deliveryContainer);
        btn.disabled = true;
        btn.textContent = t('discoveryRequesting', 'Requesting...');
        var payload = { TmdbId: tmdbId, MediaType: mediaType };
        var deliveryId = btn.closest('.jfh-discovery-card')?._jfhDeliveryId;
        if (deliveryId) payload.DeliveryId = deliveryId;
        if (serverId != null) payload.ServerId = serverId;
        if (profileId != null) payload.ProfileId = profileId;
        if (rootFolder) payload.RootFolder = rootFolder;
        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl(API_URL + '/Request'),
            data: JSON.stringify(payload),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (result) {
            if (!isSameDiscoverySession(request) || _discoveryDisabled) return;
            if (!result?.Success && _consumedDiscoveryItems.has(discoveryCardKey(tmdbId, mediaType))) {
                markDiscoveryRequestDone(btn);
                return;
            }
            if (result?.Success) {
                if (result.AlreadyRequested === true) showToast(t('discoveryAlreadyRequested', 'Title has already been requested'));
                consumeDiscoveryItem(tmdbId, mediaType);
                markDiscoveryRequestDone(btn);
                updateVisibleRequestedCards(tmdbId, mediaType, card);
                rememberDiscoveryRemovalRefill(card, deliveryView, request);
                reconcileConsumedDiscoveryCards(tmdbId, mediaType, card, deliveryView);
                resumeAcceptedDiscoveryRefills();
                // After 5 seconds: fade out and remove the card (consumed from pool)
                if (card?.isConnected && deliveryContainer && isCurrentDiscoveryView(deliveryContainer, deliveryView)
                    && !deferProtectedDiscoveryConsumption(card, deliveryView, true)) {
                    card._jfhConsuming = true;
                    card._jfhConsumeView = deliveryView;
                    var scopeEl = card.closest('.jfh-discovery-container');
                    card._jfhConsumeTimer = setTimeout(function () {
                        card._jfhConsumeTimer = null;
                        if (!card.isConnected || !isSameDiscoverySession(request) || _discoveryDisabled
                            || !isCurrentDiscoveryView(deliveryContainer, deliveryView)) return;
                        if (deferProtectedDiscoveryConsumption(card, deliveryView, true)) return;
                        window.JellyfinHelperUi.removeCard(card, function () {
                            if (!isSameDiscoverySession(request) || _discoveryDisabled) return;
                            if (isCurrentDiscoveryView(deliveryContainer, deliveryView)) {
                                refreshDiscoveryDelivery(deliveryContainer, captureDiscoveryRequest(), true);
                            } else checkEmptyDiscoveryState(scopeEl);
                        });
                    }, 5000);
                }
            } else {
                btn.textContent = t('discoveryRequestFailed', 'Failed');
                btn.classList.add('jfh-discovery-btn-failed');
                showToast(getUserFriendlyErrorMessage(result?.Message));
                scheduleDiscoveryRequestReset(btn, request);
            }
        }).catch(function (err) {
            if (!isSameDiscoverySession(request) || _discoveryDisabled) return;
            if (_consumedDiscoveryItems.has(discoveryCardKey(tmdbId, mediaType))) {
                markDiscoveryRequestDone(btn);
                return;
            }
            if (recoverActionDelivery(btn, err, request, deliveryId)) return;
            btn.textContent = t('discoveryRequestFailed', 'Failed');
            btn.classList.add('jfh-discovery-btn-failed');
            var serverMessage = extractErrorMessage(err);
            showToast(getUserFriendlyErrorMessage(serverMessage));
            scheduleDiscoveryRequestReset(btn, request);
        });
    }

    function scheduleDiscoveryRequestReset(btn, request) {
        if (btn._resetTimer) clearTimeout(btn._resetTimer);
        btn._resetTimer = setTimeout(function () {
            btn._resetTimer = null;
            if (!btn.isConnected || !isSameDiscoverySession(request) || _discoveryDisabled) return;
            if (_consumedDiscoveryItems.has(discoveryCardKey(btn.dataset.tmdb, btn.dataset.type))) {
                markDiscoveryRequestDone(btn);
                return;
            }
            btn.textContent = t('discoveryRequest', 'Request');
            btn.classList.remove('jfh-discovery-btn-failed');
            btn.disabled = false;
            setDismissSiblingHidden(btn, false);
        }, 3000);
    }

    function markDiscoveryRequestDone(btn) {
        if (!btn) return;
        if (btn._resetTimer) clearTimeout(btn._resetTimer);
        btn._resetTimer = null;
        btn.classList.remove('jfh-discovery-btn-failed');
        btn.disabled = true;
        btn.textContent = '\u2713 ' + t('discoveryRequested', 'Requested');
        btn.classList.add('jfh-discovery-btn-done');
        var row = btn.closest('.jfh-discovery-btn-row');
        var dismissBtn = row ? row.querySelector('.jfh-discovery-btn-dismiss') : null;
        if (dismissBtn) dismissBtn.style.display = 'none';
    }

    // Update the same typed title in the current view, never the detached origin's removal timer.
    function updateVisibleRequestedCards(tmdbId, mediaType, origin) {
        var key = discoveryCardKey(tmdbId, mediaType);
        document.querySelectorAll('.jfh-discovery-card').forEach(function (card) {
            if (card !== origin && discoveryCardKey(card.dataset.tmdb, card.dataset.type) === key) {
                markDiscoveryRequestDone(card.querySelector('[data-jfh-action="request"]'));
            }
        });
    }

    /** * Checks if all discovery cards have been removed (requested/dismissed) and shows * the empty-state message so the user doesn't see a blank page. */
    function checkEmptyDiscoveryState(scopeContainer) {
        var grid = scopeContainer ? scopeContainer.querySelector('.jfh-discovery-grid') : null;
        if (!grid) return;
        if (grid.querySelectorAll('.jfh-discovery-card').length === 0) {
            var host = grid.closest('.jfh-discovery-container');
            if (host) {
                var ownedFocus = host.contains(document.activeElement);
                var owner = grid.closest('.jfh-ui-surface');
                var deferred = owner?._jfhRefreshDeferred === true;
                var messageText = discoveryEmptyMessage(owner || host, deferred);
                host.innerHTML = '<div class="jfh-discovery-msg' + (deferred ? ' jfh-discovery-refresh-deferred' : '') + '" role="status"><p>' + esc(messageText) + '</p></div>';
                if (ownedFocus) {
                    var message = host.querySelector('.jfh-discovery-msg');
                    message.tabIndex = -1;
                    message.focus({ preventScroll: true });
                }
            }
        }
    }


    /**
     * Handles the dismiss button click. Shows a confirmation popup before dismissing.
     */
    function handleDismissClick(e) {
        var btn = e.currentTarget;
        if (_consumedDiscoveryItems.has(discoveryCardKey(btn.dataset.tmdb, btn.dataset.type))) return;
        if (btn.disabled) return;
        if (refreshExpiredActionCard(btn)) return;
        var tmdbId = Number.parseInt(btn.dataset.tmdb, 10);
        var mediaType = btn.dataset.type;
        var title = btn.dataset.title || '';
        if (!tmdbId || !mediaType) return;
        showDismissConfirmation(tmdbId, mediaType, title, btn);
    }

    /**
     * Shows a confirmation popup before dismissing a discovery item.
     * Reuses the same popup overlay pattern as the profile selector.
     */
    function showDismissConfirmation(tmdbId, mediaType, title, btn) {
        var request = captureDiscoveryRequest();
        var existing = document.getElementById('jfhDiscoveryPopup');
        if (existing) {
            if (existing._onEsc) document.removeEventListener('keydown', existing._onEsc);
            window.JellyfinHelperUi.closeDialog(existing, false);
        }
        injectPopupStyles();

        var overlay = document.createElement('div');
        overlay.id = 'jfhDiscoveryPopup';
        overlay.className = 'jfh-discovery-popup-overlay';
        var popup = document.createElement('div');
        popup.className = 'jfh-discovery-popup';
        popup.setAttribute('role', 'dialog');
        popup.setAttribute('aria-modal', 'true');
        popup.setAttribute('aria-labelledby', 'jfhPopupTitle');

        var titleEl = document.createElement('div');
        titleEl.className = 'jfh-discovery-popup-title';
        titleEl.id = 'jfhPopupTitle';
        titleEl.textContent = t('discoveryDismissConfirmTitle', 'Dismiss suggestion?');
        popup.appendChild(titleEl);

        var subtitle = document.createElement('div');
        subtitle.className = 'jfh-discovery-popup-subtitle';
        subtitle.textContent = title
            ? t('discoveryDismissConfirmText', 'This will hide "{0}" from future suggestions. It won\'t be shown again.').replace('{0}', function () { return title; })
            : t('discoveryDismissConfirmGeneric', 'This item will be hidden from future suggestions.');
        popup.appendChild(subtitle);

        var list = document.createElement('div');
        list.className = 'jfh-discovery-popup-list';

        var confirmBtn = document.createElement('button');
        confirmBtn.className = 'jfh-discovery-popup-item';
        confirmBtn.style.justifyContent = 'center';
        confirmBtn.style.borderColor = 'rgba(231,76,60,0.4)';
        confirmBtn.style.color = '#e74c3c';
        confirmBtn.textContent = t('discoveryDismissConfirm', 'Yes, dismiss');
        confirmBtn.addEventListener('click', function () {
            if (!isCurrentDiscoveryPopup(overlay, request)) return;
            closeDiscoveryPopup(btn);
            executeDismiss(tmdbId, mediaType, btn);
        });
        list.appendChild(confirmBtn);
        finalizeDiscoveryPopup(overlay, popup, list, btn);
    }

    /**
     * Submits the dismiss API call and removes the card from the grid on success.
     */
    function executeDismiss(tmdbId, mediaType, btn) {
        if (_consumedDiscoveryItems.has(discoveryCardKey(tmdbId, mediaType))) return;
        var request = captureDiscoveryRequest();
        var card = btn.closest('.jfh-discovery-card');
        var deliveryContainer = card?.closest('.jfh-ui-surface');
        var deliveryView = deliveryContainer && captureDiscoveryView(deliveryContainer);
        var payload = { TmdbId: tmdbId, MediaType: mediaType };
        var deliveryId = btn.closest('.jfh-discovery-card')?._jfhDeliveryId;
        if (deliveryId) payload.DeliveryId = deliveryId;
        btn.disabled = true;
        btn.textContent = '...';
        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl(API_URL + '/Dismiss'),
            data: JSON.stringify(payload),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function () {
            if (!isSameDiscoverySession(request) || _discoveryDisabled) return;
            consumeDiscoveryItem(tmdbId, mediaType);
            rememberDiscoveryRemovalRefill(card, deliveryView, request);
            reconcileConsumedDiscoveryCards(tmdbId, mediaType, card, deliveryView, true);
            resumeAcceptedDiscoveryRefills();
            // Remove the card with a fade-out animation
            if (card?.isConnected && deliveryContainer && isCurrentDiscoveryView(deliveryContainer, deliveryView)
                && !deferProtectedDiscoveryConsumption(card, deliveryView, true)) {
                card._jfhConsuming = true;
                card._jfhConsumeView = deliveryView;
                var scopeEl = card.closest('.jfh-discovery-container');
                window.JellyfinHelperUi.removeCard(card, function () {
                    if (!isSameDiscoverySession(request) || _discoveryDisabled) return;
                    if (isCurrentDiscoveryView(deliveryContainer, deliveryView)) {
                        refreshDiscoveryDelivery(deliveryContainer, captureDiscoveryRequest(), true);
                    } else checkEmptyDiscoveryState(scopeEl);
                });
            }
        }).catch(function (error) {
            if (!isSameDiscoverySession(request) || _discoveryDisabled) return;
            if (recoverActionDelivery(btn, error, request, deliveryId)) return;
            btn.disabled = false;
            btn.textContent = t('discoveryDismiss', 'Not interested');
            showToast(t('discoveryDismissError', 'Could not dismiss this item. Please try again.'));
        });
    }

    function refreshExpiredActionCard(button) {
        var card = button.closest('.jfh-discovery-card');
        if (!deliveryExpired(card)) return false;
        var container = card.closest('.jfh-ui-surface');
        if (container) refreshDiscoveryDelivery(container, captureDiscoveryRequest());
        return true;
    }

    // An acknowledged card can lose its delivery before its timestamp expires (another tab may evict it).
    // Refresh evidence after that specific rejection, but never automatically repeat a media request or dismissal.
    function recoverActionDelivery(button, error, request, deliveryId) {
        if (error?.status !== 400 || extractErrorMessage(error) !== 'No matching recent discovery delivery for this action.'
            || !isSameDiscoverySession(request) || _discoveryDisabled || !deliveryId) return false;
        rememberInvalidDiscoveryDelivery(deliveryId);
        var card = button.closest('.jfh-discovery-card');
        var container = card?.closest('.jfh-ui-surface');
        if (!container?.isConnected || !card.isConnected || card._jfhDeliveryId !== deliveryId) return true;
        card._jfhInvalidDeliveryId = deliveryId;
        button.disabled = false;
        button.classList.remove('jfh-discovery-btn-failed');
        var requesting = button.dataset.jfhAction === 'request';
        button.textContent = requesting ? t('discoveryRequest', 'Request') : t('discoveryDismiss', 'Not interested');
        if (requesting) setDismissSiblingHidden(button, false);
        // An unrelated successful action may have advanced the generation while this rejected request was away.
        refreshDiscoveryDelivery(container, captureDiscoveryRequest());
        return true;
    }

    // Adds a zero-width space (U+200B) after each slash so the browser may break a slashed compound like
    // "actors/directors" after the slash instead of treating it as one unbreakable token. Input is already
    // HTML-escaped; U+200B is not an HTML metacharacter, so appending it introduces no injection risk.
    var ZERO_WIDTH_SPACE = String.fromCodePoint(0x200B);
    function insertSlashBreaks(escapedText) {
        return escapedText.replaceAll('/', '/' + ZERO_WIDTH_SPACE);
    }

    // Reason keys whose localized text embeds a {0} anchor (person name, genre). Fallbacks match en.json.
    var REASON_TEMPLATES = {
        reasonPersonNamed: 'Featuring {0}',
        reasonGenre: 'Because you enjoy {0}',
        reasonFranchiseNamed: 'More from the {0} collection',
        reasonStudioNamed: 'From {0}'
    };
    // Reason keys that render as a plain localized phrase with no anchor. Fallbacks match en.json so a
    // discovery card still shows a reason when the /Translations fetch failed and _strings is empty.
    var REASON_PHRASES = {
        reasonTrending: 'Trending - new and highly rated',
        reasonPopular: 'Popular and highly rated',
        reasonHighlyRated: 'Highly rated',
        reasonPopularAmongViewers: 'Popular with other viewers',
        reasonFranchise: 'From a franchise you follow',
        reasonCollectionContinuation: 'Because you like this collection',
        reasonDefault: 'Recommended for you'
    };

    // Translate reason key to localized human-readable text.
    // Backend DetermineReason produces: reasonPersonNamed, reasonGenre, reasonTrending, reasonPopular
    function formatReason(reasonKey, reason, relatedInfo) {
        if (!reasonKey && !reason) return '';
        var key = reasonKey || '';
        if (relatedInfo && REASON_TEMPLATES[key]) {
            return t(key, REASON_TEMPLATES[key]).replace('{0}', function () { return relatedInfo; });
        }
        if (REASON_PHRASES[key]) {
            return t(key, REASON_PHRASES[key]);
        }
        // Any other known i18n key: substitute the anchor when present.
        if (key && _strings?.[key]) {
            var val = _strings[key];
            return relatedInfo ? val.replace('{0}', function () { return relatedInfo; }) : val;
        }
        return formatRawReasonFallback(reason);
    }

    // Fallback for a reason that arrived as raw "reasonKey: anchor" text instead of a resolved key.
    // Re-dispatches through formatReason so it localizes; a bare "reason*" token with no anchor is hidden.
    function formatRawReasonFallback(reason) {
        if (reason && reason.startsWith('reason')) {
            var parts = reason.split(': ');
            if (parts.length === 2) {
                return formatReason(parts[0], null, parts[1]);
            }
            return '';
        }
        return reason || '';
    }

    function esc(str) {
        if (!str) return '';
        // Coerce before escaping: a caller may pass a number (e.g. a year or rating), and replaceAll
        // only exists on strings - without this a non-string value throws instead of being escaped.
        return String(str).replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;').replaceAll("'", '&#39;');
    }

    function getDiscoveryNavigationContainer() {
        var lists = document.querySelectorAll('.MuiDrawer-paper ul.MuiList-root');
        for (var list of lists) {
            if (list.querySelector('a[href="#/home"], a[href="#/"], a[href^="#/home?"]')) return list;
        }
        return document.querySelector('.mainDrawer-scrollContainer');
    }

    function removeDiscoveryNavigation() {
        document.querySelectorAll('.' + NAV_ITEM_CLASS).forEach(function (item) { item.remove(); });
        document.querySelectorAll('.' + SECTION_CLASS).forEach(function (section) {
            if (!section.querySelector('a, button')) section.remove();
        });
    }

    function injectNavigation() {
        if (_hostSessionChanges > 0 || _discoveryDisabled || isLoginPage() || !currentDiscoveryUserId()) return;
        var sidebar = getDiscoveryNavigationContainer();
        if (!sidebar || sidebar.querySelector('.' + NAV_ITEM_CLASS)) return;
        removeDiscoveryNavigation();
        var modern = sidebar.matches('ul.MuiList-root');
        var section = sidebar.querySelector('.' + SECTION_CLASS);
        if (!section) {
            section = document.createElement(modern ? 'li' : 'div');
            section.className = SECTION_CLASS;
            section.innerHTML = modern
                ? '<div class="MuiListSubheader-root jfh-discovery-sidebar-heading">Jellyfin Helper</div>'
                : '<h3 class="sidebarHeader jfh-discovery-sidebar-heading">Jellyfin Helper</h3>';
            var mediaSection = sidebar.querySelector('.libraryMenuOptions');
            if (mediaSection) {
                mediaSection.before(section);
            } else {
                sidebar.appendChild(section);
            }
        }
        var navItem = document.createElement('a');
        if (!modern) navItem.setAttribute('is', 'emby-linkbutton');
        navItem.className = (modern ? 'MuiListItemButton-root jfh-discovery-modern-link ' : 'navMenuOption lnkMediaFolder emby-button ') + NAV_ITEM_CLASS;
        navItem.href = '#';
        var label = t('discoveryNavigationTitle', 'Discover');
        navItem.title = label;
        navItem.setAttribute('aria-label', label);
        navItem.innerHTML =
            '<span class="material-icons ' + (modern ? 'jfh-discovery-navigation-icon' : 'navMenuOptionIcon') + '" aria-hidden="true">explore</span>' +
            '<span class="' + (modern ? 'jfh-discovery-navigation-text' : 'sectionName navMenuOptionText') + '">' + esc(label) + '</span>';
        navItem.addEventListener('click', function (e) {
            e.preventDefault();
            var request = captureDiscoveryRequest();
            if (focusDiscoveryTab()) {
                return;
            }
            // The tab strip only exists on the Home page, so go there first and
            // let the registry apply the pending focus once it has mounted.
            if (typeof Emby !== 'undefined' && Emby.Page && Emby.Page.show) {
                Emby.Page.show('/home');
                setTimeout(function () {
                    if (!isSameDiscoverySession(request)) return;
                    // Off Home the registry keeps the pending focus and applies it once
                    // the tab strip mounts, so a slow navigation must not raise an error.
                    if (isOnHomePage() && !focusDiscoveryTab()) {
                        notifyTabUnavailable();
                    }
                }, 800);
                return;
            }
            notifyTabUnavailable();
        });
        section.appendChild(navItem);
    }

    // The script is injected into the single index.html Jellyfin serves for every
    // SPA route, so it also loads on admin/dashboard pages where no Discovery tab
    // can appear. Probing /Discovery/My there is wasted traffic and, when the
    // feature is disabled, a 403 the browser logs as a console error. Gate the
    // bootstrap on the home context.
    //
    // Availability does not depend on results because a scheduled task can populate an empty panel later.
    var _bootstrapped = false;
    var _discoveryDisabled = false;
    var _probeInFlight = false;
    // The user the gates above were last decided for. An in-tab account switch must not inherit
    // the previous user's terminal 403 or in-flight probe, so a change resets the bootstrap gate.
    var _probedUserId = null;
    var _sessionApiClient = null;
    var _sessionServer = '';
    var _sessionToken = '';
    var _bootstrapSequence = 0;
    var _bootstrapRequest = null;
    var _lifecycleState = null;
    var _hostSessionChanges = 0;

    function initDiscoveryUiFull() {
        // Render immediately; the Seerr-links config loads in parallel (fired in
        // bootstrapDiscovery) and re-renders once if it arrives late with a URL.
        injectStyles();
        registerDiscoveryTab();
        injectNavigation();
        probeServices(null, false);
    }

    function handleDiscoveryProbe(data, startedUserId, request) {
        if (startedUserId !== currentDiscoveryUserId() || isLoginPage()
            || (request && (!isCurrentDiscoveryRequest(request)
                || (request.source && !isCurrentDiscoverySourceRequest(request))))) {
            return;
        }
        _bootstrapped = true;
        // Seed the own-grid cache with the probe payload: it is what the first mount
        // would fetch moments later, so the initial render is a cache hit.
        setCachedDiscoveryResult(data || { Recommendations: [] });
        initDiscoveryUiFull();
    }

    function probeDiscoveryAvailability(startedUserId, request) {
        request = request || captureDiscoveryRequest();
        if (!isCurrentDiscoveryRequest(request)) return;
        request = fetchOwnDiscovery(captureDiscoveryVisit());
        _bootstrapRequest = request;
        request.promise
            .then(function (data) {
                handleDiscoveryProbe(data, startedUserId, request);
            })
            .catch(function (err) {
                // Ignore a stale response once the account has switched - a prior user's 403 must
                // not disable Discovery for whoever is signed in now.
                if (startedUserId !== currentDiscoveryUserId() || !isCurrentDiscoverySourceRequest(request)) {
                    return;
                }
                // 403 means the admin disabled the feature: terminal, do not re-probe. Any other
                // error (network/transient) leaves the gate open for a later retry.
                if (err?.status === 403) {
                    disableDiscoveryUi();
                }
            })
            .finally(function () {
                // Only the current generation owns the gate; a stale finally must not clear a gate
                // a newer bootstrap set.
                if (_bootstrapRequest === request) {
                    _probeInFlight = false;
                    _bootstrapRequest = null;
                }
            });
    }

    function teardownDiscoveryEntryPoints() {
        _bootstrapSequence++;
        _bootstrapRequest = null;
        invalidateDiscoveryResult();
        for (var service of Object.values(SERVICES)) {
            resetServiceState(service);
            service.state.enabled = null;
        }
        selectDiscoverySource(TAB_OWN);
        _backgroundRefreshInFlight = null;
        _seerrBaseUrl = '';
        _strings = null;
        _permCache = {};
        _consumedDiscoveryItems.clear();
        _acceptedDiscoveryRefills.clear();
        _reportedImpressions = new WeakMap();
        _pendingImpressions = new WeakMap();
        _invalidDiscoveryDeliveries.clear();
        document.querySelectorAll('.jfh-ui-surface').forEach(function (container) {
            stopDiscoveryImpressions(container);
        });
        closeDiscoveryPopup(null, false);
        document.querySelectorAll('.jfh-discovery-toast').forEach(function (toast) { window.JellyfinHelperUi.closeToast(toast, true); });
        if (window.JellyfinHelperTabs && typeof window.JellyfinHelperTabs.unregister === 'function') {
            try {
                window.JellyfinHelperTabs.unregister(TAB_ID);
            } catch (_) {
                // The shell can replace its controls during navigation, so the remaining cleanup must still run.
            }
        }
        for (var id of ['jfh-tab-btn-discovery', 'jfh-tab-link-discovery', 'jfh-tab-panel-discovery']) {
            document.querySelectorAll('[id="' + id + '"]').forEach(function (element) { element.remove(); });
        }
        removeDiscoveryNavigation();
        _tabRegistered = false;
        _tabPanel = null;
        _bootstrapped = false;
        _discoveryDisabled = false;
        _probeInFlight = false;
        _probedUserId = null;
        _sessionApiClient = null;
        _sessionServer = '';
        _sessionToken = '';
    }

    function disableDiscoveryUi() {
        teardownDiscoveryEntryPoints();
        var session = captureDiscoveryRequest();
        _probedUserId = session.userId;
        _sessionApiClient = session.client;
        _sessionServer = session.server;
        _sessionToken = session.token;
        _discoveryDisabled = true;
    }

    function bootstrapDiscovery() {
        if (_hostSessionChanges > 0) return;
        var session = captureDiscoveryRequest();
        if (isLoginPage() || !session.userId) {
            if (_probedUserId || _tabRegistered) teardownDiscoveryEntryPoints();
            if (isLoginPage() || !isOnHomePage() || _probeInFlight) return;
            _probeInFlight = true;
            var sequence = _bootstrapSequence;
            waitForApi(function () {
                if (sequence !== _bootstrapSequence) return;
                _probeInFlight = false;
                bootstrapDiscovery();
            }, function () {
                if (sequence === _bootstrapSequence) _probeInFlight = false;
            });
            return;
        }
        if (session.userId !== _probedUserId || session.client !== _sessionApiClient || session.server !== _sessionServer || session.token !== _sessionToken) {
            // A new session must never inherit rendered cards or pending work from the previous session.
            teardownDiscoveryEntryPoints();
            _probedUserId = session.userId;
            _sessionApiClient = session.client;
            _sessionServer = session.server;
            _sessionToken = session.token;
        }
        if (_bootstrapped || _discoveryDisabled || _probeInFlight || !isOnHomePage()) return;
        _probeInFlight = true;
        var request = captureDiscoveryRequest();
        _bootstrapRequest = request;
        var seerrBefore = _seerrBaseUrl;
        loadExternalLinksConfig().finally(function () {
            if (isCurrentDiscoveryRequest(request) && seerrBefore !== _seerrBaseUrl
                && _tabPanel && document.contains(_tabPanel)) {
                renderDiscovery(_tabPanel, false);
            }
        });
        loadStrings(function () {
            if (isCurrentDiscoveryRequest(request)) probeDiscoveryAvailability(request.userId, request);
        }, request).finally(function () {
            if (_bootstrapRequest === request && !isCurrentDiscoveryRequest(request)) {
                _probeInFlight = false;
                _bootstrapRequest = null;
            }
        });
    }

    function syncDiscoveryLifecycle() {
        if (_hostSessionChanges > 0) return;
        var session = captureDiscoveryRequest();
        var hash = window.location.hash;
        var routeChanged = _lifecycleState?.hash !== hash;
        var unfinishedRefills = [];
        if (routeChanged) {
            cancelDeferredDiscoveryRechecks();
            _discoveryViewGeneration++;
            document.querySelectorAll('.jfh-ui-surface').forEach(function (container) {
                var refill = container._jfhPendingRefill || container._jfhActiveRefill;
                if (refill) unfinishedRefills.push({ container: container, ...refill });
                unfinishedRefills.push(...(container._jfhSuspendedRefills || []));
                container._jfhSuspendedRefills = null;
                for (var card of container.querySelectorAll('.jfh-discovery-card')) {
                    if (card._jfhRemovalRefill) unfinishedRefills.push({ container: container, card: card, ...card._jfhRemovalRefill });
                }
                stopDiscoveryImpressions(container);
                container._jfhDeliveryRefreshInFlight = null;
                container._jfhActiveRefill = null;
                container._jfhPendingRefill = null;
            });
        }
        if ((!session.userId || isLoginPage())
            && document.querySelector('#jfh-tab-btn-discovery, #jfh-tab-link-discovery, #jfh-tab-panel-discovery, .jfhelper-nav-discovery')) {
            // Cached headers can restore old controls after logout, so signed out pages must also sweep orphaned elements.
            teardownDiscoveryEntryPoints();
        }
        if (_lifecycleState?.hash !== hash || _lifecycleState.userId !== session.userId
            || _lifecycleState.client !== session.client || _lifecycleState.server !== session.server || _lifecycleState.token !== session.token) {
            _lifecycleState = { hash: hash, userId: session.userId, client: session.client, server: session.server, token: session.token };
            bootstrapDiscovery();
            window.JellyfinHelperTabs?.refresh?.();
        }
        if (routeChanged) {
            resumeDiscoveryViewLoad();
            resumeDiscoveryRefills(unfinishedRefills);
            resumeDiscoveryImpressions();
        }
        resumeAcceptedDiscoveryRefills();
        // The drawer can mount or change its links without changing the session or route.
        if (_bootstrapped) injectNavigation();
        for (var state of Object.values(_deferredDiscoveryRechecks)) {
            if (!isCurrentDiscoveryRequest(state.request) || !state.container?.isConnected
                || !isCurrentDiscoveryView(state.container, state.view)
                || (state.timer && !canRecheckDeferredDiscovery(state.container, state.view, state.request))) cancelDeferredDiscoveryRecheck(state);
        }
        for (var container of document.querySelectorAll('.jfh-ui-surface')) {
            resumeDiscoveryProjection(container);
            if (container._jfhDeferredDiscoveryEmpty) scheduleDeferredDiscoveryRecheck(container);
        }
        runDiscoveryReload();
        updateSimklChecks();
    }

    function beforeHostSessionChange() {
        _hostSessionChanges++;
        teardownDiscoveryEntryPoints();
        _lifecycleState = null;
    }

    function resumeDiscoveryViewLoad() {
        if (_discoveryDisabled || !isOnHomePage() || !_tabPanel?.isConnected) return;
        if (_tabPanel.classList.contains('tabContent') && !_tabPanel.classList.contains('is-active')) return;
        if (_tabPanel.querySelector('.jfh-discovery-spinner')) renderDiscovery(_tabPanel, false);
    }

    function suspendDiscoveryRefill(refill) {
        var pending = refill.container._jfhSuspendedRefills;
        if (!pending) {
            pending = [];
            refill.container._jfhSuspendedRefills = pending;
        }
        if (!pending.some(function (item) { return item.card === refill.card; })) pending.push(refill);
    }

    function resumeDiscoveryRefills(refills) {
        if (_discoveryDisabled) return;
        var owners = new Set();
        for (var refill of refills) {
            var view = captureDiscoveryView(refill.container);
            if (!isSameDiscoverySession(refill.request) || !isCurrentDiscoveryView(refill.container, view)
                || view.source !== refill.view.source || view.visit !== refill.view.visit) continue;
            if (!isOnHomePage()) {
                suspendDiscoveryRefill(refill);
                continue;
            }
            if (refill.card) {
                refill.card._jfhRemovalRefill = { request: captureDiscoveryRequest(), view: view };
                settleStaleDiscoveryConsumption(refill.container);
                if (refill.card.isConnected) continue;
                refill.card._jfhRemovalRefill = null;
            }
            owners.add(refill.container);
        }
        for (var owner of owners) refreshDiscoveryDelivery(owner, captureDiscoveryRequest(), true);
    }

    function afterHostSessionChange() {
        if (_hostSessionChanges > 0) _hostSessionChanges--;
        syncDiscoveryLifecycle();
    }

    function initDiscoveryLifecycle() {
        var pending = false;
        var disposed = false;
        var observer = new MutationObserver(function (records) {
            if (pending || records.every(function (record) {
                return record.target.closest?.('.jfh-discovery-grid, .jfh-discovery-popup-overlay, .jfh-toast-stack');
            })) return;
            pending = true;
            requestAnimationFrame(function () {
                pending = false;
                if (!disposed) syncDiscoveryLifecycle();
            });
        });
        observer.observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['class', 'hidden', 'href'] });
        document.addEventListener('jfh:session-changing', beforeHostSessionChange);
        document.addEventListener('jfh:session-changed', afterHostSessionChange);
        document.addEventListener('jfh:navigation', syncDiscoveryLifecycle);
        window.addEventListener('hashchange', syncDiscoveryLifecycle);
        window.addEventListener('popstate', syncDiscoveryLifecycle);
        window.addEventListener('pageshow', syncDiscoveryLifecycle);
        document.addEventListener('viewshow', syncDiscoveryLifecycle, true);
        document.addEventListener('visibilitychange', handleDiscoveryVisibilityChange);
        syncDiscoveryLifecycle();
        return function () {
            disposed = true;
            observer.disconnect();
            document.removeEventListener('jfh:session-changing', beforeHostSessionChange);
            document.removeEventListener('jfh:session-changed', afterHostSessionChange);
            document.removeEventListener('jfh:navigation', syncDiscoveryLifecycle);
            window.removeEventListener('hashchange', syncDiscoveryLifecycle);
            window.removeEventListener('popstate', syncDiscoveryLifecycle);
            window.removeEventListener('pageshow', syncDiscoveryLifecycle);
            document.removeEventListener('viewshow', syncDiscoveryLifecycle, true);
            document.removeEventListener('visibilitychange', handleDiscoveryVisibilityChange);
            teardownDiscoveryEntryPoints();
        };
    }

    initDiscoveryLifecycle();
})();
