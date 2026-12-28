import { versionModes } from '@/features/methodologies/versionModeLabels';
import { Suspense, useEffect, useMemo, useState, type JSX } from 'react';
import { preloadScriptEditorWhenIdle } from '@/features/methodologyScript/preloadScriptEditor';
import { Alert, Button, Group, Select, Skeleton, Stack, Table, Text, TextInput } from '@mantine/core';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate, useParams } from 'react-router-dom';
import type { CalculationLevel, MethodologyDraftVersionDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { createMethodologyVersion, methodologyVersions } from '@/features/methodologies/api';
import { mayEditContent } from '@/features/methodologies/draft';
import { useDeleteVersionAction } from '@/features/methodologies/DeleteVersionAction';
import { VersionDiffModal } from '@/features/methodologies/VersionDiffModal';
import { usePublishVersion } from '@/features/methodologies/PublishVersionFlow';
import {
  currentScriptVersion,
  modesVersion,
  NewVersionEngine,
  scriptVersions,
  todayIso,
} from '@/features/methodologies/newVersionEngine';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatusBadge, statusKey } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { showApiError, showDone } from '@/shared/ui/notify';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⛔ Methodology panels are behind `import()` (route budget `D-132`): modes, bindings, publication log and the
 * trace flag load in parallel with the versions request. All from `MethodologyContentPanels` resolve into ONE chunk.
 */
const MethodologyModesForm = lazyPart(async () => ({
  default: (await import('@/features/methodologies/MethodologyContentPanels')).MethodologyModesForm,
}));

const MethodologyBindingsPanel = lazyPart(async () => ({
  default: (await import('@/features/methodologies/MethodologyContentPanels')).MethodologyBindingsPanel,
}));

/** Publication log (F-16) — its own chunk. */
const MethodologyPublicationsPanel = lazyPart(async () => ({
  default: (await import('@/features/methodologies/MethodologyPublicationsPanel')).MethodologyPublicationsPanel,
}));

/** The "trace intermediate steps" flag (`D-565`) — its own chunk. */
const MethodologyTraceStepsPanel = lazyPart(async () => ({
  default: (await import('@/features/methodologies/TraceStepsPanel')).MethodologyTraceStepsPanel,
}));

/** Address of the version script editor. */
function scriptHref(methodologyId: number, versionId: number): string {
  return `/admin/methodologies/${String(methodologyId)}/versions/${String(versionId)}/script`;
}

/**
 * Methodology: script versions and methodology settings (`METHODOLOGY-SCRIPT-PLAN.md`).
 *
 * ✎ 24.11, human decision: "overall I am interested in a real transition, not sitting on two chairs, only our new
 * editor must remain". The screen is no longer a formula configurator: working versions are scripts only, edited in the script editor
 * (`/versions/:vid/script` — with tests, required columns, inputs and outputs there). What remains here is what belongs to the
 * METHODOLOGY, not to the script text: the version list with publishing and draft deletion, modes of the current version
 * (the script reads them — `NumericPolicy`, `CalendarContext`), output-to-column bindings, tracing and the publication log.
 *
 * ⚠ Formula engine versions remain in the database (past runs refer to them), but are absent from the interface entirely
 * (human 24.11: no read-only view at all). A methodology that so far has only formula versions (until the migration window
 * P-1124-2) shows the explanation "being migrated" — without an editor.
 */
export function MethodologyVersionsPage(): JSX.Element {
  const params = useParams();
  const navigate = useNavigate();
  const methodologyId = Number(params['id']);
  const known = Number.isFinite(methodologyId);

  const queryClient = useQueryClient();
  const session = useSession();
  const mayEdit = can(session.data, 'Calculation.EditFormula');

  // ⛔ The right is dangerous (`sec.Permission.IsDangerous`): publishing changes numbers already submitted to the regulator.
  const mayPublish = can(session.data, 'Calculation.Publish');

  const [creating, setCreating] = useState(false);
  const [newVersion, setNewVersion] = useState('');
  const [copyFrom, setCopyFrom] = useState<string | null>(null);

  // ⛔ Expressiveness ladder level (`FR-9.2`) — a choice only for an EMPTY draft: a clone takes it from the source.
  const [level, setLevel] = useState<CalculationLevel>('Configuration');

  // ⛔ Publishing — a flow shared with the script page (`PublishVersionFlow`): reason and date are required.
  const publishFlow = usePublishVersion(methodologyId);

  const versions = useQuery({
    queryKey: queryKeys.methodologies.versionsOf(methodologyId),
    queryFn: () => methodologyVersions(methodologyId),
    enabled: known,
  });

  const all = useMemo(() => versions.data ?? [], [versions.data]);
  const scripts = useMemo(() => scriptVersions(all), [all]);
  const current = useMemo(() => currentScriptVersion(all, todayIso()), [all]);
  // ⚠ Modes are edited by the draft: if there is a script draft — its form (editable), otherwise — the current one's (read-only).
  const modesTarget = useMemo(() => modesVersion(all, current), [all, current]);

  // ✎ P-1124-1 (measurement 25.11): from here the person goes to the script editor — Monaco warms up in the browser's idle time.
  useEffect(() => preloadScriptEditorWhenIdle(), []);

  const versionDeletion = useDeleteVersionAction({ methodologyId, allowed: mayEdit });
  const [compareTarget, setCompareTarget] = useState<MethodologyDraftVersionDto | null>(null);

  const create = useMutation({
    mutationFn: () =>
      createMethodologyVersion(methodologyId, {
        versionNumber: newVersion,
        copyFromVersionId: copyFrom === null ? null : Number(copyFrom),

        // ⛔ The engine — always explicit and script only: an omitted one the server once read as `Formulas`.
        engine: NewVersionEngine,
        level,
      }),
    onSuccess: async (draft) => {
      await queryClient.invalidateQueries({
        queryKey: queryKeys.methodologies.versionsOf(methodologyId),
      });
      setCreating(false);
      setNewVersion('');
      setCopyFrom(null);
      showDone(t('methodologies.versionCreated'));

      // A script version is edited only by the script editor: we lead there at once.
      void navigate(scriptHref(methodologyId, draft.id));
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: spinner on the button — only after 100 ms of the action, not from the first frame.
  const createLoading = usePendingLoading(create.isPending);

  return (
    <Stack gap="md">
      <PageHeader
        title={t('methodologies.versionsTitle')}
        actions={
          mayEdit && (
            <Button variant="default" onClick={() => setCreating(true)}>
              {t('methodologies.newVersion')}
            </Button>
          )
        }
      />

      {versionDeletion.refusal}

      <ErrorAlert error={versions.error} onRetry={() => void versions.refetch()} />

      {/* ⛔ The current script version is the main thing on the screen: it is what calculates today, and the person goes from it to the editor.
          A formula V1 is never current, even when it is first in the server list. */}
      {known && versions.data !== undefined && current !== undefined && (
        <Alert
          color="statusInfo"
          title={t('methodologies.currentScript.title')}
          data-testid="current-script-version"
        >
          <Stack gap="xs">
            <Group justify="space-between" wrap="wrap" gap="xs">
              <Group gap="xs">
                <Text fw={600}>{current.versionNumber}</Text>
                <StatusBadge kind="version" state={current.status} />
                <Text size="sm" c="dimmed">
                  {t('methodologies.effectiveFrom')}: <Timestamp value={current.effectiveFrom} dateOnly />
                </Text>
              </Group>
              <Button component={Link} to={scriptHref(methodologyId, current.id)} size="xs">
                {t('methodologyScript.versions.openEditor')}
              </Button>
            </Group>
            {/* ⛔ UI pass 24.11: a draft calculates nothing yet — "calculations use this version" would be untrue. */}
            <Text size="sm" data-testid="current-script-hint">
              {t(current.status === 'Published' ? 'methodologies.currentScript.hint' : 'methodologies.currentScript.draftHint')}
            </Text>
          </Stack>
        </Alert>
      )}

      {/* ⛔ Formula versions only (until the migration window P-1124-2): there is no editor for them — an explanation, not emptiness. */}
      {known && versions.data !== undefined && current === undefined && all.length > 0 && (
        <Alert color="statusWarning" title={t('methodologies.converting.title')} data-testid="methodology-converting">
          {t('methodologies.converting.hint')}
        </Alert>
      )}

      {known && versions.data !== undefined && all.length === 0 && (
        <Alert color="gray" title={t('methodologies.noVersions')} data-testid="no-versions">
          {t('methodologies.noVersionsHint')}
        </Alert>
      )}

      {versions.isPending && known && <Skeleton height={120} data-testid="versions-loading" />}

      {scripts.length > 0 && (
        // ⚠ Narrow screen (500 px): the table scrolls by itself, the page does not (e2e methodologyUi.spec.ts).
        <Table.ScrollContainer minWidth={640} type="native">
        <Table striped className="ecr-sticky-head" data-testid="script-versions">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('methodologies.version')}</Table.Th>
              <Table.Th>{t('methodologies.status')}</Table.Th>
              <Table.Th>{t('methodologies.modes')}</Table.Th>
              <Table.Th>{t('methodologies.effectiveFrom')}</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {scripts.map((version) => (
              <Table.Tr key={version.id}>
                <Table.Td>{version.versionNumber}</Table.Td>
                <Table.Td>
                  <StatusBadge kind="version" state={version.status} />
                </Table.Td>
                <Table.Td>
                  {/* ⚠ Modes next to the status: they determine the numbers (`FV-9.9`, `FV-16.11`), and a clone carries them over. */}
                  {/* ✎ DOCUX (UI review 27.11): modes in words, explanation — in the hint. */}
                  <Text size="sm" c="dimmed" title={versionModes(version).hint} data-version-modes="">
                    {versionModes(version).label}
                  </Text>
                </Table.Td>
                {/* ⚠ `dateOnly`: the effective date is compared with the period calendar, not with the clock. */}
                <Table.Td>
                  <Timestamp value={version.effectiveFrom} dateOnly />
                </Table.Td>
                <Table.Td>
                  <Group gap="xs" wrap="nowrap">
                    <Button
                      component={Link}
                      to={scriptHref(methodologyId, version.id)}
                      size="xs"
                      variant={current?.id === version.id ? 'filled' : 'subtle'}
                    >
                      {t('methodologies.openVersion')}
                    </Button>

                    {version.status !== 'Published' && mayPublish && (
                      <Button size="xs" variant="default" onClick={() => publishFlow.open(version.id)}>
                        {t('methodologies.publish')}
                      </Button>
                    )}

                    {/* ⚠ Only when there is something to compare with: with one version the dialog would open without a base. */}
                    {scripts.length > 1 && (
                      <Button size="xs" variant="subtle" onClick={() => setCompareTarget(version)}>
                        {t('methodologies.compare')}
                      </Button>
                    )}

                    {versionDeletion.triggerFor(version)}
                  </Group>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
        </Table.ScrollContainer>
      )}

      {/* ⚠ Modes of the current script version: the script reads them. Edit — the draft only (the server holds the same). */}
      {modesTarget !== undefined && (
        <Suspense fallback={null}>
          <MethodologyModesForm
            methodologyId={methodologyId}
            version={modesTarget}
            editable={mayEditContent(modesTarget, mayEdit)}
          />
        </Suspense>
      )}

      {/* ⚠ They belong to the METHODOLOGY, not the version: they survive all versions and are not copied by cloning. */}
      {known && (
        <Suspense fallback={null}>
          <MethodologyBindingsPanel
            methodologyId={methodologyId}
            editable={can(session.data, 'Calculation.EditRule')}
          />
          <MethodologyTraceStepsPanel methodologyId={methodologyId} editable={mayEdit} />
          <MethodologyPublicationsPanel methodologyId={methodologyId} />
        </Suspense>
      )}

      <ResizableModal
        sizeKey="methodology.newVersion"
        opened={creating}
        onClose={() => setCreating(false)}
        title={t('methodologies.newVersionTitle')}
      >
        <Stack gap="sm">
          {/* ⛔ A clone is the only way to change a published version (`FV-9.1`). */}
          <Alert color="statusWarning">{t('methodologies.cloneHint')}</Alert>

          <TextInput
            label={t('methodologies.versionNumber')}
            description={t('methodologies.versionNumberHint')}
            value={newVersion}
            onChange={(event) => setNewVersion(event.currentTarget.value)}
            data-autofocus
          />

          {/* ⛔ A refusal of `GET …/versions` must not read as "nothing to copy from" (`D15-00`, L10).
              ⚠ The copy source is only a script version: a clone takes the source's engine, and the formula engine is retired. */}
          {versions.error !== null ? (
            <ErrorAlert error={versions.error} onRetry={() => void versions.refetch()} />
          ) : (
            <Select
              label={t('methodologies.copyFrom')}
              description={t('methodologies.copyFromHint')}
              placeholder={t('methodologies.emptyDraft')}
              clearable
              disabled={versions.isPending}
              value={copyFrom}
              data={scripts.map((version) => ({
                value: String(version.id),
                label: `${version.versionNumber} · ${t(statusKey('version', version.status))}`,
              }))}
              onChange={setCopyFrom}
            />
          )}

          {/* ⛔ FP-3: when script versions already exist and no source is chosen — a direct warning about an empty draft. */}
          {copyFrom === null && versions.error === null && !versions.isPending && scripts.length > 0 && (
            <Alert color="statusWarning" data-testid="empty-draft-warning">
              {t('methodologies.emptyDraftWarning')}
            </Alert>
          )}

          {/* ⛔ Only for an EMPTY draft: a clone takes the level from the source. */}
          {copyFrom === null && (
            <Select
              label={t('methodologies.level')}
              description={t('methodologies.levelHint')}
              allowDeselect={false}
              value={level}
              data={[
                { value: 'Configuration', label: 'Configuration' },
                { value: 'Module', label: 'Module' },
              ]}
              onChange={(value) => setLevel(value === 'Module' ? 'Module' : 'Configuration')}
            />
          )}

          <Button
            disabled={newVersion.trim().length === 0}
            loading={createLoading}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the button of a closed `Modal` (~200 ms in the DOM) created the version even after the refusal.
              if (!creating || create.isPending) return;
              create.mutate();
            }}
          >
            {t('methodologies.createVersion')}
          </Button>
        </Stack>
      </ResizableModal>

      {publishFlow.dialogs}

      {versionDeletion.dialog}

      <VersionDiffModal
        methodologyId={methodologyId}
        versions={scripts}
        target={compareTarget}
        onClose={() => setCompareTarget(null)}
      />
    </Stack>
  );
}
