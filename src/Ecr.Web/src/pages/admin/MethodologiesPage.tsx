import { useEffect, useState, type JSX } from 'react';
import { preloadScriptEditorWhenIdle } from '@/features/methodologyScript/preloadScriptEditor';
import {
  Badge,
  Button,
  Code,
  Group,
  Menu,
  ScrollArea,
  Select,
  Stack,
  Table,
  Text,
  TextInput,
  Tooltip,
} from '@mantine/core';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type {
  MethodologyDto,
  MethodologyKind,
  SimulateMethodologyRequest,
  SimulationResultDto,
} from '@/api/types';
import { createMethodology } from '@/features/methodologies/api';
import { currentScriptVersion, scriptVersions, todayIso } from '@/features/methodologies/newVersionEngine';
import { formatCount } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { methodologyMatches, methodologyTitle, versionBadge } from '@/features/methodologies/versionModeLabels';
import { FilterBar } from '@/shared/ui/FilterBar';
import { RenameMethodologyDialog, type RenameTarget } from '@/features/methodologies/RenameMethodologyDialog';
import { useUrlState } from '@/shared/ui/useUrlState';
import { useMethodologyPackage } from '@/features/methodologies/package/MethodologyPackageLauncher';
import { currentPeriodKey } from '@/shared/format/currentPeriodKey';

/** The script version that the row's main button opens: the one in force today (the list contains only published ones). */
function listedEditorTarget(methodology: MethodologyDto): MethodologyDto['versions'][number] | undefined {
  return currentScriptVersion(methodology.versions, todayIso());
}

/**
 * Methodology list: creation, dry run, entry into the editor of the current script version and into the version list
 * (✎ P-1124-1: formula package import removed — formula authoring is retired).
 *
 * ⛔ L9-43: publishing is NO LONGER here — and this is not a loss. The list by construction
 * contains only PUBLISHED versions (`ListMethodologiesHandler.Map` drops
 * the rest), so a "Publish" button with the condition `status !== 'Published'` never
 * appeared, and with it the reason/date dialog, the mutation and the
 * diff dialog were dead. Publishing with a reason, effective date and result diff lives
 * on the versions screen (`MethodologyVersionsPage.tsx`) — where a version is brought
 * to readiness.
 */
export function MethodologiesPage(): JSX.Element {
  // ✎ P-1124-1 (measurement 25.11): the row's main button leads to the script editor — Monaco warms up in idle time.
  useEffect(() => preloadScriptEditorWhenIdle(), []);

  const queryClient = useQueryClient();
  const session = useSession();
  // Creating a methodology from scratch: until then there was nowhere at all to get the methodology
  // identifier from, and the version configurator worked only on what the
  // offline test data generator brought in.
  const [creating, setCreating] = useState(false);
  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const [kind, setKind] = useState<MethodologyKind>('DataDriven');
  const [group, setGroup] = useState('');
  // ✎ DOCUX (UI review 27.11): 100+ methodologies without search — search field by code and name, value in the URL (like Registries).
  const [query] = useUrlState('q');

  // Which version is being run; `null` — the simulation dialog is closed.
  const [simulating, setSimulating] = useState<{ id: number; versionId: number } | null>(null);
  const [simulationPeriod, setSimulationPeriod] = useState(currentPeriodKey());
  const [simulationResult, setSimulationResult] = useState<SimulationResultDto | null>(null);
  // ✎ AC-15: methodologies with the list of earlier versions expanded.
  const [expanded, setExpanded] = useState<ReadonlySet<number>>(new Set());
  // ✎ ms-rename: which methodology is being renamed; `null` — the dialog is closed.
  const [renaming, setRenaming] = useState<RenameTarget | null>(null);

  const methodologies = useQuery({
    queryKey: queryKeys.methodologies.list(),
    queryFn: () => apiFetch<MethodologyDto[]>('/api/v1/methodologies'),
  });

  const methodologyPackage = useMethodologyPackage(methodologies.data);

  const create = useMutation({
    mutationFn: () =>
      createMethodology({
        code,
        nameL10n: { en: name },
        kind,
        group: group.trim() === '' ? null : group,
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.methodologies.list() });
      setCreating(false);
      setCode('');
      setName('');
      setGroup('');
      showDone(t('methodologies.created'));
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: spinner on the button — only after 100 ms of the action, not from the first frame.
  const createLoading = usePendingLoading(create.isPending);

  /**
   * Dry run of a methodology (`FR-13.5`).
   *
   * ⛔ The action was not in the interface (`A7-39`), and it is the one that answers
   * the question publishing exists for: "what will change in the numbers".
   * Without it the only way to learn the consequence was to publish —
   * that is, to make the change irreversible before it was seen.
   *
   * ⚠ Available with the VIEW right, not the publish right: a dry run saves nothing,
   * and hiding it behind a dangerous right would force the author
   * to ask the publisher to "just have a look".
   */
  const simulate = useMutation({
    mutationFn: (target: { id: number; versionId: number }) =>
      apiFetch<SimulationResultDto>(`/api/v1/methodologies/${target.id}/simulate`, {
        method: 'POST',
        body: JSON.stringify({
          methodologyVersionId: target.versionId,
          periodKey: simulationPeriod,
        } satisfies SimulateMethodologyRequest),
      }),
    onSuccess: setSimulationResult,
    onError: showApiError,
  });

  const simulateLoading = usePendingLoading(simulate.isPending);

  /**
   * ✎ AC-15/16: version row — number, modes in words and "Simulate". Without the level ("CONFIGURATION" is an internal ladder
   * of expressiveness that says nothing to the list reader) and without the effective date: the date is internal (the server picks the
   * version for a period by it, and for imported versions it is artificial), its place is the methodology version table.
   */
  const versionRow = (
    methodology: MethodologyDto,
    version: MethodologyDto['versions'][number],
    withSimulate = true,
  ): JSX.Element => (
    <Group key={version.id} gap="xs" data-methodology-version={version.id}>
      <Badge variant={version.status === 'Published' ? 'filled' : 'light'}>{version.versionNumber}</Badge>
      {/* ⚠ Mode and trace level are visible next to the version: they determine whether the numbers change on
          publishing, and they are what the publish diff compares. The words are the same as in `versionModes` (DOCUX). */}
      {(() => {
        // B-16: short mode name instead of Legacy numbers · trace: errors only; full explanation — in the hint.
        const modes = versionBadge({ numericMode: version.numericMode, traceLevel: version.traceLevel });
        return (
          <Tooltip label={modes.hint} multiline w={320} withArrow disabled={modes.hint.length === 0}>
            <Badge variant="outline" size="sm" tt="none" tabIndex={0} data-version-modes="">
              {modes.label}
            </Badge>
          </Tooltip>
        );
      })()}
      {/* ⚠ A dry run is available for ANY version, including a published one: the question "what would this version give on this
          period" is legitimate after publishing too — that is how a discrepancy is reconciled. */}
      {withSimulate && can(session.data, 'Calculation.View') && (
        <Button size="xs" variant="subtle" onClick={() => setSimulating({ id: methodology.id, versionId: version.id })}>
          {t('methodologies.simulate')}
        </Button>
      )}
    </Group>
  );

  return (
    <>
      <PageHeader
        title={t('methodologies.title')}
        actions={
          <Group gap="xs">
            {/* ✎ 24.11 ("only our new editor must remain"): package import from AF created FORMULA drafts — the button
                was removed together with the formula engine in the interface; the package remains a server path of the tools. */}
            {/* Script methodology package (v2): export of selected versions as one file and import as drafts with a plan. */}
            {methodologyPackage.canExport && (
              <Button variant="default" onClick={methodologyPackage.openExport} data-testid="methodology-package-export">
                {t('methodologyPackage.exportAction')}
              </Button>
            )}
            {methodologyPackage.canImport && (
              <Button variant="default" onClick={methodologyPackage.openImport} data-testid="methodology-package-import">
                {t('methodologyPackage.importAction')}
              </Button>
            )}
            {can(session.data, 'Calculation.EditFormula') && (
              <Button variant="default" onClick={() => setCreating(true)}>
                {t('methodologies.newMethodology')}
              </Button>
            )}
          </Group>
        }
      />
      <AsyncBoundary<MethodologyDto[]>
        isPending={methodologies.isPending}
        error={methodologies.error}
        data={methodologies.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('methodologies.empty')}
        emptyHint={t('methodologies.emptyHint')}
        skeleton="table"
        onRetry={() => void methodologies.refetch()}
      >
        {(all) => {
          const shown = all.filter((methodology) => methodologyMatches(query ?? '', localized(methodology.nameL10n), methodology.code));
          return (
        <>
        <FilterBar
          search={{ label: t('methodologies.search'), placeholder: t('methodologies.searchPlaceholder') }}
          clearLabel={t('filters.clear')}
        />
        {shown.length === 0 && (
          <Text c="dimmed" data-methodologies-no-match="">
            {t('methodologies.searchNoMatches')}
          </Text>
        )}
        <Table striped className="ecr-sticky-head">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('methodologies.code')}</Table.Th>
              <Table.Th>{t('methodologies.versions')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {shown.map((methodology) => {
              // ✎ DOCUX: name = code — the code once, not "ECW_C05_01 (ECW_C05_01)".
              const title = methodologyTitle(localized(methodology.nameL10n), methodology.code);
              return (
              <Table.Tr key={methodology.id} data-methodology-row={methodology.code}>
                <Table.Td>
                  {title.name}
                  {title.code !== null && (
                    <>
                      {' '}
                      <Text span c="dimmed">
                        ({title.code})
                      </Text>
                    </>
                  )}
                </Table.Td>
                <Table.Td>
                  <Group gap="xs">
                    {/* ⛔ Entry into the version configurator. Without it drafts are
                        not visible ANYWHERE: this list by construction shows only
                        published versions — what is used for calculation — and the "Publish"
                        button next to it stood for versions it does not
                        contain (`FV-9.15`). */}
                    {/* ✎ P-1124-1 (24.11, "only our new editor must remain"): main entry — the editor of the current
                        script version; there are no formula versions in the list (only in the database). */}
                    {listedEditorTarget(methodology) !== undefined && (
                      <Button
                        size="xs"
                        component={Link}
                        to={`/admin/methodologies/${String(methodology.id)}/versions/${String(listedEditorTarget(methodology)?.id)}/script`}
                      >
                        {t('methodologyScript.versions.openEditor')}
                      </Button>
                    )}

                    {(() => {
                      // ✎ AC-15: the list has only the current version; the rest — under "N earlier versions".
                      const versions = scriptVersions(methodology.versions);
                      const current = listedEditorTarget(methodology) ?? versions[0];
                      const earlier = versions.filter((version) => version.id !== current?.id);
                      const open = expanded.has(methodology.id);
                      return (
                        <>
                          {current !== undefined && versionRow(methodology, current, false)}
                          {/* B-16: main action — the editor; the rest (versions, dry run) — in the "More" menu, not five buttons in a row. */}
                          <Menu shadow="md" position="bottom-end" withinPortal>
                            <Menu.Target>
                              <Button size="xs" variant="default" rightSection={<span aria-hidden="true">▾</span>} data-methodology-more="">
                                {t('methodologies.moreActions')}
                              </Button>
                            </Menu.Target>
                            <Menu.Dropdown>
                              <Menu.Item component={Link} to={`/admin/methodologies/${String(methodology.id)}/versions`}>
                                {t('methodologies.versionsTitle')}
                              </Menu.Item>
                              {current !== undefined && can(session.data, 'Calculation.View') && (
                                <Menu.Item onClick={() => setSimulating({ id: methodology.id, versionId: current.id })}>
                                  {t('methodologies.simulate')}
                                </Menu.Item>
                              )}
                              {/* ✎ ms-rename (08.12): one name for all languages; the right is the same as for editing a methodology. */}
                              {can(session.data, 'Calculation.EditFormula') && (
                                <Menu.Item
                                  data-methodology-rename=""
                                  onClick={() => setRenaming({ id: methodology.id, code: methodology.code, name: title.name })}
                                >
                                  {t('methodologies.rename')}
                                </Menu.Item>
                              )}
                            </Menu.Dropdown>
                          </Menu>
                          {/* ✎ b12-ui-polish AC-2: library without versions (migrated/empty) — an explanation, not an empty row. */}
                          {current === undefined && (
                            <Text size="sm" c="dimmed" data-methodology-no-versions="">
                              {t('methodologies.noVersions')}
                            </Text>
                          )}
                          {earlier.length > 0 && (
                            <Button
                              size="xs"
                              variant="subtle"
                              aria-expanded={open}
                              data-earlier-versions={earlier.length}
                              onClick={() =>
                                setExpanded((previous) => {
                                  const next = new Set(previous);
                                  if (next.has(methodology.id)) next.delete(methodology.id);
                                  else next.add(methodology.id);
                                  return next;
                                })
                              }
                            >
                              {open
                                ? t('methodologies.hideEarlierVersions')
                                : formatCount(earlier.length, 'methodologies.earlierVersions')}
                            </Button>
                          )}
                          {open && earlier.map((version) => versionRow(methodology, version))}
                        </>
                      );
                    })()}
                  </Group>
                </Table.Td>
              </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
        </>
          );
        }}
      </AsyncBoundary>

      <ResizableModal
        sizeKey="methodology.new"
        guard
        opened={creating}
        onClose={() => setCreating(false)}
        title={t('methodologies.newMethodologyTitle')}
      >
        <Stack gap="sm">
          <TextInput
            label={t('methodologies.code')}
            description={t('methodologies.methodologyCodeHint')}
            value={code}
            onChange={(event) => setCode(event.currentTarget.value)}
            data-autofocus
          />

          <TextInput
            label={t('methodologies.name')}
            value={name}
            onChange={(event) => setName(event.currentTarget.value)}
          />

          {/* ⛔ The nature of a methodology is a load-bearing field, not a descriptive one. `Bespoke` modules
              have no binding rules in principle, and `Library` does not calculate for
              anyone — and publish validation rests exactly on this. */}
          <Select
            label={t('methodologies.kind')}
            description={t('methodologies.kindHint')}
            allowDeselect={false}
            value={kind}
            data={[
              { value: 'DataDriven', label: t('methodologies.kind.DataDriven') },
              { value: 'Bespoke', label: t('methodologies.kind.Bespoke') },
              { value: 'Library', label: t('methodologies.kind.Library') },
            ]}
            onChange={(value) =>
              setKind(value === 'Bespoke' ? 'Bespoke' : value === 'Library' ? 'Library' : 'DataDriven')
            }
          />

          <TextInput
            label={t('methodologies.group')}
            description={t('methodologies.groupHint')}
            value={group}
            onChange={(event) => setGroup(event.currentTarget.value)}
          />

          <Group justify="flex-end">
            <Button variant="default" onClick={() => setCreating(false)} data-testid="methodology-new-cancel">
              {t('common.cancel')}
            </Button>
            <Button
              disabled={code.trim().length === 0 || name.trim().length === 0}
              loading={createLoading}
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the dialog is always mounted, "Cancel" does not reset the form — the button of a closed `Modal`
                // (~200 ms in the DOM) created the methodology even after the refusal.
                if (!creating || create.isPending) return;
                create.mutate();
              }}
            >
              {t('methodologies.create')}
            </Button>
          </Group>
        </Stack>
      </ResizableModal>

      <RenameMethodologyDialog target={renaming} onClose={() => setRenaming(null)} />
      {methodologyPackage.dialog}

      <ResizableModal
        sizeKey="methodology.simulate"
        opened={simulating !== null}
        onClose={() => {
          setSimulating(null);
          setSimulationResult(null);
        }}
        title={t('methodologies.simulate')}
        size="lg"
      >
        {/* ⛔ UI-06: `NumberInput` → `PeriodPicker` (`DIRECTIVE-15-FRONTEND.md:129`).
            `simulationPeriod` — local dialog state, never `null`
            (starts from `currentPeriodKey()`); `value ?? simulationPeriod`
            preserves the old behavior of a cleared field — keeps the previous choice.

            ⚠ `description` here used to carry `methodologies.simulatePeriodHint`
            ("nothing is saved"), while `PeriodPicker` already gives its own `description`
            under the period label in the interface language — the texts cannot
            stand in one place at the same time. The hint is not lost, but moved
            to a separate line under the control.

            ⚠ `data-autofocus` is NOT carried over: `PeriodPicker` does not proxy arbitrary
            HTML attributes to the inner `NumberInput` (only `id`), and extending
            its API for a single place is out of scope of this task. Judgment:
            the loss is small (the first focus in the dialog is simply not set
            automatically), documented here and in the PR report. */}
        <PeriodPicker
          value={simulationPeriod}
          onChange={(value) => setSimulationPeriod(value ?? simulationPeriod)}
        />
        <Text size="xs" c="dimmed" mt="xs">
          {t('methodologies.simulatePeriodHint')}
        </Text>

        <Button
          mt="md"
          loading={simulateLoading}
          onClick={() => {
            // ⛔ L9-37: the spinner (`usePendingLoading`) appears only after 100 ms —
            // before that the button is active, and a double click/Enter sent two runs.
            if (simulate.isPending) return;
            if (simulating !== null) simulate.mutate(simulating);
          }}
        >
          {t('methodologies.run')}
        </Button>

        {simulationResult !== null && (
          <Stack gap="xs" mt="md">
            <Text fw={600}>{t('methodologies.outputs')}</Text>
            <Table striped withTableBorder>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('methodologies.output')}</Table.Th>
                  <Table.Th>{t('methodologies.value')}</Table.Th>
                  <Table.Th>{t('methodologies.diff')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {Object.entries(simulationResult.outputs).map(([key, value]) => (
                  <Table.Tr key={key}>
                    <Table.Td>{key}</Table.Td>
                    <Table.Td>{value}</Table.Td>
                    {/* ⛔ The discrepancy with the published version is the main
                        column of this table. It answers
                        the question "will the numbers change", for which a dry run
                        is done; the values alone say nothing without it. */}
                    <Table.Td>{simulationResult.diffWithPublished[key] ?? '—'}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>

            {simulationResult.trace.length > 0 && (
              <>
                <Text fw={600}>{t('methodologies.trace')}</Text>
                {/* ⚠ The trace is shown as is and is not formatted: it is
                    a sequence of calculation steps, and any "prettiness" here
                    gets in the way of checking it against the formula. */}
                <ScrollArea h={200}>
                  <Code block>{simulationResult.trace.join('\n')}</Code>
                </ScrollArea>
              </>
            )}
          </Stack>
        )}
      </ResizableModal>
    </>
  );
}
