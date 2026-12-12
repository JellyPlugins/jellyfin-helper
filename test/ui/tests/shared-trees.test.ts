import { afterAll, describe, expect, test } from 'vitest';
import { loadConfigPage, saveCoverage } from '../src/loader.js';

const ui = loadConfigPage();

afterAll(saveCoverage);

describe('collectFlatPaths and collectDictPaths', () => {
  const libs = [
    { P: ['/a', '/b'], D: { h264: ['/a'] } },
    { P: null, D: {} },
    { Nope: ['/x'] },
  ];

  test('flattens across libraries and skips missing props', () => {
    expect(ui.collectFlatPaths(libs, 'P')).toEqual(['/a', '/b']);
    expect(ui.collectFlatPaths(null, 'P')).toEqual([]);
    expect(ui.collectFlatPaths(libs, 'Missing')).toEqual([]);
  });

  test('picks one dictionary key across libraries', () => {
    expect(ui.collectDictPaths(libs, 'D', 'h264')).toEqual(['/a']);
    expect(ui.collectDictPaths(libs, 'D', 'hevc')).toEqual([]);
    expect(ui.collectDictPaths(null, 'D', 'h264')).toEqual([]);
  });

  test('both collectors preserve library order and duplicate paths', () => {
    const libraries = [
      { P: ['/b', '/a'], D: { codec: ['/b', '/a'] } },
      { P: [], D: null },
      { P: ['/a', '/c'], D: { codec: ['/a', '/c'] } },
    ];
    expect(ui.collectFlatPaths(libraries, 'P')).toEqual(['/b', '/a', '/a', '/c']);
    expect(ui.collectDictPaths(libraries, 'D', 'codec')).toEqual(['/b', '/a', '/a', '/c']);
  });
});

describe('aggregateDict', () => {
  test('sums numeric values per key', () => {
    expect(ui.aggregateDict([{ C: { a: 1, b: 2 } }, { C: { a: 3 } }], 'C')).toEqual({ a: 4, b: 2 });
  });

  test('ignores missing dictionaries', () => {
    expect(ui.aggregateDict([{}, { C: null }], 'C')).toEqual({});
  });

  test('does not aggregate inherited keys or drop zero values', () => {
    const dictionary = Object.assign(Object.create({ inherited: 99 }), { zero: 0, total: 2 });
    expect(ui.aggregateDict([{ C: dictionary }, { C: { total: -1 } }], 'C')).toEqual({ zero: 0, total: 1 });
  });
});

describe('buildPathTree and countTreeItems', () => {
  test.each(['constructor', 'toString', '__proto__', 'ordinary'])('valid %s folders work at root and nested levels', name => {
    const paths = [`/m/${name}/b.mkv`, `/m/${name}/a.mkv`, `/m/parent/${name}/c.mkv`, `/m/${name}/${name}/d.mkv`];
    const tree = ui.buildPathTree(paths, ['/m']);
    expect(Object.keys(tree.children)).toEqual([name, 'parent']);
    expect(tree.children[name].items.map((item: any) => item.fullPath)).toEqual(paths.slice(0, 2));
    expect(tree.children.parent.children[name].items[0].fullPath).toBe(paths[2]);
    expect(tree.children[name].children[name].items[0].fullPath).toBe(paths[3]);
    expect(ui.countTreeItems(tree)).toBe(4);
    expect(ui.countTreeItems(tree.children[name])).toBe(3);
    document.body.innerHTML = '<div id="valid-folders"></div>';
    const host = document.getElementById('valid-folders')!;
    host.innerHTML = ui.renderFileTree({ movies: paths, rootPaths: { movies: ['/m'] } }, 'Valid folders');
    ui.bindFileTreeHandlers(host);
    ui.runTreeAction(host, 'expand', host);
    expect(host.querySelector('[data-tree-total="4"]')).not.toBeNull();
    expect(host.querySelectorAll('.tree-leaf')).toHaveLength(4);
    const orderedPaths = [name, 'parent'].sort((a, b) => a.localeCompare(b))
      .flatMap(folder => folder === name ? [paths[3], paths[0], paths[1]] : [paths[2]]);
    expect(Array.from(host.querySelectorAll('.tree-leaf')).map(leaf => leaf.getAttribute('title'))).toEqual(orderedPaths);
    expect(Array.from(host.querySelectorAll('.tree-leaf-file-name')).map(leaf => leaf.textContent))
      .toEqual(orderedPaths.map(path => path.split('/').at(-1)));
    expect(host.textContent).toContain(name);
  });

  test('nests by segments and counts recursively', () => {
    const tree = ui.buildPathTree(['/media/Movies/a.mkv', '/media/Movies/b.mkv', '/media/Music/s.mp3'], ['/media']);
    expect(Object.keys(tree.children).sort()).toEqual(['Movies', 'Music']);
    expect(ui.countTreeItems(tree)).toBe(3);
    expect(ui.countTreeItems(tree.children.Movies)).toBe(2);
  });

  test('leaf without segments keeps the full path as name', () => {
    const tree = ui.buildPathTree(['lonely'], []);
    expect(tree.items).toEqual([{ name: 'lonely', fullPath: 'lonely', meta: null }]);
  });

  test('meta attaches per-file labels', () => {
    const tree = ui.buildPathTree(['/m/a.mkv'], ['/m'], { '/m/a.mkv': '1920x800' });
    expect(tree.items[0].meta).toBe('1920x800');
  });

  test('empty input yields an empty root', () => {
    const tree = ui.buildPathTree([], []);
    expect(ui.countTreeItems(tree)).toBe(0);
  });

  test('preserves input order and duplicates within each directory', () => {
    const tree = ui.buildPathTree(['/m/d/b.mkv', '/m/d/a.mkv', '/m/d/b.mkv'], ['/m']);
    expect(tree.children.d.items.map((item: any) => item.name)).toEqual(['b.mkv', 'a.mkv', 'b.mkv']);
  });
});

describe('encodeTreeKey and resolveTreeNode', () => {
  test('round-trips segments with separators and unicode', () => {
    const tree = ui.buildPathTree(['/m/A B/c.mkv', '/m/A%s/d.mkv'], ['/m']);
    for (const key of [ui.encodeTreeKey(['A B']), ui.encodeTreeKey(['A%s'])]) {
      const node = ui.resolveTreeNode(tree, key);
      expect(node && node.items.length).toBe(1);
    }
  });

  test('empty key resolves the root, garbage resolves null', () => {
    const tree = ui.buildPathTree(['/m/a.mkv'], ['/m']);
    expect(ui.resolveTreeNode(tree, '')).toBe(tree);
    expect(ui.resolveTreeNode(tree, 'nope')).toBeNull();
    expect(ui.resolveTreeNode(tree, '%zz')).toBeNull();
  });
});

describe('renderFileTree', () => {
  const result = {
    movies: ['/m/a.mkv'],
    tvShows: ['/t/s01e01.mkv'],
    music: [],
    books: [],
    other: [],
    rootPaths: { movies: ['/m'], tvShows: ['/t'], music: [], books: [], other: [] },
  };

  test('empty result renders the empty state', () => {
    const html = ui.renderFileTree({ movies: [], tvShows: [], other: [], rootPaths: {} }, 'T');
    expect(html).toContain('file-tree-empty');
  });

  test('sections render with counts and total', () => {
    const html = ui.renderFileTree(result, 'Title <b>');
    expect(html).toContain('data-tree-total="2"');
    expect(html).toContain('(1)');
    expect(html).toContain('Title &lt;b&gt;');
    expect(html).toContain('file-tree-multi');
  });

  test('single section omits the multi class', () => {
    const html = ui.renderFileTree({ movies: ['/m/a.mkv'], rootPaths: { movies: ['/m'] } }, 'T');
    expect(html).not.toContain('file-tree-multi');
  });

  test('directory leaves keep the folder icon', () => {
    const dir = ui.renderTreeLeaf({ name: 'd', fullPath: '/m/d/', meta: null }, 'SECTIONICON');
    const file = ui.renderTreeLeaf({ name: 'f', fullPath: '/m/f', meta: null }, 'SECTIONICON');
    expect(dir).not.toContain('SECTIONICON');
    expect(file).toContain('SECTIONICON');
  });

  test('file leaves show meta and escaped names', () => {
    const html = ui.renderTreeLeaf({ name: 'a<b', fullPath: '/m/a', meta: '5.1' }, 'ICON');
    expect(html).toContain('a&lt;b');
    expect(html).toContain('5.1');
    expect(html).toContain('ICON');
  });
});

describe('bindFileTreeHandlers is idempotent', () => {
  test('second bind is a no-op', () => {
    document.body.innerHTML = '<div id="c"></div>';
    const c = document.getElementById('c')!;
    ui.bindFileTreeHandlers(c);
    ui.bindFileTreeHandlers(c);
    expect(c.dataset.treeBound).toBe('1');
  });

  test('null container does not throw', () => {
    expect(() => ui.bindFileTreeHandlers(null)).not.toThrow();
  });
});

describe('lazy tree expansion', () => {
  function treeDom() {
    document.body.innerHTML = '<div id="c"></div>';
    const c = document.getElementById('c')!;
    c.innerHTML = ui.renderFileTree(
      { movies: ['/m/d/f1.mkv', '/m/d/f2.mkv'], rootPaths: { movies: ['/m'] } },
      'T',
    );
    ui.bindFileTreeHandlers(c);
    return c;
  }

  test('folders start collapsed and materialize on toggle', () => {
    const c = treeDom();
    expect(c.querySelector('.tree-leaf')).toBeNull();
    (c.querySelector('[data-tree-toggle]') as HTMLElement).click();
    const leaves = c.querySelectorAll('.tree-leaf');
    expect(leaves).toHaveLength(2);
    expect(c.textContent).toContain('f1.mkv');
  });

  test('expand-all fills everything and collapse closes', () => {
    const c = treeDom();
    ui.runTreeAction(c, 'expand', c);
    expect(c.querySelectorAll('.tree-leaf')).toHaveLength(2);
    ui.runTreeAction(c, 'collapse', c);
    expect(c.querySelector('.tree-node.tree-expanded')).toBeNull();
  });

  test('keyboard enter toggles folders', () => {
    const c = treeDom();
    const toggle = c.querySelector('[data-tree-toggle]') as HTMLElement;
    toggle.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    expect(c.querySelector('.tree-leaf')).not.toBeNull();
  });

  test('toggle helpers tolerate garbage', () => {
    expect(() => ui.toggleTreeNode(null)).not.toThrow();
    expect(ui.ensureTreeChildren(null)).toBe(0);
    document.body.innerHTML = '<div id="c"></div>';
    expect(() => ui.collapseAllTreeNodes(document.getElementById('c')!)).not.toThrow();
  });
});

describe('normalizeStatisticsLibraries', () => {
  test('passes through array payloads untouched', () => {
    const data = { Libraries: [{ LibraryName: 'M' }] };
    expect(ui.normalizeStatisticsLibraries(data)).toBe(data);
  });

  test('rebuilds the union honoring LibraryOrder', () => {
    const data = {
      Movies: [{ LibraryName: 'B' }, { LibraryName: 'A' }],
      TvShows: [{ LibraryName: 'C' }],
      LibraryOrder: ['A', 'B'],
    } as any;
    const out = ui.normalizeStatisticsLibraries(data);
    expect(out.Libraries.map((l: any) => l.LibraryName)).toEqual(['A', 'B', 'C']);
  });

  test('dedups the same library across groups', () => {
    const lib = { LibraryName: 'A', CollectionType: 'movies' };
    const out = ui.normalizeStatisticsLibraries({ Movies: [lib], Other: [lib] }) as any;
    expect(out.Libraries).toEqual([lib]);
  });

  test('null input stays null', () => {
    expect(ui.normalizeStatisticsLibraries(null)).toBeNull();
  });
});

describe('pluralize and formatTimeAgo', () => {
  test('singular only for exactly one', () => {
    expect(ui.pluralize(1, 'sk', 'pk', 's', 'p')).toBe('s');
    expect(ui.pluralize(0, 'sk', 'pk', 's', 'p')).toBe('p');
    expect(ui.pluralize(2, 'sk', 'pk', 's', 'p')).toBe('p');
  });

  test('time buckets', () => {
    expect(ui.formatTimeAgo('')).toBe('');
    expect(ui.formatTimeAgo(new Date(Date.now() + 60000).toISOString())).toBe('');
    expect(ui.formatTimeAgo(new Date().toISOString())).toBe('just now');
    expect(ui.formatTimeAgo(new Date(Date.now() - 5 * 60000).toISOString())).toBe('5 min ago');
    expect(ui.formatTimeAgo(new Date(Date.now() - 3 * 3600000).toISOString())).toBe('3 hours ago');
    expect(ui.formatTimeAgo(new Date(Date.now() - 2 * 86400000).toISOString())).toBe('2 days ago');
  });
});

describe('describeApiError classifies without leaking bodies', () => {
  test.each([
    [null, 'network'],
    [{}, 'network'],
    [{ status: 401 }, 'unauthorized'],
    [{ status: 403 }, 'unauthorized'],
    [{ status: 404 }, 'notfound'],
    [{ status: 500 }, 'server'],
    [{ status: 200 }, 'unknown'],
  ])('status maps correctly', (err, kind) => {
    expect(ui.describeApiError(err).kind).toBe(kind);
  });

  test('long bodies are truncated', () => {
    const out = ui.describeApiError({ status: 500, responseText: 'x'.repeat(500) });
    expect(out.snippet.length).toBeLessThanOrEqual(201);
  });

  test('plain errors stringify', () => {
    expect(ui.describeApiError(new Error('boom')).snippet).toContain('boom');
  });

  test.each([
    [{ status: 400, responseText: '  <html>blocked</html>' }, 'proxy', '  <html>blocked</html>'],
    [{ status: 429, responseText: '{"error":"limit"}' }, 'server', '{"error":"limit"}'],
    [{ status: 400 }, 'server', ''],
    [{ status: 500, responseText: '<html>down</html>' }, 'server', '<html>down</html>'],
    [{ status: 403, responseText: '<html>denied</html>' }, 'unauthorized', '<html>denied</html>'],
    [{ responseText: 'first', response: 'second', message: 'third' }, 'network', 'first'],
    [{ responseText: '', response: 'second', message: 'third' }, 'network', 'second'],
    [{ responseText: {}, response: {}, message: 42 }, 'network', '42'],
    [{ status: '500', statusText: 42, message: '' }, 'network', ''],
    ['offline', 'network', 'offline'],
    [false, 'network', ''],
    [0, 'network', ''],
  ])('keeps diagnostic precedence for %j', (error, kind, snippet) => {
    const status = (error as any)?.status;
    expect(ui.describeApiError(error)).toEqual({
      status: typeof status === 'number' ? status : 0, statusText: '', snippet, kind,
    });
  });

  test('retains status text and caps the body at exactly 200 characters plus an ellipsis', () => {
    const exact = 'x'.repeat(200);
    expect(ui.describeApiError({ status: 404, statusText: 'Not Found', responseText: exact })).toEqual({
      status: 404, statusText: 'Not Found', snippet: exact, kind: 'notfound',
    });
    expect(ui.describeApiError({ responseText: exact + 'y' }).snippet).toBe(exact + '\u2026');
  });
});

describe('dialog helpers', () => {
  test('overlay carries title and buttons', () => {
    const d = ui.createDialogOverlay('dlg1', 'Title', '#fff', 'Body');
    document.body.appendChild(d.overlay);
    expect(document.getElementById('dlg1')).not.toBeNull();
    expect(d.overlay.textContent).toContain('Title');
    const btn = ui.createDialogBtn('Ok', 'success', () => undefined);
    d.btnRow.appendChild(btn);
    expect(btn.textContent).toBe('Ok');
    ui.removeDialogById('dlg1');
    expect(document.getElementById('dlg1')).toBeNull();
  });

  test('removing a missing dialog is a no-op', () => {
    expect(() => ui.removeDialogById('nope')).not.toThrow();
  });

  test('cancel buttons stay transparent', () => {
    const cancel = ui.createDialogBtn('C', 'cancel', () => undefined);
    const danger = ui.createDialogBtn('D', 'danger', () => undefined);
    document.body.append(cancel, danger);
    const cancelStyle = getComputedStyle(cancel);
    expect(cancelStyle.borderTopWidth).toBe('1px');
    expect(cancelStyle.borderTopStyle).toBe('solid');
    expect(cancelStyle.backgroundColor).toBe('rgba(0, 0, 0, 0)');
    expect(cancelStyle.backgroundImage).toBe('none');
    expect(getComputedStyle(danger).backgroundColor).toMatch(/^rgb\(/);
  });
});
