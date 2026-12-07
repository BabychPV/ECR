import { lazy, Suspense, useCallback, useDeferredValue, useLayoutEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Alert, Badge, Box, Button, Card, Group, List, Stack, Text, TextInput, Title } from '@mantine/core';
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
import { saveBlob } from '@/features/piData/saveBlob';
import {
  fetchDatasetExport,
  sourceColumnsQuery,
  useReportDatasetEditor,
  type DatasetDiagnostic,
  type ReportDatasetEditor,
} from '@/features/reportDatasets/api';
import { ReportDatasetsPath } from '@/features/reportDatasets/datasetPaths';
import { diagnosticPlace, diagnosticText } from '@/features/reportDatasets/diagnosticText';
import {
  addColumn,
  mapOf,
  moveColumn,
  moveColumns,
  removeColumns,
  setMap,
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
import { SourcesPanel } from '@/features/reportDatasets/SourcesPanel';
import { useMatrixSpec } from '@/features/reportDatasets/useMatrixSpec';
import { useDatasetEditor, type DatasetCheckState } from '@/features/reportDatasets/useDatasetEditor';

// ⚠ Бюджет маршруту (D-132, 250 КБ gzip): усе, що не потрібне для першого екрана редактора — картки під матрицею й
// діалоги, — окремими чанками. Статичний імпорт цих пʼяти давав 260,7 КБ.
// Редактор клітинки зʼявляється лише після кліку по клітинці — теж окремим чанком.
const MappingCellEditor = lazy(async () => ({
  default: (await import('@/features/reportDatasets/MappingCellEditor')).MappingCellEditor,
}));
const CoverageCard = lazy(async () => ({ default: (await import('@/features/reportDatasets/CoverageCard')).CoverageCard }));
const DatasetContractDialog = lazy(async () => ({
  default: (await import('@/features/reportDatasets/DatasetContractDialog')).DatasetContractDialog,
}));
const DatasetPreviewPanel = lazy(async () => ({
  default: (await import('@/features/reportDatasets/DatasetPreviewPanel')).DatasetPreviewPanel,
}));
const PublishDatasetDialog = lazy(async () => ({
  default: (await import('@/features/reportDatasets/PublishDatasetDialog')).PublishDatasetDialog,
}));
const RevisionsCard = lazy(async () => ({ default: (await import('@/features/reportDatasets/RevisionsCard')).RevisionsCard }));

function levelColor(level: DatasetDiagnostic['level']): string {
  return level === 'Error' ? 'statusError' : level === 'Warning' ? 'statusWarning' : 'statusInfo';
}

function levelLabel(level: DatasetDiagnostic['level']): string {
  switch (level) {
    case 'Error':
      return t('reportDatasets.check.level.error');
    case 'Warning':
      return t('reportDatasets.check.level.warning');
    case 'Info':
      return t('reportDatasets.check.level.info');
  }
}

/** Результат перевірки: зауваження з місцем; клік по зауваженню з джерелом і колонкою виділяє клітинку матриці. */
function CheckResult({ checked, onGoTo }: { readonly checked: DatasetCheckState; readonly onGoTo: (cell: CellRef) => void }): JSX.Element {
  return (
    <Card withBorder data-dataset-check="">
      <Stack gap="xs">
        <Group gap="xs">
          <Title order={2} size="h4">
            {t('reportDatasets.check.title')}
          </Title>
          <Badge variant="light" color={checked.canPublish ? 'statusSuccess' : 'statusError'}>
            {checked.canPublish ? t('reportDatasets.check.canPublish') : t('reportDatasets.check.cannotPublish')}
          </Badge>
        </Group>
        {checked.stale && <Alert color="statusWarning">{t('reportDatasets.check.stale')}</Alert>}
        {checked.diagnostics.length === 0 ? (
          <Text size="sm">{t('reportDatasets.check.clean')}</Text>
        ) : (
          <List spacing={4} size="sm" listStyleType="none">
            {checked.diagnostics.map((diagnostic, index) => {
              const place = diagnosticPlace(diagnostic);
              const cell =
                typeof diagnostic.sourceOrdinal === 'number' && typeof diagnostic.columnCode === 'string' && diagnostic.columnCode.length > 0
                  ? { column: diagnostic.columnCode, source: diagnostic.sourceOrdinal }
                  : null;
              return (
                <List.Item key={index}>
                  <Group gap="xs" wrap="nowrap" align="flex-start">
                    <Badge variant="light" size="sm" color={levelColor(diagnostic.level)} style={{ flexShrink: 0 }}>
                      {levelLabel(diagnostic.level)}
                    </Badge>
                    <Text size="sm">
                      {place.length > 0 && <strong>{`${place}: `}</strong>}
                      {diagnosticText(diagnostic)}
                    </Text>
                    {cell !== null && (
                      <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={() => onGoTo(cell)}>
                        {t('reportDatasets.check.goTo')}
                      </Button>
                    )}
                  </Group>
                </List.Item>
              );
            })}
          </List>
        )}
      </Stack>
    </Card>
  );
}

function EditorBody({ initial, onReload }: { readonly initial: ReportDatasetEditor; readonly onReload: () => void }): JSX.Element {
  const session = useSession();
  const mayEdit = can(session.data, 'ReportDataset.Edit') && session.data?.isSimulation !== true;
  const mayPublish = can(session.data, 'ReportDataset.Publish') && session.data?.isSimulation !== true;
  // ⛔ Окреме право: перегляд читає рядки повз права на документи. Без нього картки перегляду на сторінці немає взагалі.
  const mayPreview = can(session.data, 'ReportDataset.PreviewData') && session.data?.isSimulation !== true;
  const readOnly = !mayEdit;
  const editor = useDatasetEditor(initial);
  const queryClient = useQueryClient();
  const [publishing, setPublishing] = useState(false);
  const [contractOpen, setContractOpen] = useState(false);
  const publishedSpec = initial.publishedSpec ?? null;
  const publishedRevision = initial.publishedRevision ?? null;
  const { spec, change } = editor;
  const [selected, setSelected] = useState<CellRef | null>(null);
  // Усі виділені клітинки матриці разом з головною (`selected`): редактор клітинки пише в кожну з них.
  const [selection, setSelection] = useState<readonly CellRef[]>([]);
  const [pickedSource, setPickedSource] = useState<number | null>(null);
  const select = (cell: CellRef | null): void => {
    setSelected(cell);
    setSelection(cell === null ? [] : [cell]);
  };

  // ⚠ Швидкість вводу. Матриця — найважча частина сторінки (рядок на колонку набору, у Land їх близько двохсот), а опис
  // змінюється на кожне натискання клавіші в будь-якому полі. Тому матриця малюється з відкладеного опису (поле
  // оновлюється одразу, матриця — слідом і поступається наступному натисканню), а її дії незмінні між малюваннями —
  // інакше `memo` матриці нічого б не дав.
  // ⚠ Але разова дія (Delete, вставка, зняття приєднання, колонка) не набір тексту: її результат матриця показує одразу, з
  // поточного опису (urgent), а не через ~0,5 с відкладеного малювання. Щойно відкладене значення наздогнало опис —
  // прапорець знімається, і набір тексту знову не гальмує матрицю.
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
  // Редактор клітинки пише в усі виділені клітинки; дія незмінна, доки не змінилося виділення.
  // Виділення читається за посиланням: дія не змінюється разом із виділенням, і редактор клітинки не малюється через неї.
  const picked = useRef({ selected, selection });
  useLayoutEffect(() => {
    picked.current = { selected, selection };
  });

  // Видалення колонок (одної чи вибраних прапорцями) — одна зміна чернетки без запитів до сервера; збереження — кнопкою
  // «Зберегти», одним запитом. Попередній опис лишається для «Скасувати», доки чернетку не змінили чимось іншим.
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
  // Редактор клітинки йде слідом за виділенням: підсвічування в матриці (стрілки, клік) не чекає на список колонок джерела.
  const editorCell = useDeferredValue(selected);
  const moveMatrixColumn = useCallback((code: string, toIndex: number) => changeNow((current) => moveColumn(current, code, toIndex)), [changeNow]);

  const schemas = useQueries({
    queries: spec.sources.map((source) =>
      sourceColumnsQuery({
        templateCode: source.templateCode,
        sheetCode: source.sheetCode,
        tableCode: source.tableCode,
        shape: source.shape,
      }),
    ),
  });

  const selectedColumn = editorCell === null ? undefined : spec.columns.find((column) => column.code === editorCell.column);
  // Джерело редактор бере з відкладеного опису: з нього йому потрібні лише приєднання й шаблон, а набір тексту в
  // приєднаннях чи підписі джерела не має малювати список колонок на кожне натискання. Сама відповідність клітинки
  // (`map` нижче) — зі свіжого опису: поле редактора показує набране одразу.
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
              {t('reportDatasets.editor.check')}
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
          <SourcesPanel
            datasetId={initial.datasetId}
            spec={spec}
            schemas={schemas.map((schema) => schema.data)}
            canCheckJoins={editor.hasDraft && !editor.dirty}
            readOnly={readOnly}
            pickedSource={pickedSource}
            onPickSource={(ordinal) => setPickedSource((current) => (current === ordinal ? null : ordinal))}
            onChange={(next) => {
              // Номери джерел могли зсунутись — виділення клітинки більше не про те саме джерело.
              if (next.sources.length !== spec.sources.length) {
                select(null);
                setPickedSource(null);
              }

              changeNow(() => next);
            }}
          />
        </Stack>
      </Card>

      {/* `overflow: visible`: типове `hidden` картки вимикало б «липкість» редактора клітинки. */}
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
          {/* Матриця й редактор клітинки поруч на широкому екрані, один під одним на вузькому. Не `Grid`: його стилі відсічені (mantineCssPrune). */}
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
            {/* Редактор клітинки не росте (матриці потрібна ширина) і тримається у вікні: матриця буває на сотні рядків. */}
            <Box miw={0} pos="sticky" top={72} style={{ flex: '0 1 340px' }}>
              <Card withBorder data-dataset-cell="">
                {editorCell !== null && selectedColumn !== undefined && selectedSource !== undefined ? (
                  <Stack gap="sm">
                    <Title order={3} size="h5">
                      {t('reportDatasets.editor.cellTitle', { column: selectedColumn.code, source: sourceTitle(spec, editorCell.source) })}
                    </Title>
                    <Suspense fallback={null}>
                      <MappingCellEditor
                        column={selectedColumn}
                        source={selectedSource}
                        map={mapOf(spec, editorCell)}
                        sourceColumns={selectedSchema?.exists === true ? selectedSchema.columns : undefined}
                        readOnly={readOnly}
                        onChange={changeSelectedMap}
                      />
                    </Suspense>
                    {selectedSchema?.exists === false && (
                      <Alert color="statusWarning">{t('reportDatasets.create.viewMissing', { view: `rpt.${selectedSchema.viewName}` })}</Alert>
                    )}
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

      {editor.checked !== null && <CheckResult checked={editor.checked} onGoTo={select} />}

      <Suspense fallback={null}>
        {mayPreview && <DatasetPreviewPanel datasetId={initial.datasetId} spec={spec} dirty={editor.dirty} />}
      </Suspense>

      <Suspense fallback={null}>
        {initial.publishedSpec !== null && initial.publishedSpec !== undefined && (
          <CoverageCard datasetId={initial.datasetId} spec={initial.publishedSpec} />
        )}
      </Suspense>

      <Suspense fallback={null}>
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

function EditorById({ datasetId }: { readonly datasetId: number }): JSX.Element {
  const query = useReportDatasetEditor(datasetId);
  // Перечитування після конфлікту: новий ключ скидає локальний стан редактора на щойно прочитаний опис.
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
 * Редактор звітного набору (`/admin/report-datasets/:id`, RDS, PLAN.md 7.3): властивості, джерела з межами, матриця
 * відповідностей «колонка набору × джерело» з бічною панеллю клітинки, збереження чернетки, перевірка правилами
 * публікації, файл опису. Без `ReportDataset.Edit` — лише перегляд.
 *
 * Публікація збереженої чернетки — діалогом із різницею контракту й причиною (`ReportDataset.Publish`); унизу — історія
 * редакцій.
 *
 * Перегляд даних — лише з правом `ReportDataset.PreviewData`; покриття діючої редакції — для опублікованого набору.
 *
 * Приєднання джерела (дозвіл, таблиця дозволу, реєстр) — діалогом із панелі джерел.
 *
 * ⚠ Редагування відбору рядків і версій шаблону джерела тут ще немає — наступними зрізами.
 */
export function ReportDatasetEditorPage(): JSX.Element {
  const { id } = useParams();
  const datasetId = Number(id);

  return Number.isInteger(datasetId) && datasetId > 0 ? <EditorById datasetId={datasetId} /> : <NotFoundPage />;
}
