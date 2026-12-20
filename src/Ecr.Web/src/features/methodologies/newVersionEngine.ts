import type { MethodologyDraftVersionDto } from '@/api/types';

/**
 * Methodology versions on screen after the formula engine was removed from the interface.
 *
 * ✎ 24.11, human decision: "there must be only our new editor". Working versions are only script versions: they are shown by
 * the versions table, opened by the script editor, and only they can be a copy source. Formula engine versions remain
 * only in the database (past runs refer to them) — they are not in the interface.
 *
 * ⛔ A new version is always `Script`, and the client sends the engine explicitly: a missing engine the server once read as `Formulas`.
 */
export const NewVersionEngine = 'Script' as const;

type VersionFacts = Pick<MethodologyDraftVersionDto, 'id' | 'engine' | 'status' | 'effectiveFrom'>;

/** A script version: "Open" leads to the script editor. */
export function opensScriptEditor(version: Pick<MethodologyDraftVersionDto, 'engine'> | undefined): boolean {
  return version?.engine === 'Script';
}

/** Working versions are only scripts, in the same order as in the server list. */
export function scriptVersions<T extends VersionFacts>(versions: readonly T[]): T[] {
  return versions.filter((version) => opensScriptEditor(version));
}

/** Today's date `YYYY-MM-DD` in local time — in the same form as the contract's `effectiveFrom`. */
export function todayIso(now: Date = new Date()): string {
  const month = String(now.getMonth() + 1).padStart(2, '0');
  const day = String(now.getDate()).padStart(2, '0');

  return `${String(now.getFullYear())}-${month}-${day}`;
}

/**
 * Current script version: the one used for calculation today (published with the latest `effectiveFrom` ≤ today); if there is
 * none — the newest script draft; otherwise — the newest script version. A formula version is never current.
 */
export function currentScriptVersion<T extends VersionFacts>(versions: readonly T[], today: string): T | undefined {
  const scripts = scriptVersions(versions);
  const newest = (list: readonly T[]): T | undefined =>
    list.reduce<T | undefined>((best, item) => (best === undefined || item.id > best.id ? item : best), undefined);

  const effective = scripts
    .filter((item) => item.status === 'Published' && item.effectiveFrom !== null && item.effectiveFrom <= today)
    .reduce<T | undefined>(
      (best, item) =>
        best === undefined || (item.effectiveFrom ?? '') > (best.effectiveFrom ?? '') ? item : best,
      undefined,
    );

  return effective ?? newest(scripts.filter((item) => item.status === 'Draft')) ?? newest(scripts);
}

/**
 * The version whose modes the form shows: the newest script draft (its modes can be edited), and without one — the current version
 * (read-only). A formula one — never.
 */
export function modesVersion<T extends VersionFacts>(versions: readonly T[], current: T | undefined): T | undefined {
  const draft = scriptVersions(versions)
    .filter((item) => item.status === 'Draft')
    .reduce<T | undefined>((best, item) => (best === undefined || item.id > best.id ? item : best), undefined);

  return draft ?? current;
}