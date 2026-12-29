import { Suspense, useCallback, useDeferredValue, useLayoutEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Alert, Badge, Box, Button, Card, Group, Stack, Text, TextInput, Title } from '@mantine/core';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router-dom';
import { stateBadgeProps } from '@/features/reportDatasets/neutralBadge';
import { NotFoundPage } from '@/app/NotFoundPage';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { datasetTitle } from '@/features/reportDatasets/listModel';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone, showWarning } from '@/shared/ui/notify';
import { PageHeader } from '@/shared/ui/PageHeader';
import { saveBlob } from '@/shared/download/saveBlob';
import {
  fetchDatasetExport,
  sourceColumnsQuery,
  useReportDatasetEditor,
  type ReportDatasetEditor,
} from '@/features/reportDatasets/api';
import { ReportDatasetsPath } from '@/features/reportDatasets/datasetPaths';
import {
  addColumn,
  mapOf,
  moveColumn,
  moveColumns,
  removeColumns,
  setMap,
  sourceRefOf,
  unmappedCells,
  updateColumn,
  type CellRef,
  type ColumnShift,
  type DatasetColumnSpec,
  type DatasetMapSpec,
  type DatasetSpec,
} from '@/features/reportDatasets/draftModel';
import { MappingMatrix, sourceTitle } from '@/features/reportDatasets/MappingMatrix';
import { liveCells, type MapChange } from '@/features/reportDatasets/matrixSelection';
import { useMatrixSpec } from '@/features/reportDatasets/useMatrixSpec';
import { useDatasetEditor } from '@/features/reportDatasets/useDatasetEditor';
import { lazyPart } from '@/shared/ui/lazyPart';
import { PartLoading } from '@/features/reportDatasets/PartLoading';

// ⚠ Route budget (D-132, 250 KB gzip): everything not needed for the editor's first screen - the cards under the matrix and
// dialogs - as separate chunks. A static import of these five gave 260.7 KB.
// The cell editor appears only after clicking a cell - also as a separate chunk.
const MappingCellEditor = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/MappingCellEditor')).MappingCellEditor,
}));
const CheckResult = lazyPart(async () => ({ default: (await import('@/features/reportDatasets/CheckResult')).CheckResult }));
const CoverageCard = lazyPart(async () => ({ default: (await import('@/features/reportDatasets/CoverageCard')).CoverageCard }));
const DatasetContractDialog = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/DatasetContractDialog')).DatasetContractDialog,
}));
const DatasetPreviewPanel = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/DatasetPreviewPanel')).DatasetPreviewPanel,
}));
const PublishDatasetDialog = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/PublishDatasetDialog')).PublishDatasetDialog,
}));
const RevisionsCard = lazyPart(async () => ({ default: (await import('@/features/reportDatasets/RevisionsCard')).RevisionsCard }));
// The sources panel (timeline, connection dialogs) - as a separate chunk: route budget D-132.
const SourcesPanel = lazyPart(async () => ({ default: (await import('@/features/reportDatasets/SourcesPanel')).SourcesPanel }));
// PI-FLOW-B (D-600): "Show chain" - a dialog on click, as a separate chunk.
const ColumnChainModal = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/ColumnChainModal')).ColumnChainModal,
}));

function EditorBody({ initial, onReload }: { readonly initial: ReportDatasetEditor; readonly onReload: () => void }): JSX.Element {
  const session = useSession();
  const mayEdit = can(session.data, 'ReportDataset.Edit') && session.data?.isSimulation !== true;
  const mayPublish = can(session.data, 'ReportDataset.Publish') && session.data?.isSimulation !== true;
  // ⛔ A separate permission: preview reads rows bypassing document permissions. Without it the preview card is absent from the page entirely.
  const mayPreview = can(session.data, 'ReportDataset.PreviewData') && session.data?.isSimulation !== true;
  const readOnly = !mayEdit;
  const editor = useDatasetEditor(initial);
  const queryClient = useQueryClient();
  const [publishing, setPublishing] = useState(false);
  const [contractOpen, setContractOpen] = useState(false);
  const [chainColumn, setChainColumn] = useState<string | null>(null);
  const publishedSpec = initial.publishedSpec ?? null;
  const publishedRevision = initial.publishedRevision ?? null;
  const { spec, change } = editor;
  const [selected, setSelected] = useState<CellRef | null>(null);
  // All selected matrix cells together with the main one (`selected`): the cell editor writes to each of them.
  const [selection, setSelection] = useState<readonly CellRef[]>([]);
  const [pickedSource, setPickedSource] = useState<number | null>(null);
  const select = (cell: CellRef | null): void => {
    setSelected(cell);
    setSelection(cell === null ? [] : [cell]);
  };

  // ⚠ Input speed. The matrix is the heaviest part of the page (a row per dataset column, in Land about two hundred), and the description
  // changes on every keystroke in any field. So the matrix is drawn from a deferred description (the field
  // updates immediately, the matrix follows and yields to the next keystroke), and its actions are unchanged between renders -
  // otherwise the matrix's `memo` would achieve nothing.
  // ⚠ But a one-off action (Delete, paste, detaching a join, a column) is not typing: the matrix shows its result immediately, from
  // the current description (urgent), not after ~0.5 s of deferred rendering. As soon as the deferred value catches up with the description -
  // the flag is cleared, and typing again does not slow the matrix.
  const { matrixSpec, markUrgent } = useMatrixSpec(spec);
  const changeNow = useCallback(
    (update: (current: DatasetSpec) => DatasetSpec) => {
      markUrgent();
      change(update);
    },
    [change, markUrgent],
  );
  const mapsChange = useCallback(
    (changes: readonly MapChange[]) => changeNow((current) => changes.reduce((next, item) => setMap(next, [item.cell], item.map), current)),
    [changeNow],
  );
  const addMatrixColumn = useCallback((column: DatasetColumnSpec) => changeNow((current) => addColumn(current, column)), [changeNow]);
  const updateMatrixColumn = useCallback(
    (code: string, patch: Partial<DatasetColumnSpec>) => changeNow((current) => updateColumn(current, code, patch)),
    [changeNow],
  );
  // The cell editor writes to all selected cells; the action is unchanged until the selection changes.
  // The selection is read by reference: the action does not change along with the selection, and the cell editor is not re-rendered because of it.
  const picked = useRef({ selected, selection });
  useLayoutEffect(() => {
    picked.current = { selected, selection };
  });

  // Deleting columns (one or those chosen by checkboxes) - one draft change without server requests; saving - by the
  // "Save" button, in one request. The previous description is kept for "Cancel" until the draft is changed by something else.
  const specNow = useRef(spec);
  useLayoutEffect(() => {
    specNow.current = spec;
  });
  const [removal, setRemoval] = useState<{ readonly before: DatasetSpec; readonly after: DatasetSpec; readonly count: number } | null>(null);
  const removeMatrixColumns = useCallback(
    (codes: readonly string[]) => {
      const before = specNow.current;
      const after = removeColumns(before, codes);
      if (after === before) {
        return;
      }

      const gone = new Set(codes.map((code) => code.toLowerCase()));
      if (picked.current.selected !== null && gone.has(picked.current.selected.column.toLowerCase())) {
        setSelected(null);
        setSelection([]);
      }

      setRemoval({ before, after, count: before.columns.length - after.columns.length });
      changeNow(() => after);
    },
    [changeNow],
  );
  const removeMatrixColumn = useCallback((code: string) => removeMatrixColumns([code]), [removeMatrixColumns]);
  const moveMatrixColumns = useCallback(
    (codes: readonly string[], shift: ColumnShift) => changeNow((current) => moveColumns(current, codes, shift)),
    [changeNow],
  );
  const removedNotice = useMemo(
    () =>
      removal !== null && removal.after === spec
        ? {
            count: removal.count,
            onUndo: () => {
              changeNow(() => removal.before);
              setRemoval(null);
            },
          }
        : null,
    [removal, spec, changeNow],
  );
  const changeSelectedMap = useCallback(
    (map: DatasetMapSpec | null) =>
      change((current) => {
        const head = picked.current.selected;
        const targets = liveCells(current, picked.current.selection);
        return head === null ? current : setMap(current, targets.length > 0 ? targets : [head], map);
      }),
    [change],
  );
  // The cell editor follows the selection: highlighting in the matrix (arrows, click) does not wait for the source column list.
  const editorCell = useDeferredValue(selected);
  const moveMatrixColumn = useCallback((code: string, toIndex: number) => changeNow((current) => moveColumn(current, code, toIndex)), [changeNow]);

  const schemas = useQueries({
    queries: spec.sources.map((source) => sourceColumnsQuery(sourceRefOf(source))),
  });

  const selectedColumn = editorCell === null ? undefined : spec.columns.find((column) => column.code === editorCell.column);
  // The editor takes the source from the deferred description: it needs only joins and the template from it, and typing in
  // joins or the source label must not redraw the column list on every keystroke. The cell mapping itself
  // (`map` below) is from the fresh description: the editor field shows what was typed immediately.
  const selectedSource = editorCell === null ? undefined : matrixSpec.sources[editorCell.source - 1];
  const selectedSchema = editorCell === null ? undefined : schemas[editorCell.source - 1]?.data;
  const unmapped = unmappedCells(spec).length;
  const title = datasetTitle(spec.name, spec.code);

  const exportFile = async (): Promise<void> => {
    try {
      saveBlob(await fetchDatasetExport(initial.datasetId), `${spec.code}.ecr-report-dataset.json`);
    } catch (error) {
      showApiError(error);
    }
  };

  return (
    <Stack gap="md">
      <PageHeader
        title={title}
        description={t('reportDatasets.editor.subtitle', { view: `rpt.${initial.viewName}` })}
        back={{ label: t('reportDatasets.title'), href: ReportDatasetsPath }}
        badge={
          <Group gap="xs">
            <Badge {...stateBadgeProps(initial.publishedRevision === null ? null : 'statusSuccess')}>
              {initial.publishedRevision === null
                ? t('reportDatasets.editor.notPublished')
                : t('reportDatasets.editor.publishedRevision', { revision: initial.publishedRevision })}
            </Badge>
            {editor.hasDraft && (
              <Badge variant="light" color="statusWarning">
                {t('reportDatasets.editor.hasDraft')}
              </Badge>
            )}
            {editor.dirty && (
              <Badge variant="light" color="statusInfo">
                {t('reportDatasets.editor.unsaved')}
              </Badge>
            )}
          </Group>
        }
        actions={
          <Group gap="xs">
            <Button variant="default" disabled={editor.dirty} onClick={() => void exportFile()}>
              {t('reportDatasets.editor.export')}
            </Button>
            <Button
              variant="default"
              disabled={publishedSpec === null}
              title={publishedSpec === null ? t('reportDatasets.contract.openHint') : undefined}
              onClick={() => setContractOpen(true)}
            >
              {t('reportDatasets.contract.open')}
            </Button>
            <Button variant="default" loading={editor.checking} onClick={editor.check}>
              {editor.checking ? t('reportDatasets.editor.checking') : t('reportDatasets.editor.check')}
            </Button>
            {mayEdit && (
              <Button
                variant={editor.dirty ? 'filled' : 'default'}
                loading={editor.saving}
                disabled={!editor.dirty || editor.conflict}
                onClick={editor.save}
              >
                {t('reportDatasets.editor.save')}
              </Button>
            )}
            {mayPublish && editor.hasDraft && (
              <Button
                disabled={editor.dirty || editor.conflict || editor.rowVersion === null}
                title={editor.dirty ? t('reportDatasets.publish.saveFirst') : undefined}
                onClick={() => setPublishing(true)}
              >
                {t('reportDatasets.publish.open')}
              </Button>
            )}
          </Group>
        }
      />

      {/* The check result - right under the "Check" button, not at the bottom of the page: no need to hunt for it by scrolling. */}
      {editor.checked !== null && (
        <Suspense fallback={null}>
          <CheckResult checked={editor.checked} onGoTo={select} />
        </Suspense>
      )}

      {editor.conflict && (
        <Alert color="statusError" title={t('reportDatasets.editor.conflictTitle')} role="alert">
          <Stack gap="xs" align="flex-start">
            <Text size="sm">{t('reportDatasets.editor.conflictText')}</Text>
            <Button size="xs" variant="default" onClick={onReload}>
              {t('reportDatasets.editor.reload')}
            </Button>
          </Stack>
        </Alert>
      )}

      {readOnly && <Alert color="statusInfo">{t('reportDatasets.editor.readOnly')}</Alert>}

      <Card withBorder>
        <Stack gap="sm">
          <Title order={2} size="h4">
            {t('reportDatasets.editor.general')}
          </Title>
          {readOnly ? (
            <Text size="sm">{title}</Text>
          ) : (
            <LocalizedInput
              required
              label={t('reportDatasets.create.name')}
              value={spec.name}
              onChange={(name) => change((current) => ({ ...current, name }))}
            />
          )}
          <TextInput
            label={t('reportDatasets.create.consumer')}
            description={t('reportDatasets.create.consumerHint')}
            readOnly={readOnly}
            value={spec.consumer ?? ''}
            onChange={(event) => {
              const text = event.currentTarget.value;
              change((current) => ({ ...current, consumer: text.length === 0 ? null : text }));
            }}
          />
        </Stack>
      </Card>

      <Card withBorder>
        <Stack gap="sm">
          <Title order={2} size="h4">
            {t('reportDatasets.editor.sources')}
          </Title>
          <Suspense fallback={<PartLoading />}>
          <SourcesPanel
            datasetId={initial.datasetId}
            spec={spec}
            schemas={schemas.map((schema) => schema.data)}
            canCheckJoins={editor.hasDraft && !editor.dirty}
            readOnly={readOnly}
            pickedSource={pickedSource}
            onPickSource={(ordinal) => setPickedSource((current) => (current === ordinal ? null : ordinal))}
            onChange={(next) => {
              // Source numbers may have shifted - the cell selection is no longer about the same source.
              if (next.sources.length !== spec.sources.length) {
                select(null);
                setPickedSource(null);
              }

              changeNow(() => next);
            }}
          />
          </Suspense>
        </Stack>
      </Card>

      {/* `overflow: visible`: the card's default `hidden` would disable the "stickiness" of the cell editor. */}
      <Card withBorder style={{ overflow: 'visible' }}>
        <Stack gap="sm">
          <Group gap="xs">
            <Title order={2} size="h4">
              {t('reportDatasets.editor.matrix')}
            </Title>
            {unmapped > 0 && (
              <Badge variant="light" color="statusWarning">
                {t('reportDatasets.editor.unmappedCount', { count: unmapped })}
              </Badge>
            )}
          </Group>
          {/* The matrix and cell editor side by side on a wide screen, one under the other on a narrow one. Not `Grid`: its styles are pruned (mantineCssPrune). */}
          <Group align="flex-start" gap="md" wrap="wrap">
            <Box miw={0} style={{ flex: '1 1 520px' }}>
              <MappingMatrix
                spec={matrixSpec}
                selected={selected}
                readOnly={readOnly}
                onSelect={setSelected}
                highlightSource={pickedSource}
                selection={selection}
                onSelectionChange={setSelection}
                onMapsChange={mapsChange}
                onAddColumn={addMatrixColumn}
                onUpdateColumn={updateMatrixColumn}
                onRemoveColumn={removeMatrixColumn}
                onMoveColumn={moveMatrixColumn}
                onRemoveColumns={removeMatrixColumns}
                onMoveColumns={moveMatrixColumns}
                removedNotice={removedNotice}
              />
            </Box>
            {/* The cell editor does not grow (the matrix needs width) and stays in the viewport: the matrix can be hundreds of rows. */}
            <Box miw={0} pos="sticky" top={72} style={{ flex: '0 1 340px' }}>
              <Card withBorder data-dataset-cell="">
                {editorCell !== null && selectedColumn !== undefined && selectedSource !== undefined ? (
                  <Stack gap="sm">
                    <Title order={3} size="h5">
                      {t('reportDatasets.editor.cellTitle', { column: selectedColumn.code, source: sourceTitle(spec, editorCell.source) })}
                    </Title>
                    <Suspense fallback={<PartLoading />}>
                      <MappingCellEditor
                        column={selectedColumn}
                        source={selectedSource}
                        map={mapOf(spec, editorCell)}
                        sourceColumns={selectedSchema?.exists === true ? selectedSchema.columns : undefined}
                        readOnly={readOnly}
                        onChange={changeSelectedMap}
                      />
                    </Suspense>
                    {schemas[editorCell.source - 1]?.isPending === true && <PartLoading />}
                    {selectedSchema?.exists === false && (
                      <Alert color="statusWarning">{t('reportDatasets.create.viewMissing', { view: `rpt.${selectedSchema.viewName}` })}</Alert>
                    )}
                    <Button
                      size="xs"
                      variant="default"
                      title={t('piflow.chainButtonHint')}
                      data-show-chain=""
                      onClick={() => setChainColumn(selectedColumn.code)}
                    >
                      {t('piflow.chainButton')}
                    </Button>
                  </Stack>
                ) : (
                  <Text size="sm" c="dimmed">
                    {t('reportDatasets.editor.cellHint')}
                  </Text>
                )}
              </Card>
            </Box>
          </Group>
        </Stack>
      </Card>

      <Suspense fallback={mayPreview ? <CardLoading /> : null}>
        {mayPreview && <DatasetPreviewPanel datasetId={initial.datasetId} spec={spec} dirty={editor.dirty} />}
      </Suspense>
      <Suspense fallback={null}>
        {chainColumn !== null && (
          <ColumnChainModal
            datasetId={initial.datasetId}
            column={chainColumn}
            dirty={editor.dirty}
            onClose={() => setChainColumn(null)}
          />
        )}
      </Suspense>

      <Suspense fallback={<CardLoading />}>
        {initial.publishedSpec !== null && initial.publishedSpec !== undefined && (
          <CoverageCard datasetId={initial.datasetId} spec={initial.publishedSpec} />
        )}
      </Suspense>

      <Suspense fallback={<CardLoading />}>
        <RevisionsCard datasetId={initial.datasetId} />
      </Suspense>

      {contractOpen && publishedSpec !== null && publishedRevision !== null && (
        <Suspense fallback={null}>
          <DatasetContractDialog
            opened
            viewName={initial.viewName}
            revision={publishedRevision}
            spec={publishedSpec}
            onClose={() => setContractOpen(false)}
          />
        </Suspense>
      )}

      {publishing && editor.rowVersion !== null && (
        <Suspense fallback={null}>
        <PublishDatasetDialog
          opened
          datasetId={initial.datasetId}
          viewName={initial.viewName}
          draft={spec}
          published={initial.publishedSpec ?? null}
          rowVersion={editor.rowVersion}
          onClose={() => setPublishing(false)}
          onPublished={(result) => {
            if (result.viewWarning !== null && result.viewWarning.length > 0) {
              showWarning(t('reportDatasets.publish.viewWarning', { revision: result.revision, warning: result.viewWarning }));
            } else {
              showDone(t('reportDatasets.publish.done', { revision: result.revision }));
            }

            void queryClient.invalidateQueries({ queryKey: queryKeys.reportDatasets.all(), exact: true });
            void queryClient.invalidateQueries({ queryKey: queryKeys.reportDatasets.revisions(initial.datasetId) });
            onReload();
          }}
        />
        </Suspense>
      )}
    </Stack>
  );
}

/** A card of its own that is on its way. */
function CardLoading(): JSX.Element {
  return (
    <Card withBorder>
      <PartLoading />
    </Card>
  );
}

function EditorById({ datasetId }: { readonly datasetId: number }): JSX.Element {
  const query = useReportDatasetEditor(datasetId);
  // Refetch after a conflict: a new key resets the editor's local state to the just-read description.
  const [generation, setGeneration] = useState(0);

  return (
    <AsyncBoundary isPending={query.isPending} error={query.error} data={query.data} onRetry={() => void query.refetch()} skeleton="form">
      {(data) => (
        <EditorBody
          key={`${String(datasetId)}:${String(generation)}`}
          initial={data}
          onReload={() => void query.refetch().then(() => setGeneration((value) => value + 1))}
        />
      )}
    </AsyncBoundary>
  );
}

/**
 * Report dataset editor (`/admin/report-datasets/:id`, RDS, PLAN.md 7.3): properties, sources with boundaries, a matrix of
 * correspondences "dataset column × source" with a cell side panel, draft saving, checking by publication
 * rules, description file. Without `ReportDataset.Edit` - view only.
 *
 * Publishing a saved draft - via a dialog with the contract difference and a reason (`ReportDataset.Publish`); at the bottom - the history
 * of revisions.
 *
 * Data preview - only with the `ReportDataset.PreviewData` permission; coverage of the current revision - for a published dataset.
 *
 * Attaching a source (permit, permit table, registry) - via a dialog from the sources panel.
 *
 * ⚠ Editing row selection and source template versions is not here yet - in the next slices.
 */
export function ReportDatasetEditorPage(): JSX.Element {
  const { id } = useParams();
  const datasetId = Number(id);

  return Number.isInteger(datasetId) && datasetId > 0 ? <EditorById datasetId={datasetId} /> : <NotFoundPage />;
}
