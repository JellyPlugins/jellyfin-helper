import { readFileSync } from 'node:fs';
import { stripTypeScriptTypes } from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { describe, expect, test, vi } from 'vitest';
import { REPO_ROOT } from '../src/loader.js';

interface CanaryFixture {
  CANARY_PATHS: readonly string[];
  plantCanaries(): void;
  plantedCanaries(): readonly string[];
  ensureCanariesPlanted(): readonly string[];
  verifyCanaries(expectedPaths?: readonly string[]): string[];
}

function fixture() {
  const files = new Map<string, string>();
  const unwritable = new Set<string>();
  const unreadable = new Set<string>();
  const execFileSync = vi.fn((_command: string, args: string[]) => {
    const command = args.at(-1) ?? '';
    if (command === 'echo jfh-docker-probe') return 'jfh-docker-probe\n';
    const write = /printf %s '([^']*)' \| base64 -d > '([^']+)'$/.exec(command);
    if (write) {
      if (unwritable.has(write[2])) throw { status: 1, stderr: 'fixture path is not writable' };
      files.set(write[2], Buffer.from(write[1], 'base64').toString('utf8'));
      return '';
    }
    const exists = /^test -f '([^']+)'$/.exec(command);
    if (exists) {
      if (!files.has(exists[1])) throw { status: 1, stderr: 'fixture file is missing' };
      return '';
    }
    const read = /^cat '([^']+)'$/.exec(command);
    if (read) {
      if (!files.has(read[1]) || unreadable.has(read[1])) throw { status: 1, stderr: 'fixture file cannot be read' };
      return files.get(read[1]);
    }
    throw new Error(`Unexpected filesystem fixture command: ${command}`);
  });
  const path = join(REPO_ROOT, 'test/e2e/setup/fs-assert.ts');
  const source = readFileSync(path, 'utf8')
    .replace(/^import[\s\S]*?from ['"][^'"]+['"];[ \t]*$/gm, '')
    .replace(/^export /gm, '')
    .replaceAll('import.meta.url', JSON.stringify(pathToFileURL(path).href));
  const compiled = stripTypeScriptTypes(source, { mode: 'strip' });
  const bindings = { execFileSync, fileURLToPath, dirname, join, test: { skip: vi.fn() }, expect };
  const sut = new Function(...Object.keys(bindings), compiled + '\nreturn { CANARY_PATHS, plantCanaries, plantedCanaries, ensureCanariesPlanted, verifyCanaries };')(...Object.values(bindings)) as CanaryFixture;
  return { sut, files, unwritable, unreadable };
}

describe('actual E2E canary containment helpers', () => {
  test.each([0, 1, 2])('deleting planted canary %s fails containment instead of passing an empty result', index => {
    const { sut, files } = fixture();
    sut.plantCanaries();
    const path = sut.CANARY_PATHS[index];
    expect(sut.plantedCanaries()).toContain(path);
    files.delete(path);
    expect(sut.verifyCanaries()).toContain(`${path} (missing)`);
  });

  test.each(['changed', 'newline', 'unreadable'])('a planted canary becoming %s fails verification', failure => {
    const { sut, files, unreadable } = fixture();
    sut.plantCanaries();
    const path = sut.CANARY_PATHS[0];
    if (failure === 'unreadable') unreadable.add(path);
    else files.set(path, failure === 'newline' ? files.get(path) + '\n' : 'unexpected private data');
    const result = sut.verifyCanaries();
    expect(result.some(value => value.startsWith(path))).toBe(true);
    expect(result.join('\n')).not.toContain('unexpected private data');
  });

  test('never-planted and wholly unwritable fixtures cannot produce a successful empty proof', () => {
    const { sut, unwritable } = fixture();
    expect(sut.verifyCanaries()).not.toEqual([]);
    sut.CANARY_PATHS.forEach(path => unwritable.add(path));
    sut.plantCanaries();
    expect(sut.plantedCanaries()).toEqual([]);
    expect(sut.verifyCanaries()).not.toEqual([]);
  });

  test('records only successfully planted paths, without requiring an unwritable path', () => {
    const { sut, unwritable } = fixture();
    unwritable.add(sut.CANARY_PATHS[2]);
    sut.plantCanaries();
    expect(sut.plantedCanaries()).toEqual(sut.CANARY_PATHS.slice(0, 2));
    expect(sut.verifyCanaries()).toEqual([]);
  });

  test('an explicit pre-cleanup snapshot cannot lose a deleted canary when later planting narrows the baseline', () => {
    const { sut, files, unwritable } = fixture();
    const expected = sut.ensureCanariesPlanted();
    const path = sut.CANARY_PATHS[0];
    files.delete(path);
    unwritable.add(path);
    sut.plantCanaries();
    expect(sut.verifyCanaries(expected)).toContain(`${path} (missing)`);
  });
});
