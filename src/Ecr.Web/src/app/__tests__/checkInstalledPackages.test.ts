import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { findPackageMismatch } from '../../../scripts/check-installed-packages.mjs';

const script = pathToFileURL(path.resolve('scripts/check-installed-packages.mjs')).href;

let root = '';

function writeLock(packages: Record<string, object>): void {
  writeFileSync(path.join(root, 'package-lock.json'), JSON.stringify({ packages: { '': { name: 'web' }, ...packages } }));
}

function install(entry: string, version: string, base = root): void {
  const folder = path.join(base, entry);
  mkdirSync(folder, { recursive: true });
  writeFileSync(path.join(folder, 'package.json'), JSON.stringify({ version }));
}

describe('check-installed-packages', () => {
  beforeEach(() => {
    root = realpathSync(mkdtempSync(path.join(tmpdir(), 'ecr-lock-')));
  });
  afterEach(() => {
    rmSync(root, { recursive: true, force: true });
  });

  it('equal versions, nested ones included: nothing to say', () => {
    writeLock({ 'node_modules/@x/a': { version: '1.2.3' }, 'node_modules/@x/a/node_modules/b': { version: '2.0.0' } });
    install('node_modules/@x/a', '1.2.3');
    install('node_modules/@x/a/node_modules/b', '2.0.0');

    expect(findPackageMismatch(root)).toBeNull();
  });

  it('another version: package, wanted, installed and the count of the rest', () => {
    writeLock({ 'node_modules/@x/a': { version: '1.2.3' }, 'node_modules/b': { version: '2.0.0' } });
    install('node_modules/@x/a', '1.2.2');
    install('node_modules/b', '1.0.0');

    expect(findPackageMismatch(root)).toBe(
      'Installed packages differ from package-lock.json: @x/a wanted 1.2.3, installed 1.2.2 (and 1 more); ' +
        `run "npm ci" in ${root}`,
    );
  });

  it('a missing package', () => {
    writeLock({ 'node_modules/a': { version: '1.0.0' } });

    expect(findPackageMismatch(root)).toContain('a wanted 1.0.0, installed none; run "npm ci"');
  });

  it('an optional package: missing or of another version, not a difference', () => {
    writeLock({
      'node_modules/other-platform': { version: '1.0.0', optional: true },
      'node_modules/this-platform': { version: '1.0.0', optional: true },
    });
    install('node_modules/this-platform', '0.9.0');

    expect(findPackageMismatch(root)).toBeNull();
  });

  it('node_modules is a link: compares through it, and a difference names the target and warns against npm ci', () => {
    writeLock({ 'node_modules/a': { version: '1.0.0' } });
    const shared = path.join(root, 'shared');
    install('a', '1.0.0', shared);
    symlinkSync(shared, path.join(root, 'node_modules'), 'junction');
    expect(findPackageMismatch(root)).toBeNull();

    install('a', '0.9.0', shared);
    expect(findPackageMismatch(root)).toContain(
      `a wanted 1.0.0, installed 0.9.0; node_modules is a link to ${shared}: do NOT run "npm ci" through it, remove only the link`,
    );
  });

  it('stops the start with exactly one line and code 1', () => {
    writeLock({ 'node_modules/a': { version: '1.0.0' } });

    const run = spawnSync(
      process.execPath,
      [
        '--input-type=module',
        '-e',
        `import { requireInstalledPackages } from ${JSON.stringify(script)}; requireInstalledPackages(${JSON.stringify(root)}); console.error('went on');`,
      ],
      { encoding: 'utf8' },
    );

    expect(run.status).toBe(1);
    expect(run.stderr.trimEnd().split('\n')).toEqual([findPackageMismatch(root)]);
  });
});
