import { Suspense, useMemo, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Modal, Select, Stack, Text, TextInput, Tooltip } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { createUnit, deleteUnit, unitReferences, unitUsage } from '@/features/units/api';
import { UnitEditModal } from '@/features/units/UnitEditModal';
import { UsageKindLabel } from '@/features/usage/UsageKindLabel';
import { decimalEquals, formatDecimal, formatDecimalReadable, normalizeDecimal } from '@/shared/format';
import { can, useSession } from '@/shared/session/useSession';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import type { StatItem } from '@/shared/ui/StatStrip';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { problemText } from '@/shared/ui/problemText';
import { dimensionLabel } from '@/features/units/dimensionLabel';
import { derivedBaseSymbol, unitName, unitSymbol } from '@/features/units/unitFormat';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The drawer and the converter are LAZY chunks (UI-21): both are closed by
 * default, and the list route should not pay for them.
 */
const UnitDetailBody = lazyPart(() => import('@/features/units/UnitDetailBody'));
const UnitConvertModal = lazyPart(() => import('@/features/units/UnitConvertModal'), DialogNotLoaded);

/** Value of the unit drawer's `?panel=`. */
export function unitPanelId(unitId: number): string {
  return `unit-${String(unitId)}`;
}

/** Significant digits of the multiplier in the list; the full value is in the tooltip. */
const MultiplierSignificantDigits = 10;

/** Strip indicator that filters: units with an offset (temperature). */
const OffsetStat = 'offset';

/** Strip indicator that filters: units that no column or field holds. */
const UnusedStat = 'unused';

/** Unit label — see `unitFormat.ts` (used to live here; the name remains a page export). */
export { unitSymbol };

/**
 * Base unit of each dimension.
 *
 * ⚠ First — the server flag `isBase` (LS, `UnitRef.isBase`): it says
 * through which unit the conversion goes. A dimension without a marked base
 * (an old server, a test double) — by value: multiplier 1 and offset 0.
 *
 * ⛔ `decimalEquals`, not `Number(x) === 1`: the multiplier arrives with the column
 * scale (`"1.0000000000"`), and `Number` would not distinguish the base unit from
 * one that deviates from it at the 17th digit. Several candidates (should not
 * happen) — the first by code, so that the answer does not depend on array order.
 */
export function baseUnits(units: readonly UnitRef[]): ReadonlyMap<number, string> {
  const bases = new Map<number, string>();
  const byCode = [...units].sort((a, b) => a.code.localeCompare(b.code));

  for (const unit of byCode) {
    if (unit.isBase === true && !bases.has(unit.dimensionId)) bases.set(unit.dimensionId, unit.code);
  }

  for (const unit of byCode) {
    if (bases.has(unit.dimensionId)) continue;
    if (decimalEquals(unit.factorToBase, '1') && decimalEquals(unit.offsetToBase, '0')) {
      bases.set(unit.dimensionId, unit.code);
    }
  }

  return bases;
}

/**
 * Units reference and converter (`FR-16.1`, `FR-16.2`, `FR-16.5`).
 *
 * ⛔ There was neither a list nor a converter in the interface. `GET /api/v1/units` was
 * called by nobody, and `POST /api/v1/units/convert` sat in the guard's
 * exemption list with the explanation "numbers are converted where they are entered" — and this was
 * **untrue**: no place in the client converted anything. An exemption that
 * asserts nonexistent behavior is worse than a missing button: it closes
 * the question instead of answering it.
 *
 * ⚠ The question "in which units can a formula be written" arises every time one
 * is written, and there was no answer to it anywhere except SQL against `uom.Unit`.
 *
 * ⛔ Conversion is possible **only within a single dimension**. A switch
 * «mass ↔ volume» is not a conversion but a contextual coefficient (density), and it
 * lives in the methodology constants (`FR-16.5`, `D-75`). Therefore the choice of target
 * unit is narrowed to the same dimension: offering a switch that the
 * server would reject would mean promising the impossible.
 */
export function UnitsPage(): JSX.Element {
  const session = useSession();
  const queryClient = useQueryClient();

  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),

    // The unit catalog changes once in years — by a new dimension, not by editing.
    staleTime: 60 * 60 * 1000,
  });

  const all = useMemo(() => units.data ?? [], [units.data]);
  const [panel, setPanel] = useDetailPanel();

  // UI-21: «Check a conversion» — the second header action, as a dialog; `null` — closed,
  // a string — the «From» unit it was opened from (drawer), `''` — without one.
  const [converting, setConverting] = useState<string | null>(null);

  // ⛔ UI audit, lane 4: no account, including a full-rights
  // administrator, had a way to add a unit of measure — the same class of
  // defect already fixed for registries (`Q-200`).
  //
  // ⚠ The dimension is chosen from a LIST derived from the already loaded
  // units (unique `dimensionId`/`dimensionCode` pairs), not by a separate
  // request: `GET /api/v1/dimensions` does not exist in the system at all —
  // dimensions are never returned on their own, only nested in each
  // unit. Implementer's judgment: all 11 dimensions of the seed are already
  // represented by at least one unit, so this list is enough for the form;
  // adding a new endpoint just for a dropdown would mean
  // widening the contract for a field that already has a source.
  const [creating, setCreating] = useState(false);
  const [newCode, setNewCode] = useState('');
  const [newSymbol, setNewSymbol] = useState('');
  const [newName, setNewName] = useState('');
  const [newDimensionId, setNewDimensionId] = useState<string | null>(null);
  const [newFactor, setNewFactor] = useState('1');
  const [newOffset, setNewOffset] = useState('0');

  const dimensions = Array.from(
    new Map(all.map((unit) => [unit.dimensionId, unit.dimensionCode])).entries(),
  ).sort(([, a], [, b]) => a.localeCompare(b));

  const create = useMutation({
    mutationFn: () =>
      createUnit({
        code: newCode,
        symbolL10n: { en: newSymbol },
        nameL10n: { en: newName },
        dimensionId: Number(newDimensionId ?? 0),

        // ⚠ The string goes as is (after `trim`). `Number(newFactor)` here would cost
        // the 16th digit of the factor, and that is exactly what distinguishes an exact coefficient
        // from a rounded one.
        factorToBase: newFactor.trim(),
        offsetToBase: newOffset.trim(),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.units.all() });
      setCreating(false);
      setNewCode('');
      setNewSymbol('');
      setNewName('');
      setNewDimensionId(null);
      setNewFactor('1');
      setNewOffset('0');
      showDone(t('units.created'));
    },
    onError: showApiError,
  });

  const createLoading = usePendingLoading(create.isPending);

  // Directive No.15, BE-15: the delete dialog FIRST shows dependents, and on
  // the `ECR-UOM-0409` refusal — the list from the refusal itself instead of «retry»:
  // a retry would give the same answer.
  const canEdit = can(session.data, 'Uom.EditCatalog');
  const [deleting, setDeleting] = useState<UnitRef | null>(null);
  const [editing, setEditing] = useState<UnitRef | null>(null);

  const usage = useQuery({
    queryKey: queryKeys.units.usage(deleting?.id),
    queryFn: () => unitUsage(deleting?.id ?? 0),
    enabled: deleting !== null,
    staleTime: 0,
  });

  const remove = useMutation({
    // The dialog shows the refusal by reading `remove.error` in render.
    meta: { handled: true },
    mutationFn: (unitId: number) => deleteUnit(unitId),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.units.all() });
      setDeleting(null);

      // The drawer of a deleted unit has nothing to show — and neither does `?panel=`.
      setPanel(null);
      showDone(t('units.deleted'));
    },
  });

  // ⚠ The refusal is fresher than the list read on open: a reference could
  // appear while the dialog stood open.
  const dependents = unitReferences(remove.error) ?? usage.data;

  const bases = baseUnits(all);
  const byCode = new Map(all.map((unit) => [unit.code, unit]));
  // The base unit — with the same notation as in the first column (`°C`, not `degC`).
  const baseSymbol = (dimensionId: number): string | null => {
    const code = bases.get(dimensionId);
    if (code === undefined) return null;

    const base = byCode.get(code);
    return base === undefined ? code : unitSymbol(base);
  };
  const [params] = useSearchParams();
  const [stat, setStat] = useUrlState('stat');
  const setParams = useUrlParamsSetter();
  const query = (params.get('q') ?? '').trim().toLowerCase();
  const dimension = params.get('dimension');

  const dimensionOptions = Array.from(new Set(all.map((unit) => unit.dimensionCode)))
    .sort((a, b) => a.localeCompare(b))
    .map((code) => ({ value: code, label: dimensionLabel(code) }));

  // ⚠ The filter is on the client: `GET /units` returns the whole catalog as one array.
  const shown =
    units.data === undefined
      ? undefined
      : units.data.filter(
          (unit) =>
            (query.length === 0 ||
              unit.code.toLowerCase().includes(query) ||
              unitSymbol(unit).toLowerCase().includes(query) ||
              unit.dimensionCode.toLowerCase().includes(query) ||
              dimensionLabel(unit.dimensionCode).toLowerCase().includes(query)) &&
            (dimension === null || unit.dimensionCode === dimension) &&
            (stat !== OffsetStat || !decimalEquals(unit.offsetToBase, '0')) &&
            (stat !== UnusedStat || unit.usedIn === 0),
        );

  const filtered = query.length > 0 || dimension !== null || stat !== null;

  /*
   * ⚠ `usedIn` — only for whoever has `Uom.EditCatalog`; otherwise `null`
   * («don't know», not «nowhere»). Therefore the «Used in» column and the «not used
   * anywhere» indicator appear only when the server returned a number for EVERY unit:
   * counting over a part would present the unknown as zero (`D15-06`).
   */
  const usageKnown = all.length > 0 && all.every((unit) => unit.usedIn !== null && unit.usedIn !== undefined);

  const baseStats: readonly [StatItem, StatItem, StatItem] = [
    { id: 'units', label: t('units.statUnits'), value: all.length, filter: false },
    { id: 'dimensions', label: t('units.statDimensions'), value: dimensionOptions.length, filter: false },
    {
      id: OffsetStat,
      label: t('units.statOffset'),
      value: all.filter((unit) => !decimalEquals(unit.offsetToBase, '0')).length,
    },
  ];
  const stats: readonly [StatItem, StatItem, StatItem] | readonly [StatItem, StatItem, StatItem, StatItem] =
    usageKnown
      ? [...baseStats, { id: UnusedStat, label: t('units.statUnused'), value: all.filter((unit) => unit.usedIn === 0).length }]
      : baseStats;

  const openUnit = all.find((unit) => unitPanelId(unit.id) === panel);

  /*
   * ⛔ Both decimal columns — `num` + `formatDecimal` WITHOUT a ceiling (UI-21):
   * trailing zeros of the column scale (`1000.000000000000000000`) are trimmed,
   * thousands are separated per the interface language, and the significant digits are ALL kept. The ceiling on the fractional
   * part of the list (three digits, `CellFractionCeiling`) is not suitable here:
   * the factor `0.4535923700` would go to the screen as `0.454`, yet it is
   * the very answer people come here for (`e470777a`). The string never passes through
   * `Number`.
   *
   * ⚠ `num` itself stays, and not for alignment: it enables NUMERIC
   * comparison of decimal strings (`compareDecimals`). Without it the column
   * would be sorted by collator, i.e. `'0.001'` would come after `'0.0001'`, and
   * `'10'` — before `'9'`.
   */
  const columns: readonly DataTableColumn<UnitRef>[] = [
    {
      key: 'code',
      label: t('units.code'),
      sortValue: (unit) => unitSymbol(unit),

      // ⚠ The code is also a LINK to the drawer: a click on the row (`onRowClick`) has no
      // keyboard path, while the button in the first cell does (`Tab`, `Enter`).
      // The unit name on the second line (mockup: `twoLine(symbol, name)`) —
      // `nameL10n` in the interface language; no name — no second line.
      render: (unit) => (
        <TwoLine
          primary={
            <Anchor
              component="button"
              type="button"
              size="sm"
              data-unit-open={unit.code}
              onClick={(event) => {
                event.stopPropagation();
                setPanel(unitPanelId(unit.id));
              }}
            >
              {unitSymbol(unit)}
            </Anchor>
          }
          secondary={unitName(unit)}
        />
      ),
    },
    {
      // Q-297: before the fix a bare `unit.dimensionId` stood here — a number with no
      // meaning for a person looking at the screen.
      key: 'dimensionCode',
      label: t('units.dimension'),
      render: (unit) => dimensionLabel(unit.dimensionCode),

      // ⚠ The dimension GROUPS, and within a group the order is set by code — both on
      // open (`defaultSort` below) and after a click on the header.
      sortValue: (unit) => [unit.dimensionCode, unit.code],
    },
    {
      // UI-21: the dimension's base unit — as a separate column (mockup «Base
      // unit»), not a badge in the code: every conversion goes through it, and
      // the factor of the rest is the factor TO IT.
      key: 'base',
      label: t('units.baseUnit'),
      sortValue: (unit) => derivedBaseSymbol(unit, byCode, bases)?.symbol ?? bases.get(unit.dimensionId) ?? null,
      render: (unit) => {
        // ⛔ AC-23: derived dimensions (mass/time…) have no base in the catalog — the column was empty; here it is
        // composed from the numerator base and the denominator base (`g_per_s` → `kg/s`).
        const derived = derivedBaseSymbol(unit, byCode, bases);
        if (derived !== null && !derived.isSelf) return derived.symbol;

        return derived?.isSelf === true || bases.get(unit.dimensionId) === unit.code ? (
          // ⚠ Mockup: a muted word («is the base»), not a capitalized «BASE» badge (check of
          // batch-4 against the mockup, item 19): it is not a state but an answer to the column's question.
          <Text span size="sm" c="dimmed" data-unit-base="">
            {t('units.base')}
          </Text>
        ) : (
          (baseSymbol(unit.dimensionId) ?? derived?.symbol ?? null)
        );
      },
    },
    {
      key: 'factorToBase',
      label: t('units.factor'),
      num: true,
      // ⛔ AC-23: `0.016666666666666667` in a cell is noise; 10 significant digits, the full value — in the tooltip.
      render: (unit) => {
        const readable = formatDecimalReadable(unit.factorToBase, MultiplierSignificantDigits, undefined, 'always');
        if (readable === null) return unit.factorToBase;

        return readable.rounded ? (
          <Tooltip label={readable.exact} withArrow>
            <Text span size="sm" data-factor-rounded="">
              {readable.text}
            </Text>
          </Tooltip>
        ) : (
          readable.text
        );
      },
    },
    {
      key: 'offsetToBase',
      label: t('units.offset'),
      num: true,
      // ⚠ A zero offset is not data but an absence: the cell is empty (mockup).
      render: (unit) =>
        decimalEquals(unit.offsetToBase, '0') ? null : (formatDecimal(unit.offsetToBase) ?? unit.offsetToBase),
    },
    ...(usageKnown
      ? [
          {
            key: 'usedIn',
            label: t('units.usedIn'),
            num: true,
            // ⚠ How many template columns and registry fields hold the unit.
            render: (unit: UnitRef) => (unit.usedIn === null || unit.usedIn === undefined ? '—' : String(unit.usedIn)),
            sortValue: (unit: UnitRef) => unit.usedIn ?? -1,
          } satisfies DataTableColumn<UnitRef>,
        ]
      : []),
  ];

  return (
    <ListPage
      header={{
        title: t('units.title'),
        // The page explanation INSTEAD OF the route explanation, not a second line under it (batch-2-a, defect 3).
        description: t('units.description'),
        primary: canEdit ? { label: t('units.new'), onClick: () => setCreating(true) } : undefined,
        secondary: [{ label: t('units.checkConversion'), onClick: () => setConverting('') }],
      }}
      stats={
        units.data === undefined
          ? undefined
          : { label: t('units.statsLabel'), items: stats, active: stat, onSelect: setStat }
      }
      filters={
        <FilterBar
          search={{ label: t('units.search'), placeholder: t('units.searchPlaceholder') }}
          filters={[{ id: 'dimension', label: t('units.dimension'), placeholder: t('units.dimensionAll'), options: dimensionOptions }]}
          clearLabel={t('filters.clear')}
        />
      }
      table={
        /*
         * ⛔ `DataTable` holds the states (loading, refusal, empty) itself —
         * there is no outer states wrapper here.
         *
         * ⛔ `rows` — the filtered `units.data`: `undefined` stays
         * `undefined` («request not made yet» ≠ «empty»).
         *
         * ⚠ The order on open — dimension, within it the code
         * (`defaultSort`), so the «Dimension» header at start tells the truth
         * `aria-sort="ascending"`.
         */
        <DataTable<UnitRef>
          columns={columns}
          rows={shown}
          rowKey={(unit) => String(unit.id)}
          defaultSort={{ key: 'dimensionCode', direction: 'asc' }}
          urlSortParam="sort"
          isPending={units.isPending}
          error={units.error}
          emptyTitle={t('units.empty')}
          emptyHint={t('units.emptyHint')}
          filtered={filtered}
          noMatchTitle={t('units.noMatch')}
          // ⛔ ONE transition for all parameters: several `setSearchParams` in a row
          // in one handler lost changes (`useUrlState.ts`).
          onClearFilters={() => setParams({ q: null, dimension: null, stat: null })}
          clearFiltersLabel={t('filters.clear')}
          onRetry={() => void units.refetch()}
          onRowClick={(unit) => setPanel(unitPanelId(unit.id))}
          selectedKey={openUnit === undefined ? undefined : String(openUnit.id)}
        />
      }
      detail={
        openUnit === undefined
          ? undefined
          : {
              panelId: unitPanelId(openUnit.id),
              title: unitSymbol(openUnit),
              subtitle: dimensionLabel(openUnit.dimensionCode),
              closeLabel: t('common.close'),
              // ⚠ Edit and delete — here, not as buttons in the row (UI-21,
              // mockup: `Delete…` on the left, `Convert…`, `Edit` as primary).
              footer: (
                <>
                  {canEdit && (
                    <Button
                      // The panel’s destructive action is outlined (`docs/design/ui-conventions.md`).
                      variant="outline"
                      color="statusError"
                      mr="auto"
                      onClick={() => {
                        remove.reset();
                        setDeleting(openUnit);
                      }}
                    >
                      {t('common.delete')}
                    </Button>
                  )}
                  <Button variant="default" onClick={() => setConverting(openUnit.code)}>
                    {t('units.convert')}
                  </Button>
                  {canEdit && <Button onClick={() => setEditing(openUnit)}>{t('units.edit')}</Button>}
                </>
              ),
              children: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <UnitDetailBody
                    unit={openUnit}
                    baseCode={bases.get(openUnit.dimensionId) ?? null}
                    baseSymbol={baseSymbol(openUnit.dimensionId)}
                    canEdit={canEdit}
                  />
                </Suspense>
              ),
            }
      }
    >
      {/*
       * ⛔ X-23: a bare `<Modal>` stood here — focus fell on the close cross (Enter
       * closed instead of cancelling, and vice versa), the title «Remove kg» did not say
       * that this is a unit, and while the «where used» check ran the dialog
       * stood EMPTY for ~2 s. Now — `ConfirmModal` (focus on «Cancel», the object
       * name in the title) and a visible check state.
       *
       * ⚠ The confirm button is unavailable until it is known that there are no dependents:
       * it would lead to a known `409` refusal.
       */}
      <ConfirmModal
        opened={deleting !== null}
        title={t('units.deleteTitle', { code: deleting?.code ?? '' })}
        verb={t('common.delete')}
        confirmDisabled={dependents?.total !== 0}
        isPending={remove.isPending}
        onConfirm={() => {
          if (deleting !== null) {
            remove.mutate(deleting.id);
          }
        }}
        onClose={() => setDeleting(null)}
      >
        <Stack gap="sm">
          {usage.error !== null && remove.error === null && (
            <Text size="sm" c="statusError">
              {problemText(usage.error).detail ?? problemText(usage.error).title}
            </Text>
          )}

          {dependents === undefined && usage.error === null && (
            <Text size="sm" c="dimmed" data-testid="unit-usage-pending">
              {t('units.deleteChecking')}
            </Text>
          )}

          {dependents !== undefined &&
            (dependents.total === 0 ? (
              <Text size="sm">{t('units.deleteUnused')}</Text>
            ) : (
              <>
                <Text size="sm">{t('units.deleteUsedIn', { total: dependents.total })}</Text>
                <Stack gap="xs" data-testid="unit-references">
                  {/* ⛔ R-20: the row was a `<Text>` (i.e. `<p>`) with a `<Badge>` (`<div>`)
                      inside — invalid markup that React complained about in the console. */}
                  {dependents.items.map((item) => (
                    <Group gap="xs" wrap="nowrap" key={`${item.kind}:${item.id}`}>
                      <Badge size="xs" variant="light">
                        <UsageKindLabel kind={item.kind} />
                      </Badge>
                      <Text size="sm">{item.label}</Text>
                    </Group>
                  ))}
                </Stack>
              </>
            ))}

          {/* A refusal of another kind (403, 404, network) — with the server text, if it
              is localized, otherwise with the catalog name (`FV-14.9a`). */}
          {remove.error !== null && unitReferences(remove.error) === null && (
            <Text size="sm" c="statusError">
              {problemText(remove.error).detail ?? problemText(remove.error).title}
            </Text>
          )}
        </Stack>
      </ConfirmModal>

      <UnitEditModal unitId={editing?.id ?? null} code={editing?.code ?? ''} onClose={() => setEditing(null)} />

      <Modal opened={creating} onClose={() => setCreating(false)} title={t('units.new')}>
        <Stack gap="sm">
          <TextInput
            label={t('units.newCode')}
            description={t('units.newCodeHint')}
            value={newCode}
            onChange={(event) => setNewCode(event.currentTarget.value)}
            data-autofocus
          />

          <TextInput
            label={t('units.symbol')}
            description={t('units.symbolHint')}
            value={newSymbol}
            onChange={(event) => setNewSymbol(event.currentTarget.value)}
          />

          <TextInput
            label={t('units.name')}
            value={newName}
            onChange={(event) => setNewName(event.currentTarget.value)}
          />

          <Select
            label={t('units.dimension')}
            data={dimensions.map(([id, code]) => ({ value: String(id), label: dimensionLabel(code) }))}
            value={newDimensionId}
            onChange={setNewDimensionId}
          />

          <TextInput
            label={t('units.factor')}
            description={t('units.factorHint')}
            inputMode="decimal"
            value={newFactor}
            onChange={(event) => setNewFactor(event.currentTarget.value)}
          />

          <TextInput
            label={t('units.offset')}
            description={t('units.offsetHint')}
            inputMode="decimal"
            value={newOffset}
            onChange={(event) => setNewOffset(event.currentTarget.value)}
          />

          <Group justify="flex-end" mt="sm">
            <Button variant="default" onClick={() => setCreating(false)}>
              {t('common.cancel')}
            </Button>
            <Button
              disabled={
                newCode.trim().length === 0 ||
                newSymbol.trim().length === 0 ||
                newName.trim().length === 0 ||
                newDimensionId === null ||
                // ⚠ A consequence of switching to a text field: what `NumberInput`
                // did not allow to enter at all, now has to be checked by hand.
                normalizeDecimal(newFactor) === null ||
                normalizeDecimal(newOffset) === null
              }
              loading={createLoading}
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the dialog is always mounted, «Cancel» does not reset the form — the button of a closed `Modal`
                // (~200 ms in the DOM) created the unit even after the refusal.
                if (!creating || create.isPending) return;
                create.mutate();
              }}
            >
              {t('units.new')}
            </Button>
          </Group>
        </Stack>
      </Modal>

      {converting !== null && (
        <Suspense fallback={null}>
          <UnitConvertModal
            units={all}
            initialFrom={converting === '' ? null : converting}
            onClose={() => setConverting(null)}
          />
        </Suspense>
      )}
    </ListPage>
  );
}
