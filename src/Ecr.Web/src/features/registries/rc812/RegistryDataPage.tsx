import { Suspense, lazy, useCallback, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Anchor, Button, Group, Stack, Text, TextInput, VisuallyHidden } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link, useParams } from 'react-router-dom';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { isExternalRegistry, isGasCompositionRegistryCode } from '@/features/registries/externalRegistry';
import { useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { RegistryExportButton } from '@/features/registries/export/RegistryExportButton';
import { saveBatch, type RegistryBatchResult, type RegistryRow } from '@/features/registries/rows/api';
import { formatDateOnly, formatTime, parseDateOnly, todayDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Banner } from '@/shared/ui/Banner';
import { showApiError } from '@/shared/ui/notify';
import { PageHeader } from '@/shared/ui/PageHeader';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { useUrlState } from '@/shared/ui/useUrlState';
import {
  resolveLookups,
  useRegistryDefinition,
  useRegistryList,
  useRegistryRows,
  useUnits,
} from './data';
import { entryPanelId } from './entryPanel';
import { RegistryDataGrid, type GridRow } from './RegistryDataGrid';
import { FilterRow } from '@/shared/ui/FilterBar';
import {
  cellValue,
  draftOf,
  duplicateKeys,
  existingRowKey,
  isDirty,
  newDraft,
  normalizeCellInput,
  parseBlock,
  pastedBool,
  planBlockPaste,
  problemsByRow,
  setCell,
  toBatch,
  validateCell,
  type CellProblem,
  type RegistryField,
  type RowDraft,
} from './rowModel';

const DateInput = lazy(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

/**
 * Шторка запису — окремим чанком (`D-132`): вона відкривається кліком/Enter по рядку, а тягнула в маршрут
 * Mantine `Drawer`/`Tabs`, редактор запису і зовнішні ключі. Вантажиться заздалегідь, щойно приїхали рядки
 * (див. `useEffect` нижче), тож перше відкриття не чекає мережі. Стиль — `loadX`/`lazy(async () => ...)`,
 * як `BusinessKeyChangeAction.tsx`.
 */
const loadEntryDrawer = () => import('./EntryDrawer');
const EntryDrawer = lazy(async () => ({ default: (await loadEntryDrawer()).EntryDrawer }));

/** Пауза перед живою перевіркою `dryRun` (§8.4). */
export const LiveCheckDelayMs = 600;

/**
 * Дані довідника — табличний редактор (`ФВ-8.12`, FEATURE-REGISTRY-TABLES §8.4):
 * `/admin/registries/:code/entries`.
 *
 * ⚠ Правки живуть у чернетках до `Ctrl+S`; одне збереження — один пакет
 * (`POST …/entries/batch`), і пакет пише все або нічого. Поки правки не збережені, їх щоразу
 * після паузи перевіряє той самий пакет із `dryRun=true`: помилки й дублі ключа видно до
 * збереження, у комірці, до якої вони належать.
 */
export function RegistryDataPage(): JSX.Element {
  const { code = '' } = useParams();
  const queryClient = useQueryClient();
  const session = useSession();
  const list = useRegistryList();
  const registry = list.data?.find((r) => r.code === code);
  // P3 F13 #841: довідники складу газу до імпорту чи першого потоку не існують — спершу перелік, і лише якщо довідник у ньому є,
  // опис. Інакше кожне відкриття давало `404` у консолі браузера на запиті, відповідь якого відома наперед.
  // ✎ no-hardcode-templates PR9: які коди — склад газу, каже сервер (ролі довідників); до відповіді опис не питаємо.
  const systemCodes = useSystemRegistryCodes();
  const gasCode = isGasCompositionRegistryCode(code, systemCodes.data);
  // ✎ #1242 огляд: коди невідомі (ще йдуть або сервер відмовив) — опис не питаємо: довідник складу газу, якого ще немає,
  // дав би 404; відмова кодів показується помилкою з повтором.
  const definition = useRegistryDefinition(code, systemCodes.isSuccess && (!gasCode || (list.isSuccess && registry !== undefined)));
  const temporal = definition.data?.isTemporal ?? registry?.isTemporal ?? false;

  const [asOfParam, setAsOf] = useUrlState('asOf');
  const asOf = temporal ? (asOfParam ?? todayDateOnly()) : null;
  const [search, setSearch] = useUrlState('q');
  const [debouncedSearch] = useDebouncedValue(search ?? '', 300);
  const rows = useRegistryRows(code, asOf, debouncedSearch, definition.isSuccess);

  const [drafts, setDrafts] = useState<ReadonlyMap<string, RowDraft>>(new Map());
  const [newKeys, setNewKeys] = useState<readonly string[]>([]);
  const [problems, setProblems] = useState<ReadonlyMap<string, readonly CellProblem[]>>(new Map());
  const [checkSummary, setCheckSummary] = useState<string>('');
  const [savedAt, setSavedAt] = useState<Date | null>(null);
  const [unmatched, setUnmatched] = useState(0);
  const seq = useRef(0);
  // ⚠ `?panel=` — через `useUrlState`, а не `useDetailPanel` з `DetailDrawer`: той тягнув Mantine `Drawer` у
  // маршрут, хоча шторка лінива (той самий прийом, що «Edit access» на `DocumentPage`). Ключ той самий — `panel`.
  const [panel, setPanel] = useUrlState('panel');

  const fields = useMemo<readonly RegistryField[]>(() => definition.data?.fields ?? [], [definition.data]);
  const keys = useMemo(() => definition.data?.keys ?? [], [definition.data]);
  const loaded = useMemo<readonly RegistryRow[]>(() => rows.data?.pages.flatMap((p) => p.items) ?? [], [rows.data]);
  const byKey = useMemo(() => new Map(loaded.map((row) => [existingRowKey(row.id), row])), [loaded]);
  const totalCount = rows.data?.pages[0]?.totalCount ?? loaded.length;
  const units = useUnits(fields.some((f) => f.dataType === 'Unit'));

  // ⛔ Під симуляцією «очима користувача» сервер відхиляє КОЖЕН не-GET (`ECR-SIM-0403`), а `can()`
  // бачить права цілі: без цієї умови сітка правилась би, а кожне збереження й жива перевірка
  // `dryRun` (теж POST) падали б 403 (L9-18; так само, як `SheetActions` у сітці документа).
  const simulation = session.data?.isSimulation === true;
  // D-NEW (людина 24.11): довідники складу газу (`STREAM`, `STREAM_CASE`, `GAS_COMPOSITION`) пише лише сторінка «Склад газу»
  // (шкала версій, замкнені періоди, Σ) — тут вони лише для читання, з посиланням туди. До імпорту з FLERT чи першого потоку
  // довідника немає — це очікуваний стан, а не помилка: нейтральний текст замість червоного «не знайдено» і жодного «New entry».
  const definitionMissing = definition.error instanceof EcrApiError && definition.error.problem.status === 404;
  const gasMissing = gasCode && ((list.isSuccess && registry === undefined) || definitionMissing);
  const canOpenGas = can(session.data, 'GasComposition.View');
  const readOnly =
    simulation || !can(session.data, 'Registry.EditData') || isExternalRegistry(registry) || gasCode;
  const manualCode = definition.data?.codeMode !== 'Auto';

  const gridRows = useMemo<GridRow[]>(
    () => [
      ...loaded.map((row) => {
        const rowKey = existingRowKey(row.id);
        return { rowKey, row, draft: drafts.get(rowKey) };
      }),
      ...newKeys.map((rowKey) => ({ rowKey, row: undefined, draft: drafts.get(rowKey) })),
    ],
    [loaded, newKeys, drafts],
  );

  const dirty = useMemo(() => [...drafts.values()].filter(isDirty), [drafts]);
  const locallyInvalid = dirty.some(
    (draft) => !draft.deleted && fields.some((f) => validateCell(f, cellValue(byKey.get(draft.rowKey), draft, f.code)) !== null && (draft.id === null || f.code in draft.values)),
  );

  const duplicates = useMemo(
    () =>
      duplicateKeys(
        gridRows
          .filter((g) => g.draft?.deleted !== true)
          .map((g) => ({
            rowKey: g.rowKey,
            values: Object.fromEntries(fields.map((f) => [f.code, cellValue(g.row, g.draft, f.code)])),
          })),
        keys,
        fields,
      ),
    [gridRows, keys, fields],
  );

  const lookupCodeOf = useCallback(
    (field: RegistryField): string | null =>
      list.data?.find((r) => r.id === field.lookupRegistryDefId)?.code ?? null,
    [list.data],
  );

  const update = (rowKey: string, change: (draft: RowDraft) => RowDraft): void => {
    setDrafts((current) => {
      const row = byKey.get(rowKey);
      const base = current.get(rowKey) ?? (row === undefined ? undefined : draftOf(row));
      if (base === undefined) return current;
      const next = new Map(current);
      next.set(rowKey, change(base));
      return next;
    });
    setSavedAt(null);
  };

  const onEdit = (rowKey: string, field: string, value: string | null, display?: string): void => {
    const typed = fields.find((f) => f.code === field);
    const normalized = typed === undefined ? value : normalizeCellInput(typed, value);
    update(rowKey, (draft) => setCell(draft, byKey.get(rowKey), field, normalized, display));
  };

  const addRow = (): string => {
    seq.current += 1;
    const draft = newDraft(seq.current);
    setDrafts((current) => new Map(current).set(draft.rowKey, draft));
    setNewKeys((current) => [...current, draft.rowKey]);
    return draft.rowKey;
  };

  const onToggleDelete = (rowKey: string): void => {
    if (rowKey.startsWith('n:')) {
      setNewKeys((current) => current.filter((k) => k !== rowKey));
      setDrafts((current) => {
        const next = new Map(current);
        next.delete(rowKey);
        return next;
      });
      return;
    }
    update(rowKey, (draft) => ({ ...draft, deleted: !draft.deleted }));
  };

  /**
   * Вставка блоку: нові рядки за краєм, `Lookup` — за кодом або назвою цілі.
   *
   * ⚠ Усі `Lookup` вставки резолвляться ДО правок, однакові — один раз (`resolveLookups`): стовпець
   * із 300 рядків і 10 різними компонентами — 10 запитів, а не 300 послідовних, і правки лягають
   * разом. Відмова запиту — незіставлена комірка в лічильнику, а не мовчки відкинутий хвіст.
   */
  const onPaste = async (rowIndex: number, columnIndex: number, text: string): Promise<void> => {
    const cells = planBlockPaste(parseBlock(text), rowIndex, columnIndex, fields.map((f) => f.code));
    const lookups: { target: string; text: string }[] = [];
    for (const cell of cells) {
      const field = fields.find((f) => f.code === cell.field);
      const target = field?.dataType === 'Lookup' ? lookupCodeOf(field) : null;
      if (target !== null && cell.text !== '') lookups.push({ target, text: cell.text });
    }
    const resolved = await resolveLookups(lookups, asOf);
    const keysByIndex = gridRows.map((g) => g.rowKey);
    let misses = 0;

    for (const cell of cells) {
      while (keysByIndex.length <= cell.rowIndex) keysByIndex.push(addRow());
      const rowKey = keysByIndex[cell.rowIndex];
      const field = fields.find((f) => f.code === cell.field);
      if (rowKey === undefined || field === undefined) continue;
      if (cell.text === '') {
        onEdit(rowKey, field.code, null);
        continue;
      }

      if (field.dataType === 'Lookup') {
        const target = lookupCodeOf(field);
        const hit = target === null ? null : resolved(target, cell.text);
        if (hit === null) misses += 1;
        else onEdit(rowKey, field.code, hit.id, hit.display);
      } else if (field.dataType === 'Unit') {
        const unit = units.data?.find((u) => u.code.toLowerCase() === cell.text.toLowerCase());
        if (unit === undefined) misses += 1;
        else onEdit(rowKey, field.code, String(unit.id), unit.code);
      } else if (field.dataType === 'Bool') {
        const value = pastedBool(cell.text);
        if (value === null) misses += 1;
        else onEdit(rowKey, field.code, value);
      } else {
        onEdit(rowKey, field.code, cell.text);
      }
    }
    setUnmatched(misses);
  };

  // Жива перевірка: пакет із dryRun після паузи. Відповідь, що запізнилася, не перетирає свіжішу.
  const checkRun = useRef(0);
  useEffect(() => {
    const items = toBatch(dirty);
    if (items.length === 0 || readOnly) {
      setProblems(new Map());
      setCheckSummary('');
      return undefined;
    }
    const run = ++checkRun.current;
    const timer = setTimeout(() => {
      saveBatch(code, items, true)
        .then((result) => {
          if (run !== checkRun.current) return;
          setProblems(problemsByRow(result));
          setCheckSummary(summaryOf(result));
        })
        .catch(() => {
          // Перевірка — підказка; відмову покаже збереження.
        });
    }, LiveCheckDelayMs);
    return () => clearTimeout(timer);
  }, [dirty, code, readOnly]);

  const save = useMutation({
    mutationFn: () => saveBatch(code, toBatch(dirty), false),
    // ⚠ L9-03: `async` з `await` інвалідацій (як `CompositionPanel` у rc816): мутація лишається `isPending`, доки
    // не прийшли свіжі `version` рядків, — інакше Ctrl+S / «Save» одразу після збереження шле пакет зі
    // старими `version` і дає `entryChanged` на щойно збережений рядок.
    onSuccess: async (result) => {
      checkRun.current += 1;
      if (!result.applied) {
        setProblems(problemsByRow(result));
        setCheckSummary(summaryOf(result));
        return;
      }
      setDrafts(new Map());
      setNewKeys([]);
      setProblems(new Map());
      setCheckSummary('');
      setUnmatched(0);
      setSavedAt(new Date());
      // Сторінка впливу (RT-25) — ключ поза доменом `registries` (`RegistryImpactPage` `impactKey`):
      // без цього після правки вона показувала попередній перелік зачеплених документів (L9-21).
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() }),
        queryClient.invalidateQueries({ queryKey: ['registry-impact', code] }),
      ]);
    },
    onError: showApiError,
  });

  const canSave = !readOnly && dirty.length > 0 && !locallyInvalid && duplicates.size === 0 && !save.isPending;
  const doSave = (): void => {
    if (canSave) save.mutate();
  };

  // Ctrl+S — зберегти (§8.8). Ref: обробник вікна бачить свіжий стан без перевішування.
  const saveRef = useRef(doSave);
  saveRef.current = doSave;
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
        event.preventDefault();
        saveRef.current();
      }
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, []);

  // Вихід із незбереженим — спитає `UnsavedGuard` (у `AppLayout`).
  const dirtyRef = useRef(dirty.length);
  dirtyRef.current = dirty.length;
  useEffect(
    () =>
      registerUnsavedSource('registry-data', {
        hasUnsaved: () => dirtyRef.current > 0,
        unsavedCount: () => dirtyRef.current,
      }),
    [],
  );

  // Чанк шторки — заздалегідь, щойно є рядки: перший клік по рядку відкриває її без очікування мережі.
  const hasRows = rows.data !== undefined;
  useEffect(() => {
    if (hasRows) void loadEntryDrawer();
  }, [hasRows]);

  const name = registry ? localized(registry.nameL10n) : code;
  const openRow = panel?.startsWith('entry-') ? loaded.find((r) => entryPanelId(r.id) === panel) : undefined;
  const status = savedAt !== null
    ? t('registries.data.saved', { time: formatTime(savedAt) })
    : dirty.length > 0
      ? t('registries.data.unsaved', { count: dirty.length })
      : '';

  return (
    <Stack gap="md">
      {/*
       * P3 F13 #841 (b): довідника ще немає — назва дорівнює коду, і шапка читалась «STREAM STREAM 0». Код — один раз,
       * без лічильника (0 записів у неіснуючому довіднику нічого не означає) і без конструктора цього коду (його
       * сторінка — той самий 404).
       */}
      <PageHeader
        title={name}
        badge={name === code ? undefined : <Text size="sm" ff="monospace" c="dimmed">{code}</Text>}
        count={gasMissing || (gasCode && registry === undefined) ? undefined : totalCount}
        back={{ label: t('registries.data.back'), href: `/admin/registries?code=${encodeURIComponent(code)}` }}
        secondary={
          gasMissing
            ? []
            : [{ label: t('registries.constructor'), href: `/admin/registries/${encodeURIComponent(code)}/definition` }]
        }
        primary={
          readOnly
            ? undefined
            : {
                label: dirty.length > 0 ? t('registries.data.saveChanges', { count: dirty.length }) : t('common.save'),
                onClick: doSave,
                disabled: !canSave,
              }
        }
      />

      {gasCode && (
        <Banner
          tone="info"
          testId="gas-composition-managed"
          text={
            <span>
              {t('gasComposition.registryManaged')}
              {canOpenGas && (
                <>
                  {' '}
                  <Anchor component={Link} to="/admin/gas-composition" data-testid="gas-composition-link">
                    {t('gasComposition.open')}
                  </Anchor>
                </>
              )}
            </span>
          }
        />
      )}

      {readOnly && !gasCode && registry !== undefined && (
        <Banner
          tone="info"
          text={
            simulation
              ? t('deny.SimulationReadOnly')
              : isExternalRegistry(registry)
                ? t('registries.data.readOnlyExternal')
                : t('registries.data.readOnly')
          }
        />
      )}
      {unmatched > 0 && (
        <Banner
          tone="warning"
          text={t('registries.data.unmatchedPaste', { count: unmatched })}
          dismiss={{ label: t('common.close'), onDismiss: () => setUnmatched(0) }}
        />
      )}

      {gasMissing ? (
        // Довідника складу газу ще немає: смуга «керується сторінкою Склад газу» вище вже пояснює, що робити.
        null
      ) : (
        <>
          <Group gap="sm" align="end" justify="space-between">
            <FilterRow gap="sm">
              <TextInput
                size="xs"
                label={t('registries.search')}
                placeholder={t('registries.searchPlaceholder')}
                value={search ?? ''}
                onChange={(event) => setSearch(event.currentTarget.value)}
              />
              {temporal && (
                <Suspense fallback={null}>
                  <DateInput
                    size="xs"
                    label={t('registries.data.asOf')}
                    value={parseDateOnly(asOf)}
                    onChange={(day) => setAsOf(formatDateOnly(day))}
                  />
                </Suspense>
              )}
              {!readOnly && (
                <Button variant="default" disabled={save.isPending} onClick={() => addRow()}>
                  {t('registries.newEntry')}
                </Button>
              )}
              {/* RT-16: експорт — записи, чинні на ту саму дату, що й сітка. */}
              <RegistryExportButton registryCode={code} asOf={asOf} />
            </FilterRow>
            <Text size="sm" c="dimmed" aria-live="polite" data-testid="registry-data-status">
              {[status, checkSummary].filter((s) => s !== '').join(' · ')}
            </Text>
          </Group>

          <AsyncBoundary
            isPending={definition.isPending || rows.isPending}
            error={systemCodes.error ?? definition.error ?? rows.error}
            data={gridRows}
            isEmpty={(data) => data.length === 0}
            emptyTitle={debouncedSearch !== '' ? t('registries.searchNoMatches') : t('registries.data.emptyTitle')}
            emptyHint={debouncedSearch !== '' ? undefined : t('registries.data.emptyText')}
            emptyAction={
              !readOnly && debouncedSearch === '' ? (
                <Button onClick={() => addRow()}>
                  {t('registries.newEntry')}
                </Button>
              ) : undefined
            }
            skeleton="table"
            // ⛔ Відмова опису: повторювати треба САМЕ опис — інакше «повторити» мертва.
            onRetry={() =>
              void (systemCodes.error !== null ? systemCodes.refetch() : definition.error !== null ? definition.refetch() : rows.refetch())
            }
          >
            {() => (
              <>
                <RegistryDataGrid
                  caption={name}
                  fields={fields}
                  rows={gridRows}
                  totalCount={totalCount + newKeys.length}
                  readOnly={readOnly}
                  busy={save.isPending}
                  manualCode={manualCode}
                  problems={problems}
                  duplicates={duplicates}
                  lookupCodeOf={lookupCodeOf}
                  asOf={asOf}
                  onEdit={onEdit}
                  onEditCode={(rowKey, value) => update(rowKey, (draft) => ({ ...draft, code: value }))}
                  onToggleDelete={onToggleDelete}
                  onOpen={(rowKey) => {
                    const row = byKey.get(rowKey);
                    if (row !== undefined) setPanel(entryPanelId(row.id));
                  }}
                  onAddRow={() => void addRow()}
                  onPaste={(r, c, text) => void onPaste(r, c, text)}
                />
                {rows.hasNextPage && (
                  <Group justify="center">
                    <Button variant="default" loading={rows.isFetchingNextPage} onClick={() => void rows.fetchNextPage()}>
                      {t('registries.data.loadMore', { shown: loaded.length, total: totalCount })}
                    </Button>
                  </Group>
                )}
                <VisuallyHidden>{t('registries.data.keyboardHint')}</VisuallyHidden>
              </>
            )}
          </AsyncBoundary>
        </>
      )}

      {openRow !== undefined && registry !== undefined && (
        <Suspense fallback={null}>
          <EntryDrawer registry={registry} row={openRow} fields={fields} asOf={asOf} readOnly={readOnly} />
        </Suspense>
      )}
    </Stack>
  );
}

/** Підсумок перевірки словами для `aria-live`: «2 errors, 1 warning». */
function summaryOf(result: RegistryBatchResult): string {
  const errors = result.rows.reduce((sum, row) => sum + row.errors.length, 0);
  const warnings = (result.rules ?? []).length;
  if (errors === 0 && warnings === 0) return t('registries.data.checkOk');
  return t('registries.data.checkSummary', { errors, warnings });
}
