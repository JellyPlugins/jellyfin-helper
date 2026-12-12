'use strict';
var MAX_ACTIVITY_ROWS = 15;

var _profileReqId = 0;
var _activityReqId = 0;
var _recsListReqId = 0;
var _recsResults = null;
var _recsTimestamp = null;
var _seerrServicesCache = null;
var _discoveryPagesComplete = false;
var _adminDiscoveryViewGeneration = 0;
var _adminDiscoveryRoots = new WeakSet();

function initRecommendationsTab() {
    // If browser-cache already has results (e.g. from a previous tab visit), render directly without triggering another API call.
    var ttlMs = 5 * 60 * 1000; // 5 minutes
    if (_recsResults !== null && _recsTimestamp && (Date.now() - _recsTimestamp) < ttlMs) {
        var container = document.getElementById('recsContent');
        if (container) { renderRecommendations(container, _recsResults); }
        return;
    }
    loadRecommendations();
}

function loadRecommendations() {
    var container = document.getElementById('recsContent');
    if (!container) return;
    _ensembleDiagCache.clear();
    ++_ensembleDiagReqId;
    container.innerHTML = '<div class="loading-overlay" style="padding:2em;"><div class="spinner"></div><p>' + T('loadingRecommendations', 'Loading recommendations…') + '</p></div>';
    var reqId = ++_recsListReqId;
    apiGet('JellyfinHelper/Recommendations', function (data) {
        if (reqId !== _recsListReqId) return;
        _recsTimestamp = Date.now();
        renderRecommendations(container, data);
    }, function (err) {
        if (reqId !== _recsListReqId) return;
        container.innerHTML = '<div class="error-msg">' + mi('error') + ' ' + T('recsError', 'Failed to load recommendations. Make sure the recommendation task has run at least once.') + '</div>';
        console.error('Jellyfin Helper: Error loading recommendations', err);
    });
}

function renderRecommendations(container, results) {
    // Cache results (including empty) so tab re-visits don't re-trigger API calls.
    // Timestamp tracks when the cache was populated for TTL-based invalidation.
    _recsResults = results || [];
    if (!results || results.length === 0) {
        container.innerHTML = '<div class="recs-empty"><div class="recs-empty-icon">' + mi('smart_toy') + '</div><p>' + T('recsEmpty', 'No recommendations available yet. Run the "Helper Cleanup" scheduled task first.') + '</p></div>';
        return;
    }
    var html = '';
    var totalRecs = 0, totalUsers = results.length;
    for (var result of results) { totalRecs += result.Recommendations ? result.Recommendations.length : 0; }
    html += '<div class="recs-info-line"><span class="icon-label-inline">' + mi('group') + totalUsers + ' ' + escHtml(T('recsUsers', 'Users')) + '</span><span class="recs-info-sep">\u2022</span><span class="icon-label-inline">' + mi('track_changes') + totalRecs + ' ' + escHtml(T('recsTotal', 'Recommendations')) + '</span></div>';
    html += '<div class="recs-user-selector"><label for="recsUserSelect">' + escHtml(T('recsSelectUser', 'Select User')) + ': </label><select id="recsUserSelect" class="recs-select">';
    for (var u = 0; u < results.length; u++) {
        html += '<option value="' + u + '">' + escHtml(results[u].UserName) + ' (' + (results[u].Recommendations ? results[u].Recommendations.length : 0) + ' ' + escHtml(T('recsItems', 'items')) + ')</option>';
    }
    html += '</select></div>';

    // Collapsible Recommendations section
    html += '<div class="recs-collapsible"><button class="recs-collapsible-toggle" id="recsGridToggle" aria-expanded="false" aria-controls="recsGridBody"><span class="recs-collapsible-arrow">\u25B6</span> ' + mi('track_changes') + ' ' + escHtml(T('recsSubtabRecommendations', 'Recommendations')) + ' <span>(<span id="recsGridCount">0</span> ' + escHtml(T('recsItems', 'items')) + ')</span></button>';
    html += '<div class="recs-collapsible-body" id="recsGridBody" hidden inert aria-hidden="true">';
    html += '<div id="recsUserGrid"></div>';
    html += '</div></div>';

    // Collapsible Watch Activity section
    html += '<div class="recs-collapsible"><button class="recs-collapsible-toggle" id="recsActivityToggle" aria-expanded="false" aria-controls="recsActivityBody"><span class="recs-collapsible-arrow">\u25B6</span> ' + mi('bar_chart') + ' ' + escHtml(T('recsActivityToggle', 'Watch Activity')) + '</button>';
    html += '<div class="recs-collapsible-body" id="recsActivityBody" hidden inert aria-hidden="true">';
    html += '<div id="recsUserProfile"><div class="loading-overlay" style="padding:0.5em;"><div class="spinner"></div></div></div>';
    html += '<div id="recsUserActivity"><div class="loading-overlay" style="padding:0.5em;"><div class="spinner"></div></div></div>';
    html += '</div></div>';
    html += '<div id="discoverySection"></div>';

    // Read-only current model state for the selected user, not a claim about the cached recommendation batch.
    html += '<div id="recsEnsembleFootnote" class="recs-diag-footnote"></div>';
    container.innerHTML = html;
    var recsSelect = document.getElementById('recsUserSelect');
    if (recsSelect) {
        recsSelect.addEventListener('change', function () {
            var idx = Number.parseInt(recsSelect.value, 10);
            // Persist selected user in browser storage so it survives page refresh
            try { var uid = results[idx]?.UserId; if (uid) localStorage.setItem('jh_recsSelectedUser', uid); } catch { /* localStorage unavailable */ }
            onUserChanged(idx);
        });
    }

    // Toggle for Recommendations collapsible
    var gridToggleBtn = document.getElementById('recsGridToggle');
    if (gridToggleBtn) { gridToggleBtn.addEventListener('click', function () { toggleCollapsible('recsGridBody', 'recsGridToggle'); }); }

    // Toggle for Watch Activity collapsible
    var toggleBtn = document.getElementById('recsActivityToggle');
    if (toggleBtn) { toggleBtn.addEventListener('click', function () { toggleCollapsible('recsActivityBody', 'recsActivityToggle'); }); }

    var discoveryContainer = document.getElementById('discoverySection');
    if (discoveryContainer) { renderDiscoverySection(discoveryContainer); }

    // Restore previously selected user from browser storage (fallback: first user)
    var initialIdx = getSavedRecommendationUserIndex(results);
    if (recsSelect && initialIdx > 0) { recsSelect.value = '' + initialIdx; }
    onUserChanged(initialIdx);
}

function getSavedRecommendationUserIndex(results) {
    try {
        var savedUserId = (localStorage.getItem('jh_recsSelectedUser') || '').toLowerCase();
        if (savedUserId) {
            for (var s = 0; s < results.length; s++) {
                if ((results[s].UserId || '').toLowerCase() === savedUserId) { return s; }
            }
        }
    } catch { /* localStorage unavailable - use default */ }
    return 0;
}

function onUserChanged(index) {
    renderUserRecommendations(index);
    // Keep collapsible states as-is on user change - content updates in place
    loadUserWatchProfile(index);
    loadUserActivity(index);
    loadDiscoveryForUser(index);
    // The model footnote now describes the SELECTED user's model (per-user), so refresh it on user change.
    var selected = _recsResults ? _recsResults[index] : null;
    loadEnsembleDiagnostics(selected ? selected.UserId : null);
}

function toggleCollapsible(bodyId, toggleId) {
    var body = document.getElementById(bodyId);
    var toggle = document.getElementById(toggleId);
    var arrow = document.querySelector('#' + toggleId + ' .recs-collapsible-arrow');
    if (!body) return;
    var expanded = !body.classList.contains('open');
    window.JellyfinHelperUi.setExpanded(body, expanded, toggle, {
        update: function () { body.classList.toggle('open', expanded); }
    });
    if (arrow) arrow.textContent = expanded ? '\u25BC' : '\u25B6';
}

// Short-lived, bounded per-user cache. Reloading recommendations explicitly invalidates it.
var _ensembleDiagCache = new Map();
var ENSEMBLE_DIAG_TTL_MS = 30000;
var ENSEMBLE_DIAG_CACHE_LIMIT = 128;
// Monotonic token so a slow response for a previously selected user cannot overwrite the footnote after the
// admin has already switched to another user, matching the profile/activity/discovery loaders in this file.
var _ensembleDiagReqId = 0;
function loadEnsembleDiagnostics(userId) {
    var host = document.getElementById('recsEnsembleFootnote');
    var key = userId || '';
    var url = 'JellyfinHelper/Recommendations/Diagnostics/Ensemble';
    if (userId) { url += '?userId=' + encodeURIComponent(userId); }

    var reqId = ++_ensembleDiagReqId;

    var cached = _ensembleDiagCache.get(key);
    if (cached && Date.now() - cached.timestamp < ENSEMBLE_DIAG_TTL_MS) {
        if (host) renderEnsembleDiagnostics(host, cached.data);
        return;
    }
    _ensembleDiagCache.delete(key);
    // Never leave the previous user's mixture visible while a different selection is pending.
    if (host) { host.innerHTML = ''; host.setAttribute('aria-busy', 'true'); }

    apiGet(url, function (data) {
        // A late response must not poison the cache, including an older response for the SAME user.
        if (reqId !== _ensembleDiagReqId) return;
        _ensembleDiagCache.set(key, { data: data, timestamp: Date.now() });
        if (_ensembleDiagCache.size > ENSEMBLE_DIAG_CACHE_LIMIT) _ensembleDiagCache.delete(_ensembleDiagCache.keys().next().value);
        // Resolve the host again here: a tab re-render may have replaced the element while the request was in flight.
        var h = document.getElementById('recsEnsembleFootnote');
        if (h) { h.removeAttribute('aria-busy'); renderEnsembleDiagnostics(h, data); }
    }, function () {
        if (reqId !== _ensembleDiagReqId) return;
        // A footnote stays silent on failure rather than showing an error banner.
        var h = document.getElementById('recsEnsembleFootnote');
        if (h) { h.removeAttribute('aria-busy'); h.innerHTML = ''; }
    });
}

// Clamp a blend factor to [0,1] and render it as a whole-number percentage. Hoisted to module scope so it is
// defined once rather than rebuilt on every footnote render.
function ensembleShareText(x) {
    return Math.round(Math.max(0, Math.min(1, x)) * 100) + '%';
}

// Render one strategy share as "<name> <bold value>" so the percentage carries the typographic weight while
// the strategy name stays quiet.
function ensembleShareHtml(nameKey, nameFallback, valueHtml) {
    return escHtml(T(nameKey, nameFallback)) + ' <strong class="recs-ensemble-val">' + valueHtml + '</strong>';
}

function ensembleBlendFactor(data, effectiveKey, storedKey, enabled) {
    if (!enabled) return 0;
    var factor = data[effectiveKey];
    if (!Number.isFinite(factor)) factor = data[storedKey];
    if (!Number.isFinite(factor)) return 0;
    return Math.max(0, Math.min(1, factor));
}

function ensemblePreciseShareText(units) {
    var text = (units / 100).toFixed(2);
    if (text.endsWith('.00')) text = text.slice(0, -3);
    else if (text.endsWith('0')) text = text.slice(0, -1);
    return text + '%';
}

function ensembleCompositionHtml(data) {
    var alpha = ensembleBlendFactor(data, 'EffectiveAlpha', 'Alpha', !data.QualityGateFrozen);
    var beta = ensembleBlendFactor(data, 'EffectiveNeuralBeta', 'NeuralBeta', data.NeuralEnabled);
    var neuralShare = alpha * beta;
    // Largest-remainder rounding at 0.01% precision keeps the displayed composition at 100%.
    var rawUnits = [1 - alpha, alpha * (1 - beta), neuralShare].map(function (share) { return share * 10000; });
    var units = rawUnits.map(Math.floor);
    var order = [0, 1, 2].sort(function (a, b) { return (rawUnits[b] - units[b]) - (rawUnits[a] - units[a]) || a - b; });
    var remainder = 10000 - units.reduce(function (sum, value) { return sum + value; }, 0);
    for (var i = 0; i < remainder; i++) units[order[i % 3]]++;
    var values = units.map(ensemblePreciseShareText);
    // An arbitrarily small but positive Neural coefficient is participating, not "off".
    var neuralValue = escHtml(T('recsEnsembleOff', 'off'));
    if (neuralShare > 0) neuralValue = units[2] ? values[2] : '&lt;0.01%';
    return [
        ensembleShareHtml('recsEnsembleHeuristic', 'Heuristic', values[0]),
        ensembleShareHtml('recsEnsembleMl', 'Machine Learning', values[1]),
        ensembleShareHtml('recsEnsembleNeural', 'Neural Engine', neuralValue)
    ].join(' <span class="recs-ensemble-sep">\u00B7</span> ');
}

function ensembleModelLabel(data, modelScope) {
    if (data.IsPerUser || data.UserName) {
        // A scoped user name does not imply personal fitting or current-derivation validation.
        // Keep the coordinate source and evidence status explicit in the following labels.
        var who = data.UserName ? String(data.UserName) : T('recsEnsembleThisUser', 'this user');
        var userLabel = T('recsEnsembleStrategyPerUser', 'Recommendation strategy for {0}:').replace('{0}', function () { return who; });
        return escHtml(userLabel.replace(/[:：]\s*$/, '') + ' — ' + modelScope + ':');
    }
    return escHtml(modelScope + ':');
}

function ensembleStatusSummary(data) {
    // Second line: the plain-language maturity status, not the raw sigmoid internals. The trend arrives as
    // its backend enum name (Improving/Stable/Degrading/InsufficientData); translate it rather than showing
    // the raw English token.
    var trendKeys = {
        Improving: ['recsEnsembleTrendImproving', 'Improving'],
        Stable: ['recsEnsembleTrendStable', 'Stable'],
        Degrading: ['recsEnsembleTrendDegrading', 'Degrading'],
        InsufficientData: ['recsEnsembleTrendInsufficient', 'Warming up']
    };
    var trendRaw = String(data.Trend || '');
    var trendPair = trendKeys[trendRaw];
    var trendText = trendPair ? escHtml(T(trendPair[0], trendPair[1])) : escHtml(trendRaw);
    var status = data.QualityGateFrozen
        ? escHtml(T('recsEnsembleStatusFrozen', 'frozen'))
        : trendText;
    if (!data.QualityGateFrozen) {
        var levels = {
            Provisional: ['recsEnsembleStatusProvisional', 'Provisional — ranking not yet verified'],
            Verified: ['recsEnsembleStatusVerified', 'Independently verified'],
            ChoiceRanking: ['recsEnsembleStatusChoiceRanking', 'Independently verified choice ranking'],
            GlobalPrior: ['recsEnsembleStatusPrior', 'Starting mixture from global priors']
        };
        var level = levels[data.ValidationLevel];
        if (level) status = escHtml(T(level[0], level[1]));
        if (data.FeatureDerivationStatus !== 'Current' && (data.EffectiveAlpha > 0 || data.Alpha > 0)) {
            status = escHtml(T('recsEnsembleStatusOlderDerivation', 'Older feature-derivation prior — current ranking not verified'));
        }
    }
    return escHtml(T('recsEnsembleTrainedOn', 'Trained on {0} examples').replace('{0}', String(data.TrainingExampleCount)))
        + ' <span class="recs-ensemble-sep">\u00B7</span> '
        + escHtml(T('recsEnsembleStatus', 'Status')) + ' <span class="recs-ensemble-trend">' + status + '</span>';
}

function ensembleCalibrationSummaryHtml(data) {
    var fields = [
        ['ProvisionalIncumbentCalibrationLoss', 'recsCalibrationPrevious', 'Previous model'],
        ['ProvisionalAttemptedCalibrationLoss', 'recsCalibrationJoint', 'New parameters and mixture'],
        ['ProvisionalFrozenMixtureCalibrationLoss', 'recsCalibrationFixed', 'New parameters, previous mixture'],
        ['ProvisionalCalibrationLoss', 'recsCalibrationSelected', 'Selected model']
    ];
    var values = [];
    for (var field of fields) {
        var loss = data[field[0]];
        if (Number.isFinite(loss) && loss >= 0) {
            values.push(escHtml(T(field[1], field[2])) + ': ' + escHtml(loss.toPrecision(6)));
        }
    }
    if (!values.length) return '';
    var html = '<div class="recs-ensemble-line recs-ensemble-calibration">'
        + escHtml(T('recsCalibrationHeading', 'Calibration MSE — lower is better; not independent ranking evidence'))
        + ': ' + values.join(' · ') + '</div>';
    if (typeof data.AdmissionReason === 'string' && data.AdmissionReason) {
        html += '<div class="recs-ensemble-line">' + escHtml(T('recsCalibrationDecision', 'Training decision'))
            + ': ' + escHtml(data.AdmissionReason.slice(0, 128)) + '</div>';
    }
    return html;
}

function renderEnsembleDiagnostics(host, data) {
    host.removeAttribute('aria-busy');
    if (!data || data.Available === false) {
        host.innerHTML = '';
        return;
    }
    var modelScope = data.IsPerUser ? T('recsEnsembleModelPersonal', 'Personal model') : T('recsEnsembleModelGlobal', 'Global model');
    if (!data.IsPerUser && data.ValidationLevel === 'GlobalPrior') modelScope = T('recsEnsembleModelPrior', 'Global priors, personal mixture');
    var label = ensembleModelLabel(data, modelScope);
    var composition = ensembleCompositionHtml(data);
    var summary = ensembleStatusSummary(data);
    var details = T('recsEnsembleStoredTarget', 'Stored ML target') + ': ' + ensembleShareText(Number.isFinite(data.Alpha) ? data.Alpha : 0)
        + ' · Δα: ' + (Number.isFinite(data.AlphaOffset) ? (data.AlphaOffset * 100).toFixed(2) : '0') + '%';
    details += ' · ' + modelScope;
    if (data.NeuralModelVersion === 6 && data.NeuralInputFeatureCount === 41) {
        details += ' · ' + T('recsEnsembleNeuralSchema', 'Neural model v{0}: {1} features').replace('{0}', '6').replace('{1}', '41');
        var names = Array.isArray(data.NeuralFeatures) ? data.NeuralFeatures.filter(function (name) { return typeof name === 'string'; }).slice(0, 41) : [];
        if (names.length === 41) details += ' · ' + names.join(', ');
    }
    host.innerHTML =
        '<div class="recs-ensemble-line recs-ensemble-blend" title="' + escAttr(details) + '"><span class="recs-ensemble-label">' + label + '</span> ' + composition + '</div>' +
        '<div class="recs-ensemble-line recs-ensemble-status">' + summary + '</div>' + ensembleCalibrationSummaryHtml(data);
}

function renderUserRecommendations(index) {
    var grid = document.getElementById('recsUserGrid');
    var countSpan = document.getElementById('recsGridCount');
    if (!grid || !_recsResults) return;
    var result = _recsResults[index];
    if (!result) return;
    var recs = result.Recommendations || [];

    // Update the count in the collapsible header
    if (countSpan) countSpan.textContent = '' + recs.length;

    if (recs.length === 0) { grid.innerHTML = '<div class="recs-empty"><p>' + T('recsNoItems', 'No recommendations for this user yet. More watch history is needed.') + '</p></div>'; return; }
    // Sort by score descending so the UI ranking matches the match percentage. The backend uses MMR diversity-reranking which intentionally interleaves genres, but the display order should be intuitive (highest match first).
    var sorted = recs.slice().sort(function (a, b) { return (b.Score || 0) - (a.Score || 0); });
    var html = '<div class="recs-grid">';
    for (var i = 0; i < sorted.length; i++) { html += renderRecommendationCard(sorted[i], i + 1); }
    html += '</div>';
    grid.innerHTML = html;
}

function renderRecommendationCard(rec, rank) {
    var scorePercent = Math.max(0, Math.min(100, Math.round((Number(rec.Score) || 0) * 100)));
    var scoreClass = getScoreThresholdClass(scorePercent, 'recs-score-high', 'recs-score-mid', 'recs-score-low');
    var html = '<div class="recs-item"><div class="recs-item-rank">#' + rank + '</div><div class="recs-item-body">';
    html += '<div class="recs-item-title">' + escHtml(rec.Name || T('recsUnknownTitle', 'Unknown')) + '</div><div class="recs-item-meta">';
    if (rec.ItemType) { html += '<span class="recs-tag recs-tag-type">' + escHtml(rec.ItemType) + '</span>'; }
    if (rec.Genres?.length > 0) { for (var g = 0; g < Math.min(rec.Genres.length, 3); g++) { html += '<span class="recs-tag">' + escHtml(rec.Genres[g]) + '</span>'; } }
    if (typeof rec.Year === 'number' && rec.Year > 0) { html += '<span class="recs-tag recs-tag-year">' + rec.Year + '</span>'; }
    html += '</div>';
    html += '<div class="recs-item-reason"><span class="recs-reason-label">' + T('recsReason', 'Why') + ':</span> ';
    var reasonText = rec.ReasonKey ? T(rec.ReasonKey, rec.Reason || '') : (rec.Reason || T('recsReasonGeneric', 'Based on your viewing history'));
    // Replace {0}, {1}, ... placeholders with parts from RelatedItemName (split on " | ")
    // Uses a single-pass regex to prevent cascading replacements when a part contains "{1}" etc.
    if (rec.RelatedItemName) {
        var parts = rec.RelatedItemName.split(' | ');
        reasonText = reasonText.replace(/\{(\d+)}/g, function (m, idx) {
            var i = Number.parseInt(idx, 10);
            return (i >= 0 && i < parts.length) ? parts[i] : m;
        });
    }
    html += escHtml(reasonText) + '</div>';
    html += '<div class="recs-item-score ' + scoreClass + '"><div class="recs-score-bar" style="width:' + scorePercent + '%"></div>';
    html += '<span class="recs-score-text">' + scorePercent + '% ' + T('recsMatch', 'match') + '</span></div>';
    html += '</div></div>';
    return html;
}

function loadUserWatchProfile(index) {
    // A cached or invalid selection also supersedes any in-flight request.
    var reqId = ++_profileReqId;
    var container = document.getElementById('recsUserProfile');
    if (!container || !_recsResults) return;
    var result = _recsResults[index];
    if (!result?.UserId) { container.innerHTML = ''; return; }
    // Return cached profile if already fetched (avoids redundant API calls on user switch)
    if (result._cachedProfile !== undefined) {
        renderCompactWatchProfile(container, result._cachedProfile);
        return;
    }
    container.innerHTML = '<div class="loading-overlay" style="padding:0.5em;"><div class="spinner"></div></div>';
    apiGet('JellyfinHelper/Recommendations/WatchProfile/' + result.UserId, function (profile) {
        if (reqId !== _profileReqId) return;
        result._cachedProfile = profile;
        renderCompactWatchProfile(container, profile);
    }, function () {
        if (reqId !== _profileReqId) return;
        // Do not cache failures so a later user-switch can retry.
        container.innerHTML = '<div class="recs-profile-compact-empty">' + T('recsNoProfiles', 'No watch profile available.') + '</div>';
    });
}

function renderCompactWatchProfile(container, profile) {
    if (!profile) { container.innerHTML = '<div class="recs-profile-compact-empty">' + T('recsNoProfiles', 'No watch profile available.') + '</div>'; return; }
    var totalWatched = (profile.WatchedMovieCount || 0) + (profile.WatchedEpisodeCount || 0);
    var topGenres = getTopGenresFromDistribution(profile.GenreDistribution, 5);
    var html = '<div class="recs-profile-compact"><div class="recs-profile-compact-stats">';
    html += '<span class="recs-profile-compact-stat">' + mi('movie') + totalWatched + ' ' + T('recsWatched', 'Watched') + '</span>';
    html += '<span class="recs-profile-compact-stat">' + mi('tv') + (profile.WatchedSeriesCount || 0) + ' ' + T('recsSeries', 'Series') + '</span>';
    html += '<span class="recs-profile-compact-stat">' + mi('star') + (profile.FavoriteCount || 0) + ' ' + T('recsFavorites', 'Favorites') + '</span></div>';
    if (topGenres.length > 0) {
        html += '<div class="recs-profile-compact-genres"><span class="recs-profile-compact-genres-label">' + T('recsTopGenres', 'Top Genres') + ':</span> ';
        var gl = [];
        for (var genre of topGenres) { gl.push(escHtml(genre)); }
        html += gl.join(', ') + '</div>';
    }
    html += '</div>';
    container.innerHTML = html;
}

function loadUserActivity(index) {
    var reqId = ++_activityReqId;
    var container = document.getElementById('recsUserActivity');
    if (!container || !_recsResults) return;
    var result = _recsResults[index];
    if (!result?.UserId) { container.innerHTML = ''; return; }
    // Return cached activity if already fetched (avoids redundant API calls on user switch)
    if (result._cachedActivity !== undefined) {
        renderCompactActivityTable(container, result._cachedActivity);
        return;
    }
    container.innerHTML = '<div class="loading-overlay" style="padding:0.5em;"><div class="spinner"></div></div>';
    apiGet('JellyfinHelper/UserActivity/User/' + result.UserId, function (items) {
        if (reqId !== _activityReqId) return;
        result._cachedActivity = items;
        renderCompactActivityTable(container, items);
    }, function () {
        if (reqId !== _activityReqId) return;
        // Do not cache failures so a later user-switch can retry.
        container.innerHTML = '<div class="recs-profile-compact-empty">' + T('activityNoData', 'No watch activity data available.') + '</div>';
    });
}

function renderCompactActivityTable(container, items) {
    if (!items || items.length === 0) { container.innerHTML = '<div class="recs-profile-compact-empty">' + T('activityNoData', 'No watch activity data available.') + '</div>'; return; }
    var maxRows = Math.min(items.length, MAX_ACTIVITY_ROWS);
    var html = '<div class="recs-activity-section-title">' + T('recsRecentActivity', 'Recent Activity') + '</div>';
    html += '<table class="activity-table"><thead><tr>';
    html += '<th>' + T('activityItemName', 'Title') + '</th>';
    html += '<th>' + T('activityItemType', 'Type') + '</th>';
    html += '<th class="activity-cell-num">' + T('activityPlays', 'Plays') + '</th>';
    html += '<th>' + T('activityLastWatched', 'Last Watched') + '</th>';
    html += '<th>' + T('activityCompletion', 'Completion') + '</th>';
    html += '</tr></thead><tbody>';
    for (var r = 0; r < maxRows; r++) {
        var it = items[r];
        var pct = Math.max(0, Math.min(100, Math.round(Number(it.AverageCompletionPercent) || 0)));
        var sc;
        if (pct >= 90) {
            sc = 'activity-status-done';
        } else if (pct > 0) {
            sc = 'activity-status-progress';
        } else {
            sc = 'activity-status-new';
        }
        var dn = it.ItemName || '\u2014';
        if (it.SeriesName) {
            dn = it.SeriesName;
            var episodePart = it.EpisodeLabel || it.ItemName;
            if (episodePart) { dn += ' \u2013 ' + episodePart; }
        }
        html += '<tr><td class="activity-cell-title">' + escHtml(dn) + '</td>';
        html += '<td><span class="recs-tag recs-tag-type">' + escHtml(it.ItemType || '') + '</span></td>';
        html += '<td class="activity-cell-num">' + (it.TotalPlayCount || 0) + '</td>';
        var d = new Date(it.MostRecentWatch);
        var dateStr = Number.isNaN(d.getTime()) ? '' : d.toLocaleDateString();
        html += '<td>' + (dateStr || '\u2014') + '</td>';
        html += '<td><div class="activity-completion-bar"><div class="activity-completion-fill ' + sc + '" style="width:' + pct + '%"></div>';
        html += '<span class="activity-completion-text">' + pct + '%</span></div></td></tr>';
    }
    html += '</tbody></table>';
    if (items.length > maxRows) { html += '<div class="activity-more">' + escHtml(T('recsAndMore', 'and {0} more\u2026').replaceAll('{0}', items.length - maxRows)) + '</div>'; }
    container.innerHTML = html;
}

function getTopGenresFromDistribution(genreDistribution, maxGenres) {
    if (!genreDistribution || typeof genreDistribution !== 'object') return [];
    var entries = [];
    for (var genre in genreDistribution) { if (Object.hasOwn(genreDistribution, genre)) { entries.push({ name: genre, count: genreDistribution[genre] || 0 }); } }
    entries.sort(function (a, b) { return b.count - a.count; });
    var result = [];
    for (var i = 0; i < Math.min(entries.length, maxGenres); i++) { result.push(entries[i].name); }
    return result;
}
var _discoveryReqId = 0;

function renderDiscoverySection(container) {
    var html = '<div class="recs-collapsible">';
    html += '<button class="recs-collapsible-toggle" id="discoveryToggle" ';
    html += 'aria-expanded="false" aria-controls="discoveryBody">';
    html += '<span class="recs-collapsible-arrow">\u25B6</span> ';
    html += mi('explore') + ' ';
    html += T('discoveryTitle', 'Discover New Content');
    html += ' <span>(<span id="discoveryCount">0</span> ';
    html += T('recsItems', 'items') + ')</span>';
    html += '</button>';
    html += '<div class="recs-collapsible-body" id="discoveryBody">';
    html += '<div id="discoveryGrid"></div>';
    html += '</div></div>';
    container.innerHTML = html;

    var toggleBtn = document.getElementById('discoveryToggle');
    if (toggleBtn) {
        toggleBtn.addEventListener('click', function () {
            toggleCollapsible('discoveryBody', 'discoveryToggle');
        });
    }
}

// Global cache for the full /Discovery API response (all users in one call)
var _discoveryAllUsersCache;
var _discoveryAllUsersCacheTimestamp = 0;
// Discovery cache TTL: 5 minutes (same as recommendations results cache)
var _discoveryCacheTtlMs = 5 * 60 * 1000;

function loadDiscoveryForUser(index) {
    var reqId = ++_discoveryReqId;
    var grid = document.getElementById('discoveryGrid');
    var countSpan = document.getElementById('discoveryCount');
    if (!grid) return;

    var results = _recsResults;
    if (!results?.[index]) return;
    var result = results[index];

    var cacheAge = Date.now() - _discoveryAllUsersCacheTimestamp;

    // If we already have a per-user cache entry AND the global cache is still fresh, render immediately
    if (result._cachedDiscovery !== undefined && cacheAge < _discoveryCacheTtlMs) {
        renderDiscoveryCards(grid, countSpan, result._cachedDiscovery);
        return;
    }

    // If we have the global response cached and it's still fresh, extract user data without another API call
    if (_discoveryAllUsersCache !== undefined && cacheAge < _discoveryCacheTtlMs
        && (_discoveryPagesComplete || findUserDiscovery(_discoveryAllUsersCache, result.UserId))) {
        result._cachedDiscovery = findUserDiscovery(_discoveryAllUsersCache, result.UserId);
        renderDiscoveryCards(grid, countSpan, result._cachedDiscovery);
        return;
    }

    // Cache expired - invalidate ALL per-user caches so fresh data is fetched
    if (_discoveryAllUsersCache !== undefined && cacheAge >= _discoveryCacheTtlMs) {
        _discoveryAllUsersCache = undefined;
        _discoveryPagesComplete = false;
        for (var userResult of results) {
            if (userResult) { userResult._cachedDiscovery = undefined; }
        }
    }

    grid.innerHTML = '<div class="loading-overlay" style="padding:0.5em;"><div class="spinner"></div></div>';
    loadDiscoveryPages(result.UserId, reqId, function (data) {
        if (reqId !== _discoveryReqId) return;
        // Cache the full API response globally so subsequent user switches don't re-fetch
        _discoveryAllUsersCache = data || [];
        _discoveryAllUsersCacheTimestamp = Date.now();
        result._cachedDiscovery = findUserDiscovery(_discoveryAllUsersCache, result.UserId);
        renderDiscoveryCards(grid, countSpan, result._cachedDiscovery);
    }, function () {
        if (reqId !== _discoveryReqId) return;
        if (countSpan) countSpan.textContent = '0';
        grid.innerHTML = '<div class="recs-profile-compact-empty">' +
            T('discoveryLoadError', 'Could not load discovery suggestions.') + '</div>';
    });
}

function loadDiscoveryPages(userId, reqId, success, failure) {
    var rows = _discoveryAllUsersCache ? _discoveryAllUsersCache.slice() : [];
    function next() {
        var skip = rows.length;
        var url = 'JellyfinHelper/Discovery' + (skip ? '?skip=' + skip + '&take=100' : '');
        apiGet(url, function (page) {
            if (reqId !== _discoveryReqId) return;
            page = Array.isArray(page) ? page : [];
            rows = rows.concat(page);
            _discoveryPagesComplete = page.length < 100;
            // Bound local pagination even if a malformed server never terminates its pages.
            if (!_discoveryPagesComplete && !findUserDiscovery(rows, userId) && rows.length < 10000) next();
            else success(rows);
        }, failure);
    }
    next();
}

function captureAdminDiscoveryOrigin(btn) {
    var client = ApiClient;
    var root = btn.closest('#JellyfinHelperConfigPage') || document;
    if (!_adminDiscoveryRoots.has(root)) {
        _adminDiscoveryRoots.add(root);
        root.addEventListener('viewhide', function () { ++_adminDiscoveryViewGeneration; });
        root.addEventListener('viewshow', function () { ++_adminDiscoveryViewGeneration; });
        root.addEventListener('click', function (event) {
            if (event.target.closest?.('.tab-btn')) ++_adminDiscoveryViewGeneration;
        }, true);
    }
    return { client: client, user: client.getCurrentUserId?.() || '', token: client.accessToken?.() || '',
        generation: _adminDiscoveryViewGeneration, request: _discoveryReqId, route: window.location.hash,
        content: btn.closest('#recsContent'), root: root };
}

function isCurrentAdminDiscoveryOrigin(btn, origin, allowHidden) {
    if (!origin || !btn.isConnected || ApiClient !== origin.client
        || (ApiClient.getCurrentUserId?.() || '') !== origin.user || (ApiClient.accessToken?.() || '') !== origin.token
        || origin.generation !== _adminDiscoveryViewGeneration || origin.request !== _discoveryReqId
        || origin.route !== window.location.hash || (origin.content && !origin.content.contains(btn))) return false;
    if (allowHidden) return true;
    for (var node = btn; node && node !== document; node = node.parentElement) {
        if (node.hidden || node.getAttribute('aria-hidden') === 'true' || node.style.display === 'none') return false;
    }
    return true;
}

function isSameAdminDiscoveryIdentity(origin) {
    return origin && ApiClient === origin.client
        && (ApiClient.getCurrentUserId?.() || '') === origin.user
        && (ApiClient.accessToken?.() || '') === origin.token;
}

function beginAdminDiscoveryOperation(btn, origin) {
    var operation = { origin: origin };
    var selected = document.getElementById('recsUserSelect');
    operation.displayTargetUser = selected && _recsResults?.[Number.parseInt(selected.value, 10)]?.UserId;
    operation.requestUser = origin.user;
    btn._adminDiscoveryOperation = operation;
    if (btn._discoveryErrorTimer) {
        clearTimeout(btn._discoveryErrorTimer);
        btn._discoveryErrorTimer = null;
    }
    if (btn._discoveryLookupFeedbackTimer) {
        clearTimeout(btn._discoveryLookupFeedbackTimer);
        btn._discoveryLookupFeedbackTimer = null;
    }
    btn.classList.remove('success', 'error');
    btn.disabled = true;
    return operation;
}

function finishAdminDiscoveryOperation(btn, operation) {
    if (btn._adminDiscoveryOperation !== operation) return false;
    // Cleanup belongs to the operation, even when its presentation is no longer current.
    btn.disabled = false;
    btn.innerHTML = mi('cloud_download') + ' ' + T('discoveryRequest', 'Request');
    return true;
}

function markAdminDiscoveryButtonAccepted(btn) {
    btn.disabled = true;
    btn.classList.add('discovery-request-done');
    btn.innerHTML = mi('check_circle') + ' ' + T('discoveryRequested', 'Requested');
}

function completeAdminDiscoveryPost(res, btn, tmdbId, mediaType, operation) {
    var origin = operation.origin;
    if (res?.Success && operation.requestUser && isSameAdminDiscoveryIdentity(origin)) {
        markDiscoveryItemRequested(tmdbId, mediaType, operation.requestUser);
    }
    if (!finishAdminDiscoveryOperation(btn, operation)) return;
    if (res?.Success && btn.isConnected && isSameAdminDiscoveryIdentity(origin)) markAdminDiscoveryButtonAccepted(btn);
    if (!isCurrentAdminDiscoveryOrigin(btn, origin)) return;
    handleDiscoveryRequestResponse(res, btn, tmdbId, mediaType, operation);
}

function failAdminDiscoveryPost(btn, operation) {
    if (!finishAdminDiscoveryOperation(btn, operation) || !isCurrentAdminDiscoveryOrigin(btn, operation.origin)) return;
    handleDiscoveryRequestError(btn);
}

function findUserDiscovery(allData, userId) {
    if (!allData || allData.length === 0 || !userId) return null;
    var targetId = userId.toLowerCase();
    for (var discovery of allData) {
        if ((discovery.UserId || discovery.userId || '').toLowerCase() === targetId) {
            return discovery;
        }
    }
    return null;
}

function renderDiscoveryCards(grid, countSpan, userDiscovery) {
    if (!userDiscovery?.Recommendations || userDiscovery.Recommendations.length === 0) {
        if (countSpan) countSpan.textContent = '0';
        var message = T('discoveryNoResults', 'No suggestions available yet. Results will appear after the next scheduled task run.');
        grid.innerHTML = '<div class="recs-profile-compact-empty">' + message + '</div>';
        return;
    }

    var recs = userDiscovery.Recommendations.filter(function(r) { return !r.AlreadyRequested; });
    if (countSpan) countSpan.textContent = '' + recs.length;

    if (recs.length === 0) {
        grid.innerHTML = '<div class="recs-profile-compact-empty">' +
            T('discoveryNoResults', 'No suggestions available yet. Results will appear after the next scheduled task run.') +
            '</div>';
        return;
    }

    var html = '<div class="discovery-grid">';
    for (var i = 0; i < recs.length; i++) {
        html += renderDiscoveryCard(recs[i], i);
    }
    html += '</div>';
    if (userDiscovery.GeneratedAt) {
        var genDate = new Date(userDiscovery.GeneratedAt);
        if (!Number.isNaN(genDate.getTime())) {
            html += '<div class="discovery-footer">' +
                T('discoveryGeneratedAt', 'Last updated') + ': ' +
                genDate.toLocaleDateString() + ' ' + genDate.toLocaleTimeString() +
                '</div>';
        }
    }
    grid.innerHTML = html;

    var buttons = grid.querySelectorAll('.discovery-request-btn:not([disabled])');
    for (var button of buttons) {
        button.addEventListener('click', handleDiscoveryRequest);
    }
}

function renderDiscoveryCard(rec, index) {
    var html = '<div class="discovery-card" data-index="' + index + '">';
    html += renderDiscoveryPoster(rec.PosterPath);

    html += '<div class="discovery-card-body">';
    html += '<div class="discovery-card-title">' + escHtml(rec.Title || T('recsUnknownTitle', 'Unknown')) + '</div>';
    html += '<div class="discovery-card-meta">';
    var mediaType = String(rec.MediaType || '').trim().toLowerCase();
    if (mediaType) {
        html += '<span class="recs-tag recs-tag-type">' + escHtml(mediaType === 'tv' ? T('tvShows', 'Series') : T('movies', 'Movie')) + '</span>';
    }
    if (rec.Genres?.length > 0) {
        for (var g = 0; g < Math.min(rec.Genres.length, 3); g++) {
            html += '<span class="recs-tag">' + escHtml(rec.Genres[g]) + '</span>';
        }
    }
    if (rec.Year) { html += '<span class="recs-tag recs-tag-year">' + escHtml(String(rec.Year)) + '</span>'; }
    var ratingNum = Number(rec.TmdbRating);
    if (Number.isFinite(ratingNum) && (rec.HasRatingMetadata === true || (rec.HasRatingMetadata == null && ratingNum > 0))) { html += '<span class="recs-tag recs-tag-rating">' + ratingNum.toFixed(1) + '</span>'; }
    html += '</div>';

    html += renderDiscoveryScore(rec);

    var reasonText = rec.ReasonKey ? T(rec.ReasonKey, rec.Reason || '') : (rec.Reason || '');
    if (rec.RelatedInfo) {
        // Use function form to prevent $& / $' / $` substitution patterns in RelatedInfo
        // from being interpreted as replacement directives.
        reasonText = reasonText.replaceAll('{0}', function () { return rec.RelatedInfo; });
    }
    if (reasonText) {
        html += '<div class="discovery-card-reason">' + escHtml(reasonText) + '</div>';
    }

    html += renderDiscoveryActions(rec, mediaType);

    html += '</div></div>';
    return html;
}

function renderDiscoveryActions(rec, mediaType) {
    var html = '';
    if (rec.AlreadyRequested) {
        html += '<button class="discovery-request-btn discovery-request-done" disabled>';
        html += mi('check_circle') + ' ' + escHtml(T('discoveryRequested', 'Requested'));
        html += '</button>';
    } else if (mediaType) {
        html += '<button class="discovery-request-btn" ';
        html += 'data-tmdb-id="' + (Number.parseInt(rec.TmdbId, 10) || 0) + '" data-media-type="' + escHtml(mediaType) + '">';
        html += mi('cloud_download') + ' ' + escHtml(T('discoveryRequest', 'Request'));
        html += '</button>';
    }

    return html;
}

function renderDiscoveryScore(rec) {
    if (rec.IsPersonalized === false) {
        return '<span class="recs-score-text">' + escHtml(T('discoveryColdStart', 'Not personalized')) + '</span>';
    }
    var pct = Math.max(0, Math.min(100, Math.round((Number(rec.Score) || 0) * 100)));
    var cls = getScoreThresholdClass(pct, 'recs-score-high', 'recs-score-mid', 'recs-score-low');
    return '<div class="recs-item-score ' + cls + '">' +
        '<div class="recs-score-bar" style="width:' + pct + '%"></div>' +
        '<span class="recs-score-text">' + pct + '% ' + T('recsMatch', 'match') + '</span></div>';
}

function renderDiscoveryPoster(posterPath) {
    var rawPoster = posterPath && /^\/[a-zA-Z0-9/_.-]+\.(?:jpg|png|webp)$/.test(posterPath)
        ? posterPath
        : '';
    if (!rawPoster) {
        return '<div class="discovery-card-poster discovery-card-poster-empty">' + mi('image') + '</div>';
    }
    var posterUrl = 'https://image.tmdb.org/t/p/w185' + encodeURI(rawPoster);
    return '<div class="discovery-card-poster"><img src="' + posterUrl + '" alt="" loading="lazy"></div>';
}

function handleDiscoveryRequest(e) {
    var btn = e.currentTarget;
    if (btn.disabled) return;

    var tmdbId = Number.parseInt(btn.dataset.tmdbId, 10);
    var mediaType = btn.dataset.mediaType;
    if (!tmdbId || !mediaType) return;

    // Show profile selection popup before submitting
    showSeerrUserPopup(tmdbId, mediaType, btn);
}

// TTL for the cached Seerr service/profile lookup (5 minutes).
// Ensures that Seerr configuration changes (new servers, profiles, root folders)
// are picked up without requiring a full page reload.
var _seerrServicesCacheTtlMs = 5 * 60 * 1000;
// Module-level cache: keyed by serviceType ('sonarr' or 'radarr').
// Each entry: { data: [], cachedAt: <timestamp> }
// (replaces the previous window['_seerrServices_*'] pattern)

function showSeerrUserPopup(tmdbId, mediaType, btn) {
    var origin = captureAdminDiscoveryOrigin(btn);
    btn._adminDiscoveryOrigin = origin;
    // Determine which service to query based on media type
    var serviceType = (mediaType === 'tv') ? 'sonarr' : 'radarr';

    // Lazily initialise the module-level cache object
    if (!_seerrServicesCache) { _seerrServicesCache = {}; }
    var entry = _seerrServicesCache[serviceType];

    // Check if we have cached service info that is still fresh
    if (entry && entry.client === origin.client && entry.user === origin.user && entry.token === origin.token
        && (Date.now() - entry.cachedAt) < _seerrServicesCacheTtlMs) {
        renderQualityProfilePopup(tmdbId, mediaType, btn, entry.data);
        return;
    }

    // Fetch service info from Seerr
    var operation = beginAdminDiscoveryOperation(btn, origin);
    btn.innerHTML = '<div class="spinner" style="width:1em;height:1em;"></div>';

    apiGet('JellyfinHelper/Discovery/Services/' + serviceType, function (services) {
        if (!finishAdminDiscoveryOperation(btn, operation) || !isCurrentAdminDiscoveryOrigin(btn, origin)) return;
        _seerrServicesCache[serviceType] = { data: services || [], cachedAt: Date.now(), client: origin.client, user: origin.user, token: origin.token };
        btn.disabled = false;
        btn.innerHTML = mi('cloud_download') + ' ' + T('discoveryRequest', 'Request');
        renderQualityProfilePopup(tmdbId, mediaType, btn, _seerrServicesCache[serviceType].data);
    }, function () {
        if (!finishAdminDiscoveryOperation(btn, operation) || !isCurrentAdminDiscoveryOrigin(btn, origin)) return;
        // Fail closed: do NOT auto-submit when profile lookup fails.
        // A transient network/Seerr error could route the request to a wrong server/profile.
        // Allow retry on next click by not caching the failure.
        if (_seerrServicesCache) { delete _seerrServicesCache[serviceType]; }
        if (!btn.isConnected) return;
        btn.disabled = false;
        btn.innerHTML = mi('cloud_download') + ' ' + T('discoveryRequest', 'Request');
        btn._discoveryLookupFeedbackTimer = showButtonFeedback(btn, false, T('discoveryServiceFetchFailed', 'Could not load profiles. Please try again.'), mi('cloud_download') + ' ' + T('discoveryRequest', 'Request'), 3000);
    });
}

function renderQualityProfilePopup(tmdbId, mediaType, btn, services) {
    btn._adminDiscoveryOrigin = btn._adminDiscoveryOrigin || captureAdminDiscoveryOrigin(btn);
    if (!isCurrentAdminDiscoveryOrigin(btn, btn._adminDiscoveryOrigin)) return;
    // Remove any existing popup and clean up its Escape key handler.
    // The previous popup's onEscape listener is stored on the element as _onEscape.
    var existing = document.getElementById('seerrUserPopup');
    if (existing) {
        if (existing._onEscape) {
            document.removeEventListener('keydown', existing._onEscape);
        }
        window.JellyfinHelperUi.closeDialog(existing, false);
    }

    // If no services or no profiles available, submit directly with defaults
    if (!services || services.length === 0) {
        submitDiscoveryRequest(tmdbId, mediaType, null, btn);
        return;
    }

    // Collect all profiles across all servers
    var allProfiles = collectSeerrQualityProfiles(services);

    // If no profiles found, submit with defaults
    if (allProfiles.length === 0) {
        submitDiscoveryRequest(tmdbId, mediaType, null, btn);
        return;
    }

    // Create popup overlay
    var overlay = document.createElement('div');
    overlay.id = 'seerrUserPopup';
    overlay.className = 'discovery-popup-overlay';

    var popup = document.createElement('div');
    popup.className = 'discovery-popup';
    popup.setAttribute('role', 'dialog');
    popup.setAttribute('aria-modal', 'true');
    popup.setAttribute('aria-labelledby', 'seerrPopupTitle');
    popup.setAttribute('aria-describedby', 'seerrPopupSubtitle');

    var title = document.createElement('div');
    title.className = 'discovery-popup-title';
    title.id = 'seerrPopupTitle';
    title.textContent = T('discoverySelectQualityProfile', 'Select Quality Profile');
    popup.appendChild(title);

    var subtitle = document.createElement('div');
    subtitle.className = 'discovery-popup-subtitle';
    subtitle.id = 'seerrPopupSubtitle';
    subtitle.textContent = T('discoverySelectQualityProfileDesc', 'Choose which quality profile to use for the download:');
    popup.appendChild(subtitle);

    var list = document.createElement('div');
    list.className = 'discovery-popup-list';

    for (var prof of allProfiles) {
        var item = document.createElement('button');
        item.className = 'discovery-popup-user' + (prof.isDefault ? ' discovery-popup-user-default' : '');
        var label = escHtml(prof.profileName);
        if (services.length > 1) { label += ' <span style="opacity:0.6">(' + escHtml(prof.serverName) + ')</span>'; }
        if (prof.isDefault) { label += ' <span style="opacity:0.5; font-size:0.8em">\u2605 ' + escHtml(T('discoveryProfileDefault', 'default')) + '</span>'; }
        item.innerHTML = mi('high_quality') + ' ' + label;
        item.addEventListener('click', (function (serverId, profileId, rootFolder) {
            return function () {
                if (!isCurrentAdminDiscoveryOrigin(btn, btn._adminDiscoveryOrigin)) return;
                closePopup();
                submitDiscoveryRequestWithProfile(tmdbId, mediaType, serverId, profileId, rootFolder, btn);
            };
        })(prof.serverId, prof.profileId, prof.rootFolder));
        list.appendChild(item);
    }
    popup.appendChild(list);

    // Cancel button
    var cancelBtn = document.createElement('button');
    cancelBtn.className = 'discovery-popup-cancel';
    cancelBtn.textContent = T('discoveryCancel', 'Cancel');
    cancelBtn.addEventListener('click', closePopup);
    popup.appendChild(cancelBtn);

    overlay.appendChild(popup);
    window.JellyfinHelperUi.openDialog(overlay, popup, btn, closePopup);

    // Set initial focus to the first profile button for keyboard accessibility
    var firstItem = list.querySelector('.discovery-popup-user');
    if (firstItem) { firstItem.focus(); }

    // Close on overlay click (outside popup)
    overlay.addEventListener('click', function (ev) {
        if (ev.target === overlay) closePopup();
    });

    // Close on Escape key
    function onEscape(ev) {
        if (ev.key === 'Escape') closePopup();
    }
    document.addEventListener('keydown', onEscape);
    // Store reference on the element so a subsequent popup can clean up this handler
    overlay._onEscape = onEscape;

    function closePopup() {
        document.removeEventListener('keydown', onEscape);
        var el = document.getElementById('seerrUserPopup');
        if (el) window.JellyfinHelperUi.closeDialog(el);
        // Restore focus to the trigger button if still in DOM
        if (btn?.isConnected) { btn.focus(); }
    }
}

function collectSeerrQualityProfiles(services) {
    var allProfiles = [];
    for (var svc of services) {
        var profiles = svc.Profiles || svc.profiles || [];
        for (var profile of profiles) {
            allProfiles.push({
                serverId: svc.Id ?? svc.id,
                serverName: svc.Name || svc.name || ('Server #' + escHtml(String(svc.Id ?? svc.id ?? ''))),
                profileId: profile.Id ?? profile.id,
                profileName: profile.Name || profile.name,
                isDefault: (profile.Id ?? profile.id) === (svc.ActiveProfileId ?? svc.activeProfileId),
                rootFolder: svc.ActiveDirectory || svc.activeDirectory || ''
            });
        }
    }
    return allProfiles;
}

/**
 * Shared handler for discovery request API responses.
 * Manages button state, card removal animation, and counter updates.
 */
function handleDiscoveryRequestResponse(res, btn, tmdbId, mediaType, operation) {
    if (res?.Success) {
        if (res.AlreadyRequested === true) window.JellyfinHelperUi.showToast(T('discoveryAlreadyRequested', 'Title has already been requested'));
        markAdminDiscoveryButtonAccepted(btn);
        if (!operation) markDiscoveryItemRequested(tmdbId, mediaType);

        // Fade out and remove the card after brief success display. Guard: only decrement the counter if the card is still in the DOM when the timeout fires (prevents incorrect counter updates if the user switches profiles before the animation completes).
        var card = btn.closest('.discovery-card');
        if (card) {
            var originalGrid = card.closest('.discovery-grid');
            var originalCount = document.getElementById('discoveryCount');
            setTimeout(function () {
                if (operation && (btn._adminDiscoveryOperation !== operation || !isCurrentAdminDiscoveryOrigin(btn, operation.origin, true))) return;
                if (!document.contains(card)) return;
                card.classList.add('discovery-card-removing');
                setTimeout(function () {
                    completeAdminDiscoveryCardRemoval(card, btn, operation, originalGrid, originalCount);
                }, 300);
            }, 5000);
        }
    } else {
        handleDiscoveryRequestError(btn);
    }
}

function completeAdminDiscoveryCardRemoval(card, btn, operation, grid, countSpan) {
    if (!card.isConnected) return;
    if (operation && (btn._adminDiscoveryOperation !== operation || !isSameAdminDiscoveryIdentity(operation.origin))) {
        if (btn._adminDiscoveryOperation === operation) card.classList.remove('discovery-card-removing');
        return;
    }
    if (grid ? !grid.isConnected || !grid.contains(card) : card.closest('.discovery-grid')) {
        card.classList.remove('discovery-card-removing');
        return;
    }
    card.remove();
    if (!grid) return;
    if (countSpan?.isConnected && (!operation?.origin.content || operation.origin.content.contains(countSpan))) {
        var current = Number.parseInt(countSpan.textContent, 10) || 0;
        countSpan.textContent = '' + Math.max(0, current - 1);
    }
    if (grid.querySelectorAll('.discovery-card').length === 0) {
        grid.innerHTML = '<div class="recs-empty"><div class="recs-empty-icon">' + mi('smart_toy') + '</div><p>' + T('discoveryNoResults', 'No suggestions available yet. Results will appear after the next scheduled task run.') + '</p></div>';
    }
}

/**
 * Shared error handler for discovery request failures.
 * Resets button state with a brief error display.
 * Clears any previous error-reset timer to prevent stale callbacks from
 * overwriting a successful retry's "Requested" state.
 */
function handleDiscoveryRequestError(btn) {
    if (btn._discoveryErrorTimer) {
        clearTimeout(btn._discoveryErrorTimer);
        btn._discoveryErrorTimer = null;
    }
    btn.disabled = false;
    btn.innerHTML = mi('error') + ' ' + T('discoveryRequestFailed', 'Failed');
    btn._discoveryErrorTimer = setTimeout(function () {
        btn._discoveryErrorTimer = null;
        if (!btn.isConnected || btn.disabled || btn.classList.contains('discovery-request-done')) return;
        btn.innerHTML = mi('cloud_download') + ' ' + T('discoveryRequest', 'Request');
    }, 3000);
}

function submitDiscoveryRequestWithProfile(tmdbId, mediaType, serverId, profileId, rootFolder, btn) {
    var origin = btn._adminDiscoveryOrigin || captureAdminDiscoveryOrigin(btn);
    if (!isCurrentAdminDiscoveryOrigin(btn, origin)) return;
    var operation = beginAdminDiscoveryOperation(btn, origin);
    btn.innerHTML = '<div class="spinner" style="width:1em;height:1em;"></div> ' + T('discoveryRequesting', 'Requesting\u2026');

    var payload = { TmdbId: tmdbId, MediaType: mediaType, ServerId: serverId, ProfileId: profileId, RootFolder: rootFolder };

    apiPost('JellyfinHelper/Discovery/Request', payload, function (res) {
        completeAdminDiscoveryPost(res, btn, tmdbId, mediaType, operation);
    }, function () {
        failAdminDiscoveryPost(btn, operation);
    });
}

function submitDiscoveryRequest(tmdbId, mediaType, seerrUserId, btn) {
    var origin = btn._adminDiscoveryOrigin || captureAdminDiscoveryOrigin(btn);
    if (!isCurrentAdminDiscoveryOrigin(btn, origin)) return;
    var operation = beginAdminDiscoveryOperation(btn, origin);
    btn.innerHTML = '<div class="spinner" style="width:1em;height:1em;"></div> ' + T('discoveryRequesting', 'Requesting\u2026');

    var payload = { TmdbId: tmdbId, MediaType: mediaType };
    if (seerrUserId) payload.SeerrUserId = seerrUserId;

    apiPost('JellyfinHelper/Discovery/Request', payload, function (res) {
        completeAdminDiscoveryPost(res, btn, tmdbId, mediaType, operation);
    }, function () {
        failAdminDiscoveryPost(btn, operation);
    });
}

function markDiscoveryItemRequested(tmdbId, mediaType, userId) {
    // Update the cached discovery data so the item is marked as already requested and won't reappear when switching between users and back.
    function markInDiscovery(userDiscovery) {
        if (!userDiscovery?.Recommendations) return;
        if (userId && String(userDiscovery.UserId || userDiscovery.userId || '').toLowerCase() !== String(userId).toLowerCase()) return;
        for (var rec of userDiscovery.Recommendations) {
            var recTmdbId = Number.parseInt(rec.TmdbId, 10);
            var recMediaType = String(rec.MediaType || '').trim().toLowerCase();
            if (recTmdbId === tmdbId && (!mediaType || recMediaType === mediaType)) {
                rec.AlreadyRequested = true;
            }
        }
    }

    // Mark in per-user cached discovery (from _recsResults)
    var results = _recsResults;
    if (results) {
        for (var result of results) {
            markInDiscovery(result?._cachedDiscovery);
        }
    }

    // Also mark in the global all-users cache so switching users doesn't resurface the item
    if (Array.isArray(_discoveryAllUsersCache)) {
        for (var userDiscovery of _discoveryAllUsersCache) {
            markInDiscovery(userDiscovery);
        }
    }
}
