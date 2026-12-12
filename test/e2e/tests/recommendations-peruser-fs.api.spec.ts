/**
 * Per-user recommendation model lifecycle (filesystem behaviour).
 *
 * Proves, against the real Jellyfin 12 container, what the unit tests (mocked) cannot:
 *  - observed positive fitting/calibration titles can produce bounded provisional v6 bundles, not verified ranking;
 *  - personal bundles and diagnostics expose the same operating mixture and explicit evidence level;
 *  - repeated training retains unique-title maturity without manufacturing fresh acceptance;
 *  - deleting a user and re-running the task prunes that user's per-user files while the global files remain.
 *
 * The suite runs on the HOST; the plugin writes inside the container, so file assertions go through
 * `execInContainer`. Gated on docker availability like the other *-fs specs.
 */
import { test, expect, request, type APIRequestContext } from '@playwright/test';
import { createHash, randomUUID } from 'node:crypto';
import { apiContext, loadAuth, p, runCleanupTask, sleep } from '../setup/api-client.ts';
import {
  hasDocker,
  execInContainer,
  containerLs,
  containerFind,
  readContainerFile,
  containerFileExists,
  q,
} from '../setup/fs-assert.ts';

/**
 * The plugin writes its model and blend-state files to Plugin.Instance.DataFolderPath, which is the plugin's
 * own subfolder under the Jellyfin data directory, not the plain data root the recommendation cache uses. The
 * exact folder name is a Jellyfin implementation detail, so resolve it by locating a file the plugin actually
 * writes rather than hardcoding a path that would silently look in the wrong place.
 */
let dataDir: string | undefined;
function resolveDataDir(): string {
  if (dataDir) {
    return dataDir;
  }
  // The unsuffixed global state file is the most reliable anchor: the ensemble writes it on every training
  // attempt. Fall back to the learned weights in case a future change reorders which file appears first.
  for (const name of ['ensemble_state.json.assessment.json', 'ensemble_state.json.accepted-model.json', 'ensemble_state.json', 'ml_weights.json', 'neural_weights.json']) {
    const hit = containerFind('/config', name).find((f) => !/_[0-9a-f]{32}\.json$/i.test(f));
    if (hit) {
      dataDir = hit.slice(0, hit.length - `/${name}`.length);
      return dataDir;
    }
  }
  throw new Error('could not locate the plugin data folder (no global model file found under /config)');
}

/** Synthetic user id planted by the prune test. Cleaned up unconditionally so a failed run cannot leak it. */
const ORPHAN_ID = '00000000000000000000000000000abc';

/**
 * Config fields this suite changes via activateRecommendationsOnly. The teardown restores every one of them
 * to the suite default so a later spec that shares the container does not inherit disabled tasks.
 */
const CONFIG_DEFAULTS = {
  RecommendationsTaskMode: 'DryRun',
  SyncRecommendationsToPlaylist: false,
  TrickplayTaskMode: 'DryRun',
  EmptyMediaFolderTaskMode: 'DryRun',
  OrphanedSubtitleTaskMode: 'DryRun',
  LinkRepairTaskMode: 'DryRun',
  SeerrCleanupTaskMode: 'DryRun',
};

interface OwnedPlaybackUser {
  auth: ReturnType<typeof loadAuth>;
  deviceId: string;
}

function completionAuthHeader(deviceId: string, token?: string): string {
  return `MediaBrowser Client="jfh-e2e-completion", Device="e2e-runner", DeviceId="${deviceId}", Version="1.0.0"${token ? `, Token="${token}"` : ''}`;
}

async function deleteOwnedPlaybackUser(admin: APIRequestContext, owned: OwnedPlaybackUser, sharedUserId: string) {
  const normalize = (id: string) => id.replaceAll('-', '').toLowerCase();
  if (!owned.auth.userId || normalize(owned.auth.userId) === normalize(sharedUserId)) {
    throw new Error('refusing to delete a shared or unidentified playback user');
  }
  const deleted = await admin.delete(`/Users/${owned.auth.userId}`);
  if (![204, 404].includes(deleted.status())) throw new Error(`delete owned playback user: ${deleted.status()}`);
}

async function createOwnedPlaybackUser(admin: APIRequestContext, sharedAuth: ReturnType<typeof loadAuth>): Promise<OwnedPlaybackUser> {
  const userName = `jfh-peruser-${randomUUID()}`;
  const password = randomUUID();
  const deviceId = `jfh-e2e-completion-${randomUUID()}`;
  const owned: OwnedPlaybackUser = { auth: { ...sharedAuth, userId: '', userName, token: '', normalUser: null }, deviceId };
  let login: APIRequestContext | undefined;
  let creationMayHaveLanded = true;
  try {
    const created = await admin.post('/Users/New', { data: { Name: userName, Password: password } });
    creationMayHaveLanded = created.ok() || created.status() >= 500;
    if (!created.ok()) throw new Error(`create owned playback user: ${created.status()}`);
    const user = await created.json() as { Id: string; Name: string };
    if (user.Name !== userName || !user.Id) throw new Error('created playback user identity mismatch');
    owned.auth.userId = user.Id;
    login = await request.newContext({ baseURL: sharedAuth.baseUrl, extraHTTPHeaders: { Authorization: completionAuthHeader(deviceId), Accept: 'application/json' } });
    const authenticated = await login.post('/Users/AuthenticateByName', { data: { Username: userName, Pw: password } });
    if (!authenticated.ok()) throw new Error(`authenticate owned playback user: ${authenticated.status()}`);
    const result = await authenticated.json() as { AccessToken: string; User: { Id: string; Name: string; Policy: { IsAdministrator: boolean; IsDisabled: boolean; EnableMediaPlayback: boolean } } };
    const policy = result.User?.Policy;
    if (result.User?.Id !== user.Id || result.User.Name !== userName || !result.AccessToken
      || !policy || policy.IsAdministrator !== false || policy.IsDisabled !== false || policy.EnableMediaPlayback !== true) {
      throw new Error('owned playback login must identify an enabled, non-admin playback user');
    }
    owned.auth.token = result.AccessToken;
    await login.dispose();
    login = undefined;
    return owned;
  } catch (error) {
    const failures: unknown[] = [error];
    try { await login?.dispose(); } catch (disposeError) { failures.push(disposeError); }
    try {
      // A lost response or malformed creation DTO can leave an account without a captured id.
      if (creationMayHaveLanded && !owned.auth.userId) {
        const roster = await admin.get('/Users');
        if (!roster.ok()) throw new Error(`recover partially created playback user: ${roster.status()}`);
        const matches = (await roster.json() as Array<{ Id: string; Name: string }>).filter(user => user.Name === userName);
        if (matches.length > 1) throw new Error('ambiguous owned playback user identity');
        owned.auth.userId = matches[0]?.Id ?? '';
      }
      if (owned.auth.userId) await deleteOwnedPlaybackUser(admin, owned, sharedAuth.userId);
    } catch (cleanupError) {
      failures.push(cleanupError);
    }
    if (failures.length > 1) throw new AggregateError(failures, 'playback user setup and partial cleanup failed');
    throw error;
  }
}

let ctx: APIRequestContext;
let auth: ReturnType<typeof loadAuth>;
let sharedAuth: ReturnType<typeof loadAuth>;
let ownedPlaybackUser: OwnedPlaybackUser | undefined;

/** Only the owned user's data is seeded; the shared admin remains the task/config controller. */
const seededPlayedIds: string[] = [];
const seededFavoriteIds: string[] = [];
const createdSeedFiles: Array<{ file: string; directory: string }> = [];
const PER_USER_FIT_THRESHOLD = 12;
const CALIBRATION_SEED_TITLES = 4;
const MAX_SEED_BATCHES = 10;
const SEED_REFRESH_TIMEOUT = 60_000;
const OBSERVED_SEED_SETUP_TIMEOUT = MAX_SEED_BATCHES * (SEED_REFRESH_TIMEOUT + 30_000) + 90_000;

test.beforeAll(async () => {
  sharedAuth = loadAuth();
  ctx = await apiContext(sharedAuth);
  auth = sharedAuth;
  if (hasDocker()) {
    ownedPlaybackUser = await createOwnedPlaybackUser(ctx, sharedAuth);
    auth = ownedPlaybackUser.auth;
  }
});
test.afterAll(async () => {
  // The unchanged 90-second task wait needs separate room for account, file and configuration cleanup.
  test.setTimeout(180_000);
  if (!ctx) return;
  const failures: unknown[] = [];
  const cleanup = async (action: () => Promise<unknown>) => {
    try { await action(); } catch (error) { failures.push(error); }
  };
  try {
    if (ownedPlaybackUser) {
      // Account deletion removes its user data; resetting flags first queues host notifications for a deleted user.
      await cleanup(async () => {
        await deleteOwnedPlaybackUser(ctx, ownedPlaybackUser!, sharedAuth.userId);
        // Prune owned model artifacts through the normal task, never by rewriting completion evidence.
        await activateRecommendationsOnly();
        expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
        const id = ownedPlaybackUser!.auth.userId.replaceAll('-', '').toLowerCase();
        expect(id, 'owned cleanup must identify one exact user').toMatch(/^[0-9a-f]{32}$/);
        const artifacts = execInContainer(`find /config \\( -name ${q(`ml_weights_${id}.json*`)} -o -name ${q(`neural_weights_${id}.json*`)} -o -name ${q(`ensemble_state_${id}.json*`)} \\) -print`);
        expect(artifacts.code, artifacts.stderr).toBe(0);
        expect(artifacts.stdout.trim(), 'owned model artifacts remain after pruning').toBe('');
      });
    }
    for (const seed of createdSeedFiles) {
      await cleanup(async () => {
        const removed = execInContainer(`rm -f -- ${q(seed.file)} && rmdir -- ${q(seed.directory)}`);
        expect(removed.code, removed.stderr).toBe(0);
      });
    }
    if (createdSeedFiles.length) await cleanup(async () => expect((await ctx.post('/Library/Refresh')).ok()).toBe(true));
    await cleanup(async () => expect((await ctx.put(p('Configuration'), {
      headers: { 'Content-Type': 'application/json' }, data: CONFIG_DEFAULTS,
    })).ok()).toBe(true));
  } finally {
    await ctx.dispose();
  }
  if (failures.length) throw new AggregateError(failures, 'owned per-user fixture cleanup failed');
});

async function putConfig(body: Record<string, unknown>) {
  const res = await ctx.put(p('Configuration'), {
    headers: { 'Content-Type': 'application/json' },
    data: body,
  });
  expect(res.ok(), `config update failed: ${res.status()}`).toBeTruthy();
}

/** All Movie item ids in the scanned library. */
interface SeedMovie { id: string; name: string; path: string; played: boolean; favorite: boolean; tmdbId: number; runtimeTicks: number }

async function movieItems(): Promise<SeedMovie[]> {
  const res = await ctx.get(`/Items?IncludeItemTypes=Movie&Recursive=true&Fields=Path,ProviderIds&IsMissing=false&userId=${auth.userId}`);
  expect(res.ok(), `/Items status ${res.status()}`).toBeTruthy();
  const body = (await res.json()) as { Items?: Array<{ Id: string; Name: string; Path?: string; RunTimeTicks?: number; IsVirtualItem?: boolean; ProviderIds?: { Tmdb?: string }; UserData?: { Played?: boolean; IsFavorite?: boolean } }> };
  return (body.Items ?? [])
    .filter(item => !item.IsVirtualItem && /\.(mkv|mp4|avi|mov|webm)$/i.test(item.Path ?? '') && Number.isSafeInteger(item.RunTimeTicks) && item.RunTimeTicks! > 0)
    .map(item => {
      const provider = item.ProviderIds?.Tmdb ?? '';
      const tmdbId = /^\s*\+?\d+\s*$/.test(provider) ? Number(provider) : 0;
      return { id: item.Id, name: item.Name, path: item.Path!, played: item.UserData?.Played === true, favorite: item.UserData?.IsFavorite === true,
        tmdbId: Number.isSafeInteger(tmdbId) && tmdbId > 0 && tmdbId <= 2_147_483_647 ? tmdbId : 0, runtimeTicks: item.RunTimeTicks! };
    });
}

function partitionMovies(movies: SeedMovie[], partition: 'fit' | 'calibration'): SeedMovie[] {
  const user = auth.userId.replaceAll('-', '').toLowerCase();
  const seen = new Set<string>();
  return movies.filter(movie => {
    const item = movie.id.replaceAll('-', '').toLowerCase();
    const key = movie.tmdbId > 0 ? `tmdb:movie:${movie.tmdbId}` : `library:${item}`;
    if (seen.has(key)) return false;
    seen.add(key);
    const identity = createHash('sha256').update(`${user}:${key}`).digest().subarray(0, 16);
    const heldOut = identity.readUInt32LE(0) % 10 === 0;
    if (partition === 'fit') return !heldOut;
    return heldOut && (createHash('sha256').update(identity).digest()[0] & 1) === 0;
  });
}

function fittingMovies(movies: SeedMovie[]): SeedMovie[] { return partitionMovies(movies, 'fit'); }
function calibrationMovies(movies: SeedMovie[]): SeedMovie[] { return partitionMovies(movies, 'calibration'); }

async function ensureObservedSeed(): Promise<SeedMovie[]> {
  let movies = await movieItems();
  const supported = () => fittingMovies(movies).length >= PER_USER_FIT_THRESHOLD && calibrationMovies(movies).length >= CALIBRATION_SEED_TITLES;
  if (!supported()) {
    const source = movies.find(movie => containerFileExists(movie.path));
    expect(source, 'need a real playable movie to expand the isolated model fixture').toBeDefined();
    const extension = source!.path.slice(source!.path.lastIndexOf('.'));
    const run = randomUUID().slice(0, 8);
    // Copies are cheap, isolated to this suite and removed afterwards; no generated-only feedback is fabricated.
    for (let batch = 0; batch < MAX_SEED_BATCHES && !supported(); batch++) {
      const previousCount = movies.length;
      for (let i = 0; i < 24; i++) {
        const title = `JFH Per User Seed ${run}-${batch * 24 + i} (2020)`;
        const directory = `/media/Movies/${title}`;
        const file = `${directory}/${title}${extension}`;
        createdSeedFiles.push({ file, directory });
        const copied = execInContainer(`mkdir -p -- ${q(directory)} && cp -- ${q(source!.path)} ${q(file)}`);
        expect(copied.code, copied.stderr).toBe(0);
      }
      expect((await ctx.post('/Library/Refresh')).ok()).toBeTruthy();
      await expect.poll(async () => (await movieItems()).length, { timeout: SEED_REFRESH_TIMEOUT }).toBeGreaterThanOrEqual(previousCount + 24);
      movies = await movieItems();
    }
  }
  expect(fittingMovies(movies).length, 'permanent fitting support').toBeGreaterThanOrEqual(PER_USER_FIT_THRESHOLD);
  expect(calibrationMovies(movies).length, 'separate permanent calibration support').toBeGreaterThanOrEqual(CALIBRATION_SEED_TITLES);
  return [...fittingMovies(movies).slice(0, PER_USER_FIT_THRESHOLD), ...calibrationMovies(movies).slice(0, CALIBRATION_SEED_TITLES)];
}

interface SeedSession {
  Id: string;
  UserId: string;
  Client: string;
  DeviceId: string;
  AdditionalUsers?: Array<{ UserId: string }>;
  NowPlayingItem?: { Id: string; RunTimeTicks?: number };
  PlayState?: { PositionTicks?: number; MediaSourceId?: string; CanSeek?: boolean; IsPaused?: boolean; PlayMethod?: string };
}
interface CompletionJournal {
  version: number;
  epoch: string;
  sequence: number;
  clockFault?: boolean;
  entries: Array<{ user: string; item: string; epoch: string; sequence: number; completedAtUtc: string }>;
}

async function seedConfirmedCompletions(movies: SeedMovie[]) {
  expect(ownedPlaybackUser, 'completion seeding requires an owned playback account').toBeDefined();
  const deviceId = ownedPlaybackUser!.deviceId;
  const playback = await request.newContext({
    baseURL: auth.baseUrl,
    extraHTTPHeaders: {
      Authorization: completionAuthHeader(deviceId, auth.token),
      Accept: 'application/json',
    },
  });
  const normalize = (id: string) => id.replaceAll('-', '').toLowerCase();
  let journalPath: string | undefined;
  let activePlay: { ItemId: string; MediaSourceId: string; PlaySessionId: string; SessionId: string } | undefined;
  const readJournal = (): CompletionJournal | undefined => {
    journalPath ??= containerFind('/config', 'confirmed-completions-v2.json')[0];
    return journalPath && containerFileExists(journalPath) ? JSON.parse(readContainerFile(journalPath)) as CompletionJournal : undefined;
  };
  const sharedEntries = () => readJournal()?.entries.filter(entry => normalize(entry.user) === normalize(sharedAuth.userId)) ?? [];
  try {
    const sharedBefore = sharedEntries();
    // Capabilities establishes the authenticated device session; playback bodies cannot impersonate a user.
    const capabilities = await playback.post('/Sessions/Capabilities/Full', { data: { PlayableMediaTypes: ['Video'], SupportsMediaControl: true } });
    expect(capabilities.status(), 'register isolated playback session').toBe(204);
    const sessionsResponse = await playback.get(`/Sessions?deviceId=${encodeURIComponent(deviceId)}`);
    expect(sessionsResponse.ok(), 'resolve authenticated playback session').toBe(true);
    const session = (await sessionsResponse.json() as SeedSession[]).find(value => normalize(value.UserId) === normalize(auth.userId));
    expect(session, 'playback reports require a real user-owned session').toBeDefined();
    expect(session!.DeviceId).toBe(deviceId);
    expect(session!.Client).toBe('jfh-e2e-completion');
    expect(session!.AdditionalUsers ?? [], 'completion seed must not alter another user').toEqual([]);

    for (const movie of movies) {
      if (!movie.played) seededPlayedIds.push(movie.id);
      const before = readJournal();
      const startedAt = Date.now();
      const position = Math.max(1, Math.floor(movie.runtimeTicks * .95));
      let attempts = 0;
      const reportCompletion = async () => {
        attempts++;
        const playSessionId = randomUUID().replaceAll('-', '');
        const identity = { ItemId: movie.id, MediaSourceId: normalize(movie.id), PlaySessionId: playSessionId, SessionId: session!.Id };
        activePlay = identity;
        const progress = { ...identity, CanSeek: true, IsPaused: false, IsMuted: true, PlayMethod: 'DirectPlay' };
        const started = await playback.post('/Sessions/Playing', { data: { ...progress, PositionTicks: 0 } });
        expect(started.status(), `start playback ${movie.name}`).toBe(204);
        await expect.poll(async () => {
          const response = await playback.get(`/Sessions?deviceId=${encodeURIComponent(deviceId)}`);
          expect(response.ok(), 'observe native playback session').toBe(true);
          const current = (await response.json() as SeedSession[]).find(value => value.Id === session!.Id);
          return current !== undefined && normalize(current.UserId) === normalize(auth.userId)
            && current.DeviceId === deviceId && current.Client === 'jfh-e2e-completion' && (current.AdditionalUsers ?? []).length === 0
            && current.NowPlayingItem !== undefined && normalize(current.NowPlayingItem.Id) === normalize(movie.id)
            && current.NowPlayingItem.RunTimeTicks === movie.runtimeTicks && current.PlayState !== undefined
            && current.PlayState.MediaSourceId === normalize(movie.id) && current.PlayState.CanSeek === true && current.PlayState.IsPaused === false
            && current.PlayState.PlayMethod === 'DirectPlay' && Number.isSafeInteger(current.PlayState.PositionTicks)
            && current.PlayState.PositionTicks! >= 0 && current.PlayState.PositionTicks! < position;
        }, { message: `native session acknowledges playback start ${movie.name}`, timeout: 5_000 }).toBe(true);
        const advanced = await playback.post('/Sessions/Playing/Progress', { data: { ...progress, PositionTicks: position } });
        expect(advanced.status(), `near-end playback ${movie.name}`).toBe(204);
        const stopped = await playback.post('/Sessions/Playing/Stopped', { data: { ...identity, PositionTicks: position, Failed: false } });
        expect(stopped.status(), `complete playback ${movie.name}`).toBe(204);
        activePlay = undefined;
      };
      await reportCompletion();
      await expect.poll(async () => {
        const journal = readJournal();
        const confirmed = journal !== undefined && journal.version === 2 && !journal.clockFault && journal.entries.some(entry =>
          normalize(entry.user) === normalize(auth.userId) && normalize(entry.item) === normalize(movie.id)
          && entry.epoch === journal.epoch && entry.sequence > 0 && (before?.epoch !== journal.epoch || entry.sequence > before.sequence)
          && Date.parse(entry.completedAtUtc) >= startedAt && Date.parse(entry.completedAtUtc) <= Date.now());
        // SDK plugin events are queued independently; retry only the real native protocol, never a journal write or timestamp substitution.
        if (!confirmed && attempts < 3) await reportCompletion();
        return confirmed;
      }, { message: `durably confirmed completion ${movie.name}` }).toBe(true);
    }
    expect(sharedEntries(), 'owned playback must preserve existing shared native completion records').toEqual(sharedBefore);
  } finally {
    if (activePlay) {
      await playback.post('/Sessions/Playing/Stopped', { data: { ...activePlay, PositionTicks: 0, Failed: true } }).catch(() => undefined);
    }
    await playback.dispose();
  }
}

/** Activate recommendations only; disable every filesystem stage so the run is isolated. */
async function activateRecommendationsOnly() {
  await putConfig({
    RecommendationsTaskMode: 'Activate',
    SyncRecommendationsToPlaylist: false,
    TrickplayTaskMode: 'Deactivate',
    EmptyMediaFolderTaskMode: 'Deactivate',
    OrphanedSubtitleTaskMode: 'Deactivate',
    LinkRepairTaskMode: 'Deactivate',
    SeerrCleanupTaskMode: 'Deactivate',
  });
}

/** Per-user weight files currently on disk (ml_weights_{id}.json). */
function perUserWeightFiles(): string[] {
  return containerLs(resolveDataDir()).filter((n) => /^ml_weights_[0-9a-f]{32}\.json$/.test(n));
}

/** Per-user state files currently on disk (ensemble_state_{id}.json). */
function perUserStateFiles(): string[] {
  return containerLs(resolveDataDir()).filter((n) => /^ensemble_state_[0-9a-f]{32}\.json$/.test(n));
}

test.describe.serial('per-user recommendation model files', () => {
  test.skip(!hasDocker(), 'docker exec unavailable - cannot inspect the plugin data folder');

  test.beforeAll(async () => {
    test.setTimeout(OBSERVED_SEED_SETUP_TIMEOUT);
    if (!hasDocker()) {
      return;
    }

    // Manual played/favorite flags remain undated preferences; real playback completion supplies calibration age.
    const movies = await ensureObservedSeed();
    expect(movies.length, 'separate observed fitting and calibration seed titles').toBe(PER_USER_FIT_THRESHOLD + CALIBRATION_SEED_TITLES);
    await seedConfirmedCompletions(movies);
    if (!movies[0].favorite) {
      const fav = await ctx.post(`/UserFavoriteItems/${movies[0].id}?userId=${auth.userId}`);
      expect([200, 204]).toContain(fav.status());
      seededFavoriteIds.push(movies[0].id);
    }
  });

  test.afterEach(() => {
    if (!hasDocker() || !dataDir) {
      return;
    }

    // The planted orphan is normally removed by a successful prune, but a failed assertion (or a retry of
    // this serial group) would otherwise leave it in place, and the earlier tests read this directory with
    // regexes that match the planted names. Remove it unconditionally so one failure cannot bleed into them.
    try {
      execInContainer(`rm -f ${dataDir}/ml_weights_${ORPHAN_ID}.json ${dataDir}/ensemble_state_${ORPHAN_ID}.json`);
    } catch {
      // Nothing to clean up.
    }
  });

  test('positive-only fitting and calibration persist provisional serving without fabricated ranking approval', async () => {
    await activateRecommendationsOnly();

    // Training runs off the previous run's cached results, so the very first Activate run only generates
    // recommendations (nothing cached yet to train on) and writes no model files. The first run here seeds
    // the results cache; the second is the one that actually trains and persists the global model.
    expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);
    const result = await runCleanupTask(ctx);
    expect(result.LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);

    // The ensemble writes its blend state whenever training is attempted, on both the success and the
    // insufficient-data branch, so with a seeded watch profile driving training this file must exist. Locate
    // it by name under /config rather than assuming its directory, since the plugin writes to its own data
    // subfolder. This also fixes the directory every later test in the group resolves against.
    const stateHits = containerFind('/config', 'ensemble_state.json.assessment.json');
    expect(stateHits.length, 'global assessment should exist after fitting, without changing a weights timestamp').toBeGreaterThan(0);

    const dir = resolveDataDir();
    const assessment = JSON.parse(readContainerFile(`${dir}/ensemble_state.json.assessment.json`));
    expect(assessment.TrainingExampleCount).toBeGreaterThanOrEqual(PER_USER_FIT_THRESHOLD);
    expect(assessment.ObservedTrainingIds).toHaveLength(assessment.TrainingExampleCount);
    expect(assessment.Decision.Accepted).toBe(false);
    expect(assessment.Decision.Utility.CandidateLoss).toBeNull();
    const bundlePath = `${dir}/ensemble_state.json.accepted-model.json`;
    expect(containerFileExists(bundlePath), 'independently seeded calibration supports bounded provisional serving').toBe(true);
    const bundle = JSON.parse(readContainerFile(bundlePath));
    expect(bundle.Version).toBe(2);
    expect(bundle.IsProvisional).toBe(true);
    expect(bundle.Utility).toBeNull();
    expect(bundle.CalibrationTitleCount).toBeGreaterThanOrEqual(CALIBRATION_SEED_TITLES);
    expect(bundle.CalibrationLoss).toBeLessThanOrEqual(.6);
    expect(bundle.AcceptanceObservationIds).toEqual([]);
    expect(bundle.Learned.Version).toBe(6);
    expect(bundle.Learned.Weights).toHaveLength(41);
    expect(bundle.Learned.ImputationMeans).toHaveLength(41);
    expect(bundle.Learned.TrainingGeneration).toBeGreaterThan(0);
    // The learned and neural weight files are written only once their own example thresholds are met (learned
    // needs at least twelve pooled examples, the neural MLP at least thirty). The smoke fixture is a couple of
    // users over a handful of playable items, which does not reliably reach those counts, so persistence is
    // legitimately gated rather than guaranteed. When the files do appear their JSON must still be well formed,
    // and neither may be present without the ensemble state that accompanies every trained model.
    if (containerFileExists(`${dir}/ml_weights.json`)) {
      const weights = JSON.parse(readContainerFile(`${dir}/ml_weights.json`)) as { Weights?: number[]; Bias?: number; Version?: number };
      expect(Array.isArray(weights.Weights), 'global learned weights must be an array').toBeTruthy();
      expect(weights.Version).toBe(6);
      expect(weights.Weights).toHaveLength(41);
      expect(typeof weights.Bias, 'global learned bias must be numeric').toBe('number');
    }
    if (containerFileExists(`${dir}/neural_weights.json`)) {
      expect(containerFileExists(`${dir}/ensemble_state.json`), 'neural weights without ensemble state is inconsistent').toBeTruthy();
      const neural = JSON.parse(readContainerFile(`${dir}/neural_weights.json`));
      expect(neural.Version).toBe(6);
      expect(neural.WeightsIH).toHaveLength(41 * 82);
      expect(neural.BiasH1).toHaveLength(82);
      expect(neural.WeightsH1H2).toHaveLength(82 * 96);
    }
  });

  test('personal provisional diagnostics match the atomic mixture without claiming independent approval', async () => {
    await activateRecommendationsOnly();
    expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);

    const weightFiles = perUserWeightFiles();
    // The eligible observed fitting slice clears the per-user example threshold, so this user's model
    // must exist. A hard assertion here (rather than a skip) keeps the per-user shape checks from silently
    // passing vacuously if the fixture ever stops driving training past the threshold.
    const id = auth.userId.replaceAll('-', '').toLowerCase();
    const personalAssessment = `${resolveDataDir()}/ensemble_state_${id}.json.assessment.json`;
    expect(containerFileExists(personalAssessment), 'the complete user slice must have reached fitting').toBe(true);
    const assessment = JSON.parse(readContainerFile(personalAssessment));
    expect(assessment.TrainingExampleCount).toBeGreaterThanOrEqual(PER_USER_FIT_THRESHOLD);
    expect(assessment.Decision.Accepted).toBe(false);
    expect(weightFiles).not.toContain(`ml_weights_${id}.json`);
    const diagnosticResponse = await ctx.get(p(`Recommendations/Diagnostics/Ensemble?userId=${auth.userId}`));
    expect(diagnosticResponse.ok()).toBe(true);
    const diagnostics = await diagnosticResponse.json();
    expect(diagnostics.IsPerUser).toBe(true);
    expect(diagnostics.ValidationLevel).toBe('Provisional');
    expect(diagnostics.QualityGateFrozen).toBe(false);
    expect(diagnostics.EffectiveAlpha).toBeGreaterThanOrEqual(.3);
    expect(diagnostics.EffectiveAlpha).toBeLessThanOrEqual(.75);
    if (diagnostics.NeuralModelVersion != null) {
      expect(diagnostics.NeuralModelVersion).toBe(6);
      expect(diagnostics.NeuralInputFeatureCount).toBe(41);
      expect(diagnostics.NeuralFeatures).toHaveLength(41);
      expect(diagnostics.NeuralFeatures.slice(-3)).toEqual(['ContentFitAffinity', 'ContentFitSupport', 'AudienceMismatch']);
    }
    const bundle = JSON.parse(readContainerFile(`${resolveDataDir()}/ensemble_state_${id}.json.accepted-model.json`));
    expect(bundle.IsProvisional).toBe(true);
    expect(bundle.Utility).toBeNull();
    expect(bundle.AcceptanceObservationIds).toEqual([]);
    expect(diagnostics.LearnedShare).toBeCloseTo(bundle.Mixture.Learned, 12);
    expect(diagnostics.NeuralShare).toBeCloseTo(bundle.Mixture.Neural, 12);
    expect(diagnostics.HeuristicShare + diagnostics.LearnedShare + diagnostics.NeuralShare).toBeCloseTo(1, 12);

    // Every per-user weight file must pair with an ensemble-state file for the same id.
    const dir = resolveDataDir();
    const stateFiles = perUserStateFiles();
    for (const wf of weightFiles) {
      const id = wf.slice('ml_weights_'.length, -'.json'.length);
      expect(stateFiles, `state file missing for ${id}`).toContain(`ensemble_state_${id}.json`);

      const weights = JSON.parse(readContainerFile(`${dir}/${wf}`)) as {
        Weights?: number[];
        Bias?: number;
        Version?: number;
      };
      expect(Array.isArray(weights.Weights), 'per-user weights must be an array').toBeTruthy();
      expect(weights.Version).toBe(6);
      expect(weights.Weights).toHaveLength(41);
      expect(typeof weights.Bias, 'per-user bias must be numeric').toBe('number');

      const state = JSON.parse(readContainerFile(`${dir}/ensemble_state_${id}.json`)) as {
        Alpha?: number;
        NeuralBeta?: number;
        TrainingExampleCount?: number;
      };
      expect(typeof state.Alpha, 'per-user alpha must be numeric').toBe('number');
      expect(typeof state.NeuralBeta, 'per-user neural beta must be numeric').toBe('number');
      expect(state.TrainingExampleCount ?? -1, 'per-user example count must be >= 0').toBeGreaterThanOrEqual(0);
    }
  });

  test('a second training run evolves per-user state without regressing the example count', async () => {
    await activateRecommendationsOnly();

    // Snapshot state after run N.
    expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);
    const dir = resolveDataDir();
    const firstId = auth.userId.replaceAll('-', '').toLowerCase();
    const assessmentPath = `${dir}/ensemble_state_${firstId}.json.assessment.json`;
    expect(containerFileExists(assessmentPath), 'a per-user fit assessment is required, not optional').toBe(true);
    const firstCount = (JSON.parse(readContainerFile(assessmentPath)) as {
      TrainingExampleCount?: number;
    }).TrainingExampleCount ?? 0;

    // Run N+1.
    expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);

    const secondCount = (JSON.parse(readContainerFile(assessmentPath)) as {
      TrainingExampleCount?: number;
    }).TrainingExampleCount ?? 0;

    // The per-user example counter accumulates across runs, so it must not regress.
    expect(secondCount, 'per-user TrainingExampleCount must not regress across runs').toBeGreaterThanOrEqual(firstCount);
  });

  test('deleting a user prunes their per-user files on the next run; global files remain', async () => {
    await activateRecommendationsOnly();
    expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);

    const dir = resolveDataDir();
    // Plant a valid-schema per-user file for a synthetic user id that is NOT in the live user list.
    // The id in the filename is what PruneOrphans reconciles against.
    const orphanWeights = `${dir}/ml_weights_${ORPHAN_ID}.json`;
    const orphanState = `${dir}/ensemble_state_${ORPHAN_ID}.json`;
    const orphanParameters = JSON.stringify({ Version: 6, Weights: Array(41).fill(0), Bias: 0.5, TrainingGeneration: 1 });
    execInContainer(`printf %s ${q(orphanParameters)} > ${q(orphanWeights)}`);
    // A per-user weight file always pairs with a state file, so require it here rather than skipping the copy.
    // Otherwise the state-pruned assertion below could pass simply because the file was never planted.
    const legacyState = JSON.stringify({ SchemaVersion: 3, Alpha: 0.3, NeuralBeta: 0, TrainingExampleCount: 20, QualityGateFrozen: true });
    execInContainer(`printf %s ${q(legacyState)} > ${q(orphanState)}`);
    expect(containerFileExists(orphanWeights), 'planted orphan weights file should exist').toBeTruthy();
    expect(containerFileExists(orphanState), 'planted orphan state file should exist').toBeTruthy();

    // The next training run reconciles per-user files against the live user list and prunes the orphan.
    expect((await runCleanupTask(ctx)).LastExecutionResult?.Status).toBe('Completed');
    await sleep(1000);

    expect(containerFileExists(orphanWeights), 'orphan per-user weights must be pruned').toBeFalsy();
    expect(containerFileExists(orphanState), 'orphan per-user state must be pruned').toBeFalsy();
    // The global blend state is never pruned. It is written on every training attempt, so unlike the
    // threshold-gated learned weights it is always present to assert against.
    expect(containerFileExists(`${dir}/ensemble_state.json.assessment.json`), 'global assessment must survive removed-user pruning').toBeTruthy();
  });
});
