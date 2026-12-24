import { afterAll, beforeEach, describe, expect, test, vi } from 'vitest';
import { flush } from '../src/apiStub.js';
import { loadConfigPage, saveCoverage } from '../src/loader.js';

const ui = loadConfigPage();

afterAll(saveCoverage);


function discoveryDom(opts: { mode: string; url: string; key: string; checked: boolean; disabled?: boolean }) {
  document.body.innerHTML =
    '<select id="cfgRecommendationsMode">' +
    `<option value="Activate">a</option><option value="DryRun">d</option><option value="Deactivate">x</option></select>` +
    `<input id="cfgSeerrUrl" value="${opts.url}">` +
    `<input id="cfgSeerrApiKey" value="${opts.key}">` +
    '<div id="discoveryAccessWrapper"></div>' +
    `<input type="checkbox" id="cfgDiscoveryUserAccess"${opts.checked ? ' checked' : ''}${opts.disabled ? ' disabled' : ''}>` +
    '<div class="discovery-access-disabled-hint" style="display:none;"></div>' +
    '<div class="help-text discovery-setup-hint"></div>';
  (document.getElementById('cfgRecommendationsMode') as HTMLSelectElement).value = opts.mode;
}

function traktDom(checked: boolean, disabled: boolean) {
  document.body.innerHTML =
    '<div id="traktSourcingRow" style="display:none;"></div>' +
    '<div id="traktSourcingHint" style="display:none;"></div>' +
    `<input type="checkbox" id="cfgDiscoveryUserAccess"${checked ? ' checked' : ''}${disabled ? ' disabled' : ''}>`;
}

function ajaxReturning(payload: unknown) {
  (globalThis as any).ApiClient = {
    getUrl: (p: string) => p,
    getCurrentUserId: () => '',
    ajax: () => Promise.resolve(payload),
  };
}

describe('isSeerrConfigured', () => {
  test.each([
    ['http://x', 'k', true],
    ['  http://x  ', 'k', true],
    ['', 'k', false],
    ['http://x', '', false],
    ['   ', '   ', false],
  ])('url=%s key=%s', (url, key, expected) => {
    expect(ui.isSeerrConfigured(url, key)).toBe(expected);
  });
});

describe('refreshDiscoveryAccessState', () => {
  beforeEach(() => {
    (globalThis as any).ApiClient = {
      getUrl: (p: string) => p,
      getCurrentUserId: () => '',
      ajax: () => Promise.resolve({}),
    };
  });

  test('enabled only with active mode and configured seerr', () => {
    discoveryDom({ mode: 'DryRun', url: 'http://seerr:5055', key: 'k', checked: true });
    ui.refreshDiscoveryAccessState();
    const chk = document.getElementById('cfgDiscoveryUserAccess') as HTMLInputElement;
    expect(chk.disabled).toBe(false);
    expect(document.getElementById('discoveryAccessWrapper')!.getAttribute('aria-disabled')).toBe('false');
  });

  test('Deactivate mode disables without unchecking', () => {
    discoveryDom({ mode: 'Deactivate', url: 'http://seerr:5055', key: 'k', checked: true });
    ui.refreshDiscoveryAccessState();
    const chk = document.getElementById('cfgDiscoveryUserAccess') as HTMLInputElement;
    expect(chk.disabled).toBe(true);
    expect(chk.checked).toBe(true);
  });

  // Only Deactivate disables: an unselected mode still counts as "not Deactivate",
  // so discovery stays enabled when Seerr is configured.
  test('empty mode leaves discovery enabled', () => {
    discoveryDom({ mode: '', url: 'http://seerr:5055', key: 'k', checked: true });
    ui.refreshDiscoveryAccessState();
    expect((document.getElementById('cfgDiscoveryUserAccess') as HTMLInputElement).disabled).toBe(false);
  });

  test('blank key disables even in activate mode', () => {
    discoveryDom({ mode: 'Activate', url: 'http://seerr:5055', key: '  ', checked: false });
    ui.refreshDiscoveryAccessState();
    expect((document.getElementById('cfgDiscoveryUserAccess') as HTMLInputElement).disabled).toBe(true);
  });
});

describe('trakt row follows probe and discovery toggle', () => {
  test('visible only when the plugin is present and discovery is on', async () => {
    ajaxReturning({ Present: true });
    traktDom(true, false);
    ui.loadTraktOfficialStatus();
    await flush();
    expect(document.getElementById('traktSourcingRow')!.style.display).toBe('');
  });

  test('hidden when discovery is off but the stored value survives', async () => {
    ajaxReturning({ Present: true });
    traktDom(false, false);
    ui.loadTraktOfficialStatus();
    await flush();
    const row = document.getElementById('traktSourcingRow')!;
    expect(row.style.display).toBe('none');
  });

  test('hidden when the official plugin is absent', async () => {
    ajaxReturning({ Present: false });
    traktDom(true, false);
    ui.loadTraktOfficialStatus();
    await flush();
    expect(document.getElementById('traktSourcingRow')!.style.display).toBe('none');
  });

  test('a failing probe hides instead of throwing', async () => {
    // Start from a present plugin so the hidden row below proves the failure handler
    // resets the flag, instead of inheriting "absent" from the previous test.
    ajaxReturning({ Present: true });
    traktDom(true, false);
    ui.loadTraktOfficialStatus();
    await flush();
    expect(document.getElementById('traktSourcingRow')!.style.display).toBe('');
    (globalThis as any).ApiClient = {
      getUrl: (p: string) => p,
      getCurrentUserId: () => '',
      ajax: () => Promise.reject(new Error('down')),
    };
    ui.loadTraktOfficialStatus();
    await flush();
    expect(document.getElementById('traktSourcingRow')!.style.display).toBe('none');
  });
});

function sourcingDom(checked: boolean) {
  document.body.innerHTML =
    '<div id="traktSourcingRow" style="display:none;"></div>' +
    '<div id="traktSourcingHint" style="display:none;"></div>' +
    '<div id="simklSourcingRow" style="display:none;"></div>' +
    '<div id="simklSourcingHint" style="display:none;"></div>' +
    `<input type="checkbox" id="cfgDiscoveryUserAccess"${checked ? ' checked' : ''}>`;
}

// null makes that service's status request fail.
function ajaxStatus(trakt: boolean | null, simkl: boolean | null) {
  (globalThis as any).ApiClient = {
    getUrl: (p: string) => p,
    getCurrentUserId: () => '',
    ajax: (opts: any) => {
      const present = String(opts.url).includes('Simkl/') ? simkl : trakt;
      return present === null ? Promise.reject(new Error('down')) : Promise.resolve({ Present: present });
    },
  };
}

const shown = (id: string) => document.getElementById(id)!.style.display !== 'none';

async function probeBoth() {
  ui.loadTraktOfficialStatus();
  ui.loadSimklOfficialStatus();
  await flush();
}

describe('simkl row follows probe and discovery toggle', () => {
  test.each([
    ['plugin present and discovery on', true, true, true],
    ['discovery off', true, false, false],
    ['plugin absent', false, true, false],
  ])('%s', async (_name, present, discovery, visible) => {
    ajaxStatus(false, present);
    sourcingDom(discovery);
    await probeBoth();
    expect(shown('simklSourcingRow')).toBe(visible);
    expect(shown('simklSourcingHint')).toBe(visible);
  });

  test('a failing probe hides a previously shown row', async () => {
    ajaxStatus(false, true);
    sourcingDom(true);
    await probeBoth();
    expect(shown('simklSourcingRow')).toBe(true);
    ajaxStatus(false, null);
    await probeBoth();
    expect(shown('simklSourcingRow')).toBe(false);
  });

  test.each([
    ['only trakt present', true, false, true, false],
    ['only simkl present', false, true, false, true],
    ['simkl request fails', true, null, true, false],
    ['trakt request fails', null, true, false, true],
  ])('rows are independent: %s', async (_name, trakt, simkl, traktShown, simklShown) => {
    ajaxStatus(trakt, simkl);
    sourcingDom(true);
    await probeBoth();
    expect(shown('traktSourcingRow')).toBe(traktShown);
    expect(shown('simklSourcingRow')).toBe(simklShown);
  });
});

describe('updateRecsTabVisibility', () => {
  beforeEach(() => {
    document.body.innerHTML =
      '<button class="tab-btn active" data-tab="recommendations"></button>' +
      '<button class="tab-btn" data-tab="overview"></button>' +
      '<div id="tab-recommendations" class="active"></div>';
  });

  test('deactivate hides and reroutes to overview', () => {
    const overview = document.querySelector('.tab-btn[data-tab="overview"]') as HTMLElement;
    const spy = vi.spyOn(overview, 'click');
    ui.updateRecsTabVisibility('Deactivate');
    expect(document.querySelector('.tab-btn[data-tab="recommendations"]')!.getAttribute('style')).toContain('none');
    expect(spy).toHaveBeenCalled();
  });

  test.each([['Activate'], ['DryRun'], ['']])('mode %s keeps the tab', (mode) => {
    ui.updateRecsTabVisibility(mode);
    expect((document.querySelector('.tab-btn[data-tab="recommendations"]') as HTMLElement).style.display).toBe('');
  });

  test('deactivation without a recommendations button remains safe', () => {
    document.querySelector('.tab-btn[data-tab="recommendations"]')!.remove();
    const overview = document.querySelector('.tab-btn[data-tab="overview"]') as HTMLElement;
    const spy = vi.spyOn(overview, 'click');
    expect(() => ui.updateRecsTabVisibility('Deactivate')).not.toThrow();
    expect(spy).not.toHaveBeenCalled();
  });
});

describe('updateSeerrUIState is inert when greyed out', () => {
  beforeEach(() => {
    document.body.innerHTML =
      '<div class="seerr-task-mode-wrapper"><select id="cfgSeerrMode"></select></div>' +
      '<div class="seerr-age-wrapper"><input id="cfgSeerrAgeDays"></div>' +
      '<div class="seerr-not-configured-hint"></div>';
  });

  test('unconfigured disables inputs and marks aria', () => {
    ui.updateSeerrUIState(false);
    expect((document.getElementById('cfgSeerrMode') as HTMLSelectElement).disabled).toBe(true);
    expect(document.querySelector('.seerr-task-mode-wrapper')!.getAttribute('aria-disabled')).toBe('true');
    expect((document.querySelector('.seerr-not-configured-hint') as HTMLElement).style.display).toBe('');
  });

  test('configured restores inputs', () => {
    ui.updateSeerrUIState(true);
    expect((document.getElementById('cfgSeerrMode') as HTMLSelectElement).disabled).toBe(false);
    expect((document.querySelector('.seerr-not-configured-hint') as HTMLElement).style.display).toBe('none');
  });

  test('both dependent wrappers restore pointer, opacity and aria states on a round-trip', () => {
    for (const enabled of [false, true]) {
      ui.updateSeerrUIState(enabled);
      for (const selector of ['.seerr-task-mode-wrapper', '.seerr-age-wrapper']) {
        const wrapper = document.querySelector(selector) as HTMLElement;
        expect(wrapper.style.opacity).toBe(enabled ? '' : '0.5');
        expect(wrapper.style.pointerEvents).toBe(enabled ? '' : 'none');
        expect(wrapper.getAttribute('aria-disabled')).toBe(enabled ? 'false' : 'true');
      }
    }
  });
});

describe('inline save indicator sibling guards', () => {
  test.each(['checkbox', 'library'])('%s tolerates an absent or non-label sibling', (kind) => {
    const show = () => kind === 'checkbox'
      ? ui.showInlineCheckboxIndicator(document.getElementById('target'), false)
      : ui.showLibraryMultiSelectIndicator('target', false);
    document.body.innerHTML = '<div id="target"></div>';
    expect(show).not.toThrow();
    document.body.innerHTML = kind === 'checkbox'
      ? '<input id="target"><span>Not a label</span>'
      : '<span>Not a label</span><div id="target"></div>';
    expect(show).not.toThrow();
    expect(document.querySelector('.inline-save-indicator')).toBeNull();
    document.body.innerHTML = '';
    expect(show).not.toThrow();
  });

  test.each(['checkbox', 'library'])('%s replaces the label indicator and fades it out', async (kind) => {
    document.body.innerHTML = kind === 'checkbox'
      ? '<input id="target"><label>Choice</label>'
      : '<label>Libraries</label><div id="target"></div>';
    const show = (success: boolean) => kind === 'checkbox'
      ? ui.showInlineCheckboxIndicator(document.getElementById('target'), success)
      : ui.showLibraryMultiSelectIndicator('target', success);
    show(true);
    show(false);
    const indicators = document.querySelectorAll('.inline-save-indicator');
    expect(indicators).toHaveLength(1);
    expect(indicators[0].parentElement!.tagName).toBe('LABEL');
    expect((indicators[0] as HTMLElement).style.color).toBe('rgb(231, 76, 60)');
    await vi.advanceTimersByTimeAsync(2000);
    expect((indicators[0] as HTMLElement).style.opacity).toBe('0');
    await vi.advanceTimersByTimeAsync(600);
    expect(document.querySelector('.inline-save-indicator')).toBeNull();
  });
});
