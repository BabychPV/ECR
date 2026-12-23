/**
 * Compares `node_modules` with `package-lock.json` when vitest starts (`vite.config.ts`, `vitest.a11y.config.ts`).
 *
 * Worktrees often share one `node_modules` through a link, and the shared folder stays on the versions of an older
 * commit: tests then fail in places that have nothing to do with the change. One line says so before the first test.
 *
 * Packages the lock marks `optional` are skipped: npm installs them per platform.
 */
import { lstatSync, readFileSync, realpathSync } from 'node:fs';
import path from 'node:path';

function installedVersion(root, entry) {
  try {
    return JSON.parse(readFileSync(path.join(root, entry, 'package.json'), 'utf8')).version ?? null;
  } catch {
    return null;
  }
}

function linkTarget(folder) {
  try {
    return lstatSync(folder).isSymbolicLink() ? realpathSync(folder) : null;
  } catch {
    return null; // no folder, or a link to a folder that is gone
  }
}

/** One line about the first difference, or `null` when everything the lock requires is installed. */
export function findPackageMismatch(root) {
  const lock = JSON.parse(readFileSync(path.join(root, 'package-lock.json'), 'utf8'));
  const wrong = [];
  for (const [entry, wanted] of Object.entries(lock.packages)) {
    if (!entry.startsWith('node_modules/') || wanted.optional || wanted.link) continue;
    const installed = installedVersion(root, entry);
    if (installed !== wanted.version) wrong.push({ entry, wanted: wanted.version, installed });
  }

  const [first] = wrong;
  if (!first) return null;

  const more = wrong.length > 1 ? ` (and ${wrong.length - 1} more)` : '';
  const target = linkTarget(path.join(root, 'node_modules'));
  const remedy =
    target === null
      ? `run "npm ci" in ${root}`
      : `node_modules is a link to ${target}: do NOT run "npm ci" through it, remove only the link (not its contents), then run "npm ci" in ${root}`;
  return (
    `Installed packages differ from package-lock.json: ${first.entry.slice('node_modules/'.length)} ` +
    `wanted ${first.wanted}, installed ${first.installed ?? 'none'}${more}; ${remedy}`
  );
}

/** Stops the process with that one line. */
export function requireInstalledPackages(root) {
  const mismatch = findPackageMismatch(root);
  if (mismatch === null) return;
  console.error(mismatch);
  process.exit(1);
}
