import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * Ratchet of the instant spinner (`FR-14.26`).
 *
 * ⛔ Subject. `loading={mutation.isPending}` turns the spinner on from the first frame:
 * an 80 ms action flashes it, although `FR-14.26` says "`< 100 ms` — nothing".
 * The right form is `loading={usePendingLoading(x.isPending)}`
 * (`features/common/usePendingLoading.ts`, thresholds — `useDurationIndicator`).
 *
 * ⚠ A list of files with a number, not a ban: there were ~100 places. Converted were
 * admin screens outside the budget page graph (methodologies, registries,
 * units, notification channels, jobs, snapshots, import) and the save retry /
 * new grid row. The check goes BOTH WAYS: a converted place requires
 * decreasing the number, otherwise the list stops being a measurement.
 *
 * ✎ UI-14: `SheetActions.tsx` and `DocumentPage.tsx` were converted together with the document
 * actions panel (the hook module is already in the page graph).
 *
 * ⚠ `PeriodsPage.tsx` is in the list DELIBERATELY, although these are daily paths: they are in the page graph with budget `D-132`
 * (≈235/234 KB of 250), and the conversion added ~0.2 KB gzip to each; the same
 * for `PeriodPolicyManager` (static in `PeriodsPage`)
 * and `VersionMigrationDialog` (static in `DocumentPage`). The lane
 * rule — do not increase the budget. Convert together with unloading the graph.
 *
 * ⚠ `shared/ui/ConfirmModal.tsx` and `ReasonModal.tsx` are in the list deliberately:
 * this lane does not touch `shared/ui` (zone rule), and their `isPending` comes
 * from the consumer.
 */

/** Measurement: file (from `src/`) → how many `loading={…isPending…}` are allowed. */
const Ledger: Readonly<Record<string, number>> = {
  // ✎ client debt (D-132): the key-change dialog was moved into a lazy chunk — the same place, another file.
  'features/documents/BusinessKeyChangeDialog.tsx': 1,
  'features/documents/DocumentHeaderPanel.tsx': 1,
  'features/documents/VersionMigrationDialog.tsx': 2,
  'features/expressions/TestCaseRunner.tsx': 1,
  // ✎ Period clarity: the project recalculation moved from PeriodsPage (the same entry, another file).
  'features/documents/ProjectRecalculateAction.tsx': 1,
  'features/integration/AddSourceEntityModal.tsx': 1,
  'features/integration/DataSourceFormModal.tsx': 1,
  'features/jobs/JobFacts.tsx': 1,
  'features/mapping/CreateMappingModal.tsx': 1,
  'features/mapping/PauseResumeAction.tsx': 1,
  'features/mapping/PiAfProbeAction.tsx': 1,
  'features/mapping/UnitChangeAction.tsx': 1,
  'features/notifications/RulesMatrixPanel.tsx': 1,
  'features/projects/ApprovalRouteEditor.tsx': 1,
  'features/projects/CreateProjectModal.tsx': 1,
  'features/registries/CreateRegistryModal.tsx': 1,
  'features/registries/RegistryExternalKeysPanel.tsx': 1,
  // ✎ client debt (D-132): the master-switch dialog was moved into a lazy chunk — the same place, another file.
  'features/registries/SourceKindSwitchDialog.tsx': 1,
  'features/registries/impact/RegistryImpactPage.tsx': 1,
  'features/security/CreateRoleModal.tsx': 1,
  'features/security/CreateUserModal.tsx': 1,
  'features/security/GroupAssignmentsPanel.tsx': 3,
  'features/security/RoleActions.tsx': 2,
  'features/security/SimulationPanel.tsx': 1,
  'features/security/UserAccessEditor.tsx': 1,
  'features/security/UserAdminActions.tsx': 1,
  'features/sources/RegistrySyncPolicyModal.tsx': 1,
  'features/sources/RowWindowMapModal.tsx': 1,
  'features/sources/RowWindowMapsPanel.tsx': 1,
  'features/sources/SourceEventMapModal.tsx': 1,
  'features/sources/SourceEventMapsPanel.tsx': 1,
  'features/sources/SourceEventProbePanel.tsx': 1,
  'features/sources/SourceEventsTable.tsx': 1,
  'features/templates/ConditionalFormatPanel.tsx': 1,
  'features/templates/NewTemplateVersionModal.tsx': 1,
  'features/templates/PresentationEditor.tsx': 1,
  'features/units/UnitEditModal.tsx': 1,
  'features/workflow/WorkflowHistory.tsx': 1,
  'pages/admin/GrantsPanel.tsx': 1,
  // ✎ Period clarity (07.11): 7 = 1 (reopen) + 5 (project settings) + 1 (recalculation, document list) —
  // the same buttons moved from PeriodsPage, there are no new entries.
  'pages/admin/PeriodsPage.tsx': 1,
  // ✎ Projects (08.11): activation, clone and archive were moved to the Lifecycle tab — it already has `usePendingLoading`.
  'pages/admin/ProjectSettingsPage.tsx': 1,
  'pages/admin/TableRelationsPage.tsx': 1,
  'pages/admin/TemplateCardPage.tsx': 1,
  'pages/admin/TemplatesPage.tsx': 1,
  'shared/ui/ConfirmModal.tsx': 1,
  'shared/ui/ReasonModal.tsx': 1,
};

const Root = path.resolve(process.cwd(), 'src');

const Site = /loading=\{[^}]*\bisPending\b[^}]*\}/g;

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);

    if (statSync(full).isDirectory()) return name === '__tests__' ? [] : sources(full);

    return /\.(ts|tsx)$/.test(name) && !/\.(test|spec)\.tsx?$/.test(name) ? [full] : [];
  });
}

/** Code without comments: a mention in an explanation is not the place. */
function codeOf(file: string): string {
  return readFileSync(file, 'utf8')
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1');
}

describe('ФВ-14.26: миттєвий спінер не стає частішим', () => {
  it('замір збігається з переліком в обидва боки', () => {
    const actual = new Map<string, number>();

    for (const file of sources(Root)) {
      const count = codeOf(file).match(Site)?.length ?? 0;

      if (count > 0) actual.set(path.relative(Root, file).split(path.sep).join('/'), count);
    }

    const failures: string[] = [];

    for (const [file, count] of [...actual].sort()) {
      const allowed = Ledger[file] ?? 0;

      if (count > allowed) {
        failures.push(
          `${file}: loading={…isPending} — ${count}, дозволено ${allowed}. ` +
            'Візьми `const xLoading = usePendingLoading(x.isPending)` (features/common/usePendingLoading.ts).',
        );
      } else if (count < allowed) {
        failures.push(`${file}: лишилось ${count}, а перелік обіцяє ${allowed} — зменш число в Ledger.`);
      }
    }

    for (const [file, allowed] of Object.entries(Ledger)) {
      if (!actual.has(file)) failures.push(`${file}: у переліку ${allowed}, а місць немає — прибери рядок.`);
    }

    expect(failures.join('\n')).toBe('');
  });

  it('сито бачить обидві форми і не бачить правильну', () => {
    const sample = [
      '<Button loading={submit.isPending}>',
      '<Button loading={recalculate.isPending || recalcRunning}>',
      '<Button loading={submitLoading}>',
    ].join('\n');

    expect(sample.match(Site)).toHaveLength(2);
  });
});
