import { afterAll, afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInstrumenter } from 'istanbul-lib-instrument';
import { ajaxRouter, AjaxCall, flush } from '../src/apiStub.js';
import { freshConfigPage, freshDiscoveryHelpers, prepareUiTestSource, prepareUnwrappedUiTestSource, saveCoverage, UiBridge } from '../src/loader.js';

afterAll(saveCoverage);

const FIRST = '00000000-0000-0000-0000-000000000001';
const SECOND = '00000000-0000-0000-0000-000000000002';
const traktStatusPath = '/JellyfinHelper/Discovery/My/Trakt?statusOnly=true';

describe('UI prepared source cache', () => {
  let directory = '';
  let file: string;
  const source = "(function () {\nvar count = 0;\nfunction bump() { return ++count; }\nfunction schedule() { setTimeout(bump, 10); }\nfunction current() { return count; }\nbootstrap();\n})();";
  const drops: Array<[RegExp, string]> = [[/^bootstrap\(\);$/m, 'bootstrap']];
  const instrumented = process.env.JFH_UI_NO_COVERAGE !== '1';

  beforeEach(() => {
    directory = '';
    const root = process.platform === 'win32' && process.env.LOCALAPPDATA
      ? join(process.env.LOCALAPPDATA, 'Temp', 'opencode')
      : tmpdir();
    mkdirSync(root, { recursive: true });
    directory = mkdtempSync(join(root, 'ui-source-cache-'));
    file = join(directory, 'fixture.js');
    writeFileSync(file, source);
  });

  afterEach(() => {
    const coverage = (globalThis as any).__coverage__;
    if (directory) {
      for (const key of Object.keys(coverage ?? {})) {
        if (key.endsWith('/' + directory.split(/[\\/]/).pop() + '/fixture.js')) delete coverage[key];
      }
      rmSync(directory, { recursive: true, force: true });
    }
    vi.restoreAllMocks();
  });

  function transforms() {
    return vi.spyOn(Object.getPrototypeOf(createInstrumenter()), 'instrumentSync');
  }

  test('unchanged preparation does not repeat instrumentation', () => {
    const first = prepareUiTestSource(file);
    const spy = transforms();
    expect(prepareUiTestSource(file)).toBe(first);
    expect(spy).not.toHaveBeenCalled();
  });

  test('source contents invalidate the sole current label entry even when an older variant returns', () => {
    const spy = transforms();
    const first = prepareUiTestSource(file);
    writeFileSync(file, source.replace('return ++count', 'return count += 2'));
    expect(prepareUiTestSource(file)).not.toBe(first);
    writeFileSync(file, source);
    expect(prepareUiTestSource(file)).toBe(first);
    expect(spy).toHaveBeenCalledTimes(instrumented ? 3 : 0);
  });

  test('guard labels and wrapped versus unwrapped shapes never reuse incompatible transforms', () => {
    const spy = transforms();
    const normal = prepareUnwrappedUiTestSource(file, drops);
    const guard = prepareUiTestSource(file, 'js/cache-fixture.guard.js');
    expect(guard).not.toBe(normal);
    expect(prepareUnwrappedUiTestSource(file, drops)).toBe(normal);
    const wrapped = prepareUiTestSource(file);
    expect(wrapped).not.toBe(normal);
    expect(prepareUnwrappedUiTestSource(file, drops)).toBe(normal);
    expect(spy).toHaveBeenCalledTimes(instrumented ? 4 : 0);
  });

  test.each(['open', 'close', 'drop'])('cached unwrapped preparation still validates the %s anchor', (anchor) => {
    prepareUnwrappedUiTestSource(file, drops);
    const invalid = anchor === 'open' ? source.replace('(function () {', '')
      : anchor === 'close' ? source.replace('})();', '') : source.replace('bootstrap();', '');
    writeFileSync(file, invalid);
    expect(() => prepareUnwrappedUiTestSource(file, drops)).toThrow(anchor === 'drop' ? /bootstrap not found/ : /IIFE markers not found/);
  });

  test('changed drop shapes invalidate preparation for unchanged raw source', () => {
    const first = prepareUnwrappedUiTestSource(file, drops);
    const spy = transforms();
    const changed = prepareUnwrappedUiTestSource(file, [...drops, [/function schedule\(\) \{[^\n]+\}/, 'schedule']]);
    expect(changed).not.toBe(first);
    expect(spy).toHaveBeenCalledTimes(instrumented ? 1 : 0);
  });

  test('raw source changes invalidate even when dropped text produces the same transformed source', () => {
    const flexibleDrops: Array<[RegExp, string]> = [[/^bootstrap\([^\n]*\);$/m, 'bootstrap']];
    const first = prepareUnwrappedUiTestSource(file, flexibleDrops);
    const spy = transforms();
    writeFileSync(file, source.replace('bootstrap();', 'bootstrap(1);'));
    expect(prepareUnwrappedUiTestSource(file, flexibleDrops)).toBe(first);
    expect(spy).toHaveBeenCalledTimes(instrumented ? 1 : 0);
  });

  test('equivalent transformed text still invalidates when the unwrap anchor shape changes', () => {
    const first = prepareUnwrappedUiTestSource(file, drops);
    const spy = transforms();
    expect(prepareUnwrappedUiTestSource(file, [[/^bootstrap\(\);$/gm, 'bootstrap']])).toBe(first);
    expect(spy).toHaveBeenCalledTimes(instrumented ? 1 : 0);
  });

  test('cached source creates fresh functions, closure state and timers while coverage keeps accruing', () => {
    const prepared = prepareUnwrappedUiTestSource(file, drops);
    const instantiate = () => new Function(prepared + '\nreturn { bump, schedule, current };')();
    const first = instantiate();
    const second = instantiate();
    expect(first).not.toBe(second);
    expect(first.bump).not.toBe(second.bump);
    const coverage = (globalThis as any).__coverage__;
    const key = Object.keys(coverage ?? {}).find(key => key.endsWith('/' + directory.split(/[\\/]/).pop() + '/fixture.js'));
    expect(key !== undefined).toBe(instrumented);
    const hits = () => key ? Object.values(coverage[key].s as Record<string, number>).reduce((sum, count) => sum + count, 0) : 0;
    const before = hits();
    first.schedule();
    vi.advanceTimersByTime(10);
    expect(first.current()).toBe(1);
    expect(second.current()).toBe(0);
    const afterFirst = hits();
    if (instrumented) expect(afterFirst).toBeGreaterThan(before);
    else expect(afterFirst).toBe(0);
    expect(second.bump()).toBe(1);
    if (instrumented) expect(hits()).toBeGreaterThan(afterFirst);
    else expect(hits()).toBe(0);
  });

  test('real config and Discovery bridges stay fresh after preparation is warm', () => {
    const first = freshConfigPage();
    const second = freshConfigPage();
    expect(first).not.toBe(second);
    expect(first.handleDiscoveryRequestError).not.toBe(second.handleDiscoveryRequestError);
    const discovery = freshDiscoveryHelpers();
    const fresh = freshDiscoveryHelpers();
    expect(discovery).not.toBe(fresh);
    expect(discovery.setCachedDiscoveryResult).not.toBe(fresh.setCachedDiscoveryResult);
    const data = { Recommendations: [] };
    discovery.setCachedDiscoveryResult(data);
    expect(discovery.getCachedDiscoveryResult()).toBe(data);
    expect(fresh.getCachedDiscoveryResult()).toBeNull();
  });
});

class VisibilityObserver {
  static instances: VisibilityObserver[] = [];
  readonly targets = new Set<Element>();
  active = true;

  constructor(private readonly callback: IntersectionObserverCallback) {
    VisibilityObserver.instances.push(this);
  }

  observe(target: Element) { this.targets.add(target); }
  disconnect() { this.active = false; }

  show() {
    if (!this.active) return;
    this.showQueued();
  }

  showQueued() {
    const entries = Array.from(this.targets, target => ({ target, isIntersecting: true, intersectionRatio: 1 }) as IntersectionObserverEntry);
    this.callback(entries, this as unknown as IntersectionObserver);
  }
}

describe('Discovery delivery-bound impressions', () => {
  let ui: UiBridge;
  let host: HTMLElement;
  let calls: AjaxCall[];

  beforeEach(() => {
    document.body.innerHTML = '';
    window.location.hash = '#/home';
    calls = ajaxRouter({ '/Impressions': undefined });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    VisibilityObserver.instances = [];
    vi.stubGlobal('IntersectionObserver', VisibilityObserver);
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('visible');
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ x: 0, y: 0, left: 0, top: 0, right: 100, bottom: 100, width: 100, height: 100, toJSON: () => ({}) });
    ui = freshDiscoveryHelpers();
    host = document.createElement('div');
    document.body.appendChild(host);
  });

  afterEach(() => {
    delete (window as any).JellyfinHelperTabs;
    vi.clearAllTimers();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  function render(deliveryId: string | undefined, ids = [1], expiresAt?: string, overrides: Record<string, unknown> = {}) {
    ui.renderCards(host, {
      DeliveryId: deliveryId,
      DeliveryExpiresAtUtc: expiresAt,
      Recommendations: ids.map(TmdbId => ({ TmdbId, MediaType: 'movie', Title: `Movie ${TmdbId}`, Score: 0.7, Genres: ['Drama'], AlreadyRequested: false, AvailabilityVerified: true, ...overrides })),
    });
  }

  async function show() {
    VisibilityObserver.instances.at(-1)!.show();
    vi.advanceTimersByTime(1);
    await flush();
  }

  function posts() { return calls.filter(call => call.url.endsWith('/Impressions')); }

  function freshDelivery(overrides: Record<string, unknown> = {}) {
    return { DeliveryId: SECOND, DeliveryExpiresAtUtc: new Date(Date.now() + 300_000).toISOString(),
      Recommendations: [{ TmdbId: 1, MediaType: 'movie', Title: 'Movie 1', Score: 0.7, Genres: ['Drama'], AlreadyRequested: false, AvailabilityVerified: true, ...overrides }] };
  }

  test.each(['own', 'trakt', 'trending'])('visible empty deferred %s gets one automatic recheck after the existing empty window', async source => {
    const gridHost = await mountTabs();
    if (source !== 'own') switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My' + (source === 'own' ? '' : '/Trakt' + (source === 'trending' ? '/Trending' : ''));
    const pending = deferGets(endpoint);
    const load = source === 'own' ? ui.renderOwnTab : source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending;
    load(gridHost, true);
    const empty = { Recommendations: [], RefreshDeferred: true };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: empty } : empty);
    await flush();
    expect(gridHost.querySelector('.jfh-discovery-card')).toBeNull();
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).not.toBeNull();
    expect(gridHost.textContent).toContain('We will check again automatically shortly.');
    await vi.advanceTimersByTimeAsync(14999);
    expect(pending).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(pending).toHaveLength(2);
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).not.toBeNull();
    expect(gridHost.querySelector('.jfh-discovery-spinner')).toBeNull();
    expect(gridHost.textContent).toContain('We will check again automatically shortly.');
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] };
    pending[1].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect((gridHost.querySelector('[data-tmdb="9"]') as any)._jfhDeliveryId).toBe(SECOND);
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
    expect(pending).toHaveLength(2);
  });

  test('repeated empty deferred renders neither postpone the timer nor start an automatic retry loop', async () => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    const empty = { Recommendations: [], RefreshDeferred: true };
    pending[0].resolve(empty);
    await flush();
    await vi.advanceTimersByTimeAsync(10000);
    ui.renderCards(host, empty);
    ui.renderCards(host, empty);
    await vi.advanceTimersByTimeAsync(5000);
    expect(pending).toHaveLength(2);
    pending[1].resolve({ ...empty });
    await flush();
    ui.renderCards(host, empty);
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(2);
    expect(host.querySelector('.jfh-discovery-card')).toBeNull();
    expect(host.querySelector('.jfh-discovery-refresh-deferred')).not.toBeNull();
    expect(host.textContent).toContain('Please try again shortly.');
    expect(host.textContent).not.toContain('automatically');
  });

  test('an accepted genuine empty closes a spent episode so a later deferred response gets one new attempt', async () => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    pending[1].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(30000);
    expect(pending).toHaveLength(2);
    ui.renderOwnTab(host, true);
    pending[2].resolve({ Recommendations: [] });
    await flush();
    expect(host.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
    ui.renderOwnTab(host, true);
    pending[3].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(14999);
    expect(pending).toHaveLength(4);
    await vi.advanceTimersByTimeAsync(1);
    expect(pending).toHaveLength(5);
    pending[4].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(5);
  });

  test.each(['initially-away', 'away-before-fire'])('viewport entry re-arms an unused %s deferred attempt at its original deadline', async phase => {
    let visible = phase !== 'initially-away';
    const rect = host.getBoundingClientRect();
    vi.spyOn(host, 'getBoundingClientRect').mockImplementation(() => visible ? rect : { ...rect, top: 2000, bottom: 2100 });
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    expect(host.querySelector('.jfh-discovery-card')).toBeNull();
    await vi.advanceTimersByTimeAsync(10000);
    visible = false;
    VisibilityObserver.instances.filter(observer => observer.targets.has(host)).forEach(observer => observer.show());
    await vi.advanceTimersByTimeAsync(6000);
    expect(pending).toHaveLength(1);
    visible = true;
    VisibilityObserver.instances.filter(observer => observer.targets.has(host)).forEach(observer => observer.show());
    await vi.advanceTimersByTimeAsync(1);
    expect(pending).toHaveLength(2);
    expect(VisibilityObserver.instances.filter(observer => observer.targets.has(host) && observer.active)).toHaveLength(0);
    pending[1].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(2);
  });

  test.each(['source', 'route', 'session'])('deferred viewport observers disconnect on %s teardown and queued callbacks cannot fetch', async boundary => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    const observer = VisibilityObserver.instances.find(observer => observer.targets.has(gridHost) && observer.active)!;
    expect(observer).toBeDefined();
    if (boundary === 'source') switchTab('trending');
    else if (boundary === 'route') { window.history.replaceState(null, '', '#/details?id=1'); ui.syncDiscoveryLifecycle(); }
    else ui.invalidateDiscoveryResult();
    expect(observer.active).toBe(false);
    observer.showQueued();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(1);
  });

  test.each(['own', 'trakt', 'trending'].flatMap(source => ['hidden', 'viewport'].map(boundary => [source, boundary])))('accepted automatic %s cards hidden by %s apply on visible return without a GET', async (source, boundary) => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    if (source !== 'own') switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My' + (source === 'own' ? '' : '/Trakt' + (source === 'trending' ? '/Trending' : ''));
    const pending = deferGets(endpoint);
    (source === 'own' ? ui.renderOwnTab : source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, true);
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: { Recommendations: [], RefreshDeferred: true } } : { Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    let inViewport = false;
    const rect = gridHost.getBoundingClientRect();
    if (boundary === 'hidden') gridHost.hidden = true;
    else vi.spyOn(gridHost, 'getBoundingClientRect').mockImplementation(() => inViewport ? rect : { ...rect, top: 2000, bottom: 2100 });
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9, Genres: ['New genre'] }] };
    pending[1].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBeNull();
    const gets = calls.filter(call => call.method === 'GET').length;
    if (boundary === 'hidden') {
      gridHost.hidden = false;
      ui.syncDiscoveryLifecycle();
    } else {
      inViewport = true;
      VisibilityObserver.instances.filter(observer => observer.targets.has(gridHost)).forEach(observer => observer.show());
    }
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect(gridHost.textContent).toContain('New genre');
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
    expect(pending).toHaveLength(2);
  });

  test.each(['newer', 'detached', 'token', 'source'])('hidden automatic projections cannot replace a %s owner on return', async boundary => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    gridHost.hidden = true;
    pending[1].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9, Genres: ['Obsolete genre'] }] });
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBeNull();
    if (boundary === 'newer') ui.renderCards(gridHost, { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 10, Genres: ['Current genre'] }] });
    else if (boundary === 'detached') gridHost.remove();
    else if (boundary === 'token') (globalThis as any).ApiClient.accessToken = () => 'replacement-token';
    else switchTab('trending');
    gridHost.hidden = false;
    ui.syncDiscoveryLifecycle();
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBeNull();
    expect(gridHost.textContent).not.toContain('Obsolete genre');
    if (boundary === 'newer') expect(gridHost.querySelector('[data-tmdb="10"]')).not.toBeNull();
    if (boundary !== 'token') expect(pending).toHaveLength(2);
  });

  test.each(['genuine-empty', 'retained-nonempty'])('%s results never schedule a deferred automatic recheck', async kind => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve(kind === 'genuine-empty' ? { Recommendations: [], RefreshDeferred: false } : { ...freshDelivery(), RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(1);
    expect(host.querySelector('.jfh-discovery-card') !== null).toBe(kind === 'retained-nonempty');
  });

  test.each(['leave', 'hidden', 'document-hidden', 'inactive', 'detached', 'token', 'user', 'server', 'logout', 'generation'])('a scheduled deferred recheck cannot fetch after %s ownership or visibility changes', async boundary => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    const client = (globalThis as any).ApiClient;
    if (boundary === 'leave') window.history.replaceState(null, '', '#/details?id=1');
    else if (boundary === 'hidden') host.hidden = true;
    else if (boundary === 'document-hidden') vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden');
    else if (boundary === 'inactive') host.classList.add('tabContent');
    else if (boundary === 'detached') host.remove();
    else if (boundary === 'token') client.accessToken = () => 'replacement-token';
    else if (boundary === 'user') client.getCurrentUserId = () => 'replacement-user';
    else if (boundary === 'server') client.getUrl = (path: string) => 'https://replacement.example' + path;
    else if (boundary === 'logout') client.getCurrentUserId = () => '';
    else ui.invalidateDiscoveryResult();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(1);
    expect(host.querySelector('.jfh-discovery-card')).toBeNull();
  });

  test('a foreground own load joins the pending automatic recheck without another GET', async () => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    expect(pending).toHaveLength(2);
    ui.renderOwnTab(host, true);
    expect(pending).toHaveLength(2);
    pending[1].resolve(freshDelivery());
    await flush();
    expect(host.querySelector('[data-tmdb="1"]')).not.toBeNull();
    expect(pending).toHaveLength(2);
  });

  test.each(['trakt', 'trending'])('a completed automatic own GET reconciles full-pool exclusions in the current %s view without another fetch', async source => {
    const gridHost = await mountTabs(true);
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt' + (source === 'trending' ? '/Trending' : '');
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const trakt = { ...freshDelivery(), Recommendations: [4, 9].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) };
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.url === endpoint ? Promise.resolve(source === 'trakt' ? { Linked: true, Result: trakt } : trakt) : response;
    };
    switchTab(source);
    (source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, true);
    await flush();
    switchTab('own');
    await flush();
    calls.length = 0;
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    pending[0].resolve({ Recommendations: [], OwnPoolItemKeys: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    expect(pending).toHaveLength(2);
    switchTab(source);
    const remaining = gridHost.querySelector('[data-tmdb="9"]') as any;
    const receipt = remaining._jfhDeliveryId;
    const expires = remaining._jfhDeliveryExpiresAt;
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    const gets = calls.filter(call => call.method === 'GET').length;
    const own = { ...freshDelivery(), DeliveryId: FIRST, OwnPoolItemKeys: ['movie-4', 'movie-30'],
      Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 30, Title: 'Own only' }] };
    pending[1].resolve(own);
    await flush();
    await vi.advanceTimersByTimeAsync(201);
    expect(gridHost.querySelector('[data-tmdb="4"]')).toBeNull();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBe(remaining);
    expect(remaining._jfhDeliveryId).toBe(receipt);
    expect(remaining._jfhDeliveryExpiresAt).toBe(expires);
    expect((gridHost as any)._jfhDiscoverySource).toBe(source);
    expect(gridHost.querySelector('[data-tmdb="30"]')).toBeNull();
    expect(gridHost.textContent).not.toContain('Own only');
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
    expect(pending).toHaveLength(2);
  });

  test.each(['trakt', 'trending'])('expired own exclusion membership is compared when the live %s pool becomes eligible again', async source => {
    const gridHost = await mountTabs(true);
    switchTab(source);
    await flush();
    const data = { ...freshDelivery(), Recommendations: [4, 9].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) };
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt' + (source === 'trending' ? '/Trending' : '');
    const pending = deferGets(endpoint);
    (source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, true);
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    const remaining = gridHost.querySelector('[data-tmdb="9"]');
    const gets = calls.filter(call => call.method === 'GET').length;
    ui.setCachedDiscoveryResult({ Recommendations: [], OwnPoolItemKeys: ['movie-4'], DeliveryExpiresAtUtc: new Date(Date.now() + 1).toISOString() });
    await vi.advanceTimersByTimeAsync(201);
    expect(ui.getCachedDiscoveryResult()).toBeNull();
    expect(gridHost.querySelector('[data-tmdb="4"]')).toBeNull();
    ui.setCachedDiscoveryResult({ Recommendations: [], OwnPoolItemKeys: [] });
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBe(remaining);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
  });

  test.each(['null', 'same-object'])('distinct successful personal GETs renew the empty cache for %s payloads', async kind => {
    const gridHost = await mountTabs();
    switchTab('trakt');
    await flush();
    const pending = deferGets('/JellyfinHelper/Discovery/My/Trakt');
    const result = kind === 'null' ? null : { Recommendations: [] };
    ui.renderTraktPersonal(gridHost, true);
    pending[0].resolve({ Linked: true, Result: result });
    await flush();
    await vi.advanceTimersByTimeAsync(10000);
    ui.renderTraktPersonal(gridHost, true);
    pending[1].resolve({ Linked: true, Result: result });
    await flush();
    await vi.advanceTimersByTimeAsync(14999);
    ui.renderTraktPersonal(gridHost, false);
    expect(pending).toHaveLength(2);
    expect(gridHost.textContent).toContain('No Trakt recommendations');
    await vi.advanceTimersByTimeAsync(1);
    ui.renderTraktPersonal(gridHost, false);
    expect(pending).toHaveLength(3);
  });

  test('a linked null automatic response takes the accepted genuine empty path, caches it, and ends the retry episode', async () => {
    const gridHost = await mountTabs();
    switchTab('trakt');
    await flush();
    const pending = deferGets('/JellyfinHelper/Discovery/My/Trakt');
    ui.renderTraktPersonal(gridHost, true);
    pending[0].resolve({ Linked: true, Result: { Recommendations: [], RefreshDeferred: true } });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    pending[1].resolve({ Linked: true, Result: null });
    await flush();
    expect(gridHost.textContent).toContain('No Trakt recommendations');
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
    expect(host.querySelector('[data-tab="trakt"]')).not.toBeNull();
    ui.renderTraktPersonal(gridHost, false);
    expect(pending).toHaveLength(2);
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(2);
  });

  test.each([401, 403].flatMap(status => ['foreground', 'preload'].map(stage => [status, stage] as const)))('an authoritative Trakt %s %s denial revokes the other in-flight source and retains the live own grid', async (status, stage) => {
    const gridHost = await mountTabs(true);
    const pending = deferGets();
    if (stage === 'preload') {
      ui.invalidateDiscoveryResult();
      ui.setCachedDiscoveryResult({ ...freshDelivery(), DeliveryId: FIRST });
      ui.renderDiscovery(host, false);
    } else {
      switchTab('trakt');
      ui.renderTraktPersonal(gridHost, true);
      switchTab('trending');
      ui.renderTraktTrending(gridHost, true);
      switchTab('own');
    }
    await flush();
    const ownCard = gridHost.querySelector('[data-tmdb="1"]');
    const observer = (gridHost as any)._jfhImpressionObserver;
    const requestButton = ownCard!.querySelector('[data-jfh-action="request"]') as HTMLButtonElement;
    requestButton.disabled = true;
    const focus = ownCard!.querySelector('[data-jfh-action="poster"]') as HTMLElement;
    focus.focus();
    const personal = pending.find(request => request.url.endsWith('/Trakt'))!;
    const trending = pending.find(request => request.url.endsWith('/Trending'))!;
    personal.reject({ status });
    await flush();
    expect(host.querySelector('.jfh-discovery-tabs')).toBeNull();
    expect(host.querySelector('.jfh-discovery-tab-host')).toBe(gridHost);
    expect(host.querySelector('[data-tmdb="1"]')).toBe(ownCard);
    expect((gridHost as any)._jfhImpressionObserver).toBe(observer);
    expect(document.activeElement).toBe(focus);
    expect(requestButton.disabled).toBe(true);
    trending.resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] });
    await flush();
    expect(host.querySelector('[data-tmdb="9"]')).toBeNull();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => options.url === traktStatusPath ? Promise.resolve({ Linked: true }) : ajax(options);
    ui.renderDiscovery(host, false);
    await flush();
    expect(host.querySelector('[data-tab="trending"]')).not.toBeNull();
    expect(host.querySelector('.jfh-discovery-tab-host')).toBe(gridHost);
    expect(gridHost.querySelector('[data-tmdb="1"]')).toBe(ownCard);
    expect((gridHost as any)._jfhImpressionObserver).toBe(observer);
    expect(document.activeElement).toBe(focus);
    expect(requestButton.disabled).toBe(true);
    expect(host.querySelector('[data-tmdb="9"]')).toBeNull();
  });

  test.each(['deferred', 'empty', 'results'])('cancelling a plain protected dialog applies only the latest %s projection without requesting', async latest => {
    const gridHost = await mountTabs();
    const card = gridHost.querySelector('[data-tmdb="1"]')!;
    const trigger = card.querySelector('[data-jfh-action="request"]')!;
    const pending = deferGets();
    ui.showProfilePopup(1, 'movie', trigger, [{ ServerId: 1, ProfileId: 1, ProfileName: 'Test profile' }]);
    const popup = document.getElementById('jfhDiscoveryPopup')!;
    const focus = document.activeElement;
    ui.renderCards(gridHost, { Recommendations: [], RefreshDeferred: true });
    expect(card.isConnected).toBe(true);
    expect(document.activeElement).toBe(focus);
    ui.renderCards(gridHost, { Recommendations: [], RefreshDeferred: false });
    if (latest === 'deferred') ui.renderCards(gridHost, { Recommendations: [], RefreshDeferred: true });
    if (latest === 'results') ui.renderCards(gridHost, { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9, Genres: ['Latest genre'] }] });
    expect(card.isConnected).toBe(true);
    (popup.querySelector('.jfh-discovery-popup-cancel') as HTMLButtonElement).click();
    await vi.advanceTimersByTimeAsync(201);
    expect(gridHost.querySelector('[data-tmdb="1"]')).toBeNull();
    expect(gridHost.querySelector('[data-tmdb="9"]') !== null).toBe(latest === 'results');
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred') !== null).toBe(latest === 'deferred');
    expect(pending).toHaveLength(0);
    expect(calls.filter(call => call.method === 'POST' && call.url.endsWith('/Request'))).toHaveLength(0);
  });

  test.each(['generation', 'source'])('closing a protected dialog cannot apply an obsolete %s projection', async boundary => {
    const gridHost = await mountTabs();
    const trigger = gridHost.querySelector('[data-tmdb="1"] [data-jfh-action="request"]')!;
    ui.showProfilePopup(1, 'movie', trigger, [{ ServerId: 1, ProfileId: 1, ProfileName: 'Test profile' }]);
    ui.renderCards(gridHost, { Recommendations: [], RefreshDeferred: true });
    expect(gridHost.querySelector('[data-tmdb="1"]')).not.toBeNull();
    if (boundary === 'generation') ui.invalidateDiscoveryResult();
    else switchTab('trending');
    ui.closeDiscoveryPopup(trigger);
    await vi.advanceTimersByTimeAsync(201);
    if (boundary === 'source') {
      expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
      expect((gridHost as any)._jfhDiscoverySource).toBe('trending');
    } else expect(gridHost.querySelector('[data-tmdb="1"]')).not.toBeNull();
  });

  test('switching away cancels the deferred timer without consuming the source automatic attempt', async () => {
    const gridHost = await mountTabs();
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    const empty = { Recommendations: [], RefreshDeferred: true };
    pending[0].resolve(empty);
    await flush();
    await vi.advanceTimersByTimeAsync(10000);
    switchTab('trakt');
    await vi.advanceTimersByTimeAsync(2000);
    expect(pending).toHaveLength(1);
    switchTab('own');
    expect(pending).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(2999);
    expect(pending).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(pending).toHaveLength(2);
    pending[1].resolve({ ...empty });
    await flush();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(2);
    expect(gridHost.textContent).not.toContain('automatically');
  });

  test.each(['before-payload', 'after-queue'])('a modal opened %s blocks automatic work without consuming or extending the source attempt', async phase => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    const popup = document.createElement('div');
    popup.id = 'jfhDiscoveryPopup';
    if (phase === 'before-payload') document.body.appendChild(popup);
    const empty = { Recommendations: [], RefreshDeferred: true };
    pending[0].resolve(empty);
    await flush();
    if (phase === 'after-queue') {
      expect(host.textContent).toContain('We will check again automatically shortly.');
      await vi.advanceTimersByTimeAsync(10000);
      document.body.appendChild(popup);
      await vi.advanceTimersByTimeAsync(5000);
    } else await vi.advanceTimersByTimeAsync(15000);
    expect(pending).toHaveLength(1);
    expect(host.textContent).not.toContain('automatically');
    for (let render = 0; render < 3; render++) ui.renderCards(host, empty);
    await vi.advanceTimersByTimeAsync(1000);
    expect(pending).toHaveLength(1);
    expect(popup.isConnected).toBe(true);
    popup.remove();
    ui.renderCards(host, empty);
    await vi.advanceTimersByTimeAsync(1);
    expect(pending).toHaveLength(2);
    expect(host.querySelector('.jfh-discovery-card')).toBeNull();
    pending[1].resolve({ ...empty });
    await flush();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(2);
    expect(host.textContent).not.toContain('automatically');
  });

  test.each(['trakt', 'trending'])('genuine empty %s uses its source message instead of claiming a scheduled task is required', async source => {
    const gridHost = await mountTabs();
    switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt' + (source === 'trending' ? '/Trending' : '');
    const pending = deferGets(endpoint);
    (source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, true);
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: { Recommendations: [] } } : { Recommendations: [] });
    await flush();
    expect(gridHost.textContent).toContain('No Trakt recommendations are currently available. Try again later.');
    expect(gridHost.textContent).not.toContain('scheduled task');
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(1);
  });

  test('a deferred payload cached before activation keeps its acquisition deadline', async () => {
    host.classList.add('tabContent');
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    expect(host.textContent).not.toContain('automatically');
    await vi.advanceTimersByTimeAsync(10000);
    host.classList.add('is-active');
    ui.renderOwnTab(host, false);
    expect(host.textContent).toContain('We will check again automatically shortly.');
    await vi.advanceTimersByTimeAsync(4999);
    expect(pending).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(pending).toHaveLength(2);
  });

  test.each(['hidden', 'token', 'generation'])('a pending automatic response respects %s changes before publication or rendering', async boundary => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    expect(pending).toHaveLength(2);
    if (boundary === 'hidden') host.hidden = true;
    else if (boundary === 'token') (globalThis as any).ApiClient.accessToken = () => 'replacement-token';
    else ui.invalidateDiscoveryResult();
    pending[1].resolve(freshDelivery());
    await flush();
    expect(host.querySelector('.jfh-discovery-card')).toBeNull();
    if (boundary === 'hidden') expect(ui.getCachedDiscoveryResult()?.DeliveryId).toBe(SECOND);
    else expect(ui.getCachedDiscoveryResult()).toBeNull();
    await vi.advanceTimersByTimeAsync(60000);
    expect(pending).toHaveLength(2);
  });

  test.each(['hidden', 'detached', 'source'].flatMap(boundary => [401, 403].map(status => [boundary, status] as const)))('an owned automatic %s-view denial %s revokes current Discovery access without rendering the old view', async (boundary, status) => {
    const gridHost = await mountTabs();
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    expect(pending).toHaveLength(2);
    if (boundary === 'hidden') gridHost.hidden = true;
    else if (boundary === 'detached') gridHost.remove();
    else switchTab('trakt');
    const current = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] };
    ui.setCachedDiscoveryResult(current);
    expect(ui.getCachedDiscoveryResult()).toBe(current);
    const content = gridHost.firstElementChild;
    const cards = Array.from(gridHost.querySelectorAll('.jfh-discovery-card'));
    pending[1].reject({ status });
    await flush();
    expect(ui.getCachedDiscoveryResult()).toBeNull();
    expect(gridHost.firstElementChild).toBe(content);
    expect(Array.from(gridHost.querySelectorAll('.jfh-discovery-card'))).toEqual(cards);
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBeNull();
    const count = calls.length;
    ui.bootstrapDiscovery();
    await flush();
    expect(calls).toHaveLength(count);
    expect(pending).toHaveLength(2);
  });

  test.each(['token', 'generation'])('an obsolete automatic denial cannot revoke the replacement %s owner cache', async boundary => {
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(host, true);
    pending[0].resolve({ Recommendations: [], RefreshDeferred: true });
    await flush();
    await vi.advanceTimersByTimeAsync(15000);
    expect(pending).toHaveLength(2);
    if (boundary === 'token') (globalThis as any).ApiClient.accessToken = () => 'replacement-token';
    else ui.invalidateDiscoveryResult();
    const current = freshDelivery();
    ui.setCachedDiscoveryResult(current);
    const before = host.innerHTML;
    pending[1].reject({ status: 403 });
    await flush();
    expect(ui.getCachedDiscoveryResult()).toBe(current);
    expect(host.innerHTML).toBe(before);
    expect(pending).toHaveLength(2);
  });

  async function mountTabs(trackPanel = false) {
    const root = '/JellyfinHelper/Discovery/My';
    const own = { ...freshDelivery(), DeliveryId: FIRST };
    const personal = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 2, Title: 'Personal' }] };
    const trending = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 3, Title: 'Trending' }] };
    calls = ajaxRouter({ [root]: own, [root + '/Trakt']: { Linked: true, Result: personal }, [root + '/Trakt/Trending']: trending, '/Impressions': undefined });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    if (trackPanel) {
      const registry = { mount: (_panel: HTMLElement) => {}, refresh: vi.fn(), register: (_id: string, _title: string, mount: (panel: HTMLElement) => void) => { registry.mount = mount; } };
      (window as any).JellyfinHelperTabs = registry;
      ui.bootstrapDiscovery();
      await flush(30);
      registry.mount(host);
    } else ui.renderDiscovery(host, true);
    await flush();
    calls.length = 0;
    return host.querySelector('.jfh-discovery-tab-host') as HTMLElement;
  }

  function switchTab(source: string) {
    (host.querySelector(`[data-tab="${source}"]`) as HTMLButtonElement).click();
  }

  function deferGets(endpoint?: string) {
    const pending: { url: string; resolve: (data: unknown) => void; reject: (error: unknown) => void }[] = [];
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'GET' && (!endpoint || options.url === endpoint) ? new Promise((resolve, reject) => { pending.push({ url: options.url, resolve, reject }); }) : response;
    };
    return pending;
  }

  async function mountUnlinkedTrending() {
    await mountTabs();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.url === traktStatusPath ? Promise.resolve({ Linked: false, Result: null }) : response;
    };
    ui.renderTraktNotLinked(host.querySelector('.jfh-discovery-tab-host'));
    ui.renderDiscovery(host, false);
    await flush();
    switchTab('trending');
    await flush();
    calls.length = 0;
    return host.querySelector('.jfh-discovery-tab-host') as HTMLElement;
  }

  test.each(['trakt', 'trending'])('a deferred %s refresh keeps delivered cards and marks their old result explicitly', async source => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab(source);
    await flush();
    const originalCard = gridHost.querySelector('.jfh-discovery-card');
    const generated = '2026-12-17T07:00:00Z';
    const id = source === 'trakt' ? 2 : 3;
    const data = { ...freshDelivery(), GeneratedAt: generated, RefreshDeferred: true,
      Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: id, Title: source === 'trakt' ? 'Personal' : 'Trending' }] };
    ui.renderCards(gridHost, data);
    expect(gridHost.querySelector('.jfh-discovery-card')).toBe(originalCard);
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')?.textContent).toMatch(/last available/i);
    expect(gridHost.textContent).not.toContain('No suggestions available');
    expect(data.GeneratedAt).toBe(generated);
    ui.renderCards(gridHost, { ...data, RefreshDeferred: false,
      Recommendations: [...data.Recommendations, { ...freshDelivery().Recommendations[0], TmdbId: 9 }] });
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
    expect(gridHost.querySelectorAll('.jfh-discovery-card')).toHaveLength(2);
  });

  test.each(['trakt', 'trending'])('a deferred %s response without safe old cards is not presented as an empty Trakt list', async source => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab(source);
    await flush();
    ui.renderCards(gridHost, { RefreshDeferred: true, Recommendations: [] });
    expect(gridHost.querySelectorAll('.jfh-discovery-card')).toHaveLength(0);
    expect(gridHost.textContent).toMatch(/temporarily deferred/i);
    expect(gridHost.textContent).not.toContain('No suggestions available');
    expect(gridHost.textContent).not.toContain('next scheduled task');
    expect(calls.filter(call => call.method === 'POST' && call.url.endsWith('/Request'))).toHaveLength(0);
  });

  test.each(['trakt', 'trending'])('a deferred %s result cannot restore an already consumed card', async source => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab(source);
    await flush();
    const id = source === 'trakt' ? 2 : 3;
    ui.consumeDiscoveryItem(id, 'movie');
    ui.renderCards(gridHost, { ...freshDelivery(), RefreshDeferred: true,
      Recommendations: [id, 9].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) });
    await vi.advanceTimersByTimeAsync(300);
    expect(gridHost.querySelector(`[data-tmdb="${id}"]`)).toBeNull();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).not.toBeNull();
  });

  test.each([false, true])('confirmed unlink cannot restore a cached personal result while global Trending remains available, deferred=%s', async deferred => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab('trakt');
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt';
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let linked = true;
    client.ajax = (options: any) => options.url === traktStatusPath
      ? Promise.resolve({ Linked: linked, Result: null }) : options.url === endpoint
      ? Promise.resolve({ Linked: linked, Result: linked ? { ...freshDelivery(), RefreshDeferred: deferred,
        Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 2 }] } : null })
      : ajax(options);
    ui.renderTraktPersonal(gridHost, true);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="2"]')).not.toBeNull();
    linked = false;
    ui.renderTraktPersonal(gridHost, true);
    await flush();
    ui.renderTraktPersonal(gridHost, false);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="2"]')).toBeNull();
    expect(gridHost.textContent).toContain('not linked');
    switchTab('trending');
    await flush();
    expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="3"]')).not.toBeNull();
    linked = true;
    ui.renderDiscovery(host, false);
    await flush();
    expect(host.querySelector('[data-tab="trakt"]')).not.toBeNull();
    switchTab('trakt');
    await flush();
    expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="2"]')).not.toBeNull();
  });

  test.each([false, true].flatMap(linked => [false, true].map(remount => [linked, remount] as const)))(
    'a personal renewal reporting unlinked preserves Trending on same-user remount, linked=%s, remount=%s', async (linked, remount) => {
      const gridHost = await mountTabs(true);
      switchTab('trakt');
      await flush();
      const client = (globalThis as any).ApiClient;
      const ajax = client.ajax;
      client.ajax = (options: any) => options.url === '/JellyfinHelper/Discovery/My/Trakt'
        ? Promise.resolve({ Linked: false, Result: null }) : ajax(options);
      ui.renderTraktPersonal(gridHost, true);
      await flush();
      expect(gridHost.querySelector('[data-tmdb="2"]')).toBeNull();
      expect(gridHost.textContent).toContain('not linked');
      switchTab('trending');
      await flush();
      expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
      const pending = deferGets(traktStatusPath);
      if (remount) {
        host.remove();
        host = document.createElement('div');
        document.body.appendChild(host);
      }
      ui.renderDiscovery(host, false);
      expect(pending).toHaveLength(1);
      expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
      expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="3"]')).not.toBeNull();
      pending[0].resolve({ Linked: linked, Result: null });
      await flush();
      expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
      expect(host.querySelector('[data-tab="trakt"]') !== null).toBe(linked);
      expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="3"]')).not.toBeNull();
    },
  );

  test('a negative same-user link probe expires so a later mount detects relinking', async () => {
    await mountTabs(true);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let linked = false;
    let probes = 0;
    client.ajax = (options: any) => {
      if (options.url !== traktStatusPath) return ajax(options);
      probes++;
      return Promise.resolve({ Linked: linked, Result: null });
    };
    ui.renderTraktNotLinked(host.querySelector('.jfh-discovery-tab-host'));
    ui.renderDiscovery(host, false);
    await flush();
    expect(host.querySelector('[data-tab="trakt"]')).toBeNull();
    expect(probes).toBe(1);
    linked = true;
    await vi.advanceTimersByTimeAsync(15001);
    ui.renderDiscovery(host, false);
    await flush();
    expect(probes).toBe(2);
    expect(host.querySelector('[data-tab="trakt"]')).not.toBeNull();
  });

  test.each([false, true].flatMap(linked => [false, true].map(remount => [linked, remount] as const)))(
    'a negative link recheck preserves the same-session Trending selection while pending and after linked=%s, remount=%s', async (linked, remount) => {
      const gridHost = await mountUnlinkedTrending();
      const card = gridHost.querySelector('[data-tmdb="3"]');
      const pending = deferGets(traktStatusPath);
      await vi.advanceTimersByTimeAsync(15001);
      if (remount) {
        host.remove();
        host = document.createElement('div');
        document.body.appendChild(host);
      }
      ui.renderDiscovery(host, false);
      ui.renderDiscovery(host, false);
      expect(pending).toHaveLength(1);
      expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
      expect(host.querySelector('[data-tab="trakt"]')).toBeNull();
      expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="3"]')).not.toBeNull();
      if (!remount) expect(host.querySelector('[data-tmdb="3"]')).toBe(card);
      pending[0].resolve({ Linked: linked, Result: null });
      await flush();
      expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
      expect(host.querySelector('[data-tab="trakt"]') !== null).toBe(linked);
      expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="3"]')).not.toBeNull();
      ui.renderDiscovery(host, false);
      await flush();
      expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
      expect(pending).toHaveLength(1);
      expect(calls.filter(call => call.method === 'GET' && call.url === '/JellyfinHelper/Discovery/My')).toHaveLength(0);
    },
  );

  test('an account change still resets Trending before the replacement account link probe completes', async () => {
    await mountUnlinkedTrending();
    const pending = deferGets(traktStatusPath);
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-2';
    ui.renderDiscovery(host, false);
    expect(pending).toHaveLength(1);
    expect(host.querySelector('.jfh-discovery-tabs')).toBeNull();
    expect(host.querySelector('[data-tmdb="3"]')).toBeNull();
    pending[0].resolve({ Linked: false, Result: null });
    await flush();
    expect(host.querySelector('[data-tab="own"]')?.getAttribute('aria-selected')).toBe('true');
    expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('false');
    expect(host.querySelector('.jfh-discovery-tab-host [data-tmdb="1"]')).not.toBeNull();
  });

  test('unknown status for a replacement account cannot borrow Trending and retries next mount', async () => {
    await mountUnlinkedTrending();
    const pending = deferGets(traktStatusPath);
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-2';
    ui.renderDiscovery(host, false);
    expect(pending).toHaveLength(1);
    expect(host.querySelector('.jfh-discovery-tabs')).toBeNull();
    expect(host.querySelector('[data-tmdb="3"]')).toBeNull();
    pending[0].reject({ status: 503 });
    await flush();
    expect(host.querySelector('.jfh-discovery-tabs')).toBeNull();
    expect(host.querySelector('[data-tmdb="3"]')).toBeNull();
    ui.renderDiscovery(host, false);
    expect(pending).toHaveLength(2);
    pending[1].resolve({ Linked: false, Result: null });
    await flush();
    expect(host.querySelector('[data-tab="own"]')?.getAttribute('aria-selected')).toBe('true');
    expect(host.querySelector('[data-tab="trakt"]')).toBeNull();
  });

  test.each([401, 403])('a same-user link recheck still resets Trending on access denied, status=%s', async status => {
    await mountUnlinkedTrending();
    const pending = deferGets(traktStatusPath);
    await vi.advanceTimersByTimeAsync(15001);
    ui.renderDiscovery(host, false);
    expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
    pending[0].reject({ status });
    await flush();
    expect(host.querySelector('.jfh-discovery-tabs')).toBeNull();
    expect(host.querySelector('[data-tmdb="3"]')).toBeNull();
    expect(host.querySelector('[data-tmdb="1"]')).not.toBeNull();
  });

  test.each(['timeout', 'unknown', 'network'])('a same-user %s status preserves Trending and retries next mount', async outcome => {
    const gridHost = await mountUnlinkedTrending();
    const card = gridHost.querySelector('[data-tmdb="3"]');
    const pending = deferGets(traktStatusPath);
    await vi.advanceTimersByTimeAsync(15001);
    ui.renderDiscovery(host, false);
    expect(pending).toHaveLength(1);
    if (outcome === 'timeout') await vi.advanceTimersByTimeAsync(12000);
    else pending[0].reject(outcome === 'unknown' ? { status: 503 } : new Error('offline'));
    await flush();
    expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
    expect(host.querySelector('[data-tmdb="3"]')).toBe(card);
    expect(host.querySelector('[data-tab="trakt"]')).toBeNull();
    if (outcome === 'timeout') {
      pending[0].resolve({ Linked: true, Result: null });
      await flush();
      expect(host.querySelector('[data-tab="trakt"]')).toBeNull();
    }
    ui.renderDiscovery(host, false);
    expect(pending).toHaveLength(2);
    expect(host.querySelector('[data-tmdb="3"]')).toBe(card);
    pending[1].resolve({ Linked: true, Result: null });
    await flush();
    expect(host.querySelector('[data-tab="trending"]')?.getAttribute('aria-selected')).toBe('true');
    expect(host.querySelector('[data-tab="trakt"]')).not.toBeNull();
    expect(host.querySelector('[data-tmdb="3"]')).not.toBeNull();
  });

  test.each(['own', 'trakt', 'trending'].flatMap(source => ['consuming', 'dialog'].flatMap(protection =>
    ['deferred', 'empty', 'results'].map(latest => [source, protection, latest]))))(
    'a protected %s card (%s) shows deferred status immediately and reconciles the latest %s state', async (source, protection, latest) => {
      const gridHost = await mountTabs();
      if (source !== 'own') switchTab(source);
      await flush();
      const id = source === 'own' ? 1 : source === 'trakt' ? 2 : 3;
      const card = gridHost.querySelector(`[data-tmdb="${id}"]`)!;
      const scope = gridHost.querySelector('.jfh-discovery-container')!;
      const client = (globalThis as any).ApiClient;
      const ajax = client.ajax;
      client.ajax = (options: any) => {
        const response = ajax(options);
        return options.type === 'POST' && options.url.endsWith('/Request') ? Promise.resolve({ Success: true }) : response;
      };
      const pending = deferGets();
      const trigger = card.querySelector('[data-jfh-action="request"]')!;
      ui.submitRequest(id, 'movie', null, null, null, trigger);
      if (protection === 'dialog') ui.showProfilePopup(id, 'movie', trigger, [{ ServerId: 1, ProfileId: 1, ProfileName: 'Test profile' }]);
      await flush();
      const popup = document.getElementById('jfhDiscoveryPopup');
      const focused = document.activeElement;
      expect(protection === 'consuming' ? (card as any)._jfhConsuming : (window as any).JellyfinHelperUi.ownsDialogTrigger(card)).toBe(true);
      ui.renderCards(gridHost, { RefreshDeferred: true, Recommendations: [] });
      expect(card.isConnected).toBe(true);
      expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')?.textContent).toMatch(/last available/i);
      expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')?.getAttribute('role')).toBe('status');
      expect(document.getElementById('jfhDiscoveryPopup')).toBe(popup);
      expect(document.activeElement).toBe(focused);
      ui.renderCards(gridHost, { RefreshDeferred: false, Recommendations: [] });
      expect(card.isConnected).toBe(true);
      expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
      if (latest === 'deferred') ui.renderCards(gridHost, { RefreshDeferred: true, Recommendations: [] });
      if (latest === 'results') ui.renderCards(gridHost, { ...freshDelivery(), RefreshDeferred: false,
        Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] });
      if (popup) (popup.querySelector('.jfh-discovery-popup-cancel') as HTMLButtonElement).click();
      await vi.advanceTimersByTimeAsync(protection === 'dialog' ? 201 : 5300);
      expect(card.isConnected).toBe(false);
      expect(pending).toHaveLength(1);
      ui.checkEmptyDiscoveryState(scope);
      if (latest === 'deferred') {
        expect(gridHost.textContent).toMatch(/temporarily deferred/i);
        expect(gridHost.textContent).not.toContain('No suggestions available');
        expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).not.toBeNull();
      } else {
        expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
        if (latest === 'empty') expect(gridHost.textContent).toContain(source === 'own' ? 'No suggestions available' : 'No Trakt recommendations are currently available');
        else expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
      }
      const data = { ...freshDelivery(), RefreshDeferred: false, Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 10 }] };
      pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
      await flush();
      expect(gridHost.querySelector('[data-tmdb="10"]')).not.toBeNull();
      expect(gridHost.querySelector('.jfh-discovery-refresh-deferred')).toBeNull();
      expect(calls.filter(call => call.method === 'POST' && call.url.endsWith('/Request'))).toHaveLength(1);
    },
  );

  test.each(['success', 'failure'])('a permission %s after an unrelated mutation restores the pending button without submitting', async outcome => {
    render(FIRST, [1, 2]);
    const pending = deferGets();
    const button = host.querySelector('[data-tmdb="1"] [data-jfh-action="request"]') as HTMLButtonElement;
    ui.handleRequest({ currentTarget: button });
    expect(button.disabled).toBe(true);
    ui.consumeDiscoveryItem(2, 'movie');
    if (outcome === 'success') pending[0].resolve({ CanRequest: true, Profiles: [] });
    else pending[0].reject({ status: 503 });
    await flush();
    expect(button.disabled).toBe(false);
    expect(button.textContent).toBe('Request');
    expect((host.querySelector('[data-tmdb="1"] [data-jfh-action="dismiss"]') as HTMLElement).style.display).toBe('');
    expect(calls.filter(call => call.method === 'POST')).toHaveLength(0);
  });

  test.each(['trakt', 'route', 'replacement'])('permission completion cannot open a profile popup from a stale %s view', async change => {
    const gridHost = await mountTabs();
    const pending = deferGets();
    const button = gridHost.querySelector('[data-jfh-action="request"]') as HTMLButtonElement;
    ui.handleRequest({ currentTarget: button });
    if (change === 'trakt') switchTab('trakt');
    else if (change === 'route') {
      window.location.hash = '#/details?id=1';
      ui.syncDiscoveryLifecycle();
    } else gridHost.innerHTML = '<p>Replacement view</p>';
    pending[0].resolve({ CanRequest: true, Profiles: [{ ServerId: 1, ProfileId: 1 }, { ServerId: 1, ProfileId: 2 }] });
    await flush();
    expect(document.getElementById('jfhDiscoveryPopup')).toBeNull();
    expect(calls.filter(call => call.method === 'POST')).toHaveLength(0);
  });

  test('permission failure from a stale view cannot auto-submit with defaults', async () => {
    const gridHost = await mountTabs();
    const pending = deferGets();
    ui.handleRequest({ currentTarget: gridHost.querySelector('[data-jfh-action="request"]') });
    switchTab('trending');
    pending[0].reject({ status: 503 });
    await flush();
    expect(calls.filter(call => call.method === 'POST')).toHaveLength(0);
  });

  test.each(['user', 'token', 'client'])('permission completion cannot finalize or submit across a changed %s', async change => {
    render(FIRST);
    const pending = deferGets();
    const button = host.querySelector('[data-jfh-action="request"]') as HTMLButtonElement;
    ui.handleRequest({ currentTarget: button });
    const client = (globalThis as any).ApiClient;
    if (change === 'user') client.getCurrentUserId = () => 'user-2';
    else if (change === 'token') client.accessToken = () => 'replacement-token';
    else (globalThis as any).ApiClient = { ...client };
    pending[0].resolve({ CanRequest: true, Profiles: [] });
    await flush();
    expect(button.disabled).toBe(true);
    expect(calls.filter(call => call.method === 'POST')).toHaveLength(0);
  });

  test('an older permission callback cannot finalize a newer pending permission request', async () => {
    render(FIRST);
    const pending = deferGets();
    const button = host.querySelector('[data-jfh-action="request"]') as HTMLButtonElement;
    ui.fetchPermissionsAndRequest(1, 'movie', button);
    ui.fetchPermissionsAndRequest(1, 'movie', button);
    pending[0].resolve({ CanRequest: false });
    await flush();
    expect(button.disabled).toBe(true);
    expect(button.textContent).toBe('Requesting...');
    pending[1].resolve({ CanRequest: false });
    await flush();
    expect(button.disabled).toBe(false);
    expect(button.textContent).toBe('Failed');
  });

  test('same-panel home navigation renews observation without requiring registry activation', async () => {
    const gridHost = await mountTabs();
    ui.syncDiscoveryLifecycle();
    await flush();
    const old = VisibilityObserver.instances.at(-1)!;
    const refresh = vi.fn();
    (window as any).JellyfinHelperTabs = { refresh };
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    const current = VisibilityObserver.instances.at(-1)!;
    expect(refresh).toHaveBeenCalledOnce();
    expect(current).not.toBe(old);
    expect(old.active).toBe(false);
    expect((gridHost as any)._jfhImpressionObserver).toBe(current);
    old.showQueued();
    await show();
    expect(posts()).toHaveLength(1);
    delete (window as any).JellyfinHelperTabs;
  });

  test('a coalesced background response repaints the replacement own host in the same visit', async () => {
    render(FIRST);
    ui.setCachedDiscoveryResult({ ...freshDelivery(), DeliveryId: FIRST });
    const pending = deferGets();
    ui.renderOwnTab(host, false);
    const old = host;
    host = document.createElement('div');
    document.body.appendChild(host);
    old.remove();
    ui.renderOwnTab(host, false);
    expect(pending).toHaveLength(1);
    pending[0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    expect(host.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect((host.querySelector('[data-tmdb="4"]') as any)._jfhDeliveryId).toBe(SECOND);
  });

  test('a new own visit shares background work and owns its current render callback', async () => {
    const gridHost = await mountTabs();
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.maybeRefreshInBackground(gridHost);
    switchTab('trakt');
    switchTab('own');
    expect(pending).toHaveLength(1);
    pending[0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    expect(pending).toHaveLength(1);
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect((gridHost.querySelector('[data-tmdb="4"]') as any)._jfhDeliveryId).toBe(SECOND);
    ui.renderOwnTab(gridHost, false);
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
  });

  test('rejected receipt history is bounded without reviving cached or visible evidence', async () => {
    render(FIRST);
    ui.setCachedDiscoveryResult({ ...freshDelivery(), DeliveryId: FIRST });
    ui.rememberInvalidDiscoveryDelivery(FIRST);
    for (let i = 2; i <= 129; i++) ui.rememberInvalidDiscoveryDelivery(`00000000-0000-0000-0000-${String(i).padStart(12, '0')}`);
    expect(ui.traktCacheFresh(ui.makeTraktCacheEntry({ ...freshDelivery(), DeliveryId: FIRST }, 'user-1'))).toBe(true);
    expect(ui.traktCacheFresh(ui.makeTraktCacheEntry({ ...freshDelivery(), DeliveryId: SECOND }, 'user-1'))).toBe(false);
    expect(ui.getCachedDiscoveryResult()).toBeNull();
    const pending = deferGets();
    await show();
    expect(pending).toHaveLength(1);
    expect(posts()).toHaveLength(0);
  });

  test('a late same-session 400 retains token rejection without refreshing the newly selected source', async () => {
    const gridHost = await mountTabs();
    let reject!: (error: unknown) => void;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise((_, fail) => { reject = fail; }) : response;
    };
    await show();
    switchTab('trakt');
    const gets = calls.filter(call => call.method === 'GET').length;
    reject({ status: 400, responseJSON: { Message: 'No matching recent discovery delivery.' } });
    await flush();
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
    expect(ui.getCachedDiscoveryResult()).toBeNull();
    expect((gridHost.querySelector('[data-tmdb="2"]') as any)._jfhDeliveryId).toBe(SECOND);
  });

  test.each(['request', 'dismiss'])('a delayed %s removal cannot refill a later visit to the same source', async action => {
    const gridHost = await mountTabs();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? Promise.resolve({ Success: true }) : response;
    };
    const button = gridHost.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(1, 'movie', null, null, null, button);
    else ui.executeDismiss(1, 'movie', button);
    await flush();
    if (action === 'request') vi.advanceTimersByTime(5000);
    switchTab('trakt');
    switchTab('own');
    await flush();
    const gets = calls.filter(call => call.method === 'GET').length;
    await vi.advanceTimersByTimeAsync(300);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
  });

  test('navigation takes over consumed-card refill without allowing the old request timer to repeat it', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    calls.length = 0;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.url.endsWith('/Request')) return Promise.resolve({ Success: true });
      return options.url === root ? Promise.resolve({ ...freshDelivery(), Recommendations: [2, 3].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) }) : response;
    };
    ui.renderCards(gridHost, { DeliveryId: FIRST, Recommendations: [1, 2].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) });
    ui.submitRequest(1, 'movie', null, null, null, host.querySelector('[data-jfh-action="request"]'));
    await flush();
    window.location.hash = '#/details';
    ui.syncDiscoveryLifecycle();
    window.location.hash = '#/home';
    ui.syncDiscoveryLifecycle();
    await flush();
    expect(host.querySelector('[data-tmdb="1"]')).toBeNull();
    const gets = calls.filter(call => call.method === 'GET').length;
    expect(calls.filter(call => call.method === 'GET' && call.url === root)).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(5300);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
    expect(host.querySelector('[data-tmdb="2"]')).not.toBeNull();
  });

  test.each(['trakt', 'trending'])('a late own response cannot overwrite the active %s grid', async source => {
    const gridHost = await mountTabs();
    const pending = deferGets();
    ui.renderOwnTab(gridHost, true);
    switchTab(source);
    const before = gridHost.innerHTML;
    pending[0].resolve({ ...freshDelivery(), Recommendations: [] });
    await flush();
    expect(gridHost.innerHTML).toBe(before);
    expect((gridHost as any)._jfhDiscoverySource).toBe(source);
    expect(ui.getCachedDiscoveryResult().Recommendations).toEqual([]);
  });

  test.each(['trakt', 'trending'].flatMap(source => ['success', 'failure'].map(outcome => [source, outcome])))('a shared late %s %s cannot empty the own grid', async (source, outcome) => {
    const gridHost = await mountTabs();
    switchTab(source);
    await flush();
    const endpoint = source === 'trakt' ? '/JellyfinHelper/Discovery/My/Trakt' : '/JellyfinHelper/Discovery/My/Trakt/Trending';
    const pending = deferGets(endpoint);
    const load = source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending;
    load(gridHost, true);
    switchTab('own');
    switchTab(source);
    load(gridHost, true);
    switchTab('own');
    expect(pending).toHaveLength(1);
    if (outcome === 'success') pending[0].resolve(source === 'trakt' ? { Linked: true, Result: { Recommendations: [] } } : { Recommendations: [] });
    else pending[0].reject({ status: 403 });
    await flush();
    expect(gridHost.querySelector('[data-tmdb="1"]')).not.toBeNull();
    expect(gridHost.querySelector('.jfh-discovery-msg')).toBeNull();
    expect((gridHost as any)._jfhDiscoverySource).toBe('own');
    expect(host.querySelectorAll('.jfh-discovery-tab')).toHaveLength(3);
  });

  test.each(['trakt', 'trending'])('cold %s callers in one visit share the successful foreground response', async source => {
    const gridHost = await mountTabs();
    switchTab(source);
    await flush();
    const endpoint = source === 'trakt' ? '/JellyfinHelper/Discovery/My/Trakt' : '/JellyfinHelper/Discovery/My/Trakt/Trending';
    const pending = deferGets(endpoint);
    const load = source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending;
    load(gridHost, true);
    load(gridHost, true);
    expect(pending).toHaveLength(1);
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect(gridHost.querySelector('.jfh-discovery-error')).toBeNull();
  });

  test.each(['success', 'failure'])('same-delivery impression stays single-flight across observer replacement until %s', async outcome => {
    render(FIRST);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const pending: { resolve: (data: unknown) => void; reject: (error: unknown) => void }[] = [];
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise((resolve, reject) => pending.push({ resolve, reject })) : response;
    };
    await show();
    expect(posts()).toHaveLength(1);
    ui.observeVisibleDiscoveryCards(host);
    await show();
    expect(posts()).toHaveLength(1);
    if (outcome === 'success') pending[0].resolve({ Success: true });
    else pending[0].reject({ status: 503 });
    await flush();
    await show();
    expect(posts()).toHaveLength(outcome === 'success' ? 1 : 2);
  });

  test('settling an old delivery never clears a replacement delivery impression flight', async () => {
    render(FIRST);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const pending: ((data: unknown) => void)[] = [];
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise(resolve => pending.push(resolve)) : response;
    };
    await show();
    render(SECOND);
    await show();
    expect(posts()).toHaveLength(2);
    pending[0]({ Success: true });
    await flush();
    ui.observeVisibleDiscoveryCards(host);
    await show();
    expect(posts()).toHaveLength(2);
    pending[1]({ Success: true });
    await flush();
  });

  test('a Home hash restart cannot duplicate an impression POST that is still pending', async () => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    calls.length = 0;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let resolve!: (data: unknown) => void;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise(done => { resolve = done; }) : response;
    };
    await show();
    expect(posts()).toHaveLength(1);
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    await flush();
    await show();
    expect(posts()).toHaveLength(1);
    expect(gridHost.querySelector('.jfh-discovery-card')).not.toBeNull();
    resolve({ Success: true });
    await flush();
    await show();
    expect(posts()).toHaveLength(1);
  });

  test.each(['renew', 'retry'])('a replacement observer retains its pending impression interest for %s', async action => {
    render(FIRST);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const pending: { reject: (error: unknown) => void }[] = [];
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.type === 'POST') return new Promise((_resolve, reject) => pending.push({ reject }));
      return options.url === '/JellyfinHelper/Discovery/My' ? Promise.resolve(freshDelivery()) : response;
    };
    await show();
    ui.observeVisibleDiscoveryCards(host);
    await show();
    expect(posts()).toHaveLength(1);
    const pendingObserver = VisibilityObserver.instances.at(-1)!;
    pending[0].reject({ status: action === 'renew' ? 400 : 503 });
    await flush();
    if (action === 'renew') {
      expect(calls.filter(call => call.method === 'GET' && call.url === '/JellyfinHelper/Discovery/My')).toHaveLength(1);
      expect((host.querySelector('.jfh-discovery-card') as any)._jfhDeliveryId).toBe(SECOND);
    } else {
      expect(calls.filter(call => call.method === 'GET')).toHaveLength(0);
      expect(VisibilityObserver.instances.at(-1)).not.toBe(pendingObserver);
      expect(pendingObserver.active).toBe(false);
      await show();
      expect(posts()).toHaveLength(2);
      expect(posts()[1].body).toEqual({ DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'movie' }] });
      const observerCount = VisibilityObserver.instances.length;
      pending[1].reject({ status: 503 });
      await flush();
      vi.advanceTimersByTime(1);
      await flush();
      expect(posts()).toHaveLength(2);
      expect(VisibilityObserver.instances).toHaveLength(observerCount);
    }
  });

  test('a current same-source observer renews a shared rejected POST after leaving and returning to that source', async () => {
    await mountTabs();
    const shell = host;
    host = document.createElement('div');
    document.body.appendChild(host);
    render(FIRST, [4], new Date(Date.now() + 300_000).toISOString());
    const card = host.querySelector('.jfh-discovery-card')!;
    const originalObserver = VisibilityObserver.instances.at(-1)!;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let reject!: (error: unknown) => void;
    const fresh = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] };
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.type === 'POST' && posts().length === 1) return new Promise((_resolve, fail) => { reject = fail; });
      return options.url === '/JellyfinHelper/Discovery/My' ? Promise.resolve(fresh) : response;
    };
    await show();
    expect(posts()).toHaveLength(1);
    (shell.querySelector('[data-tab="trakt"]') as HTMLElement).click();
    (shell.querySelector('[data-tab="own"]') as HTMLElement).click();
    await flush();
    expect(card.isConnected).toBe(true);
    expect(host.querySelector('.jfh-discovery-card')).toBe(card);
    ui.observeVisibleDiscoveryCards(host);
    const currentObserver = VisibilityObserver.instances.at(-1)!;
    expect(currentObserver).not.toBe(originalObserver);
    await show();
    expect(posts()).toHaveLength(1);
    const getsBefore = calls.filter(call => call.method === 'GET').length;
    reject({ status: 400, responseJSON: { Success: false, Message: 'No matching recent discovery delivery.' } });
    await flush();
    const renewalGets = calls.filter(call => call.method === 'GET').slice(getsBefore);
    expect(renewalGets.map(call => call.url)).toEqual(['/JellyfinHelper/Discovery/My']);
    expect((host.querySelector('[data-tmdb="4"]') as any)._jfhDeliveryId).toBe(SECOND);
    expect(posts()).toHaveLength(1);
    originalObserver.showQueued();
    await show();
    await show();
    expect(posts().map(post => post.body)).toEqual([
      { DeliveryId: FIRST, Items: [{ TmdbId: 4, MediaType: 'movie' }] },
      { DeliveryId: SECOND, Items: [{ TmdbId: 4, MediaType: 'movie' }] },
    ]);
  });

  test.each(['detached', 'obsolete'])('a rejected impression cannot renew a %s observer', async boundary => {
    render(FIRST);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let reject!: (error: unknown) => void;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise((_resolve, fail) => { reject = fail; }) : response;
    };
    await show();
    if (boundary === 'detached') host.remove();
    else window.history.replaceState(null, '', '#/home?replacement=1');
    reject({ status: 400 });
    await flush();
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(0);
    expect(posts()).toHaveLength(1);
  });

  test.each(['trakt', 'trending'])('a %s delivery renewal shares its current foreground GET', async source => {
    const gridHost = await mountTabs();
    switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt' + (source === 'trending' ? '/Trending' : '');
    const pending = deferGets(endpoint);
    const load = source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending;
    load(gridHost, true);
    const expired = { ...freshDelivery(), DeliveryId: FIRST, DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString(),
      Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] };
    ui.renderCards(gridHost, expired);
    await show();
    expect(pending).toHaveLength(1);
    const fresh = { ...expired, DeliveryId: SECOND, DeliveryExpiresAtUtc: new Date(Date.now() + 300_000).toISOString() };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: fresh } : fresh);
    await flush();
    expect((gridHost.querySelector('[data-tmdb="4"]') as any)._jfhDeliveryId).toBe(SECOND);
    expect(gridHost.querySelector('.jfh-discovery-error')).toBeNull();
  });

  test('an interested replacement retries a multi-card batch only once', async () => {
    render(FIRST, [1, 2]);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const pending: ((error: unknown) => void)[] = [];
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise((_resolve, reject) => pending.push(reject)) : response;
    };
    await show();
    ui.observeVisibleDiscoveryCards(host);
    await show();
    const pendingObserver = VisibilityObserver.instances.at(-1)!;
    pending[0]({ status: 503 });
    await flush();
    expect(VisibilityObserver.instances.at(-1)).not.toBe(pendingObserver);
    expect(pendingObserver.active).toBe(false);
    await show();
    expect(posts()).toHaveLength(2);
    expect(posts()[1].body).toEqual({ DeliveryId: FIRST, Items: [1, 2].map(TmdbId => ({ TmdbId, MediaType: 'movie' })) });
    ui.observeVisibleDiscoveryCards(host);
    await show();
    const observerCount = VisibilityObserver.instances.length;
    pending[1]({ status: 503 });
    await flush();
    expect(VisibilityObserver.instances).toHaveLength(observerCount);
    expect(posts()).toHaveLength(2);
  });

  test.each([[400, 'source'], [503, 'source'], [400, 'delivery'], [503, 'delivery']])('a pending %s failure cannot renew or retry another %s', async (status, boundary) => {
    const gridHost = await mountTabs();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const pending: ((error: unknown) => void)[] = [];
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise((_resolve, reject) => pending.push(reject)) : response;
    };
    await show();
    ui.observeVisibleDiscoveryCards(gridHost);
    await show();
    if (boundary === 'source') switchTab('trakt');
    else ui.renderCards(gridHost, freshDelivery());
    await flush();
    const observerCount = VisibilityObserver.instances.length;
    const callCount = calls.length;
    pending[0]({ status });
    await flush();
    expect(VisibilityObserver.instances).toHaveLength(observerCount);
    expect(calls).toHaveLength(callCount);
    expect((gridHost.querySelector('.jfh-discovery-card') as any)._jfhDeliveryId).toBe(SECOND);
  });

  test('immediate reconciliation transfers focus while the current view owns the refill', async () => {
    render(FIRST, [1, 4]);
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let resolve!: (data: unknown) => void;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise(done => { resolve = done; }) : response;
    };
    const card = host.querySelector('.jfh-discovery-card[data-tmdb="1"]')!;
    ui.executeDismiss(1, 'movie', card.querySelector('[data-jfh-action="dismiss"]'));
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    await flush();
    const sourceGetsBeforeCompletion = calls.filter(call => call.method === 'GET' && call.url === '/JellyfinHelper/Discovery/My').length;
    (card.querySelector('[data-jfh-action="poster"]') as HTMLButtonElement).focus();
    resolve({ Success: true });
    await flush();
    expect(card.isConnected).toBe(false);
    expect(host.querySelector('.jfh-discovery-card[data-tmdb="4"]')!.contains(document.activeElement)).toBe(true);
    expect(calls.filter(call => call.method === 'GET' && call.url === '/JellyfinHelper/Discovery/My')).toHaveLength(sourceGetsBeforeCompletion + 1);
  });

  test.each(['trakt', 'trending'])('older %s responses cannot replace a newer source cache or delivery', async source => {
    const gridHost = await mountTabs();
    switchTab(source);
    await flush();
    const endpoint = source === 'trakt' ? '/JellyfinHelper/Discovery/My/Trakt' : '/JellyfinHelper/Discovery/My/Trakt/Trending';
    const pending = deferGets(endpoint);
    const load = source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending;
    load(gridHost, true);
    ui.invalidateDiscoveryResult();
    switchTab('own');
    switchTab(source);
    load(gridHost, true);
    const newest = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4, Title: 'Newest' }] };
    pending[1].resolve(source === 'trakt' ? { Linked: true, Result: newest } : newest);
    await flush();
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: { Recommendations: [] } } : { Recommendations: [] });
    await flush();
    switchTab('own');
    switchTab(source);
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect((gridHost.querySelector('[data-tmdb="4"]') as any)._jfhDeliveryId).toBe(SECOND);
  });

  test('returning to a source never lets its earlier visit render over the new request', async () => {
    const gridHost = await mountTabs();
    switchTab('trending');
    ui.invalidateDiscoveryResult();
    const pending = deferGets();
    ui.renderTraktTrending(gridHost, true);
    switchTab('own');
    switchTab('trending');
    const trending = pending.filter(request => request.url.endsWith('/Trending'));
    trending.at(-1)!.resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    trending[0].resolve({ Recommendations: [] });
    await flush();
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
  });

  test('background own loading and delivery renewal share the successful response instead of racing a second failing GET', async () => {
    const gridHost = await mountTabs();
    const pending = deferGets();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let getAttempts = 0;
    client.ajax = (options: any) => {
      if (options.type === 'GET') getAttempts++;
      if (options.type === 'GET' && pending.length) return Promise.reject({ status: 503 });
      return ajax(options);
    };
    ui.maybeRefreshInBackground(gridHost);
    ui.renderCards(gridHost, { ...freshDelivery(), DeliveryId: FIRST, DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString() });
    await show();
    expect(pending).toHaveLength(1);
    pending[0].resolve(freshDelivery());
    await flush();
    expect((gridHost.querySelector('[data-tmdb="1"]') as any)._jfhDeliveryId).toBe(SECOND);
    expect(ui.getCachedDiscoveryResult().DeliveryId).toBe(SECOND);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(1);
    expect(getAttempts).toBe(1);
    await show();
    expect(posts().map(call => (call.body as any).DeliveryId)).toEqual([SECOND]);
  });

  test('a failed shared own GET releases both refresh gates and a later renewal can succeed', async () => {
    const gridHost = await mountTabs();
    const pending = deferGets();
    ui.maybeRefreshInBackground(gridHost);
    ui.renderCards(gridHost, { ...freshDelivery(), DeliveryId: FIRST, DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString() });
    await show();
    expect(pending).toHaveLength(1);
    pending[0].reject({ status: 503 });
    await flush();
    expect(gridHost.querySelector('[data-tmdb="1"]')).not.toBeNull();
    await show();
    expect(pending).toHaveLength(2);
    pending[1].resolve(freshDelivery());
    await flush();
    await show();
    expect(posts().map(call => (call.body as any).DeliveryId)).toEqual([SECOND]);
  });

  test.each(['trakt', 'trending'])('queued old observer entries and timers cannot post after switching to %s', async source => {
    const gridHost = await mountTabs();
    const old = VisibilityObserver.instances.at(-1)!;
    old.show();
    switchTab(source);
    await flush();
    const current = VisibilityObserver.instances.at(-1)!;
    old.showQueued();
    vi.advanceTimersByTime(1);
    await flush();
    expect(posts()).toHaveLength(0);
    expect(old.active).toBe(false);
    expect((gridHost as any)._jfhImpressionObserver).toBe(current);
    await show();
    expect(posts()).toHaveLength(1);
    expect((posts()[0].body as any).Items[0].TmdbId).toBe(source === 'trakt' ? 2 : 3);
  });

  test('an empty render disconnects queued visibility from removed cards', async () => {
    render(FIRST);
    const old = VisibilityObserver.instances.at(-1)!;
    old.show();
    render(SECOND, []);
    old.showQueued();
    vi.advanceTimersByTime(1);
    await flush();
    expect(old.active).toBe(false);
    expect(posts()).toHaveLength(0);
  });

  test.each(['trakt', 'trending', 'new-delivery'])('late missing-delivery 400 cannot refresh %s after observation changes', async source => {
    const gridHost = await mountTabs();
    let reject!: (error: unknown) => void;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise((_, fail) => { reject = fail; }) : response;
    };
    await show();
    if (source === 'new-delivery') ui.renderCards(gridHost, freshDelivery());
    else switchTab(source);
    const gets = calls.filter(call => call.method === 'GET').length;
    reject({ status: 400, responseJSON: { Success: false, AlreadyRequested: false, Message: 'No matching recent discovery delivery.' } });
    await flush();
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
    expect((gridHost.querySelector('.jfh-discovery-card') as any)._jfhDeliveryId).toBe(SECOND);
  });

  test('a missing-delivery 400 invalidates the old token even when renewal fails', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      ajax(options);
      return Promise.reject(options.type === 'GET' ? { status: 503 }
        : { status: 400, responseJSON: { Success: false, AlreadyRequested: false, Message: 'No matching recent discovery delivery.' } });
    };
    render(FIRST);
    await show();
    await show();
    expect(posts()).toHaveLength(1);
    expect(calls.filter(call => call.method === 'GET' && call.url === root)).toHaveLength(2);
    expect((host.querySelector('.jfh-discovery-card') as any)._jfhInvalidDeliveryId).toBe(FIRST);
    render(SECOND, []);
    render(FIRST);
    await show();
    expect(posts()).toHaveLength(1);
    expect(calls.filter(call => call.method === 'GET' && call.url === root)).toHaveLength(3);
  });

  test.each(['trakt', 'trending'])('an evicted unexpired %s delivery renews only that source and reports its new token', async source => {
    const gridHost = await mountTabs();
    switchTab(source);
    await flush();
    calls.length = 0;
    const root = '/JellyfinHelper/Discovery/My';
    const endpoint = source === 'trakt' ? root + '/Trakt' : root + '/Trakt/Trending';
    const third = '00000000-0000-0000-0000-000000000003';
    const renewed = { ...freshDelivery(), DeliveryId: third, Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] };
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.type === 'POST' && JSON.parse(options.data).DeliveryId === SECOND) {
        return Promise.reject({ status: 400, responseJSON: { Success: false, AlreadyRequested: false, Message: 'No matching recent discovery delivery.' } });
      }
      return options.url === endpoint ? Promise.resolve(source === 'trakt' ? { Linked: true, Result: renewed } : renewed) : response;
    };
    await show();
    expect(calls.filter(call => call.method === 'GET').map(call => call.url)).toEqual([endpoint]);
    expect((gridHost.querySelector('[data-tmdb="4"]') as any)?._jfhDeliveryId).toBe(third);
    expect(Array.from(VisibilityObserver.instances.at(-1)!.targets, card => (card as HTMLElement).dataset.tmdb)).toEqual(['4']);
    await show();
    expect(posts().map(call => (call.body as any).DeliveryId)).toEqual([SECOND, third]);
    expect((gridHost.querySelector('[data-tmdb="4"]') as any)._jfhDeliveryId).toBe(third);
    expect(ui.getCachedDiscoveryResult().DeliveryId).toBe(FIRST);
  });

  test('a stale renewal finally cannot clear the new source renewal gate', async () => {
    const gridHost = await mountTabs();
    const pending = deferGets();
    ui.renderCards(gridHost, { ...freshDelivery(), DeliveryId: FIRST, DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString() });
    await show();
    switchTab('trending');
    ui.renderCards(gridHost, { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 3 }],
      DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString() });
    await show();
    expect(pending.map(request => request.url)).toEqual(['/JellyfinHelper/Discovery/My', '/JellyfinHelper/Discovery/My/Trakt/Trending']);
    const currentGate = (gridHost as any)._jfhDeliveryRefreshInFlight;
    pending[0].resolve({ Recommendations: [] });
    await flush();
    expect((gridHost as any)._jfhDeliveryRefreshInFlight).toBe(currentGate);
    await show();
    expect(pending).toHaveLength(2);
    pending[1].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 3 }] });
    await flush();
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: SECOND, Items: [{ TmdbId: 3, MediaType: 'movie' }] }]);
  });

  test('a late trending preload cannot replace the newer foreground delivery', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    calls = ajaxRouter({ [root]: { ...freshDelivery(), DeliveryId: FIRST }, [root + '/Trakt']: { Linked: true, Result: freshDelivery() } });
    const client = (globalThis as any).ApiClient;
    client.getCurrentUserId = () => 'user-1';
    const ajax = client.ajax;
    const pending: ((data: unknown) => void)[] = [];
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.url.endsWith('/Trending') ? new Promise(resolve => { pending.push(resolve); }) : response;
    };
    ui.renderDiscovery(host, true);
    await flush();
    ui.invalidateDiscoveryResult();
    switchTab('trending');
    expect(pending).toHaveLength(2);
    pending[1]({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    pending[0]({ Recommendations: [] });
    await flush();
    switchTab('own');
    switchTab('trending');
    expect(host.querySelector('[data-tmdb="4"]')).not.toBeNull();
  });

  test.each([false, true])('delivery renewal has an isolated positive control and rejects stale navigation (%s)', async navigate => {
    const gridHost = await mountTabs();
    ui.syncDiscoveryLifecycle();
    await flush();
    const pending = deferGets();
    ui.renderCards(gridHost, { ...freshDelivery(), DeliveryId: FIRST, DeliveryExpiresAtUtc: new Date(Date.now() - 1).toISOString() });
    const old = VisibilityObserver.instances.at(-1)!;
    await show();
    expect(pending.map(request => request.url)).toEqual(['/JellyfinHelper/Discovery/My']);
    expect(calls.at(-1)?.method).toBe('GET');
    if (navigate) {
      window.location.hash = '#/details?id=1';
      ui.syncDiscoveryLifecycle();
      window.location.hash = '#/home';
      ui.syncDiscoveryLifecycle();
      const gets = calls.filter(call => call.method === 'GET').length;
      old.showQueued();
      vi.advanceTimersByTime(1);
      await flush();
      expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets);
    }
    pending[0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    expect(posts()).toHaveLength(0);
    expect(gridHost.querySelector(`[data-tmdb="${navigate ? 1 : 4}"]`)).not.toBeNull();
    expect(gridHost.querySelector(`.jfh-discovery-card[data-tmdb="${navigate ? 4 : 1}"]:not(.jfh-card-exiting)`)).toBeNull();
  });

  test.each(['same-session', 'account-change', 'generation-change'])('an impression acknowledgement survives observer replacement only for its current card and generation (%s)', async change => {
    render(FIRST);
    let resolve!: (result: unknown) => void;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise(done => { resolve = done; }) : response;
    };
    await show();
    const old = VisibilityObserver.instances.at(-1)!;
    const button = host.querySelector('[data-jfh-action="dismiss"]')!;
    ui.showDismissConfirmation(1, 'movie', 'Movie 1', button);
    ui.closeDiscoveryPopup(button, true);
    expect(VisibilityObserver.instances.at(-1)).not.toBe(old);
    if (change === 'account-change') client.getCurrentUserId = () => 'user-2';
    else if (change === 'generation-change') ui.invalidateDiscoveryResult();
    resolve(undefined);
    await flush();
    if (change !== 'same-session') {
      client.getCurrentUserId = () => 'user-1';
      render(FIRST);
    }
    await show();
    expect(posts()).toHaveLength(change === 'same-session' ? 1 : 2);
  });

  test.each(['request', 'dismiss'])('a successful %s from an earlier view removes the consumed key from the surviving Home panel', async action => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const data = { ...freshDelivery(), DeliveryId: FIRST, Recommendations: [1, 4].map(id => ({ ...freshDelivery().Recommendations[0], TmdbId: id })) };
    ui.setCachedDiscoveryResult(data);
    ui.renderCards(gridHost, data);
    let resolve!: (result: unknown) => void;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.type === 'POST') return new Promise(done => { resolve = done; });
      return options.url === '/JellyfinHelper/Discovery/My' ? Promise.resolve(data) : response;
    };
    const card = gridHost.querySelector('[data-tmdb="1"]')!;
    const button = card.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(1, 'movie', null, null, null, button);
    else ui.executeDismiss(1, 'movie', button);
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    expect(gridHost.querySelector('[data-tmdb="1"]')).toBe(card);
    const gets = calls.filter(call => call.method === 'GET').length;
    resolve({ Success: true });
    await flush();
    expect(gridHost.querySelector('[data-tmdb="1"]')).toBeNull();
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    await vi.advanceTimersByTimeAsync(5300);
    expect(calls.filter(call => call.method === 'POST' && !call.url.endsWith('/Impressions'))).toHaveLength(1);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(gets + 1);
  });

  test.each(['request', 'dismiss'])('a successful %s from a replaced Home panel reconciles only the current matching key', async action => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const data = { ...freshDelivery(), DeliveryId: FIRST, Recommendations: [1, 4].map(id => ({ ...freshDelivery().Recommendations[0], TmdbId: id })) };
    ui.setCachedDiscoveryResult(data);
    ui.renderCards(gridHost, data);
    let resolve!: (result: unknown) => void;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.type === 'POST') return new Promise(done => { resolve = done; });
      return options.url === '/JellyfinHelper/Discovery/My' ? Promise.resolve(data) : response;
    };
    const button = gridHost.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(1, 'movie', null, null, null, button);
    else ui.executeDismiss(1, 'movie', button);
    host.remove();
    host = document.createElement('div');
    document.body.appendChild(host);
    (window as any).JellyfinHelperTabs.mount(host);
    await flush();
    const current = host.querySelector('.jfh-discovery-tab-host')!;
    expect(current.querySelector('[data-tmdb="1"]')).not.toBeNull();
    resolve({ Success: true });
    await flush();
    expect(current.querySelector('.jfh-discovery-card[data-tmdb="1"]')).toBeNull();
    expect(current.querySelector('[data-tmdb="4"]')).not.toBeNull();
    await vi.advanceTimersByTimeAsync(5300);
    expect(calls.filter(call => call.method === 'POST' && !call.url.endsWith('/Impressions'))).toHaveLength(1);
  });

  test.each(['trakt', 'trending'])('a pool mutation before a Home hash change restarts the cold %s load without rendering its old response', async source => {
    await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    ui.invalidateDiscoveryResult();
    const pending = deferGets();
    switchTab(source);
    const endpoint = source === 'trakt' ? '/JellyfinHelper/Discovery/My/Trakt' : '/JellyfinHelper/Discovery/My/Trakt/Trending';
    const old = pending.filter(request => request.url === endpoint).at(-1)!;
    ui.invalidateDiscoveryResult();
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    const current = pending.filter(request => request.url === endpoint).at(-1)!;
    expect(current).not.toBe(old);
    old.resolve(source === 'trakt' ? { Linked: true, Result: { Recommendations: [] } } : { Recommendations: [] });
    await flush();
    expect(host.querySelector('.jfh-discovery-spinner')).not.toBeNull();
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] };
    current.resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(host.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect((host.querySelector('.jfh-discovery-tab-host') as any)._jfhDiscoverySource).toBe(source);
  });

  test.each(['own', 'trakt', 'trending'].flatMap(source => ['cold', 'refill'].map(phase => [source, phase])))('an unchanged %s pool shares its pending %s GET across a Home hash change and renders only into the current view', async (source, phase) => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    if (source !== 'own') switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My' + (source === 'own' ? '' : '/Trakt' + (source === 'trending' ? '/Trending' : ''));
    if (phase === 'cold') ui.invalidateDiscoveryResult();
    const pending = deferGets(endpoint);
    let consumedId: number | undefined;
    if (phase === 'cold') {
      (source === 'own' ? ui.renderOwnTab : source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, true);
    } else {
      const card = gridHost.querySelector('.jfh-discovery-card') as HTMLElement;
      consumedId = Number(card.dataset.tmdb);
      ui.executeDismiss(consumedId, 'movie', card.querySelector('[data-jfh-action="dismiss"]'));
      await vi.advanceTimersByTimeAsync(300);
      expect(card.isConnected).toBe(false);
    }
    expect(pending).toHaveLength(1);
    const oldObserver = (gridHost as any)._jfhImpressionObserver as VisibilityObserver | null;
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    expect(pending).toHaveLength(1);
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect((gridHost.querySelector('[data-tmdb="9"]') as any)._jfhDeliveryId).toBe(SECOND);
    expect(gridHost.querySelector('.jfh-discovery-spinner')).toBeNull();
    expect((gridHost as any)._jfhDiscoverySource).toBe(source);
    if (consumedId) expect(gridHost.querySelector(`[data-tmdb="${consumedId}"]`)).toBeNull();
    oldObserver?.showQueued();
    await flush();
    expect(posts()).toHaveLength(0);
    expect(pending).toHaveLength(1);
  });

  test.each(['trakt', 'trending'].flatMap(source => [false, true].map(navigate => [source, navigate] as const)))('a new Home panel shares cold %s work unless its pool changed (mutate and navigate=%s)', async (source, navigate) => {
    await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    ui.invalidateDiscoveryResult();
    const endpoint = source === 'trakt' ? '/JellyfinHelper/Discovery/My/Trakt' : '/JellyfinHelper/Discovery/My/Trakt/Trending';
    const pending = deferGets(endpoint);
    switchTab(source);
    const old = pending.filter(request => request.url === endpoint).at(-1)!;
    if (navigate) {
      ui.invalidateDiscoveryResult();
      window.location.hash = '#/home?tab=3';
      ui.syncDiscoveryLifecycle();
    }
    const detached = host;
    host.remove();
    host = document.createElement('div');
    document.body.appendChild(host);
    (window as any).JellyfinHelperTabs.mount(host);
    const current = pending.filter(request => request.url === endpoint).at(-1)!;
    expect(pending).toHaveLength(navigate ? 2 : 1);
    if (navigate) {
      expect(current).not.toBe(old);
      old.resolve(source === 'trakt' ? { Linked: true, Result: { Recommendations: [] } } : { Recommendations: [] });
      await flush();
      expect(host.querySelector('.jfh-discovery-spinner')).not.toBeNull();
    } else expect(current).toBe(old);
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] };
    current.resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(host.querySelector('[data-tmdb="4"]')).not.toBeNull();
    expect(detached.querySelector('[data-tmdb="4"]')).toBeNull();
  });

  test('missing poster data never issues an image request and differs from an image load failure', () => {
    render(FIRST, [1], undefined, { PosterPath: null });
    expect(host.querySelector('img')).toBeNull();
    expect((host.querySelector('.jfh-discovery-no-poster') as HTMLElement).dataset.jfhPosterState).toBe('missing');
    render(SECOND, [1], undefined, { PosterPath: '/poster.jpg' });
    const image = host.querySelector('img')!;
    expect(image.src).toBe('https://image.tmdb.org/t/p/w500/poster.jpg');
    expect(image.dataset.jfhPosterState).toBe('loading');
    image.dispatchEvent(new Event('error'));
    const failed = host.querySelector('.jfh-discovery-no-poster') as HTMLElement;
    expect(failed.dataset.jfhPosterState).toBe('failed');
    expect(failed.dataset.jfhPosterUrl).toBe(image.src);
  });

  test('a failed Trakt image retries on a later same-source render without hammering unchanged payloads', async () => {
    const gridHost = await mountTabs();
    switchTab('trakt');
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 2, PosterPath: '/poster.jpg' }] };
    ui.renderCards(gridHost, data);
    const card = gridHost.querySelector('.jfh-discovery-card');
    const image = gridHost.querySelector('img')!;
    image.dispatchEvent(new Event('error'));
    ui.renderCards(gridHost, data);
    expect(gridHost.querySelector('img')).toBeNull();
    vi.advanceTimersByTime(30_000);
    ui.renderCards(gridHost, data);
    const retry = gridHost.querySelector('img')!;
    expect(retry).not.toBe(image);
    expect(gridHost.querySelector('.jfh-discovery-card')).toBe(card);
    expect(retry.src).toBe('https://image.tmdb.org/t/p/w500/poster.jpg');
    retry.dispatchEvent(new Event('load'));
    expect(retry.dataset.jfhPosterState).toBe('loaded');
    expect((gridHost as any)._jfhDiscoverySource).toBe('trakt');
  });

  test('a changed poster path is applied immediately even during the failed-image backoff', () => {
    render(FIRST, [1], undefined, { PosterPath: '/old.jpg' });
    host.querySelector('img')!.dispatchEvent(new Event('error'));
    render(SECOND, [1], undefined, { PosterPath: '/new.jpg' });
    expect(host.querySelector('img')!.src).toBe('https://image.tmdb.org/t/p/w500/new.jpg');
    expect(host.querySelector('img')!.dataset.jfhPosterState).toBe('loading');
  });

  test('unrelated card updates preserve the same failed poster URL backoff', () => {
    render(FIRST, [1], undefined, { PosterPath: '/poster.jpg', Score: .8 });
    host.querySelector('img')!.dispatchEvent(new Event('error'));
    render(SECOND, [1], undefined, { PosterPath: '/poster.jpg', Score: .7 });
    expect(host.querySelector('img')).toBeNull();
    expect(host.querySelector('[data-jfh-poster-state="failed"]')).not.toBeNull();
    vi.advanceTimersByTime(29_000);
    render(SECOND, [1], undefined, { PosterPath: '/poster.jpg', Score: .6 });
    expect(host.querySelector('img')).toBeNull();
    vi.advanceTimersByTime(1_000);
    render(SECOND, [1], undefined, { PosterPath: '/poster.jpg', Score: .6 });
    expect(host.querySelector('img')!.src).toBe('https://image.tmdb.org/t/p/w500/poster.jpg');
  });

  test('an old source image error cannot mutate the newly selected source cards', async () => {
    const gridHost = await mountTabs();
    ui.renderCards(gridHost, { ...freshDelivery(), DeliveryId: FIRST,
      Recommendations: [{ ...freshDelivery().Recommendations[0], PosterPath: '/own.jpg' }] });
    const old = gridHost.querySelector('img')!;
    switchTab('trakt');
    const before = gridHost.innerHTML;
    old.dispatchEvent(new Event('error'));
    expect(gridHost.innerHTML).toBe(before);
    expect((gridHost as any)._jfhDiscoverySource).toBe('trakt');
  });

  test('cold own callers in the same visit still share one GET and apply its response', async () => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    ui.setCachedDiscoveryResult(null);
    const pending = deferGets();
    ui.renderOwnTab(gridHost, true);
    ui.renderOwnTab(gridHost, true);
    expect(pending.map(request => request.url)).toEqual(['/JellyfinHelper/Discovery/My']);
    pending[0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    expect(gridHost.querySelector('.jfh-discovery-card[data-tmdb="4"]')).not.toBeNull();
  });

  test.each(['success', 'failure'])('a pool mutation before a cold own Home hash change rejects the old %s and owns the new GET', async outcome => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    ui.setCachedDiscoveryResult(null);
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    ui.invalidateDiscoveryResult();
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    expect(pending.filter(request => request.url === '/JellyfinHelper/Discovery/My')).toHaveLength(2);
    if (outcome === 'success') pending[0].resolve({ Recommendations: [] });
    else pending[0].reject({ status: 403 });
    await flush();
    expect(gridHost.querySelector('.jfh-discovery-spinner')).not.toBeNull();
    expect(host.querySelectorAll('.jfh-discovery-tab')).toHaveLength(3);
    pending[1].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    expect(gridHost.querySelector('.jfh-discovery-card[data-tmdb="4"]')).not.toBeNull();
  });

  test.each([false, true])('a renamed cold own panel reuses work unless its pool changed (mutate and navigate=%s)', async navigate => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    ui.setCachedDiscoveryResult(null);
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.renderOwnTab(gridHost, true);
    if (navigate) {
      ui.invalidateDiscoveryResult();
      window.location.hash = '#/home?tab=3';
      ui.syncDiscoveryLifecycle();
    }
    host.remove();
    host = document.createElement('div');
    host.id = 'renamed-discovery-panel';
    document.body.appendChild(host);
    (window as any).JellyfinHelperTabs.mount(host);
    expect(pending.filter(request => request.url === '/JellyfinHelper/Discovery/My')).toHaveLength(navigate ? 2 : 1);
    if (navigate) {
      pending[0].resolve({ Recommendations: [] });
      await flush();
      expect(host.querySelector('.jfh-discovery-spinner')).not.toBeNull();
    }
    pending[navigate ? 1 : 0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 4 }] });
    await flush();
    expect(host.querySelector('.jfh-discovery-card[data-tmdb="4"]')).not.toBeNull();
  });

  test.each(['request', 'dismiss'].flatMap(older => ['request', 'dismiss'].flatMap(dialog => ['confirm', 'cancel'].map(close => [older, dialog, close]))))(
    'an older %s success preserves the replacement %s dialog trigger until %s without repeating an action', async (older, dialog, close) => {
      const gridHost = await mountTabs(true);
      ui.syncDiscoveryLifecycle();
      await flush();
      const data = { ...freshDelivery(), DeliveryId: FIRST, Recommendations: [1, 4].map(id => ({ ...freshDelivery().Recommendations[0], TmdbId: id })) };
      ui.setCachedDiscoveryResult(data);
      ui.renderCards(gridHost, data);
      let resolve!: (result: unknown) => void;
      const client = (globalThis as any).ApiClient;
      const ajax = client.ajax;
      client.ajax = (options: any) => {
        const response = ajax(options);
        if (options.type === 'POST') return new Promise(done => { resolve = done; });
        return options.url === '/JellyfinHelper/Discovery/My' ? Promise.resolve(data) : response;
      };
      function openDialog(kind: string, button: Element) {
        if (kind === 'request') ui.showProfilePopup(1, 'movie', button, [{ ServerId: 1, ProfileId: 1, ProfileName: 'Test profile' }]);
        else ui.showDismissConfirmation(1, 'movie', 'Movie 1', button);
      }
      openDialog(older, gridHost.querySelector(`[data-tmdb="1"] [data-jfh-action="${older}"]`)!);
      (document.querySelector('.jfh-discovery-popup-item') as HTMLButtonElement).click();
      await flush();
      expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
      switchTab('trakt');
      switchTab('own');
      await flush();
      const replacement = gridHost.querySelector('.jfh-discovery-card[data-tmdb="1"]')!;
      const trigger = replacement.querySelector(`[data-jfh-action="${dialog}"]`)!;
      openDialog(dialog, trigger);
      const popup = document.getElementById('jfhDiscoveryPopup')!;
      const focused = document.activeElement;
      expect((window as any).JellyfinHelperUi.ownsDialogTrigger(replacement)).toBe(true);
      resolve({ Success: true });
      await flush();
      expect(replacement.isConnected).toBe(true);
      expect(document.getElementById('jfhDiscoveryPopup')).toBe(popup);
      expect(document.activeElement).toBe(focused);
      expect((window as any).JellyfinHelperUi.ownsDialogTrigger(replacement)).toBe(true);
      (popup.querySelector(close === 'confirm' ? '.jfh-discovery-popup-item' : '.jfh-discovery-popup-cancel') as HTMLButtonElement).click();
      await flush();
      expect(document.getElementById('jfhDiscoveryPopup')).toBeNull();
      expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
      expect(gridHost.querySelector('.jfh-discovery-card[data-tmdb="4"]')!.contains(document.activeElement)).toBe(true);
      await vi.advanceTimersByTimeAsync(201);
      expect(replacement.isConnected).toBe(false);
      expect(document.activeElement?.isConnected).toBe(true);
      expect(document.activeElement).not.toBe(document.body);
      expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
    },
  );

  test.each(['confirm', 'cancel'])('a same-view dismissal also defers its normal animation while a new profile dialog owns the card (%s)', async close => {
    const replacement = { ...freshDelivery(), Recommendations: [4, 5].map(id => ({ ...freshDelivery().Recommendations[0], TmdbId: id })) };
    calls = ajaxRouter({ '/JellyfinHelper/Discovery/My': replacement, '/Impressions': undefined });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST, [1, 4]);
    let resolve!: (result: unknown) => void;
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise(done => { resolve = done; }) : response;
    };
    const card = host.querySelector('.jfh-discovery-card[data-tmdb="1"]')!;
    ui.showDismissConfirmation(1, 'movie', 'Movie 1', card.querySelector('[data-jfh-action="dismiss"]'));
    (document.querySelector('.jfh-discovery-popup-item') as HTMLButtonElement).click();
    const trigger = card.querySelector('[data-jfh-action="request"]')!;
    ui.showProfilePopup(1, 'movie', trigger, [{ ServerId: 1, ProfileId: 1, ProfileName: 'Test profile' }]);
    resolve({ Success: true });
    await flush();
    await vi.advanceTimersByTimeAsync(300);
    expect(card.isConnected).toBe(true);
    const popup = document.getElementById('jfhDiscoveryPopup')!;
    expect(popup).not.toBeNull();
    expect((window as any).JellyfinHelperUi.ownsDialogTrigger(card)).toBe(true);
    (popup.querySelector(close === 'confirm' ? '.jfh-discovery-popup-item' : '.jfh-discovery-popup-cancel') as HTMLButtonElement).click();
    await vi.advanceTimersByTimeAsync(201);
    expect(card.isConnected).toBe(false);
    expect(host.querySelector('.jfh-discovery-card[data-tmdb="4"]')!.contains(document.activeElement)).toBe(true);
    expect(host.querySelector('.jfh-discovery-card[data-tmdb="5"]')).not.toBeNull();
    expect(calls.filter(call => call.method === 'GET' && call.url === '/JellyfinHelper/Discovery/My')).toHaveLength(1);
    expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
  });

  test.each(['request', 'duplicate', 'dismiss'])('%s removal fetches and signs the next reserve card without repeating the action', async action => {
    const root = '/JellyfinHelper/Discovery/My';
    const endpoint = root + (action === 'dismiss' ? '/Dismiss' : '/Request');
    const next = { DeliveryId: SECOND, DeliveryExpiresAtUtc: new Date(Date.now() + 300_000).toISOString(),
      Recommendations: [2, 3].map(id => ({ TmdbId: id, MediaType: 'movie', Title: `Movie ${id}`, Score: 0.9 - id * 0.1, Genres: ['Drama'] })) };
    calls = ajaxRouter({ [root]: next, [endpoint]: { Success: true, AlreadyRequested: action === 'duplicate' }, '/Impressions': undefined });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST, [1, 2]);
    const button = host.querySelector(action === 'dismiss' ? '[data-jfh-action="dismiss"]' : '[data-jfh-action="request"]');
    if (action === 'dismiss') ui.executeDismiss(1, 'movie', button);
    else ui.submitRequest(1, 'movie', null, null, null, button);
    await flush();
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(action === 'dismiss' ? 300 : 5300);
    expect(calls.filter(call => call.method === 'GET' && call.url === root)).toHaveLength(1);
    expect(calls.filter(call => call.method === 'POST' && call.url === endpoint)).toHaveLength(1);
    expect(Array.from(host.querySelectorAll('.jfh-discovery-card'), card => (card as HTMLElement).dataset.tmdb)).toEqual(['2', '3']);
    expect((host.querySelector('[data-tmdb="3"]') as any)._jfhDeliveryId).toBe(SECOND);
    await show();
    expect(posts().at(-1)!.body).toEqual({ DeliveryId: SECOND, Items: [{ TmdbId: 2, MediaType: 'movie' }, { TmdbId: 3, MediaType: 'movie' }] });
  });

  test('failed request does not remove a card or fetch reserve cards', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    calls = ajaxRouter({ [root + '/Request']: { Success: false, Message: 'Seerr status check failed' } });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST, [1, 2]);
    ui.submitRequest(1, 'movie', null, null, null, host.querySelector('[data-jfh-action="request"]'));
    await vi.advanceTimersByTimeAsync(5300);
    expect(host.querySelectorAll('.jfh-discovery-card')).toHaveLength(2);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(0);
  });

  test('a second removal during a pending refill gets a fresh delivery instead of losing the backfill', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    const next = { DeliveryId: SECOND, Recommendations: [3, 4].map(id => ({ TmdbId: id, MediaType: 'movie', Title: `Movie ${id}`, Score: 0.9 - id * 0.1 })) };
    calls = ajaxRouter({ [root]: next, [root + '/Dismiss']: { Success: true } });
    const client = (globalThis as any).ApiClient;
    client.getCurrentUserId = () => 'user-1';
    const ajax = client.ajax;
    let completeFirst!: (value: unknown) => void;
    const first = new Promise(resolve => { completeFirst = resolve; });
    let gets = 0;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.type === 'GET' && ++gets === 1 ? first : result;
    };
    render(FIRST, [1, 2]);
    ui.executeDismiss(1, 'movie', host.querySelector('[data-tmdb="1"] [data-jfh-action="dismiss"]'));
    await vi.advanceTimersByTimeAsync(300);
    ui.executeDismiss(2, 'movie', host.querySelector('[data-tmdb="2"] [data-jfh-action="dismiss"]'));
    await vi.advanceTimersByTimeAsync(300);
    expect(gets).toBe(1);
    completeFirst(next);
    await flush();
    expect(gets).toBe(2);
    expect(Array.from(host.querySelectorAll('.jfh-discovery-card'), card => (card as HTMLElement).dataset.tmdb)).toEqual(['3', '4']);
    expect(ui.getCachedDiscoveryResult().DeliveryId).toBe(SECOND);
  });

  test.each(['own', 'trakt', 'trending'])('a surviving %s panel restarts its unfinished refill when its pool changes before a Home hash change', async source => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    if (source !== 'own') switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My' + (source === 'own' ? '' : '/Trakt' + (source === 'trending' ? '/Trending' : ''));
    const pending = deferGets(endpoint);
    const button = gridHost.querySelector('[data-jfh-action="dismiss"]')!;
    const id = Number((button as HTMLElement).dataset.tmdb);
    ui.executeDismiss(id, 'movie', button);
    await vi.advanceTimersByTimeAsync(300);
    expect(pending).toHaveLength(1);
    expect(gridHost.querySelector('.jfh-discovery-card')).toBeNull();
    expect(gridHost.querySelector('.jfh-discovery-spinner')).toBeNull();
    ui.invalidateDiscoveryResult();
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    expect(pending).toHaveLength(2);
    const data = (tmdbId: number) => ({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: tmdbId }] });
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data(8) } : data(8));
    await flush();
    expect(gridHost.querySelector('[data-tmdb="8"]')).toBeNull();
    pending[1].resolve(source === 'trakt' ? { Linked: true, Result: data(9) } : data(9));
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect((gridHost as any)._jfhDiscoverySource).toBe(source);
  });

  test.each(['own', 'trakt', 'trending'].flatMap(source => ['request', 'dismiss'].flatMap(action => ['home', 'leave-return'].map(navigation => [source, action, navigation]))))(
    'a late accepted %s %s owns its refill after %s navigation', async (source, action, navigation) => {
      const gridHost = await mountTabs(true);
      ui.syncDiscoveryLifecycle();
      await flush();
      if (source !== 'own') switchTab(source);
      await flush();
      const client = (globalThis as any).ApiClient;
      const ajax = client.ajax;
      let accept!: (result: unknown) => void;
      client.ajax = (options: any) => {
        const result = ajax(options);
        return options.type === 'POST' ? new Promise(resolve => { accept = resolve; }) : result;
      };
      const endpoint = '/JellyfinHelper/Discovery/My' + (source === 'own' ? '' : '/Trakt' + (source === 'trending' ? '/Trending' : ''));
      const pending = deferGets(endpoint);
      const card = gridHost.querySelector('.jfh-discovery-card')!;
      const id = Number((card as HTMLElement).dataset.tmdb);
      const button = card.querySelector(`[data-jfh-action="${action}"]`)!;
      if (action === 'request') ui.submitRequest(id, 'movie', null, null, null, button);
      else ui.executeDismiss(id, 'movie', button);
      await flush();
      expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
      window.location.hash = navigation === 'home' ? '#/home?tab=3' : '#/details?id=1';
      ui.syncDiscoveryLifecycle();
      accept({ Success: true });
      await flush();
      if (navigation === 'leave-return') {
        expect(pending).toHaveLength(0);
        window.location.hash = '#/home';
        ui.syncDiscoveryLifecycle();
        await flush();
      }
      expect(card.isConnected).toBe(false);
      expect(pending).toHaveLength(1);
      const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9, Title: 'Owned refill' }] };
      pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
      await flush();
      await vi.advanceTimersByTimeAsync(5300);
      expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
      expect((gridHost as any)._jfhDiscoverySource).toBe(source);
      expect(pending).toHaveLength(1);
      expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
    },
  );

  test('accepted late request refills only the Discovery host and never turns its toast into a grid', async () => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let accept!: (result: unknown) => void;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.type === 'POST' ? new Promise(resolve => { accept = resolve; }) : result;
    };
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    const card = gridHost.querySelector('.jfh-discovery-card')!;
    ui.submitRequest(Number((card as HTMLElement).dataset.tmdb), 'movie', null, null, null, card.querySelector('[data-jfh-action="request"]'));
    await flush();
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    accept({ Success: true, AlreadyRequested: true });
    await flush();
    const toast = document.querySelector('.jfh-discovery-toast')!;
    expect(toast).not.toBeNull();
    const message = toast.textContent;
    expect(pending).toHaveLength(1);
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9, Title: 'Discovery-only refill' }] };
    pending[0].resolve(data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect(toast.isConnected).toBe(true);
    expect(document.querySelector('.jfh-discovery-toast')).toBe(toast);
    expect(toast.parentElement!.querySelector('.jfh-discovery-grid, .jfh-discovery-card')).toBeNull();
    expect(toast.textContent).toBe(message);
    expect(toast.querySelector('.jfh-discovery-grid, .jfh-discovery-card')).toBeNull();
    expect(calls.filter(call => call.method === 'POST')).toHaveLength(1);
  });

  test.each(['source', 'account', 'token', 'client'])('late action refill cannot transfer across a changed %s', async boundary => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let accept!: (result: unknown) => void;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.type === 'POST' ? new Promise(resolve => { accept = resolve; }) : result;
    };
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    const card = gridHost.querySelector('.jfh-discovery-card')!;
    ui.executeDismiss(Number((card as HTMLElement).dataset.tmdb), 'movie', card.querySelector('[data-jfh-action="dismiss"]'));
    await flush();
    if (boundary === 'source') { switchTab('trakt'); await flush(); }
    if (boundary === 'account') client.getCurrentUserId = () => 'different-account';
    if (boundary === 'token') client.accessToken = () => 'different-token';
    if (boundary === 'client') (globalThis as any).ApiClient = { ...client };
    accept({ Success: true });
    await flush();
    expect(pending.filter(request => request.url === '/JellyfinHelper/Discovery/My')).toHaveLength(0);
    expect((gridHost as any)._jfhDiscoverySource).toBe(boundary === 'source' ? 'trakt' : 'own');
  });

  test.each(['own', 'trakt', 'trending'].flatMap(source => ['request', 'dismiss'].map(action => [source, action])))('a surviving %s panel takes over %s refill before delayed removal completes', async (source, action) => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    if (source !== 'own') switchTab(source);
    await flush();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => options.type === 'POST' ? Promise.resolve(ajax(options)).then(() => ({ Success: true })) : ajax(options);
    const endpoint = '/JellyfinHelper/Discovery/My' + (source === 'own' ? '' : '/Trakt' + (source === 'trending' ? '/Trending' : ''));
    const pending = deferGets(endpoint);
    const card = gridHost.querySelector('.jfh-discovery-card')!;
    const id = Number((card as HTMLElement).dataset.tmdb);
    const button = card.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(id, 'movie', null, null, null, button);
    else ui.executeDismiss(id, 'movie', button);
    await flush();
    expect(card.isConnected).toBe(true);
    expect(pending).toHaveLength(0);
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    expect(card.isConnected).toBe(false);
    expect(pending).toHaveLength(1);
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    await vi.advanceTimersByTimeAsync(5300);
    expect(pending).toHaveLength(1);
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
  });

  test.each(['trakt', 'trending'])('a pool change after consuming the last %s cached card forces a new GET on a rapid Home return', async source => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt' + (source === 'trending' ? '/Trending' : '');
    const pending = deferGets(endpoint);
    const card = gridHost.querySelector('.jfh-discovery-card')!;
    ui.executeDismiss(Number((card as HTMLElement).dataset.tmdb), 'movie', card.querySelector('[data-jfh-action="dismiss"]'));
    await vi.advanceTimersByTimeAsync(300);
    expect(pending).toHaveLength(1);
    window.location.hash = '#/details?id=1';
    ui.syncDiscoveryLifecycle();
    ui.invalidateDiscoveryResult();
    window.location.hash = '#/home';
    ui.syncDiscoveryLifecycle();
    (source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, false);
    expect(pending).toHaveLength(2);
    const data = { ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBeNull();
    pending[1].resolve(source === 'trakt' ? { Linked: true, Result: data } : data);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
  });

  test.each(['before-close', 'during-exit'])('a new Home view takes over a protected removal after its dialog releases the card (%s)', async navigation => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let complete!: (value: unknown) => void;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? new Promise(resolve => { complete = resolve; }) : response;
    };
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    const card = gridHost.querySelector('.jfh-discovery-card')!;
    ui.executeDismiss(1, 'movie', card.querySelector('[data-jfh-action="dismiss"]'));
    ui.showProfilePopup(1, 'movie', card.querySelector('[data-jfh-action="request"]'), [{ ServerId: 1, ProfileId: 1, ProfileName: 'Test' }]);
    complete({ Success: true });
    await flush();
    if (navigation === 'before-close') {
      window.location.hash = '#/home?tab=3';
      ui.syncDiscoveryLifecycle();
    }
    expect(card.isConnected).toBe(true);
    expect(pending).toHaveLength(0);
    (document.querySelector('.jfh-discovery-popup-cancel') as HTMLButtonElement).click();
    if (navigation === 'during-exit') {
      window.location.hash = '#/home?tab=3';
      ui.syncDiscoveryLifecycle();
    }
    await vi.advanceTimersByTimeAsync(300);
    expect(card.isConnected).toBe(false);
    expect(pending).toHaveLength(1);
    pending[0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 9 }] });
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
  });

  test.each(['trakt', 'trending'].flatMap(source => ['request', 'dismiss'].map(action => [source, action])))('a partial %s cache cannot abandon a pending %s refill when its pool changes across Home leave and return', async (source, action) => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab(source);
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt' + (source === 'trending' ? '/Trending' : '');
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const data = { ...freshDelivery(), Recommendations: [2, 4].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) };
    client.ajax = (options: any) => {
      const response = ajax(options);
      if (options.type === 'POST') return Promise.resolve({ Success: true });
      return options.url === endpoint ? Promise.resolve(source === 'trakt' ? { Linked: true, Result: data } : data) : response;
    };
    (source === 'trakt' ? ui.renderTraktPersonal : ui.renderTraktTrending)(gridHost, true);
    await flush();
    const pending = deferGets(endpoint);
    const button = gridHost.querySelector(`[data-tmdb="2"] [data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(2, 'movie', null, null, null, button);
    else ui.executeDismiss(2, 'movie', button);
    await vi.advanceTimersByTimeAsync(action === 'request' ? 5300 : 300);
    expect(pending).toHaveLength(1);
    expect(gridHost.querySelector('[data-tmdb="4"]')).not.toBeNull();
    window.location.hash = '#/details?id=2';
    ui.syncDiscoveryLifecycle();
    ui.invalidateDiscoveryResult();
    window.location.hash = '#/home';
    ui.syncDiscoveryLifecycle();
    expect(pending).toHaveLength(2);
    const replacement = { ...data, Recommendations: [4, 9].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) };
    pending[0].resolve(source === 'trakt' ? { Linked: true, Result: replacement } : replacement);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).toBeNull();
    pending[1].resolve(source === 'trakt' ? { Linked: true, Result: replacement } : replacement);
    await flush();
    expect(gridHost.querySelector('[data-tmdb="9"]')).not.toBeNull();
    expect(gridHost.querySelector('[data-tmdb="2"]')).toBeNull();
  });

  test.each(['source', 'session'])('a suspended partial refill cannot transfer into another %s', async boundary => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    switchTab('trakt');
    await flush();
    const endpoint = '/JellyfinHelper/Discovery/My/Trakt';
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    const data = { ...freshDelivery(), Recommendations: [2, 4].map(TmdbId => ({ ...freshDelivery().Recommendations[0], TmdbId })) };
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.url === endpoint ? Promise.resolve({ Linked: true, Result: data }) : response;
    };
    ui.renderTraktPersonal(gridHost, true);
    await flush();
    const pending = deferGets(endpoint);
    ui.executeDismiss(2, 'movie', gridHost.querySelector('[data-tmdb="2"] [data-jfh-action="dismiss"]'));
    await vi.advanceTimersByTimeAsync(300);
    window.location.hash = '#/details?id=2';
    ui.syncDiscoveryLifecycle();
    expect((gridHost as any)._jfhSuspendedRefills).toHaveLength(1);
    if (boundary === 'source') switchTab('own');
    else client.getCurrentUserId = () => 'user-2';
    window.location.hash = '#/home';
    ui.syncDiscoveryLifecycle();
    expect(pending).toHaveLength(1);
    pending[0].resolve({ Linked: true, Result: { ...data, Recommendations: [{ ...data.Recommendations[0], TmdbId: 9 }] } });
    await flush();
    expect(host.querySelector('[data-tmdb="9"]')).toBeNull();
  });

  test('repeated off-Home navigation keeps one suspended intent per pending removal', async () => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return options.type === 'POST' ? Promise.resolve({ Success: true }) : response;
    };
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.submitRequest(1, 'movie', null, null, null, gridHost.querySelector('[data-jfh-action="request"]'));
    await flush();
    for (let index = 0; index < 20; index++) {
      window.location.hash = '#/details?id=' + index;
      ui.syncDiscoveryLifecycle();
      expect((gridHost as any)._jfhSuspendedRefills).toHaveLength(1);
    }
    expect(pending).toHaveLength(0);
    window.location.hash = '#/home';
    ui.syncDiscoveryLifecycle();
    expect(pending).toHaveLength(1);
    expect((gridHost as any)._jfhSuspendedRefills).toBeNull();
  });

  test.each(['source', 'session'])('an unfinished refill cannot transfer into another %s', async boundary => {
    const gridHost = await mountTabs(true);
    ui.syncDiscoveryLifecycle();
    await flush();
    const pending = deferGets('/JellyfinHelper/Discovery/My');
    ui.executeDismiss(1, 'movie', gridHost.querySelector('[data-jfh-action="dismiss"]'));
    await vi.advanceTimersByTimeAsync(300);
    expect(pending).toHaveLength(1);
    if (boundary === 'source') switchTab('trakt');
    else (globalThis as any).ApiClient.getCurrentUserId = () => 'user-2';
    window.location.hash = '#/home?tab=3';
    ui.syncDiscoveryLifecycle();
    expect(pending).toHaveLength(1);
    pending[0].resolve({ ...freshDelivery(), Recommendations: [{ ...freshDelivery().Recommendations[0], TmdbId: 8 }] });
    await flush();
    expect(host.querySelector('[data-tmdb="8"]')).toBeNull();
  });

  test('reports only the visible delivery and deduplicates successful visibility callbacks', async () => {
    render(FIRST);
    await show();
    await show();
    expect(posts()).toHaveLength(1);
    expect(posts()[0].body).toEqual({ DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'movie' }] });
  });

  test.each([true, false, undefined])('visible cards report impressions independently of availability (%s)', async verified => {
    render(FIRST, [1], undefined, { AvailabilityVerified: verified });
    expect((host.querySelector('[data-jfh-action="request"]') as HTMLButtonElement).disabled).toBe(false);
    expect(host.querySelector('[data-jfh-action="dismiss"]')).not.toBeNull();
    await show();
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'movie' }] }]);
    expect(calls.some(call => call.url.endsWith('/Request') || call.url.includes('/RequestPermissions'))).toBe(false);
  });

  test('impressions use card identity even when all action buttons are absent', async () => {
    render(FIRST, [1], undefined, { AvailabilityVerified: false, MediaType: ' TV ' });
    host.querySelector('.jfh-discovery-btn-row')!.remove();
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'tv' }] }]);
  });

  test('requested and pending request cards do not report impressions', async () => {
    render(FIRST, [1], undefined, { AlreadyRequested: true });
    await show();
    expect(posts()).toHaveLength(0);
    render(FIRST);
    const button = host.querySelector('[data-jfh-action="request"]') as HTMLButtonElement;
    button.disabled = true;
    await show();
    expect(posts()).toHaveLength(0);
    button.disabled = false;
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'movie' }] }]);
  });

  test('a request started after the visibility callback still suppresses the queued impression', async () => {
    render(FIRST);
    VisibilityObserver.instances.at(-1)!.show();
    const button = host.querySelector('[data-jfh-action="request"]') as HTMLButtonElement;
    button.disabled = true;
    vi.advanceTimersByTime(1);
    await flush();
    expect(posts()).toHaveLength(0);
    button.disabled = false;
    await show();
    expect(posts()).toHaveLength(1);
  });

  test.each([{ TmdbId: 0 }, { TmdbId: -1 }, { TmdbId: 'invalid' }, { MediaType: 'invalid' }, { MediaType: '' }])(
    'malformed card identities are never sent as impression evidence: %j', async overrides => {
      render(FIRST, [1], undefined, overrides);
      await show();
      expect(posts()).toHaveLength(0);
      expect(calls.some(call => call.method === 'GET')).toBe(false);
    },
  );

  test('an identical card in a new delivery carries the new token, not the previous snapshot', async () => {
    render(FIRST);
    await show();
    render(SECOND);
    await show();
    expect(posts().map(call => (call.body as any).DeliveryId)).toEqual([FIRST, SECOND]);
  });

  test('a rerender cancels pending old visibility and schedules the new delivery', async () => {
    render(FIRST);
    VisibilityObserver.instances.at(-1)!.show();
    render(SECOND);
    await show();
    expect(posts()).toHaveLength(1);
    expect((posts()[0].body as any).DeliveryId).toBe(SECOND);
  });

  test('an action renews observation for remaining cards without recording the consumed card', async () => {
    render(FIRST, [1, 2]);
    const old = VisibilityObserver.instances.at(-1)!;
    ui.consumeDiscoveryItem(1, 'movie');
    expect(old.active).toBe(false);
    expect(VisibilityObserver.instances.at(-1)).not.toBe(old);
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: FIRST, Items: [{ TmdbId: 2, MediaType: 'movie' }] }]);
  });

  test('closing a popup rechecks stationary cards whose pending impressions were suppressed', async () => {
    render(FIRST, [1, 2]);
    const button = host.querySelector('[data-jfh-action="dismiss"]')!;
    ui.showDismissConfirmation(1, 'movie', 'Movie 1', button);
    await show();
    expect(posts()).toHaveLength(0);
    const suppressed = VisibilityObserver.instances.at(-1)!;
    ui.closeDiscoveryPopup(button, true);
    expect(suppressed.active).toBe(false);
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'movie' }, { TmdbId: 2, MediaType: 'movie' }] }]);
  });

  test('nested shell surfaces never own a grid observer or replace a Trakt grid with an own-tab refresh', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    calls = ajaxRouter({ [root + '/Trakt']: { Linked: true, Result: freshDelivery() } });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    const shell = document.createElement('div');
    shell.className = 'jfh-ui-surface';
    document.body.appendChild(shell);
    shell.appendChild(host);
    render(FIRST, [1, 2], new Date(Date.now() - 1).toISOString());
    (host as any)._jfhDiscoverySource = 'trakt';
    ui.consumeDiscoveryItem(2, 'movie');
    expect((shell as any)._jfhImpressionObserver).toBeUndefined();
    expect(VisibilityObserver.instances.filter(observer => observer.active)).toHaveLength(1);
    await show();
    expect(calls.filter(call => call.method === 'GET').map(call => call.url)).toEqual([root + '/Trakt']);
  });

  test('protected old cards and refreshed siblings are sent in separate delivery batches', async () => {
    render(FIRST, [1, 2]);
    const firstCard = host.querySelector('.jfh-discovery-card')!;
    vi.spyOn((window as any).JellyfinHelperUi, 'ownsDialogTrigger').mockImplementation((card: unknown) => card === firstCard);
    render(SECOND, [1, 2]);
    await show();
    expect(posts().map(call => call.body)).toEqual([
      { DeliveryId: FIRST, Items: [{ TmdbId: 1, MediaType: 'movie' }] },
      { DeliveryId: SECOND, Items: [{ TmdbId: 2, MediaType: 'movie' }] },
    ]);
  });

  test.each(['request', 'dismiss'])('a %s action carries its protected card delivery even without an impression', async action => {
    calls = ajaxRouter({ '/Request': { Success: true }, '/Dismiss': { Success: true } });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST, [1, 2]);
    const protectedCard = host.querySelector('.jfh-discovery-card')!;
    vi.spyOn((window as any).JellyfinHelperUi, 'ownsDialogTrigger').mockImplementation((card: unknown) => card === protectedCard);
    render(SECOND, [1, 2]);
    const button = protectedCard.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(1, 'movie', null, null, null, button);
    else ui.executeDismiss(1, 'movie', button);
    await flush();
    const endpoint = action === 'request' ? '/Request' : '/Dismiss';
    expect(calls.filter(call => call.url.endsWith(endpoint)).map(call => call.body)).toEqual([{ TmdbId: 1, MediaType: 'movie', DeliveryId: FIRST }]);
    expect(posts()).toHaveLength(0);
  });

  test('a late old acknowledgement cannot undo acknowledgement of the new delivery', async () => {
    let resolveOld!: (value: unknown) => void;
    const old = new Promise(resolve => { resolveOld = resolve; });
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const response = ajax(options);
      return JSON.parse(options.data).DeliveryId === FIRST ? old : response;
    };
    render(FIRST);
    await show();
    render(SECOND);
    await show();
    resolveOld(undefined);
    await flush();
    await show();
    expect(posts()).toHaveLength(2);
  });

  test('failed feedback writes remain retryable', async () => {
    calls = ajaxRouter({}, ['/Impressions']);
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST);
    await show();
    await show();
    expect(posts()).toHaveLength(2);
  });

  test('expired cached cards acquire fresh server evidence before reporting visibility', async () => {
    calls = ajaxRouter({ '/JellyfinHelper/Discovery/My': freshDelivery(), '/Impressions': undefined });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST, [1], new Date(Date.now() - 1).toISOString());
    await show();
    expect(posts()).toHaveLength(0);
    expect(calls.some(call => call.method === 'GET')).toBe(true);
    await show();
    expect(posts().map(call => (call.body as any).DeliveryId)).toEqual([SECOND]);
  });

  test.each([false, undefined])('cards without verified availability still renew an expired delivery before reporting visibility (%s)', async verified => {
    calls = ajaxRouter({ '/JellyfinHelper/Discovery/My': freshDelivery({ AvailabilityVerified: verified }), '/Impressions': undefined });
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-1';
    render(FIRST, [1], new Date(Date.now() - 1).toISOString(), { AvailabilityVerified: verified });
    await show();
    expect(posts()).toHaveLength(0);
    expect(calls.filter(call => call.method === 'GET')).toHaveLength(1);
    expect((host.querySelector('[data-jfh-action="request"]') as HTMLButtonElement).disabled).toBe(false);
    await show();
    expect(posts().map(call => call.body)).toEqual([{ DeliveryId: SECOND, Items: [{ TmdbId: 1, MediaType: 'movie' }] }]);
  });

  test('an evicted delivery triggers a fresh response instead of repeatedly sending the stale token', async () => {
    calls = ajaxRouter({ '/JellyfinHelper/Discovery/My': freshDelivery(), '/Impressions': undefined });
    const client = (globalThis as any).ApiClient;
    client.getCurrentUserId = () => 'user-1';
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.type === 'POST' && JSON.parse(options.data).DeliveryId === FIRST ? Promise.reject({ status: 400 }) : result;
    };
    render(FIRST);
    await show();
    await show();
    expect(posts().map(call => (call.body as any).DeliveryId)).toEqual([FIRST, SECOND]);
    expect((host.querySelector('.jfh-discovery-card') as any)?._jfhDeliveryId).toBe(SECOND);
  });

  test.each(['request', 'dismiss'])('an acknowledged card renews its evicted delivery after a rejected %s without automatically retrying the action', async action => {
    const root = '/JellyfinHelper/Discovery/My';
    const endpoint = action === 'request' ? root + '/Request' : root + '/Dismiss';
    calls = ajaxRouter({ [root]: freshDelivery(), [root + '/Impressions']: undefined, [endpoint]: { Success: true } });
    const client = (globalThis as any).ApiClient;
    client.getCurrentUserId = () => 'user-1';
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.url === endpoint && JSON.parse(options.data).DeliveryId === FIRST
        ? Promise.reject({ status: 400, responseJSON: { Message: 'No matching recent discovery delivery for this action.' } }) : result;
    };
    render(FIRST, [1], new Date(Date.now() + 300_000).toISOString());
    await show();
    expect(posts()).toHaveLength(1); // The impression cannot drive recovery now: this card was already acknowledged.
    let button = host.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(1, 'movie', null, null, null, button);
    else ui.executeDismiss(1, 'movie', button);
    await flush();
    expect(calls.filter(call => call.url === endpoint)).toHaveLength(1);
    expect(calls.filter(call => call.method === 'GET' && call.url === root)).toHaveLength(1);
    expect((host.querySelector('.jfh-discovery-card') as any)._jfhDeliveryId).toBe(SECOND);
    button = host.querySelector(`[data-jfh-action="${action}"]`)!;
    expect((button as HTMLButtonElement).disabled).toBe(false);
    if (action === 'request') ui.submitRequest(1, 'movie', null, null, null, button);
    else ui.executeDismiss(1, 'movie', button);
    await flush();
    expect(calls.filter(call => call.url === endpoint).map(call => (call.body as any).DeliveryId)).toEqual([FIRST, SECOND]);
  });

  test('a delivery rejection after an unrelated mutation refreshes under the current generation', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    calls = ajaxRouter({ [root]: freshDelivery(), [root + '/Request']: { Success: true } });
    const client = (globalThis as any).ApiClient;
    client.getCurrentUserId = () => 'user-1';
    const ajax = client.ajax;
    let reject!: (error: unknown) => void;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.url.endsWith('/Request') ? new Promise((_, fail) => { reject = fail; }) : result;
    };
    render(FIRST, [1, 2]);
    ui.submitRequest(1, 'movie', null, null, null, host.querySelector('[data-jfh-action="request"]'));
    ui.consumeDiscoveryItem(2, 'movie');
    reject({ status: 400, responseJSON: { Message: 'No matching recent discovery delivery for this action.' } });
    await flush();
    expect((host.querySelector('.jfh-discovery-card') as any)._jfhDeliveryId).toBe(SECOND);
  });

  test.each(['request', 'dismiss'])('a detached Trakt %s still invalidates the delivery sent with its action', async action => {
    const gridHost = await mountTabs();
    switchTab('trakt');
    await flush();
    const client = (globalThis as any).ApiClient;
    const ajax = client.ajax;
    let reject!: (error: unknown) => void;
    client.ajax = (options: any) => {
      const result = ajax(options);
      return options.url.endsWith(action === 'request' ? '/Request' : '/Dismiss') ? new Promise((_resolve, fail) => { reject = fail; }) : result;
    };
    const button = gridHost.querySelector(`[data-jfh-action="${action}"]`)!;
    if (action === 'request') ui.submitRequest(2, 'movie', null, null, null, button);
    else ui.executeDismiss(2, 'movie', button);
    switchTab('own');
    await flush();
    expect(button.isConnected).toBe(false);
    const callCount = calls.length;
    reject({ status: 400, responseJSON: { Message: 'No matching recent discovery delivery for this action.' } });
    await flush();
    expect(calls).toHaveLength(callCount);
    const pending = deferGets('/JellyfinHelper/Discovery/My/Trakt');
    switchTab('trakt');
    expect(pending).toHaveLength(1);
    expect(gridHost.querySelector('.jfh-discovery-spinner')).not.toBeNull();
    expect(calls.filter(call => call.method === 'POST' && !call.url.endsWith('/Impressions'))).toHaveLength(1);
  });

  test('a failed renewal leaves the old token invalid even when a cache-first render repeats it', async () => {
    const root = '/JellyfinHelper/Discovery/My';
    calls = ajaxRouter({ [root + '/Request']: { Success: true } });
    const client = (globalThis as any).ApiClient;
    client.getCurrentUserId = () => 'user-1';
    const ajax = client.ajax;
    client.ajax = (options: any) => {
      ajax(options);
      return Promise.reject(options.type === 'GET' ? { status: 503 } : { status: 400, responseJSON: { Message: 'No matching recent discovery delivery for this action.' } });
    };
    render(FIRST);
    ui.submitRequest(1, 'movie', null, null, null, host.querySelector('[data-jfh-action="request"]'));
    await flush();
    render(FIRST);
    ui.handleRequest({ currentTarget: host.querySelector('[data-jfh-action="request"]') });
    await flush();
    expect(calls.filter(call => call.url.endsWith('/Request'))).toHaveLength(1);
    expect(calls.filter(call => call.method === 'GET' && call.url === root)).toHaveLength(2);
  });

  test('delivery refresh cannot commit across an account change', async () => {
    let finish!: (value: unknown) => void;
    const pending = new Promise(resolve => { finish = resolve; });
    const client = (globalThis as any).ApiClient;
    client.ajax = () => pending;
    render(FIRST, [1], new Date(Date.now() - 1).toISOString());
    await show();
    client.getCurrentUserId = () => 'user-2';
    finish(freshDelivery());
    await flush();
    expect((host.querySelector('.jfh-discovery-card') as any)._jfhDeliveryId).toBe(FIRST);
    expect(posts()).toHaveLength(0);
  });

  test('nonempty Trakt caches stop being fresh when their server delivery expires', () => {
    const data = freshDelivery();
    const entry = ui.makeTraktCacheEntry(data, 'user-1');
    expect(ui.traktCacheFresh(entry)).toBe(true);
    data.DeliveryExpiresAtUtc = new Date(Date.now() - 1).toISOString();
    expect(ui.traktCacheFresh(entry)).toBe(false);
  });

  test('missing delivery ids and stale account sessions never report visibility', async () => {
    render(undefined);
    await show();
    expect(posts()).toHaveLength(0);
    render(FIRST);
    VisibilityObserver.instances.at(-1)!.show();
    (globalThis as any).ApiClient.getCurrentUserId = () => 'user-2';
    vi.advanceTimersByTime(1);
    await flush();
    expect(posts()).toHaveLength(0);
  });
});
