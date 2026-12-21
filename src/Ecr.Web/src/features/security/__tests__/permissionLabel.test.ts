import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { loadCatalog } from '@/shared/i18n';
import { permissionLabel, permissionLabelKey } from '@/features/security/permissionLabel';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';

/**
 * `U-11`: 41 columns of the permission matrix were labelled with the raw server code.
 *
 * ⛔ The main assertion of this file is NOT "the name appeared". It is about the fallback:
 * the permission catalogue comes from the server, and a permission with no row in
 * `09-seed.sql` yet must show the CODE ITSELF, not `⟦permission.…⟧`.
 * Otherwise the appearance of the 42nd permission would spoil the screen exactly at the moment when something new
 * appears on it — i.e. the "fix" would be worse than the defect.
 */

const Strings: Record<string, string> = {
  'permission.Calculation.EditConstant': 'Edit methodology constants',
  'permission.System.ManageLocalization': 'Manage interface strings and languages',
};

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

beforeEach(async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      return json(null);
    }),
  );

  await loadCatalog('en', 'private');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Назва права проти коду права (U-11)', () => {
  it('відомий код підписується рядком каталогу, а не собою', () => {
    expect(permissionLabel('Calculation.EditConstant')).toBe('Edit methodology constants');
    expect(permissionLabel('System.ManageLocalization')).toBe(
      'Manage interface strings and languages',
    );
  });

  it('НЕВІДОМИЙ код показується сам, а не позначеним ключем', () => {
    const label = permissionLabel('Future.NotSeededYet');

    // ⛔ This is exactly what breaks if `permissionLabel` is switched to a bare `t()`:
    // `⟦permission.Future.NotSeededYet⟧` would appear on screen.
    expect(label).toBe('Future.NotSeededYet');
    expect(label).not.toContain('⟦');
    expect(label).not.toContain('permission.');
  });

  it('ключ несе код так, як його називає сервер — без приведення регістру', () => {
    // ⚠ `A7-02`: any transformation of the code on its way to the key would give a second
    // mapping that nobody is left to verify.
    expect(permissionLabelKey('Calculation.EditConstant')).toBe(
      'permission.Calculation.EditConstant',
    );
  });
});

/**
 * The second half of the proof: the fallback must not be EVERYDAY.
 *
 * ⛔ The test above makes a catalogue miss harmless, and that is exactly why this one is needed:
 * without it a row forgotten in the seed would silently return the screen to the `U-11` state —
 * the column labelled with the code again, and no check is red.
 */
describe('Сід покриває ВЕСЬ каталог прав (U-11)', () => {
  const seed = readSeedSql();

  /** The `MERGE sec.Permission` block — it is the permission catalogue. */
  const start = seed.indexOf('MERGE sec.Permission');
  const end = seed.indexOf(') AS s (Code, [Group], IsDangerous)', start);
  const section = seed.slice(start, end);

  const codes = new Set(
    [...section.matchAll(/\(N'([A-Z][A-Za-z]+\.[A-Za-z]+)',\s+N'/g)].map((m) => m[1] ?? ''),
  );

  // ✎ P-1124-3: names — from the en catalogue only (`#UiEn`): removed keys (`#UiRemoved`, `permission.Report.*` of snapshots) carry
  // the same names, but are no longer a permission name.
  const named = new Set([...readSeedEnCatalog().matchAll(/N'permission\.([A-Za-z.]+)'/g)].map((m) => m[1] ?? ''));

  it('блок каталогу прав у сіді знайдено — інакше решта перевірок нічого не варта', () => {
    expect(start).toBeGreaterThan(-1);
    expect(end).toBeGreaterThan(start);
  });

  // ✎ 2026-09-29: the 42nd — `Report.ViewSnapshot` (human decision: contents of a regulatory snapshot).
  // ✎ 2026-10-05: the 43rd — `Document.Submit` (D-285, submission for the Write level).
  // ✎ 2026-10-19: the 45th — `Permit.EditType`, `Permit.PublishType` (PM-04, group `Permit`).
  // ✎ 2026-10-29: the 47th — `Document.Discuss`, `Document.DiscussModerate` (document table chat, TC).
  // ✎ 2026-10-30: the 48th — `Document.OverrideFormula` (D-461, manual value instead of a formula).
  // ✎ 2026-11-16: the 49th — `Document.RowLock` (B75, row locking; ru/kz/en names — seed/features/B75-row-lock.sql).
  // ✎ 2026-11-18: the 50th — `Calculation.ManageSourceBinding` (B80 N1, source-document links; ru/kz/en names —
  // seed/features/B80-source-binding.sql; the matrix is built from the server catalogue, there is no separate client list).
  // ✎ 2026-11-19: the 51st — `Calculation.RecalculateApprovedDependents` (B80 N5, recalculation of approved dependents;
  // ru/kz/en names in the seed — the "every permission has a name" check below).
  // ✎ 2026-11-24: −4 — removed `Report.BuildSnapshot`, `Report.ViewSnapshot`, `Report.Export`, `Report.EditDefinition`
  // (P-1124-3, D-NEW: reporting snapshots and the report builder removed, reports are in SSRS).
  // ✎ 2026-11-25: +2 — `GasComposition.View`, `GasComposition.Edit` (D-NEW, the "Gas composition" page; ru/kz/en names —
  // seed/features/GAS-composition.sql). Total 51 − 4 + 2 = 49 (batch b12 merge).
  // ✎ 2026-11-25: the 50th — `Project.DeleteWithData` (deleting a project with data; ru/kz/en names —
  // seed/features/PURGE-project-with-data.sql).
  // ✎ 2026-11-29: the 51st — `Registry.Delete` (archive and final deletion of a reference book, P-1129-REGDEL; ru/kz/en names —
  // seed/features/REG-delete.sql).
  // ✎ 2026-11-30: +2 — `Document.ViewAll`, `Document.ApproveAny` (document owner mode, P-1129-ACCESS; ru/kz/en
  // names — seed/features/SEC-document-owner-access.sql). Total 53.
  // ✎ 2026-11-30: the 54th — `Document.AdministerAll` (P-1130-ADMIN-ALL, AC-44; the same seed file).
  // ✎ 2026-12-01: the 55th — `Document.ActAsDeputy` (P-1201-DEPUTY; seed/features/SEC-document-deputy.sql).
  // ✎ 2026-12-03: the 56th — `Template.Import` (template package import, D-587; ru/kz/en names —
  // seed/features/TPLPKG-template-package.sql).
  // ✎ 2026-12-04: +4 — `ReportDataset.View`, `ReportDataset.Edit`, `ReportDataset.Publish`, `ReportDataset.PreviewData`
  // (report datasets, D-595; ru/kz/en names — seed/features/RDS-report-datasets.sql). Total 60.
  // ✎ 2026-12-13: the 61st — `Calculation.ReopenSubjectPeriod` (project-window, stage 4, §7.6: reopening an approved month of a
  // stream; ru/kz/en names — seed/features/CALCSUBJ-period-reopen.sql).
  // ✎ 2026-12-15: the 62nd — `Project.Unarchive` (project-window, stage 7, P8a: returning a project from the archive; ru/kz/en names —
  // seed/features/PROJECTS-unarchive.sql).
  // ✎ 2026-12-17: the 63rd — `System.ManageJobSchedules` (review #1307: changing the time of background jobs and layout windows separately from
  // `System.RunJob`; ru/kz/en names — seed/features/JOBS-schedule-rights.sql).
  // ✎ 2026-12-18: −1 — `Calculation.EditConstant` removed (integ-ms-script-rules, human "remove the permission").
  it('у каталозі 62 права — рівно стільки колонок і має матриця', () => {
    expect(codes.size).toBe(62);
  });

  it('кожне право має назву в каталозі рядків', () => {
    const withoutName = [...codes].filter((code) => !named.has(code)).sort();

    expect(withoutName).toEqual([]);
  });

  it('жодна назва не заведена під право, якого немає', () => {
    const orphans = [...named].filter((code) => !codes.has(code)).sort();

    expect(orphans).toEqual([]);
  });
});
