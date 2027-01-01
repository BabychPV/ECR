import { Suspense, useCallback, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Stack, Text, TextInput, VisuallyHidden } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link, useParams } from 'react-router-dom';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { isExternalRegistry, isGasCompositionRegistryCode } from '@/features/registries/externalRegistry';
import { unitTextsOf } from '@/features/units/unitTexts';
import { useSaveWithReaders } from '@/features/registries/readers/useSaveWithReaders';
import { useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { RegistryExportButton } from '@/features/registries/export/RegistryExportButton';
import { saveBatch, type RegistryBatchResult, type RegistryRow } from '@/features/registries/rows/api';
import { formatDateOnly, formatTime, parseDateOnly, todayDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { joinedError } from '@/shared/ui/failedRead';
import { changedRowKeys, readStoredNow, type StoredNow } from '@/features/registries/rows/changedMeanwhile';
import { ChangedMeanwhileNotice } from '@/features/registries/rows/ChangedMeanwhileNotice';
import { Banner } from '@/shared/ui/Banner';
import { listPartText, type ListPart } from '@/shared/ui/listPart';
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
  cellDisplay,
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
  rebase,
  setCell,
  toBatch,
  validateCell,
  type CellProblem,
  type RegistryField,
  type RowDraft,
} from './rowModel';
import { ReadersQuestionAlert } from '@/features/registries/readers/ReadersQuestionAlert';
import { DrawerNotLoaded } from '@/shared/ui/drawerNotLoaded';
import { lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

const DateInput = lazyPart(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

/**
 * The record drawer — as a separate chunk (`D-132`): it opens on click/Enter on a row, and pulled into the route
 * Mantine `Drawer`/`Tabs`, the entry editor and foreign keys. Loaded in advance as soon as rows arrive
 * (see `useEffect` below), so the first opening does not wait for the network. Style — `loadX`/`lazy(async () => ...)`,
 * like `BusinessKeyChangeAction.tsx`.
 */
const loadEntryDrawer = () => import('./EntryDrawer');

/** Pasted cells whose match is not known, because the search read only a part; the first of them is named as the example. */
interface CutPaste {
  readonly count: number;
  readonly text: string;
  readonly part: ListPart;
}
const EntryDrawer = lazyPart(async () => ({ default: (await loadEntryDrawer()).EntryDrawer }), DrawerNotLoaded);

/** Pause before the live `dryRun` check (§8.4). */
export const LiveCheckDelayMs = 600;

/**
 * Registry data — the table editor (`FR-8.12`, FEATURE-REGISTRY-TABLES §8.4):
 * `/admin/registries/:code/entries`.
 *
 * ⚠ Edits live in drafts until `Ctrl+S`; one save is one batch
 * (`POST …/entries/batch`), and the batch writes everything or nothing. While edits are unsaved, after
 * a pause the same batch with `dryRun=true` checks them each time: errors and key duplicates are visible before
 * saving, in the cell they belong to.
 */
export function RegistryDataPage(): JSX.Element {
  const { code = '' } = useParams();
  const queryClient = useQueryClient();
  const session = useSession();
  const list = useRegistryList();
  const registry = list.data?.find((r) => r.code === code);
  // P3 F13 #841: gas composition registries do not exist before import or the first stream — first the list, and only if the registry is in it,
  // the description. Otherwise every opening gave a `404` in the browser console on a request whose answer is known in advance.
  // ✎ no-hardcode-templates PR9: which codes are gas composition is told by the server (registry roles); before the response we do not ask for the description.
  const systemCodes = useSystemRegistryCodes();
  const gasCode = isGasCompositionRegistryCode(code, systemCodes.data);
  // ✎ #1242 review: the codes are unknown (still loading or the server refused) — we do not ask for the description: a gas composition registry that does not exist yet
  // would give 404; a refusal of the codes is shown as an error with a retry.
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
  const [cutPaste, setCutPaste] = useState<CutPaste | null>(null);
  const seq = useRef(0);
  // ⚠ `?panel=` — via `useUrlState`, not `useDetailPanel` from `DetailDrawer`: that one pulled Mantine `Drawer` into
  // the route although the drawer is lazy (the same technique as "Edit access" on `DocumentPage`). The key is the same — `panel`.
  const [panel, setPanel] = useUrlState('panel');

  const allFields = useMemo<readonly RegistryField[]>(() => definition.data?.fields ?? [], [definition.data]);
  // A retired field is not a column: nothing new is written into it. Its stored values are shown in the entry drawer.
  const fields = useMemo(() => allFields.filter((field) => field.isRetired !== true), [allFields]);
  const keys = useMemo(() => definition.data?.keys ?? [], [definition.data]);
  const loaded = useMemo<readonly RegistryRow[]>(() => rows.data?.pages.flatMap((p) => p.items) ?? [], [rows.data]);
  const byKey = useMemo(() => new Map(loaded.map((row) => [existingRowKey(row.id), row])), [loaded]);
  const totalCount = rows.data?.pages[0]?.totalCount ?? loaded.length;
  const units = useUnits(fields.some((f) => f.dataType === 'Unit'));

  // ⛔ Under a "through the user's eyes" simulation the server rejects EVERY non-GET (`ECR-SIM-0403`), while `can()`
  // sees the target's rights: without this condition the grid would be editable, and every save and the live `dryRun`
  // check (also a POST) would fail with 403 (L9-18; the same as `SheetActions` in the document grid).
  const simulation = session.data?.isSimulation === true;
  // D-610 (human 24.11): gas composition registries (`STREAM`, `STREAM_CASE`, `GAS_COMPOSITION`) are written only by the "Gas composition" page
  // (version timeline, closed periods, Σ) — here they are read-only, with a link there. Before the import from FLERT or the first stream the
  // registry does not exist — this is an expected state, not an error: neutral text instead of a red "not found" and no "New entry".
  const definitionMissing = definition.error instanceof EcrApiError && definition.error.problem.status === 404;
  const gasMissing = gasCode && ((list.isSuccess && registry === undefined) || definitionMissing);
  const canOpenGas = can(session.data, 'GasComposition.View');
  // The list leaves an archived registry out, so the description tells it: its entries are read, the server refuses every change.
  const archived = definition.data?.isArchived === true;
  const shown = registry ?? (archived && definition.data !== undefined ? { ...definition.data, isHierarchical: false } : undefined);
  const readOnly =
    simulation || !can(session.data, 'Registry.EditData') || isExternalRegistry(registry) || gasCode || archived;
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
   * Block paste: new rows past the end, `Lookup` — by the target code or name.
   *
   * ⚠ All `Lookup`s of the paste are resolved BEFORE the edits, identical ones — once (`resolveLookups`): a column
   * of 300 rows with 10 distinct components is 10 requests, not 300 sequential ones, and the edits land
   * together. A request refusal is an unmatched cell in the counter, not a silently dropped tail.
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
    const cuts: Omit<CutPaste, 'count'>[] = [];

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
        else if ('part' in hit) cuts.push({ text: cell.text.trim(), part: hit.part });
        else onEdit(rowKey, field.code, hit.id, hit.display);
      } else if (field.dataType === 'Unit') {
        // The same reading as in a document: `Mg` is not taken for `mg`, nor one of two units that differ in case alone.
        const found = units.data === undefined ? [] : unitTextsOf(units.data).find(cell.text.trim());
        const unit = found.length === 1 ? units.data?.find((u) => u.id === found[0]) : undefined;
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
    const example = cuts[0];
    setCutPaste(example === undefined ? null : { ...example, count: cuts.length });
  };

  // Live check: a batch with dryRun after a pause. A late response does not overwrite a fresher one.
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
          // The check is a hint; the refusal will be shown by the save.
        });
    }, LiveCheckDelayMs);
    return () => clearTimeout(timer);
  }, [dirty, code, readOnly]);

  const save = useMutation({
    mutationFn: () => saveBatch(code, toBatch(dirty), false),
    // ⚠ L9-03: `async` with `await` of invalidations (like `CompositionPanel` in rc816): the mutation stays `isPending` until
    // the fresh row `version`s arrive — otherwise Ctrl+S / "Save" right after a save sends a batch with
    // stale `version`s and gives `entryChanged` on the just-saved row.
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
      setStoredNow(null);
      setSavedAt(new Date());
      // The impact page (RT-25) — a key outside the `registries` domain (`RegistryImpactPage` `impactKey`):
      // without this after an edit it showed the previous list of affected documents (L9-21).
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() }),
        queryClient.invalidateQueries({ queryKey: ['registry-impact', code] }),
      ]);
    },
    onError: showApiError,
  });

  // F445: somebody else has changed entries edited here. What is stored now is read, the edits stay over it.
  const changedIds = changedRowKeys(problems).flatMap((key) => drafts.get(key)?.id ?? []);
  const [storedNow, setStoredNow] = useState<readonly StoredNow[] | null>(null);
  const load = useMutation({
    mutationFn: async () => {
      // The rows at the opening: by the answer the grid has the new ones already.
      const opened = byKey;
      const [read] = await Promise.all([readStoredNow(code, asOf, changedIds), rows.refetch()]);
      return { ...read, opened };
    },
    onSuccess: ({ asked, rows: now, opened }) => {
      const found: StoredNow[] = [];
      const next = new Map(drafts);
      for (const id of asked) {
        const key = existingRowKey(id);
        const draft = next.get(key);
        if (draft === undefined) continue;
        const was = opened.get(key);
        const row = now.get(id);
        if (row === undefined) {
          next.delete(key);
          found.push({ entry: was?.display ?? String(id), field: null, now: '' });
          continue;
        }
        const over = rebase(draft, was, row);
        next.set(key, over.draft);
        for (const field of fields.filter((f) => over.both.includes(f.code))) {
          found.push({
            entry: row.display,
            field: localized(field.nameL10n),
            now: cellDisplay(row, undefined, field.code),
            mine: cellDisplay(row, over.draft, field.code),
          });
        }
      }
      setDrafts(next);
      setStoredNow(found);
    },
    onError: showApiError,
  });

  const canSave = !load.isPending && !readOnly && dirty.length > 0 && !locallyInvalid && duplicates.size === 0 && !save.isPending;
  // F158: before a changed value of an existing entry is saved - which formulas and scripts read it.
  const changedFields = [...new Set(dirty.filter((d) => d.id !== null && !d.deleted).flatMap((d) => Object.keys(d.values)))];
  const checked = useSaveWithReaders(code, changedFields, canSave, () => save.mutate());
  const doSave = checked.request;

  // Ctrl+S — save (§8.8). Ref: the window handler sees fresh state without re-subscribing.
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

  // Leaving with unsaved changes — `UnsavedGuard` will ask (in `AppLayout`).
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

  // The drawer chunk — in advance, as soon as there are rows: the first click on a row opens it without waiting for the network.
  const hasRows = rows.data !== undefined;
  useEffect(() => {
    if (hasRows) preloadPart(loadEntryDrawer);
  }, [hasRows]);

  const name = shown ? localized(shown.nameL10n) : code;
  const openRow = panel?.startsWith('entry-') ? loaded.find((r) => entryPanelId(r.id) === panel) : undefined;
  const status = savedAt !== null
    ? t('registries.data.saved', { time: formatTime(savedAt) })
    : dirty.length > 0
      ? t('registries.data.unsaved', { count: dirty.length })
      : '';

  return (
    <Stack gap="md">
      {/*
       * P3 F13 #841 (b): the registry does not exist yet — the name equals the code, and the header read "STREAM STREAM 0". The code — once,
       * without a counter (0 entries in a non-existent registry mean nothing) and without the constructor of this code (its
       * page is the same 404).
       */}
      <PageHeader
        title={name}
        badge={
          name === code && !archived ? undefined : (
            <Group gap="xs">
              {name !== code && <Text size="sm" ff="monospace" c="dimmed">{code}</Text>}
              {archived && <Badge variant="default" data-testid="registry-archived">{t('registries.deletion.archivedBadge')}</Badge>}
            </Group>
          )
        }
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

      {readOnly && !gasCode && shown !== undefined && (
        <Banner
          tone="info"
          text={
            simulation
              ? t('deny.SimulationReadOnly')
              : archived
                ? t('registries.data.archived')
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
      {cutPaste !== null && (
        <Banner
          tone="warning"
          text={t('registries.data.cutPaste', {
            count: cutPaste.count,
            text: cutPaste.text,
            part: listPartText(cutPaste.part) ?? '',
          })}
          dismiss={{ label: t('common.close'), onDismiss: () => setCutPaste(null) }}
        />
      )}

      <ChangedMeanwhileNotice count={changedIds.length} loaded={storedNow} onLoad={() => load.mutate()} onDismiss={() => setStoredNow(null)} />

      <ReadersQuestionAlert question={checked.question} />

      {gasMissing ? (
        // The gas composition registry does not exist yet: the "managed by the Gas composition page" strip above already explains what to do.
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
              {/* RT-16: export — entries valid on the same date as the grid. */}
              <RegistryExportButton registryCode={code} asOf={asOf} />
            </FilterRow>
            <Text size="sm" c="dimmed" aria-live="polite" data-testid="registry-data-status">
              {[status, checkSummary].filter((s) => s !== '').join(' · ')}
            </Text>
          </Group>

          <AsyncBoundary
            isPending={definition.isPending || rows.isPending}
            error={joinedError(systemCodes, definition, rows)}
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
            // ⛔ Description refusal: it is exactly the description that must be retried — otherwise "retry" is dead.
            onRetry={() => {
              const failed = [systemCodes, definition, rows].filter((read) => read.error !== null);
              for (const read of failed) void read.refetch();
            }}
          >
            {() => (
              <>
                <RegistryDataGrid
                  caption={name}
                  fields={fields}
                  rows={gridRows}
                  totalCount={totalCount + newKeys.length}
                  readOnly={readOnly}
                  busy={save.isPending || checked.asking}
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

      {openRow !== undefined && shown !== undefined && (
        <Suspense fallback={null}>
          <EntryDrawer registry={shown} row={openRow} fields={allFields} asOf={asOf} readOnly={readOnly} />
        </Suspense>
      )}
    </Stack>
  );
}

/** Check summary in words for `aria-live`: "2 errors, 1 warning". */
function summaryOf(result: RegistryBatchResult): string {
  const errors = result.rows.reduce((sum, row) => sum + row.errors.length, 0);
  const warnings = (result.rules ?? []).length;
  if (errors === 0 && warnings === 0) return t('registries.data.checkOk');
  return t('registries.data.checkSummary', { errors, warnings });
}
