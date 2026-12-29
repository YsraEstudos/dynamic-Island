// Dynamic Island Guard — background service worker (MV3), 100% orientado a eventos.
// Quando você NÃO está no X/Twitter, nenhum timer roda e o service worker dorme (0% CPU).
// Quando a aba ativa em foco entra no X/Twitter, inicia um timer de 1s, sincroniza com o
// Dynamic Island (https://127.0.0.1:47655, quando aberto) e fecha a aba ao zerar o saldo.
(function () {
    'use strict';

    var BRIDGE_URL = 'https://127.0.0.1:47655';
    var X_HOSTS = ['x.com', 'twitter.com'];
    var STORAGE_KEY = 'di_mental_twitter_cache_v1';

    var state = {
        secondsRemaining: 0,
        pendingConsumeSeconds: 0,
        pendingSessionId: null,
        hasKnownBalance: false,
        twitterBannedUntilUtc: null,
        twitterSession: null,
        seenSentForSessionId: null,
        lastActiveXMs: 0,
        lastBridgeOkMs: 0,
        lastBridgeAttemptMs: 0,
        timerId: null,
        ticking: false,
        loaded: false
    };

    function isXUrl(urlString) {
        if (!urlString) return false;
        try {
            var host = new URL(urlString).hostname.toLowerCase().replace(/\.$/, '');
            return X_HOSTS.some(function (d) { return host === d || host.endsWith('.' + d); });
        } catch (e) {
            return false;
        }
    }

    function parseTimeMs(iso) {
        if (!iso) return 0;
        var t = Date.parse(iso);
        return isNaN(t) ? 0 : t;
    }

    function isBannedNow() {
        var until = parseTimeMs(state.twitterBannedUntilUtc);
        return until > 0 && Date.now() < until;
    }

    function isSessionActiveNow() {
        return Boolean(state.twitterSession && state.twitterSession.active);
    }

    function inGracePeriodNow() {
        if (!state.twitterSession || !state.twitterSession.graceEndsAtUtc) return false;
        var graceEnd = parseTimeMs(state.twitterSession.graceEndsAtUtc);
        return graceEnd > 0 && Date.now() < graceEnd;
    }

    function currentSessionId() {
        return state.twitterSession && state.twitterSession.sessionId ? state.twitterSession.sessionId : null;
    }

    function loadCache() {
        if (state.loaded) return Promise.resolve();
        state.loaded = true;
        if (!chrome.storage || !chrome.storage.local) return Promise.resolve();
        return new Promise(function (resolve) {
            chrome.storage.local.get([STORAGE_KEY], function (items) {
                var saved = items && items[STORAGE_KEY];
                if (saved) {
                    if (typeof saved.secondsRemaining === 'number') {
                        state.secondsRemaining = Math.floor(saved.secondsRemaining);
                    }
                    state.pendingConsumeSeconds = Math.max(0, Math.floor(saved.pendingConsumeSeconds || 0));
                    state.pendingSessionId = saved.pendingSessionId || null;
                    state.hasKnownBalance = Boolean(saved.hasKnownBalance);
                    state.twitterBannedUntilUtc = saved.twitterBannedUntilUtc || null;
                    state.twitterSession = saved.twitterSession || null;
                }
                resolve();
            });
        });
    }

    function saveCache() {
        if (!chrome.storage || !chrome.storage.local) return;
        var payload = {};
        payload[STORAGE_KEY] = {
            secondsRemaining: state.secondsRemaining,
            pendingConsumeSeconds: state.pendingConsumeSeconds,
            pendingSessionId: state.pendingSessionId,
            hasKnownBalance: state.hasKnownBalance,
            twitterBannedUntilUtc: state.twitterBannedUntilUtc,
            twitterSession: state.twitterSession,
            updatedAt: Date.now()
        };
        chrome.storage.local.set(payload);
    }

    function applyBridgeState(data) {
        if (!data || typeof data.secondsRemaining !== 'number') return false;
        var nextSession = data.twitterSession || null;
        var nextSessionId = nextSession && nextSession.sessionId ? nextSession.sessionId : null;

        if (state.pendingSessionId !== nextSessionId) {
            state.pendingConsumeSeconds = 0;
            state.pendingSessionId = nextSessionId;
        }

        state.secondsRemaining = Math.floor(data.secondsRemaining);
        state.hasKnownBalance = true;
        if (data.twitterBannedUntilUtc !== undefined) {
            state.twitterBannedUntilUtc = data.twitterBannedUntilUtc || null;
        }
        if (data.twitterSession !== undefined) {
            state.twitterSession = nextSession;
        }
        state.lastBridgeOkMs = Date.now();
        saveCache();
        return true;
    }

    function fetchBridge(path, options, timeoutMs) {
        var controller = new AbortController();
        var timer = setTimeout(function () { controller.abort(); }, timeoutMs || 1200);
        return fetch(BRIDGE_URL + path, Object.assign({ signal: controller.signal }, options || {}))
            .then(function (res) {
                if (!res.ok) return null;
                return res.json();
            })
            .catch(function () { return null; })
            .finally(function () { clearTimeout(timer); });
    }

    function refreshFromBridge() {
        return fetchBridge('/api/mental/state', { method: 'GET' }, 1200).then(function (data) {
            return applyBridgeState(data);
        });
    }

    function sendSeenIfNeeded() {
        var sid = currentSessionId();
        if (!sid || !isSessionActiveNow()) return Promise.resolve();
        if (state.twitterSession && state.twitterSession.twitterSeen) return Promise.resolve();
        if (state.seenSentForSessionId === sid) return Promise.resolve();
        state.seenSentForSessionId = sid;

        return fetchBridge('/api/mental/session/seen', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ sessionId: sid })
        }, 1200).then(function (data) {
            if (data) applyBridgeState(data);
            else state.seenSentForSessionId = null;
        });
    }

    function pauseSessionOnBridge(reason, sessionId) {
        if (!sessionId) return Promise.resolve();
        return fetchBridge('/api/mental/session/pause', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ reason: reason, sessionId: sessionId })
        }, 1200).then(function (data) {
            if (data) applyBridgeState(data);
        });
    }

    function getLocalBlockReason() {
        if (isBannedNow()) return 'banned';
        if (state.hasKnownBalance && state.secondsRemaining <= 0) return 'no-balance';
        if (!isSessionActiveNow()) return 'session-inactive';
        return null;
    }

    function consumeSeconds(seconds) {
        var safe = Math.max(0, Math.floor(seconds));
        if (safe <= 0) return Promise.resolve();
        var sid = currentSessionId();
        if (!isSessionActiveNow() || !sid || isBannedNow() || inGracePeriodNow()) {
            return Promise.resolve();
        }

        if (state.pendingSessionId !== sid) {
            state.pendingConsumeSeconds = 0;
            state.pendingSessionId = sid;
        }
        if (state.hasKnownBalance) {
            state.secondsRemaining = Math.max(0, state.secondsRemaining - safe);
        }
        state.pendingConsumeSeconds += safe;
        saveCache();

        // Only poke the bridge if it responded recently or we haven't tried in the last 10s
        // (avoids hammering closed ports when the on-demand HTTPS server is sleeping).
        var now = Date.now();
        var bridgeProbablyDown = state.lastBridgeOkMs === 0 || (now - state.lastBridgeOkMs) > 10000;
        if (bridgeProbablyDown && (now - (state.lastBridgeAttemptMs || 0)) < 10000) {
            return Promise.resolve();
        }
        state.lastBridgeAttemptMs = now;

        var toSend = state.pendingConsumeSeconds;
        return fetchBridge('/api/mental/wallet', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'consume', seconds: toSend, source: 'extension', sessionId: sid })
        }, 1200).then(function (data) {
            if (data && typeof data.secondsRemaining === 'number') {
                if (state.pendingSessionId === sid) {
                    state.pendingConsumeSeconds = Math.max(0, state.pendingConsumeSeconds - toSend);
                }
                applyBridgeState(data);
            }
        });
    }

    function closeTabSafe(tabId) {
        if (!tabId) return;
        try {
            chrome.tabs.remove(tabId, function () { void chrome.runtime.lastError; });
        } catch (e) { }
    }

    function closeAllXTabs() {
        try {
            chrome.tabs.query({}, function (tabs) {
                (tabs || []).forEach(function (tab) {
                    if (tab && tab.id && isXUrl(tab.url || '')) closeTabSafe(tab.id);
                });
            });
        } catch (e) { }
    }

    function getActiveXTab() {
        return new Promise(function (resolve) {
            try {
                chrome.tabs.query({ active: true, lastFocusedWindow: true }, function (tabs) {
                    var tab = tabs && tabs[0];
                    resolve(tab && tab.id && isXUrl(tab.url || '') ? tab : null);
                });
            } catch (e) {
                resolve(null);
            }
        });
    }

    function stopTracking() {
        if (state.timerId !== null) {
            clearInterval(state.timerId);
            state.timerId = null;
        }
        state.lastActiveXMs = 0;
    }

    function startTracking() {
        if (state.timerId !== null) return;
        state.lastActiveXMs = Date.now();
        state.timerId = setInterval(tick, 1000);
    }

    function syncTrackingState() {
        return loadCache().then(getActiveXTab).then(function (tab) {
            if (!tab) {
                stopTracking();
                return;
            }
            if (isBannedNow()) {
                stopTracking();
                closeTabSafe(tab.id);
                return;
            }
            var bridgeFresh = state.lastBridgeOkMs > 0 && (Date.now() - state.lastBridgeOkMs) <= 5000;
            if (bridgeFresh && (state.secondsRemaining <= 0 || !isSessionActiveNow())) {
                stopTracking();
                closeTabSafe(tab.id);
                return;
            }
            if (isSessionActiveNow()) sendSeenIfNeeded();
            startTracking();
        });
    }

    function tick() {
        if (state.ticking) return;
        state.ticking = true;

        getActiveXTab().then(function (tab) {
            if (!tab) {
                stopTracking();
                return null;
            }
            if (isBannedNow()) {
                stopTracking();
                closeAllXTabs();
                return null;
            }
            var now = Date.now();
            var elapsedSec = Math.floor((now - state.lastActiveXMs) / 1000);
            if (elapsedSec <= 0) return null;
            state.lastActiveXMs += elapsedSec * 1000;

            if (!isSessionActiveNow() || inGracePeriodNow()) {
                return null;
            }

            return consumeSeconds(elapsedSec).then(function () {
                var bridgeFresh = state.lastBridgeOkMs > 0 && (Date.now() - state.lastBridgeOkMs) <= 5000;
                if (isBannedNow() || (bridgeFresh && (state.secondsRemaining <= 0 || !isSessionActiveNow()))) {
                    stopTracking();
                    closeAllXTabs();
                }
            });
        }).finally(function () {
            state.ticking = false;
        });
    }

    // Event-driven wake-ups only — zero background polling when away from X/Twitter.
    if (chrome.tabs && chrome.tabs.onActivated) {
        chrome.tabs.onActivated.addListener(function () { syncTrackingState(); });
    }
    if (chrome.tabs && chrome.tabs.onUpdated) {
        chrome.tabs.onUpdated.addListener(function (_tabId, changeInfo, tab) {
            if (changeInfo.url || changeInfo.status === 'complete') {
                if (tab && tab.active) syncTrackingState();
            }
        });
    }
    if (chrome.tabs && chrome.tabs.onRemoved) {
        chrome.tabs.onRemoved.addListener(function () {
            loadCache().then(function () {
                if (!state.twitterSession || !state.twitterSession.active || !state.twitterSession.twitterSeen) return;
                var sid = currentSessionId();
                chrome.tabs.query({ url: ['*://*.x.com/*', '*://*.twitter.com/*'] }, function (tabs) {
                    if (chrome.runtime.lastError) return;
                    if (!tabs || tabs.length === 0) {
                        pauseSessionOnBridge('tab_closed', sid);
                        stopTracking();
                    }
                });
            });
        });
    }
    if (chrome.windows && chrome.windows.onFocusChanged) {
        chrome.windows.onFocusChanged.addListener(function (windowId) {
            if (windowId === chrome.windows.WINDOW_ID_NONE) stopTracking();
            else syncTrackingState();
        });
    }

    chrome.runtime.onMessage.addListener(function (msg, sender, sendResponse) {
        if (!msg || typeof msg !== 'object') return false;

        if (msg.type === 'check-x-access') {
            loadCache().then(function () {
                var localReason = getLocalBlockReason();
                var cacheStale = (Date.now() - state.lastBridgeOkMs) > 3000 &&
                    (Date.now() - (state.lastBridgeAttemptMs || 0)) > 3000;
                // Always refresh from bridge immediately if local cache would deny access
                // (prevents blocking a user who just clicked "Usar" in Rotina Blindada).
                var shouldCheckBridge = localReason !== null || cacheStale;
                if (shouldCheckBridge) {
                    state.lastBridgeAttemptMs = Date.now();
                    return refreshFromBridge();
                }
                return true;
            }).then(function () {
                var bridgeFresh = state.lastBridgeOkMs > 0 && (Date.now() - state.lastBridgeOkMs) <= 5000;
                if (isBannedNow()) {
                    if (sender && sender.tab && sender.tab.id) closeTabSafe(sender.tab.id);
                    stopTracking();
                    sendResponse({
                        allowed: false,
                        reason: 'banned',
                        twitterBannedUntilUtc: state.twitterBannedUntilUtc,
                        secondsRemaining: state.secondsRemaining
                    });
                    return;
                }

                if (bridgeFresh && state.hasKnownBalance && state.secondsRemaining <= 0) {
                    if (sender && sender.tab && sender.tab.id) closeTabSafe(sender.tab.id);
                    stopTracking();
                    sendResponse({ allowed: false, reason: 'no-balance', secondsRemaining: 0 });
                    return;
                }

                if (bridgeFresh && !isSessionActiveNow()) {
                    if (sender && sender.tab && sender.tab.id) closeTabSafe(sender.tab.id);
                    stopTracking();
                    sendResponse({
                        allowed: false,
                        reason: 'session-inactive',
                        secondsRemaining: state.secondsRemaining
                    });
                    return;
                }

                if (isSessionActiveNow()) sendSeenIfNeeded();
                startTracking();
                sendResponse({
                    allowed: true,
                    secondsRemaining: state.secondsRemaining,
                    hasKnownBalance: state.hasKnownBalance,
                    twitterSession: state.twitterSession
                });
            });
            return true;
        }

        if (msg.type === 'rotina-dom-state') {
            loadCache().then(function () {
                var htmlSeconds = Math.max(0, Math.floor(Number(msg.secondsRemaining) || 0));
                var delta = state.pendingConsumeSeconds;

                if (Date.now() - state.lastBridgeOkMs > 3000) {
                    if (delta > 0) {
                        state.pendingConsumeSeconds = 0;
                        state.secondsRemaining = Math.max(0, htmlSeconds - delta);
                    } else {
                        state.secondsRemaining = htmlSeconds;
                    }
                    state.hasKnownBalance = true;
                    saveCache();
                    sendResponse({ consumeDelta: delta, secondsRemaining: state.secondsRemaining });
                } else {
                    sendResponse({ consumeDelta: 0, secondsRemaining: state.secondsRemaining });
                }
            });
            return true;
        }

        return false;
    });

    syncTrackingState();
})();
