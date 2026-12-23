import { afterAll, afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { freshDiscoveryHelpers, saveCoverage, UiBridge } from '../src/loader.js';

afterAll(saveCoverage);

const OWN = '/JellyfinHelper/Discovery/My';
const TRAKT = OWN + '/Trakt';
const TRAKT_STATUS = TRAKT + '?statusOnly=true';
const TRAKT_TRENDING = TRAKT + '/Trending';
const SIMKL = OWN + '/Simkl';
const SIMKL_STATUS = SIMKL + '?statusOnly=true';
const SIMKL_SYNC = SIMKL + '/Sync';
const SIMKL_TRENDING = SIMKL + '/Trending';
const PERMISSIONS = OWN + '/RequestPermissions/radarr?mediaType=movie';
const SECOND = 1000;
const MINUTE = 60 * SECOND;
const REVISION = 1766300000000;

const IMPORTING = 'Importing your SIMKL history. This can take a few minutes.';
const SIGN_IN_AGAIN = 'Your SIMKL login has ended. Ask your server administrator to link your account again in the official SIMKL plugin.';
const EMPTY = 'No SIMKL suggestions yet. Finish or rate a few titles on SIMKL.';

type Reply = () => Promise<unknown>;
type State = 'notLinked' | 'signInAgain' | 'importing' | 'ready' | 'unavailable';

function list(title: string, id: number, over: Record<string, unknown> = {}) {
  return { Recommendations: [{ Title: title, TmdbId: id, MediaType: 'movie', Score: 0.8, Genres: [], AvailabilityVerified: true, ...over }] };
}

function simkl(state: State, revision = state === 'ready' ? REVISION : 0, result: unknown = null) {
  return { Linked: state !== 'notLinked', State: state, Revision: revision, Result: result };
}

const ok = (value: unknown): Reply => () => Promise.resolve(value);
const fail = (status: number): Reply => () => Promise.reject({ status });
const never: Reply = () => new Promise(() => undefined);

function deferred() {
  let resolve!: (value: unknown) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
  return { promise, resolve, reject };
}

let documentVisibility: DocumentVisibilityState = 'visible';
let stop: (() => void) | null = null;

beforeEach(() => {
  document.body.innerHTML = '';
  document.head.innerHTML = '';
  documentVisibility = 'visible';
  vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => documentVisibility);
  // jsdom has no layout, so every element counts as on screen unless its tab or document is hidden.
  vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ x: 0, y: 0, left: 0, top: 0, right: 100, bottom: 100, width: 100, height: 100, toJSON: () => ({}) });
  window.history.replaceState(null, '', '#/home');
});

afterEach(() => {
  stop?.();
  stop = null;
  vi.restoreAllMocks();
  delete (globalThis as any).JellyfinHelperTabs;
});

/** Lets requests, rendering and the page's own change observer settle without reaching any poll. */
async function settle() {
  await vi.advanceTimersByTimeAsync(100);
}

/** Runs the shipped lifecycle against a Home page whose Discovery tab starts in the background. */
async function start(replies: Record<string, Reply> = {}, user = 'a') {
  const routes: Record<string, Reply> = {
    [OWN]: ok(list('Own title', 1)),
    [TRAKT_STATUS]: fail(403), [TRAKT]: fail(403), [TRAKT_TRENDING]: fail(403),
    [SIMKL_STATUS]: ok(simkl('ready')),
    [SIMKL]: ok(simkl('ready', REVISION, list('SIMKL title', 2))),
    [SIMKL_SYNC]: ok(simkl('ready')),
    [SIMKL_TRENDING]: ok(list('SIMKL trending title', 3)),
    ...replies,
  };
  const session = { user, server: '' };
  const calls: { url: string; type: string; user: string }[] = [];
  (globalThis as any).ApiClient = {
    getUrl: (path: string) => session.server + path,
    getCurrentUserId: () => session.user,
    accessToken: () => 'token-' + session.user,
    ajax: (request: { url: string; type: string }) => {
      const url = request.url.slice(session.server.length);
      calls.push({ url, type: request.type, user: session.user });
      return (routes[url] ?? ok({}))();
    },
  };
  let panel: HTMLElement | null = null;
  let activate: ((panel: HTMLElement) => void) | null = null;
  (globalThis as any).JellyfinHelperTabs = {
    register: (_id: string, _title: string, onMount: (p: HTMLElement) => void, _icon: string, onActivate: (p: HTMLElement) => void) => {
      panel = document.createElement('div');
      panel.className = 'tabContent';
      panel.id = 'jfh-tab-panel-discovery';
      document.body.appendChild(panel);
      activate = onActivate;
      onMount(panel);
    },
    unregister: () => { panel?.remove(); panel = null; },
    focus: () => true,
  };
  const ui: UiBridge = freshDiscoveryHelpers();
  stop = ui.initDiscoveryLifecycle();
  await settle();
  const page = {
    ui, routes, calls, session,
    panel: () => panel!,
    count: (url: string) => calls.filter(call => call.url === url).length,
    tabs: () => Array.from(document.querySelectorAll('.jfh-discovery-tab')).map(tab => tab.textContent),
    activeTab: () => (document.querySelector('.jfh-discovery-tab-active') as HTMLElement | null)?.dataset.tab,
    titles: () => Array.from(document.querySelectorAll('.jfh-discovery-card-title')).map(title => title.textContent),
    text: () => document.querySelector('.jfh-discovery-tab-host')?.textContent ?? '',
    show: async () => {
      panel!.classList.add('is-active');
      activate!(panel!);
      await settle();
    },
    hide: async () => { panel!.classList.remove('is-active'); await settle(); },
    setDocumentVisibility: async (state: DocumentVisibilityState) => {
      documentVisibility = state;
      document.dispatchEvent(new Event('visibilitychange'));
      await settle();
    },
    go: async (hash: string) => {
      window.history.replaceState(null, '', hash);
      window.dispatchEvent(new Event('hashchange'));
      await settle();
    },
    open: async (tab: string) => {
      (document.querySelector(`[data-tab="${tab}"]`) as HTMLElement).click();
      await settle();
    },
    switchTo: async (next: string) => {
      session.user = next;
      window.dispatchEvent(new Event('pageshow'));
      await settle();
    },
  };
  return page;
}

const traktOn = (linked = true): Record<string, Reply> => ({
  [TRAKT_STATUS]: ok({ Linked: linked, Result: null }),
  [TRAKT]: ok({ Linked: linked, Result: linked ? list('Trakt title', 4) : null }),
  [TRAKT_TRENDING]: ok(list('Trakt trending title', 5)),
});
const simklOff: Record<string, Reply> = { [SIMKL_STATUS]: fail(403), [SIMKL]: fail(403), [SIMKL_SYNC]: fail(403), [SIMKL_TRENDING]: fail(403) };
const simklUnlinked: Record<string, Reply> = { [SIMKL_STATUS]: ok(simkl('notLinked')), [SIMKL]: ok(simkl('notLinked')), [SIMKL_SYNC]: ok(simkl('notLinked')) };

function inState(state: State, revision?: number): Record<string, Reply> {
  const answer = ok(simkl(state, revision));
  return { [SIMKL_STATUS]: answer, [SIMKL]: answer, [SIMKL_SYNC]: answer };
}

describe('Discovery tabs for two services', () => {
  test.each([
    { name: 'neither service', replies: simklOff, tabs: [] },
    { name: 'Trakt only, linked', replies: { ...simklOff, ...traktOn() }, tabs: ['For you', 'Trakt for you', 'Trakt trending'] },
    { name: 'Trakt only, unlinked', replies: { ...simklOff, ...traktOn(false) }, tabs: ['For you', 'Trakt trending'] },
    { name: 'SIMKL only, linked', replies: {}, tabs: ['For you', 'SIMKL for you', 'SIMKL trending'] },
    { name: 'SIMKL only, unlinked', replies: simklUnlinked, tabs: ['For you', 'SIMKL trending'] },
    { name: 'both, linked', replies: traktOn(), tabs: ['For you', 'Trakt for you', 'Trakt trending', 'SIMKL for you', 'SIMKL trending'] },
    { name: 'both, only Trakt linked', replies: { ...traktOn(), ...simklUnlinked }, tabs: ['For you', 'Trakt for you', 'Trakt trending', 'SIMKL trending'] },
    { name: 'both, only SIMKL linked', replies: traktOn(false), tabs: ['For you', 'Trakt trending', 'SIMKL for you', 'SIMKL trending'] },
  ])('$name', async ({ replies, tabs }) => {
    const page = await start(replies);
    await page.show();
    expect(page.tabs()).toEqual(tabs);
    expect(page.titles()).toEqual(['Own title']);
  });

  test('each SIMKL tab shows its own list', async () => {
    const page = await start(traktOn());
    await page.show();
    await page.open('simkl');
    expect(page.titles()).toEqual(['SIMKL title']);
    await page.open('simkl-trending');
    expect(page.titles()).toEqual(['SIMKL trending title']);
    await page.open('trakt');
    expect(page.titles()).toEqual(['Trakt title']);
  });

  test('an answer that is no SIMKL status shows no SIMKL tab', async () => {
    const page = await start({ [SIMKL_STATUS]: ok({}) });
    await page.show();
    expect(page.tabs()).toEqual([]);
  });

  test.each([
    { late: 'SIMKL', status: SIMKL_STATUS, answer: simkl('ready'), first: 'trakt', firstTitle: 'Trakt title', url: TRAKT },
    { late: 'Trakt', status: TRAKT_STATUS, answer: { Linked: true, Result: null }, first: 'simkl', firstTitle: 'SIMKL title', url: SIMKL },
  ])('tabs of $late that arrive late leave the open list and the focus alone', async ({ status, answer, first, firstTitle, url }) => {
    const probe = deferred();
    const page = await start({ ...traktOn(), [status]: () => probe.promise });
    await page.show();
    await page.open(first);
    const card = document.querySelector('.jfh-discovery-card');
    const fetched = page.count(url);
    (document.querySelector(`[data-tab="${first}"]`) as HTMLElement).focus();
    probe.resolve(answer);
    await settle();
    expect(page.tabs()).toHaveLength(5);
    expect(page.activeTab()).toBe(first);
    expect((document.activeElement as HTMLElement).dataset.tab).toBe(first);
    expect(page.titles()).toEqual([firstTitle]);
    expect(document.querySelector('.jfh-discovery-card')).toBe(card);
    expect(page.count(url)).toBe(fetched);
  });

  test('the score on SIMKL tabs is labelled as a local score, the own score is not', async () => {
    const page = await start();
    await page.show();
    expect(document.querySelector('.jfh-discovery-local-score')).toBeNull();
    for (const tab of ['simkl', 'simkl-trending']) {
      await page.open(tab);
      expect(document.querySelector('.jfh-discovery-local-score')!.textContent).toBe('Local score');
    }
  });

  test('an empty SIMKL trending list does not ask the user to rate titles', async () => {
    const page = await start({ [SIMKL_TRENDING]: ok({ Recommendations: [] }) });
    await page.show();
    await page.open('simkl-trending');
    expect(page.text()).toContain('No suggestions available yet.');
    expect(page.text()).not.toContain(EMPTY);
  });
});

describe('one service failing leaves the other alone', () => {
  const failures: { name: string; reply: Reply }[] = [
    { name: 'is refused', reply: fail(403) },
    { name: 'fails', reply: fail(500) },
    { name: 'never answers', reply: never },
  ];
  const services = [
    { broken: 'SIMKL', status: SIMKL_STATUS, healthy: ['For you', 'Trakt for you', 'Trakt trending'], tab: 'trakt', title: 'Trakt title', url: TRAKT },
    { broken: 'Trakt', status: TRAKT_STATUS, healthy: ['For you', 'SIMKL for you', 'SIMKL trending'], tab: 'simkl', title: 'SIMKL title', url: SIMKL },
  ];

  test.each(services.flatMap(service => failures.map(failure => ({ ...service, ...failure }))))(
    'the $broken status check $name', async ({ status, reply, healthy, tab, title, url }) => {
      const page = await start({ ...traktOn(), [status]: reply });
      await page.show();
      await page.open(tab);
      await vi.advanceTimersByTimeAsync(13 * SECOND);
      expect(page.tabs()).toEqual(healthy);
      expect(page.activeTab()).toBe(tab);
      expect(page.titles()).toEqual([title]);
      expect(page.count(url)).toBe(1);
      expect(document.querySelector('.jfh-trakt-pending')).toBeNull();
    });

  test('the waiting mark goes away when one service is refused and the other never answers', async () => {
    await start({ [SIMKL_STATUS]: never });
    await vi.advanceTimersByTimeAsync(SECOND);
    await vi.advanceTimersByTimeAsync(12 * SECOND);
    expect(document.querySelector('.jfh-trakt-pending')).toBeNull();
  });

  test('the waiting mark goes away when the status checks are refused late, once the last one has answered', async () => {
    const trakt = deferred();
    const simklProbe = deferred();
    await start({ [TRAKT_STATUS]: () => trakt.promise, [SIMKL_STATUS]: () => simklProbe.promise });
    await vi.advanceTimersByTimeAsync(SECOND);
    expect(document.querySelector('.jfh-trakt-pending')).not.toBeNull();
    trakt.reject({ status: 403 });
    await settle();
    expect(document.querySelector('.jfh-trakt-pending')).not.toBeNull();
    simklProbe.reject({ status: 403 });
    await settle();
    expect(document.querySelector('.jfh-trakt-pending')).toBeNull();
  });

  test('SIMKL switched off while a Trakt tab is open removes only the SIMKL tabs', async () => {
    const page = await start({ ...traktOn(), [SIMKL_SYNC]: fail(403) });
    // Opening the page asks SIMKL for a check, which is refused.
    await page.show();
    await page.open('trakt');
    expect(page.tabs()).toEqual(['For you', 'Trakt for you', 'Trakt trending']);
    expect(page.activeTab()).toBe('trakt');
    expect(page.titles()).toEqual(['Trakt title']);
    expect(page.count(TRAKT)).toBe(1);
  });

  test('SIMKL switched off while its tab is open falls back to For you and keeps the Trakt tabs', async () => {
    const page = await start({ ...traktOn(), [SIMKL_TRENDING]: fail(500) });
    await page.show();
    page.routes[SIMKL_TRENDING] = fail(403);
    await page.open('simkl-trending');
    expect(page.tabs()).toEqual(['For you', 'Trakt for you', 'Trakt trending']);
    expect(page.activeTab()).toBe('own');
    expect(page.titles()).toEqual(['Own title']);
  });

  test('Trakt switched off while a SIMKL tab is open keeps the SIMKL list', async () => {
    const pending = deferred();
    const page = await start({ ...traktOn(), [TRAKT_TRENDING]: () => pending.promise });
    await page.show();
    await page.open('simkl');
    const card = document.querySelector('.jfh-discovery-card');
    pending.reject({ status: 403 });
    await settle();
    expect(page.tabs()).toEqual(['For you', 'SIMKL for you', 'SIMKL trending']);
    expect(page.activeTab()).toBe('simkl');
    expect(document.querySelector('.jfh-discovery-card')).toBe(card);
    expect(page.count(SIMKL)).toBe(1);
  });

  test('a failed SIMKL list shows an error inside its tab only', async () => {
    const page = await start({ ...traktOn(), [SIMKL]: fail(500) });
    await page.show();
    await page.open('simkl');
    expect(page.text()).toContain('Could not load discovery suggestions.');
    expect(page.tabs()).toHaveLength(5);
    await page.open('trakt');
    expect(page.titles()).toEqual(['Trakt title']);
  });
});

describe('SIMKL states', () => {
  test.each<{ state: State; message: string }>([
    { state: 'importing', message: IMPORTING },
    { state: 'signInAgain', message: SIGN_IN_AGAIN },
    { state: 'unavailable', message: 'SIMKL is not responding. Please try again later.' },
    { state: 'ready', message: EMPTY },
  ])('$state shows its message and no cards', async ({ state, message }) => {
    const page = await start(inState(state));
    await page.show();
    await page.open('simkl');
    expect(page.tabs()).toContain('SIMKL for you');
    expect(page.text()).toBe(message);
    expect(page.titles()).toEqual([]);
  });

  test('cards go away when the login ends', async () => {
    const page = await start();
    await page.show();
    await page.open('simkl');
    expect(page.titles()).toEqual(['SIMKL title']);
    Object.assign(page.routes, inState('signInAgain', REVISION));
    await vi.advanceTimersByTimeAsync(5 * SECOND);
    await settle();
    expect(page.titles()).toEqual([]);
    expect(page.text()).toContain('Your SIMKL login has ended.');
  });

  test('a list that is still being built is asked for once more, like Trakt\'s', async () => {
    const page = await start({ [SIMKL]: ok(simkl('ready', REVISION, { Recommendations: [], RefreshDeferred: true })) });
    await page.show();
    await page.open('simkl');
    expect(page.text()).toContain('We will check again automatically shortly.');
    page.routes[SIMKL] = ok(simkl('ready', REVISION, list('Built title', 9)));
    await vi.advanceTimersByTimeAsync(16 * SECOND);
    expect(page.titles()).toEqual(['Built title']);
  });

  test('an account unlinked meanwhile loses its personal tab and falls back to For you', async () => {
    const page = await start({ [SIMKL]: fail(500) });
    await page.show();
    page.routes[SIMKL] = ok(simkl('notLinked'));
    await page.open('simkl');
    expect(page.tabs()).toEqual(['For you', 'SIMKL trending']);
    expect(page.activeTab()).toBe('own');
    expect(page.titles()).toEqual(['Own title']);
  });

  test('a slow list that finds the account unlinked is believed although a check answered meanwhile', async () => {
    const slow = deferred();
    const page = await start({ ...traktOn(), [SIMKL]: () => slow.promise });
    await page.show();
    await page.open('simkl');
    await vi.advanceTimersByTimeAsync(6 * SECOND);
    slow.resolve(simkl('notLinked', REVISION));
    await settle();
    expect(page.tabs()).toEqual(['For you', 'Trakt for you', 'Trakt trending', 'SIMKL trending']);
    expect(page.titles()).toEqual(['Own title']);
    expect(document.body.textContent).not.toContain('Trakt is not linked');
  });

  test('coming back after signing in again checks the status anew', async () => {
    const page = await start(inState('signInAgain'));
    await page.show();
    await page.hide();
    await vi.advanceTimersByTimeAsync(16 * SECOND);
    Object.assign(page.routes, inState('ready'), { [SIMKL]: ok(simkl('ready', REVISION, list('SIMKL title', 2))) });
    await page.show();
    await page.open('simkl');
    expect(page.titles()).toEqual(['SIMKL title']);
  });
});

describe('asking for a SIMKL check', () => {
  test('happens when the tab is opened, not while it is preloaded on the home page', async () => {
    const page = await start();
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    expect(page.count(SIMKL_STATUS)).toBe(1);
    expect(page.count(SIMKL_SYNC)).toBe(0);
    await page.show();
    expect(page.calls.filter(call => call.url === SIMKL_SYNC)).toEqual([{ url: SIMKL_SYNC, type: 'POST', user: 'a' }]);
  });

  test('waits for a hidden document', async () => {
    documentVisibility = 'hidden';
    const page = await start();
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(0);
    await page.setDocumentVisibility('visible');
    expect(page.count(SIMKL_SYNC)).toBe(1);
  });

  test('is not sent for an account without SIMKL', async () => {
    const page = await start(simklUnlinked);
    await page.show();
    await vi.advanceTimersByTimeAsync(MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(0);
  });

  test('is sent at most once per 30 minutes, also after leaving the page', async () => {
    const page = await start();
    await page.show();
    await page.open('simkl');
    await page.hide();
    await page.show();
    await page.go('#/movies');
    await page.go('#/home');
    await page.show();
    await vi.advanceTimersByTimeAsync(28 * MINUTE);
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await vi.advanceTimersByTimeAsync(3 * MINUTE);
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('is limited per user and per server', async () => {
    const page = await start();
    await page.show();
    await page.switchTo('b');
    await page.show();
    expect(page.calls.filter(call => call.url === SIMKL_SYNC).map(call => call.user)).toEqual(['a', 'b']);
    await page.switchTo('a');
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(2);
    page.session.server = 'https://other.example';
    window.dispatchEvent(new Event('pageshow'));
    await settle();
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(3);
  });

  test('a failed check is not repeated early and changes nothing', async () => {
    const page = await start({ [SIMKL_SYNC]: fail(500) });
    await page.show();
    await page.hide();
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(1);
    expect(page.tabs()).toHaveLength(3);
    expect(page.titles()).toEqual(['Own title']);
  });
});

describe('asking for a SIMKL check again', () => {
  type Page = Awaited<ReturnType<typeof start>>;

  /** Leaves Discovery for a while and opens it again. */
  async function returnAfter(page: Page, time: number) {
    await page.hide();
    await vi.advanceTimersByTimeAsync(time);
    await page.show();
  }

  test('happens every minute while an import is followed, and the following still ends', async () => {
    const page = await start(inState('importing'));
    await page.show();
    const polls = page.count(SIMKL_STATUS);
    await vi.advanceTimersByTimeAsync(55 * SECOND);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    expect(page.count(SIMKL_SYNC)).toBe(2);
    await vi.advanceTimersByTimeAsync(20 * MINUTE);
    expect(page.count(SIMKL_STATUS)).toBe(polls + 30);
    const syncs = page.count(SIMKL_SYNC);
    expect(syncs).toBeLessThanOrEqual(6);
    await vi.advanceTimersByTimeAsync(20 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(syncs);
  });

  test('brings an import back whose first request was lost', async () => {
    const page = await start({ ...inState('importing'), [SIMKL_SYNC]: fail(500) });
    await page.show();
    await page.open('simkl');
    page.routes[SIMKL_SYNC] = () => {
      Object.assign(page.routes, inState('ready'), { [SIMKL]: ok(simkl('ready', REVISION, list('SIMKL title', 2))) });
      return Promise.resolve(simkl('importing'));
    };
    await vi.advanceTimersByTimeAsync(75 * SECOND);
    expect(page.titles()).toEqual(['SIMKL title']);
  });

  test('happens after five minutes when SIMKL was unavailable, but only when the page is shown again', async () => {
    const page = await start(inState('unavailable'));
    await page.show();
    await vi.advanceTimersByTimeAsync(4 * MINUTE);
    await returnAfter(page, 30 * SECOND);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await vi.advanceTimersByTimeAsync(10 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await page.setDocumentVisibility('hidden');
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await page.setDocumentVisibility('visible');
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('does not happen while Discovery is hidden', async () => {
    const page = await start(inState('importing'));
    await page.show();
    await page.hide();
    await vi.advanceTimersByTimeAsync(20 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test.each<State>(['ready', 'signInAgain'])('still takes 30 minutes in the state %s', async state => {
    const page = await start(inState(state));
    await page.show();
    await returnAfter(page, 28 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await returnAfter(page, 3 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });
});

describe('signing in to SIMKL again', () => {
  type Page = Awaited<ReturnType<typeof start>>;
  const ready: Record<string, Reply> = { ...inState('ready'), [SIMKL]: ok(simkl('ready', REVISION, list('SIMKL title', 2))) };
  const syncs = (page: Page) => page.calls.filter(call => call.url === SIMKL_SYNC).map(call => call.user);

  /** Leaves the Discovery tab long enough for its status to be read again on return. */
  async function comeBack(page: Page, replies: Record<string, Reply>) {
    await page.hide();
    await vi.advanceTimersByTimeAsync(16 * SECOND);
    Object.assign(page.routes, replies);
    await page.show();
  }

  test('from an ended login asks for one more sync and follows the import', async () => {
    const page = await start(inState('signInAgain'));
    await page.show();
    await page.open('simkl');
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await comeBack(page, inState('importing'));
    expect(page.count(SIMKL_SYNC)).toBe(2);
    expect(page.text()).toBe(IMPORTING);
    Object.assign(page.routes, ready);
    await vi.advanceTimersByTimeAsync(11 * SECOND);
    expect(page.titles()).toEqual(['SIMKL title']);
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('from an account that was not linked asks for one more sync and follows the import', async () => {
    const page = await start();
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(1);
    // The remaining checks of the first sync find the account unlinked.
    Object.assign(page.routes, simklUnlinked);
    await vi.advanceTimersByTimeAsync(6 * SECOND);
    expect(page.tabs()).toEqual(['For you', 'SIMKL trending']);
    await comeBack(page, inState('importing'));
    expect(page.count(SIMKL_SYNC)).toBe(2);
    Object.assign(page.routes, ready);
    await vi.advanceTimersByTimeAsync(11 * SECOND);
    await page.open('simkl');
    expect(page.titles()).toEqual(['SIMKL title']);
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('with a saved history asks for one more sync', async () => {
    const page = await start(inState('signInAgain', REVISION));
    await page.show();
    await comeBack(page, ready);
    expect(page.count(SIMKL_SYNC)).toBe(2);
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    await comeBack(page, {});
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('is noticed after the page was rebuilt in between', async () => {
    const page = await start(inState('signInAgain'));
    await page.show();
    await page.switchTo('');
    Object.assign(page.routes, inState('importing'));
    await page.switchTo('a');
    expect(syncs(page)).toEqual(['a']);
    await page.show();
    expect(syncs(page)).toEqual(['a', 'a']);
  });

  test('is noticed when the first sync request got no usable answer', async () => {
    const page = await start({ ...inState('signInAgain'), [SIMKL_SYNC]: fail(500) });
    await page.show();
    await comeBack(page, inState('importing'));
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('just before the first sync request needs no second one', async () => {
    const page = await start(inState('signInAgain'));
    page.routes[SIMKL_SYNC] = ok(simkl('importing'));
    page.routes[SIMKL_STATUS] = ok(simkl('importing'));
    await page.show();
    // Short of the minute after which an import is asked for again anyway.
    await vi.advanceTimersByTimeAsync(50 * SECOND);
    expect(page.count(SIMKL_SYNC)).toBe(1);
  });

  test('waits until Discovery is really visible', async () => {
    const page = await start(inState('signInAgain'));
    await page.show();
    await page.hide();
    await vi.advanceTimersByTimeAsync(16 * SECOND);
    Object.assign(page.routes, inState('importing'));
    page.ui.renderDiscovery(page.panel());
    await settle();
    expect(page.count(SIMKL_STATUS)).toBe(2);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    await page.show();
    expect(page.count(SIMKL_SYNC)).toBe(2);
  });

  test('is the only reason: other changes of state send nothing before their own wait is over', async () => {
    const page = await start(inState('importing'));
    await page.show();
    for (const state of ['unavailable', 'importing', 'ready', 'unavailable', 'ready'] as State[]) {
      await comeBack(page, inState(state));
    }
    expect(page.count(SIMKL_SYNC)).toBe(1);
  });

  test('sends nothing for another user', async () => {
    const page = await start(ready, 'b');
    await page.show();
    Object.assign(page.routes, inState('signInAgain'));
    await page.switchTo('a');
    await page.show();
    Object.assign(page.routes, ready);
    await page.switchTo('b');
    await page.show();
    await vi.advanceTimersByTimeAsync(MINUTE);
    expect(syncs(page)).toEqual(['b', 'a']);
  });

  test.each<{ state: State; before: string }>([
    { state: 'signInAgain', before: 'Your SIMKL login has ended.' },
    { state: 'unavailable', before: 'SIMKL is not responding.' },
  ])('$state is looked at again when the user returns to the browser tab', async ({ state, before }) => {
    const page = await start(inState(state));
    await page.show();
    await page.open('simkl');
    expect(page.text()).toContain(before);
    await page.setDocumentVisibility('hidden');
    Object.assign(page.routes, ready);
    await vi.advanceTimersByTimeAsync(16 * SECOND);
    const checks = page.count(SIMKL_STATUS);
    await page.setDocumentVisibility('visible');
    expect(page.count(SIMKL_STATUS)).toBe(checks + 1);
    expect(page.titles()).toEqual(['SIMKL title']);
  });

  test('a return within 15 seconds or in another Home tab checks nothing', async () => {
    const page = await start(inState('signInAgain'));
    await page.show();
    const checks = page.count(SIMKL_STATUS);
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    await page.setDocumentVisibility('hidden');
    await page.setDocumentVisibility('visible');
    expect(page.count(SIMKL_STATUS)).toBe(checks);
    await page.hide();
    await vi.advanceTimersByTimeAsync(MINUTE);
    await page.setDocumentVisibility('hidden');
    await page.setDocumentVisibility('visible');
    expect(page.count(SIMKL_STATUS)).toBe(checks);
  });

  test('failing checks on return are not repeated within 15 seconds', async () => {
    const page = await start(inState('unavailable'));
    await page.show();
    page.routes[SIMKL_STATUS] = fail(500);
    await vi.advanceTimersByTimeAsync(16 * SECOND);
    const checks = page.count(SIMKL_STATUS);
    for (let i = 0; i < 3; i++) {
      await page.setDocumentVisibility('hidden');
      await page.setDocumentVisibility('visible');
    }
    expect(page.count(SIMKL_STATUS)).toBe(checks + 1);
  });
});

describe('following a SIMKL check', () => {
  const polls = (page: { count: (url: string) => number }) => page.count(SIMKL_STATUS);

  test('an import is polled every 10 seconds for at most 5 minutes', async () => {
    const page = await start(inState('importing'));
    await page.show();
    const before = polls(page);
    await vi.advanceTimersByTimeAsync(9 * SECOND);
    expect(polls(page)).toBe(before);
    await vi.advanceTimersByTimeAsync(SECOND);
    expect(polls(page)).toBe(before + 1);
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    expect(polls(page)).toBe(before + 2);
    await vi.advanceTimersByTimeAsync(20 * MINUTE);
    expect(polls(page)).toBe(before + 30);
  });

  test('an import that has been saved is followed for another 5 minutes while its ids are looked up', async () => {
    const page = await start(inState('importing'));
    await page.show();
    const before = polls(page);
    await vi.advanceTimersByTimeAsync(4 * MINUTE + 5 * SECOND);
    expect(polls(page)).toBe(before + 24);
    Object.assign(page.routes, inState('importing', REVISION));
    await vi.advanceTimersByTimeAsync(20 * MINUTE);
    expect(polls(page)).toBe(before + 25 + 30);
  });

  test('a finished check of a known history is looked at after about 5, 15 and 40 seconds only', async () => {
    const page = await start();
    await page.show();
    const before = polls(page);
    const seen: number[] = [];
    for (let second = 1; second <= 120; second++) {
      const count = polls(page);
      await vi.advanceTimersByTimeAsync(SECOND);
      if (polls(page) > count) seen.push(second);
    }
    expect(seen).toEqual([5, 15, 40]);
    await vi.advanceTimersByTimeAsync(20 * MINUTE);
    expect(polls(page)).toBe(before + 3);
  });

  test.each<State>(['signInAgain', 'unavailable'])('nothing is polled in the state %s', async state => {
    const page = await start(inState(state));
    await page.show();
    const before = polls(page);
    await vi.advanceTimersByTimeAsync(10 * MINUTE);
    expect(polls(page)).toBe(before);
  });

  test.each<{ name: string; leave: (page: any) => Promise<void>; back: (page: any) => Promise<void> }>([
    { name: 'the tab is hidden', leave: page => page.hide(), back: page => page.show() },
    { name: 'the document is hidden', leave: page => page.setDocumentVisibility('hidden'), back: page => page.setDocumentVisibility('visible') },
    { name: 'the user leaves the page', leave: page => page.go('#/movies'), back: page => page.go('#/home') },
  ])('polling stops while $name and goes on afterwards', async ({ leave, back }) => {
    const page = await start(inState('importing'));
    await page.show();
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    await leave(page);
    const before = polls(page);
    await vi.advanceTimersByTimeAsync(2 * MINUTE);
    expect(polls(page)).toBe(before);
    await back(page);
    await vi.advanceTimersByTimeAsync(11 * SECOND);
    expect(polls(page)).toBeGreaterThan(before);
  });

  test('checks that were due while the tab was hidden are made up for with one', async () => {
    const page = await start();
    await page.show();
    await page.hide();
    const before = polls(page);
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    expect(polls(page)).toBe(before);
    await page.show();
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    expect(polls(page)).toBe(before + 1);
  });

  test('a check that hangs does not end the polling', async () => {
    const page = await start(inState('importing'));
    await page.show();
    page.routes[SIMKL_STATUS] = never;
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    page.routes[SIMKL_STATUS] = ok(simkl('ready'));
    page.routes[SIMKL] = ok(simkl('ready', REVISION, list('SIMKL title', 2)));
    await page.open('simkl-trending');
    await vi.advanceTimersByTimeAsync(30 * SECOND);
    await page.open('simkl');
    expect(page.titles()).toEqual(['SIMKL title']);
  });

  test('a finished first import replaces the importing message', async () => {
    const page = await start(inState('importing'));
    await page.show();
    await page.open('simkl');
    expect(page.text()).toBe(IMPORTING);
    page.routes[SIMKL_STATUS] = ok(simkl('ready'));
    page.routes[SIMKL] = ok(simkl('ready', REVISION, list('SIMKL title', 2)));
    const before = page.count(SIMKL);
    await vi.advanceTimersByTimeAsync(11 * SECOND);
    expect(page.titles()).toEqual(['SIMKL title']);
    expect(page.count(SIMKL)).toBe(before + 1);
  });
});

describe('a changed SIMKL history', () => {
  /** Makes the next status check report a changed history and every list answer with new titles. */
  function changeHistory(page: { routes: Record<string, Reply> }) {
    Object.assign(page.routes, {
      [OWN]: ok(list('New own title', 11)),
      [TRAKT]: ok({ Linked: true, Result: list('New Trakt title', 14) }),
      [TRAKT_TRENDING]: ok(list('New Trakt trending title', 15)),
      [SIMKL_STATUS]: ok(simkl('ready', REVISION + 1)),
      [SIMKL]: ok(simkl('ready', REVISION + 1, list('New SIMKL title', 12))),
      [SIMKL_TRENDING]: ok(list('New SIMKL trending title', 13)),
    });
  }

  test.each([
    { tab: 'own', url: OWN, title: 'New own title' },
    { tab: 'trakt', url: TRAKT, title: 'New Trakt title' },
    { tab: 'trending', url: TRAKT_TRENDING, title: 'New Trakt trending title' },
    { tab: 'simkl', url: SIMKL, title: 'New SIMKL title' },
    { tab: 'simkl-trending', url: SIMKL_TRENDING, title: 'New SIMKL trending title' },
  ])('reloads the visible $tab list once', async ({ tab, url, title }) => {
    const page = await start(traktOn());
    await page.show();
    if (tab !== 'own') await page.open(tab);
    const before = page.count(url);
    changeHistory(page);
    await vi.advanceTimersByTimeAsync(5 * SECOND);
    await vi.advanceTimersByTimeAsync(SECOND);
    expect(page.titles()).toEqual([title]);
    expect(page.count(url)).toBe(before + 1);
    await vi.advanceTimersByTimeAsync(MINUTE);
    expect(page.count(url)).toBe(before + 1);
  });

  test('clears the lists of every other tab', async () => {
    const page = await start(traktOn());
    await page.show();
    for (const tab of ['trakt', 'trending', 'simkl', 'simkl-trending', 'own']) await page.open(tab);
    changeHistory(page);
    await vi.advanceTimersByTimeAsync(6 * SECOND);
    const seen: Record<string, (string | null)[]> = {};
    for (const tab of ['trakt', 'trending', 'simkl', 'simkl-trending', 'own']) {
      if (tab !== 'own' || page.activeTab() !== 'own') await page.open(tab);
      seen[tab] = page.titles();
    }
    expect(seen).toEqual({
      trakt: ['New Trakt title'], trending: ['New Trakt trending title'], simkl: ['New SIMKL title'],
      'simkl-trending': ['New SIMKL trending title'], own: ['New own title'],
    });
  });

  test('found by the SIMKL list itself also reloads the visible list', async () => {
    const page = await start({ [SIMKL]: fail(500) });
    await page.show();
    changeHistory(page);
    page.routes[SIMKL_STATUS] = ok(simkl('ready'));
    await page.open('simkl');
    expect(page.titles()).toEqual(['New SIMKL title']);
    await page.open('own');
    expect(page.titles()).toEqual(['New own title']);
  });

  test('an older answer arriving last does not count as another change', async () => {
    const old = deferred();
    const page = await start({ [SIMKL_SYNC]: () => old.promise });
    await page.show();
    changeHistory(page);
    await vi.advanceTimersByTimeAsync(6 * SECOND);
    const before = page.count(OWN);
    old.resolve(simkl('ready'));
    await settle();
    expect(page.count(OWN)).toBe(before);
    await vi.advanceTimersByTimeAsync(MINUTE);
    expect(page.count(OWN)).toBe(before);
  });

  test('found while the document is hidden reloads the list once it is visible', async () => {
    const poll = deferred();
    const page = await start();
    await page.show();
    changeHistory(page);
    page.routes[SIMKL_STATUS] = () => poll.promise;
    await vi.advanceTimersByTimeAsync(5 * SECOND);
    await page.setDocumentVisibility('hidden');
    const before = page.count(OWN);
    poll.resolve(simkl('ready', REVISION + 1));
    await settle();
    expect(page.count(OWN)).toBe(before);
    page.routes[SIMKL_STATUS] = ok(simkl('ready', REVISION + 1));
    await page.setDocumentVisibility('visible');
    await vi.advanceTimersByTimeAsync(SECOND);
    expect(page.titles()).toEqual(['New own title']);
    expect(page.count(OWN)).toBe(before + 1);
  });

  test.each(['request', 'dismiss'])('waits until an open %s dialog is closed', async action => {
    const profile = (id: number) => ({ ServerId: 1, ProfileId: id, RootFolder: '/m', ProfileName: 'Quality ' + id, ServerName: 'Seerr' });
    const page = await start({ [PERMISSIONS]: ok({ CanRequest: true, Profiles: [profile(1), profile(2)] }) });
    await page.show();
    (document.querySelector(`[data-jfh-action="${action}"]`) as HTMLElement).click();
    await settle();
    expect(document.getElementById('jfhDiscoveryPopup')).not.toBeNull();
    const before = page.count(OWN);
    changeHistory(page);
    await vi.advanceTimersByTimeAsync(20 * SECOND);
    expect(page.count(OWN)).toBe(before);
    expect(page.titles()).toEqual(['Own title']);
    (document.querySelector('.jfh-discovery-popup-cancel') as HTMLElement).click();
    await vi.advanceTimersByTimeAsync(SECOND);
    expect(page.count(OWN)).toBe(before + 1);
    expect(page.titles()).toEqual(['New own title']);
    await vi.advanceTimersByTimeAsync(MINUTE);
    expect(page.count(OWN)).toBe(before + 1);
  });

  test('does not cancel a request whose permission check is still running', async () => {
    const permission = deferred();
    const page = await start({ [PERMISSIONS]: () => permission.promise, [OWN + '/Request']: ok({ Success: true }) });
    await page.show();
    (document.querySelector('[data-jfh-action="request"]') as HTMLElement).click();
    changeHistory(page);
    await vi.advanceTimersByTimeAsync(6 * SECOND);
    permission.resolve({ CanRequest: true, Profiles: [] });
    await settle();
    expect(page.count(OWN + '/Request')).toBe(1);
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    expect(page.titles()).toEqual(['New own title']);
  });
});

describe('another account or server', () => {
  test.each(['account', 'server'])('nothing of SIMKL remains after the %s changes', async change => {
    const slowPoll = deferred();
    const page = await start({ ...inState('importing'), [SIMKL_TRENDING]: ok(list('Private trending', 3)) });
    await page.show();
    await page.open('simkl-trending');
    page.routes[SIMKL_STATUS] = () => slowPoll.promise;
    await vi.advanceTimersByTimeAsync(10 * SECOND);
    Object.assign(page.routes, simklOff, { [OWN]: ok(list('Second user title', 21)) });
    if (change === 'account') await page.switchTo('b');
    else {
      page.session.server = 'https://other.example';
      window.dispatchEvent(new Event('pageshow'));
      await settle();
    }
    await page.show();
    const statusCalls = page.count(SIMKL_STATUS);
    slowPoll.resolve(simkl('ready'));
    await vi.advanceTimersByTimeAsync(5 * MINUTE);
    expect(page.tabs()).toEqual([]);
    expect(page.titles()).toEqual(['Second user title']);
    expect(page.count(SIMKL_STATUS)).toBe(statusCalls);
    expect(page.count(SIMKL_SYNC)).toBe(1);
    expect(document.body.textContent).not.toContain('Private trending');
  });

  test('a late list of the first user is never shown to the second', async () => {
    const late = deferred();
    const page = await start({ [SIMKL]: () => late.promise });
    await page.show();
    await page.open('simkl');
    page.routes[SIMKL] = ok(simkl('ready', 5, list('Second user title', 22)));
    page.routes[SIMKL_STATUS] = ok(simkl('ready', 5));
    page.routes[SIMKL_SYNC] = ok(simkl('ready', 5));
    await page.switchTo('b');
    await page.show();
    late.resolve(simkl('ready', REVISION, list('First user title', 23)));
    await settle();
    await page.open('simkl');
    expect(page.titles()).toEqual(['Second user title']);
    expect(document.body.textContent).not.toContain('First user title');
  });
});

describe('SIMKL links', () => {
  const links = () => Array.from(document.querySelectorAll('.jfh-discovery-flip-link')).filter(link => link.textContent!.includes('SIMKL')) as HTMLAnchorElement[];

  test.each([
    ['movies/53536/slug', 'https://simkl.com/movies/53536/slug'],
    ['tv/17465', 'https://simkl.com/tv/17465'],
    ['anime/37089/', 'https://simkl.com/anime/37089/'],
  ])('%s opens %s in a new tab', async (path, url) => {
    const opened = vi.spyOn(window, 'open').mockReturnValue(null);
    const page = await start({ [SIMKL]: ok(simkl('ready', REVISION, list('SIMKL title', 2, { SimklPath: path }))) });
    await page.show();
    await page.open('simkl');
    expect(links().map(link => link.getAttribute('href'))).toEqual([url]);
    expect(links()[0].rel).toBe('noopener noreferrer');
    links()[0].click();
    expect(opened).toHaveBeenCalledWith(url, '_blank', 'noopener,noreferrer');
  });

  test.each([
    'movies/x/slug', 'games/1/slug', 'movies/1/Slug', 'movies/1/a/b', '/movies/1', 'movies/1/slug?x=1', 'movies/1/slug\n',
    '../movies/1', 'movies/1/"onclick=', '', null, 5,
  ])('%j gives no link', async path => {
    const page = await start({ [SIMKL]: ok(simkl('ready', REVISION, list('SIMKL title', 2, { SimklPath: path }))) });
    await page.show();
    await page.open('simkl');
    expect(page.titles()).toEqual(['SIMKL title']);
    expect(links()).toEqual([]);
  });

  test('translated labels and messages are escaped', async () => {
    const markup = '<img src=x>';
    const page = await start({
      ...inState('importing'),
      '/JellyfinHelper/Translations': ok({ discoveryTabSimklForYou: markup, discoveryTabSimklTrending: markup, discoverySimklImporting: markup }),
    });
    await page.show();
    await page.open('simkl');
    expect(page.tabs()).toEqual(['For you', markup, markup]);
    expect(page.text()).toBe(markup);
    expect(document.querySelector('.jfh-discovery-tabs img, .jfh-discovery-tab-host img')).toBeNull();
  });
});

describe('five tabs on a narrow screen', () => {
  // Five 100px tabs in a 200px bar; positions follow the bar's scroll offset as in a browser.
  function layOut() {
    vi.mocked(Element.prototype.getBoundingClientRect).mockImplementation(function (this: Element) {
      let left = 0;
      let width = 200;
      if (this.classList.contains('jfh-discovery-tab')) {
        width = 100;
        left = Array.from(this.parentElement!.children).indexOf(this) * 100 - this.parentElement!.scrollLeft;
      }
      return { x: left, y: 0, left, top: 0, right: left + width, bottom: 40, width, height: 40, toJSON: () => ({}) };
    });
  }
  const isInView = (tab: Element) => {
    const { left, right } = tab.getBoundingClientRect();
    return left >= 0 && right <= 200;
  };

  test('tabs keep the width of their label', async () => {
    const page = await start();
    page.ui.injectStyles();
    expect(document.getElementById('jfhelper-discovery-styles')!.textContent).toMatch(/\.jfh-discovery-tab \{[^}]*min-width: max-content;/);
  });

  test('the chosen tab scrolls into view', async () => {
    layOut();
    const page = await start(traktOn());
    await page.show();
    for (const tab of ['simkl-trending', 'own', 'simkl']) {
      await page.open(tab);
      expect(isInView(document.querySelector(`[data-tab="${tab}"]`)!)).toBe(true);
    }
  });

  test('every tab is reached and shown with the arrow keys', async () => {
    layOut();
    const page = await start(traktOn());
    await page.show();
    (document.querySelector('[data-tab="own"]') as HTMLElement).focus();
    const visited = [];
    for (let i = 0; i < 4; i++) {
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
      visited.push((document.activeElement as HTMLElement).dataset.tab);
      expect(isInView(document.activeElement!)).toBe(true);
    }
    expect(visited).toEqual(['trakt', 'trending', 'simkl', 'simkl-trending']);
  });

  test('the open tab stays in view when another service adds tabs before it', async () => {
    layOut();
    const probe = deferred();
    const page = await start({ ...traktOn(), [TRAKT_STATUS]: () => probe.promise });
    await page.show();
    await page.open('simkl');
    probe.resolve({ Linked: true, Result: null });
    await settle();
    expect(page.tabs()).toHaveLength(5);
    expect(isInView(document.querySelector('[data-tab="simkl"]')!)).toBe(true);
  });
});
