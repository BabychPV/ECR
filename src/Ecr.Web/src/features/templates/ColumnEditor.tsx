import { lazy, Suspense, useEffect, useMemo, type JSX } from 'react';
import { Alert, Button, Group, NumberInput, Select, Skeleton, Stack, Switch, TextInput } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { LookupTargetSelect } from '@/features/registries/LookupTargetSelect';
import { lookupTargetsQuery } from '@/features/registries/lookupTargets';
import { lookupTargetSelectData, useUnlistedTarget } from '@/features/registries/lookupTargetOptions';
import { formatMonthName } from '@/shared/format';
import { hasTotal } from '@/features/grid/totalTypes';
import { t } from '@/shared/i18n';
import { DialogFooter } from '@/shared/ui/FormModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import {
  type ColumnBlocker,
  type ColumnDraft,
  columnTakesUnit,
  EditableColumnDataTypes,
  whyCannotSaveColumn,
} from './column';
import { ColumnResultField } from './ColumnResultField';
import { dataTypeLabel } from './enumLabels';
import { emptyStyleDraft, styleDraftOf, type StyleDefDto } from './style';

/**
 * ⛔ The registry-lookup / cell-style directive, PR B1 — the `D-132` budget gate
 * (`TemplateVersionPage` — 252.3 KB gzip against the 250 limit, found by the `client`
 * CI gate): a static import of `StyleEditor.tsx` (colours, border,
 * alignment — several `@mantine/core` components that nobody else in the
 * application used) threw its weight into the column library of
 * EVERYONE who opens the template constructor, not only of whoever
 * turned on "Custom style". The same technique that already saves `DocumentGrid`
 * (`DocumentPage.tsx`, RevoGrid 79% of the route weight) and Monaco
 * (`ExpressionEditor.tsx`, 818 KB): `lazy()` moves the chunk OUT of
 * the static graph of `check-bundle-budget.mjs` — the browser loads it only
 * when the switch actually opens the panel.
 */
const StyleEditor = lazy(async () => ({
  default: (await import('./StyleEditor')).StyleEditor,
}));

/**
 * The column form — the second vertical slice of template structure authoring
 * (`W5.2`), modelled on `SheetEditor.tsx` (`FR-2.1`, `W5.0`).
 *
 * ⚠ The form decides nothing about the version state — just like `SheetEditor`:
 * `disabled` only prevents filling in what will not be saved anyway
 * (`isEditable` is computed by the server, rejected by the domain, `ECR-TMPL-0409`).
 */
export function ColumnEditor({
  draft,
  disabled,
  saving,
  templateVersionId,
  tableId,
  onChange,
  onSubmit,
  onCancel,
}: {
  draft: ColumnDraft;
  disabled: boolean;
  saving: boolean;

  /**
   * The draft version (the registry-lookup / cell-style directive, PR B1) —
   * needed only for `GET …/styles` (the list of existing styles for
   * reuse); the column itself is saved by the caller.
   */
  templateVersionId: number;

  /** The table of the column: which results it can show. Without it there is no field for the result. */
  tableId?: number | undefined;
  onChange: (next: ColumnDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}): JSX.Element {
  const blocker = whyCannotSaveColumn(draft);
  const isDecimal = draft.dataType === 'Decimal';
  const isLookup = draft.dataType === 'Lookup';
  const takesUnit = columnTakesUnit(draft.dataType);

  // ⛔ R-07: there was nowhere to set the column unit — the form did not show it, and
  // `unitId` was only carried back from the server. The same key and freshness
  // window as in `CalculationResultsPanel`: the unit catalog rarely changes.
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    staleTime: 60 * 60 * 1000,
    enabled: takesUnit,
  });

  const unitOptions = useMemo(
    () =>
      (units.data ?? []).map((unit) => ({
        value: String(unit.id),
        label: `${unit.code} (${unit.dimensionCode})`,
      })),
    [units.data],
  );

  // ⛔ The registry-lookup directive, PR A3: a `Lookup` column was configured with
  // a raw numeric `RegistryDefId` — the template author had to know the identifier
  // by heart, taken from somewhere outside this screen. The request is lazy (only when
  // the form is open on a Lookup column), because that is when the list is needed.
  // ✎ Permits: a Lookup target may also be a permit type header (`PRM_<TYPE>`) — the ordinary list hides them.
  const registries = useQuery({ ...lookupTargetsQuery(), enabled: isLookup });

  // ⚠ Memoized: a `[]` literal in the `data` prop would be rebuilt on every render
  // while the request is still `pending` — a new array reference on every render.
  // The current target outside the list: name/description/inactivity - from GET /registries/by-id/{id} (a refusal - the label with the id).
  const unlistedTarget = useUnlistedTarget(draft.lookupRegistryDefId, registries.data);
  const registryOptions = useMemo(
    () => lookupTargetSelectData(registries.data ?? [], draft.lookupRegistryDefId, unlistedTarget),
    [registries.data, draft.lookupRegistryDefId, unlistedTarget],
  );

  // ⛔ The registry-lookup / cell-style directive, PR B1: the version's style list —
  // so that turning on "own style" on a column that ALREADY HAS a `styleId`
  // (saved earlier) opens the form with the existing values, not an
  // empty draft that would silently overwrite the style on save.
  const styles = useQuery({
    queryKey: queryKeys.templates.stylesOf(templateVersionId),
    queryFn: () =>
      apiFetch<StyleDefDto[]>(`/api/v1/template-versions/${String(templateVersionId)}/styles`),
    enabled: draft.styleId !== null,
  });

  const existingStyle = styles.data?.find((s) => s.id === draft.styleId) ?? null;

  /**
   * ⛔ The D15 §0 directive, rule L10: "style state unknown" is NOT "there is
   * no style". The column already has a `styleId`, while the style list is either refused or
   * still in flight: `existingStyle` is then `null` — exactly the same value as for
   * a column WITHOUT a style. Turning the switch on in this state opened an empty
   * draft with the code `${code}Style` — i.e. exactly the style the form once
   * created — and `saveColumn` (`columnApi.ts`) wrote it with the first
   * `PUT …/styles/{code}`, silently overwriting the saved values with defaults.
   * The same safeguard as in `PeriodsPage` (#452): while we do not know — we do not
   * allow it, and say why.
   *
   * ⚠ Saving the column is NOT blocked by this: `columnBody` carries
   * `styleId: draft.styleId`, i.e. the already persistent identifier, and while
   * there is no style draft (`draft.style === null`), `saveColumn` does not call
   * `…/styles/{code}` at all. Blocking "Save" as well
   * would take away edits of the other fields without preventing any overwrite.
   */
  const styleStateUnknown =
    draft.styleId !== null && (styles.error !== null || styles.data === undefined);

  // ⛔ A live view (not a test) found a real roughness: without this effect
  // the "own style" switch showed OFF for a column that ACTUALLY
  // already has a style (`draft.styleId !== null`, just not yet loaded into
  // the form, `draft.style === null`) — the same state as "no style
  // at all", although the data differ. Auto-filling the panel as soon as the version's
  // style list loads removes this ambiguity: the switch ALWAYS
  // corresponds to the fact "the column has a style", not "the form was just opened".
  useEffect(() => {
    if (draft.style === null && existingStyle !== null) {
      onChange({ ...draft, style: styleDraftOf(existingStyle) });
    }
    // ⚠ Only `existingStyle`: `draft`/`onChange` in the dependencies would trigger
    // this effect on EVERY form field change (including those filled by the style
    // preview itself), not only on the style list load.
  }, [existingStyle]);

  return (
    <Stack gap="sm">
      <TextInput
        label={t('columns.code')}
        description={t('columns.codeHint')}
        value={draft.code}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      <LocalizedInput
        label={t('columns.header')}
        description={t('columns.headerHint')}
        value={draft.headerL10n}
        onChange={(headerL10n) => onChange({ ...draft, headerL10n })}
      />

      <Select
        label={t('columns.dataType')}
        description={t('columns.dataTypeHint')}
        // ⛔ X-16: the list had raw list values (`Decimal`, `Lookup`).
        data={EditableColumnDataTypes.map((type) => ({ value: type, label: dataTypeLabel(type) }))}
        value={draft.dataType}
        disabled={disabled || !draft.isNew}
        allowDeselect={false}
        onChange={(value) => {
          if (value !== null) onChange({ ...draft, dataType: value as ColumnDraft['dataType'] });
        }}
      />

      <NumberInput
        label={t('columns.ordinal')}
        description={t('columns.ordinalHint')}
        disabled={disabled}
        value={draft.ordinal ?? ''}
        onChange={(value) =>
          onChange({ ...draft, ordinal: typeof value === 'number' ? value : draft.ordinal })
        }
      />

      <Switch
        label={t('columns.required')}
        disabled={disabled}
        checked={draft.isRequired}
        onChange={(event) => onChange({ ...draft, isRequired: event.currentTarget.checked })}
      />

      <Switch
        label={t('columns.readOnly')}
        disabled={disabled}
        checked={draft.isReadOnly}
        onChange={(event) => onChange({ ...draft, isReadOnly: event.currentTarget.checked })}
      />

      <Switch
        label={t('columns.hidden')}
        description={t('columns.hiddenHint')}
        disabled={disabled}
        checked={draft.isHidden}
        onChange={(event) => onChange({ ...draft, isHidden: event.currentTarget.checked })}
      />

      {hasTotal(draft.dataType) && (
        <Switch
          label={t('columns.showTotal')}
          description={t('columns.showTotalHint')}
          disabled={disabled}
          checked={draft.showTotal}
          onChange={(event) => onChange({ ...draft, showTotal: event.currentTarget.checked })}
        />
      )}

      <TextInput
        label={t('columns.displayFormat')}
        description={t('columns.displayFormatHint')}
        disabled={disabled}
        value={draft.displayFormat}
        onChange={(event) => onChange({ ...draft, displayFormat: event.currentTarget.value })}
      />

      <NumberInput
        label={t('columns.width')}
        description={t('columns.widthHint')}
        disabled={disabled}
        min={40}
        max={800}
        allowDecimal={false}
        allowNegative={false}
        value={draft.widthPx ?? ''}
        onChange={(value) => onChange({ ...draft, widthPx: typeof value === 'number' ? value : null })}
      />

      <Select
        label={t('columns.month')}
        description={t('columns.monthHint')}
        placeholder={t('columns.monthNone')}
        data={MONTHS.map((month) => ({ value: String(month), label: formatMonthName(month) }))}
        value={draft.monthNumber === null ? null : String(draft.monthNumber)}
        disabled={disabled}
        clearable
        onChange={(value) => onChange({ ...draft, monthNumber: value === null ? null : Number(value) })}
      />

      {tableId !== undefined && draft.dataType === 'Calculated' && (
        <ColumnResultField
          templateVersionId={templateVersionId}
          tableId={tableId}
          draft={draft}
          disabled={disabled}
          onChange={onChange}
        />
      )}

      <TextInput
        label={t('columns.defaultValue')}
        description={t('columns.defaultValueHint')}
        disabled={disabled}
        value={draft.defaultValue}
        onChange={(event) => onChange({ ...draft, defaultValue: event.currentTarget.value })}
      />

      {isDecimal && (
        <Group grow>
          <NumberInput
            label={t('columns.precision')}
            disabled={disabled}
            min={1}
            value={draft.precision ?? ''}
            onChange={(value) =>
              onChange({ ...draft, precision: typeof value === 'number' ? value : null })
            }
          />
          <NumberInput
            label={t('columns.scale')}
            disabled={disabled}
            min={0}
            value={draft.scale ?? ''}
            onChange={(value) => onChange({ ...draft, scale: typeof value === 'number' ? value : null })}
          />
        </Group>
      )}

      {takesUnit && units.error !== null && (
        <ErrorAlert error={units.error} onRetry={() => void units.refetch()} />
      )}

      {takesUnit && units.error === null && units.isPending && (
        <Skeleton height={60} radius="sm" data-unit-select="pending" />
      )}

      {takesUnit && units.error === null && !units.isPending && (
        <Select
          label={t('columns.unit')}
          description={t('columns.unitHint')}
          disabled={disabled}
          searchable
          // ⚠ A unit can be removed only for a NEW column: the server reads
          // `unitId: null` as "do not change" (`SaveColumnDefHandler.ApplyOptionalFields`),
          // so a "cleared" field of an existing column would silently come back
          // after saving — a promise the form will not keep.
          clearable={draft.isNew}
          allowDeselect={draft.isNew}
          nothingFoundMessage={t('columns.unitEmpty')}
          data={unitOptions}
          value={draft.unitId === null ? null : String(draft.unitId)}
          onChange={(value) => onChange({ ...draft, unitId: value === null ? null : Number(value) })}
        />
      )}

      {/*
        ⛔ The D15 §0 directive, rule L10: a refusal of `GET /api/v1/registries`
        gave an empty `Select` with the label "no registries found" — the template
        author read this as "no registries were created" and went to create another.
        The order is the same as in `AsyncBoundary` and in `LocalizedInput` (#444):
        `error` → `isPending` → data. An element with no data is not
        drawn at all (`D15-06`).
      */}
      {isLookup && registries.error !== null && (
        <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />
      )}

      {/*
        ⚠ "Still loading" is not "empty" either: before this fix a list in flight
        showed the same `nothingFoundMessage` as an actually empty
        registry — and could tempt one to open the dropdown before
        the options arrived.
      */}
      {isLookup && registries.error === null && registries.isPending && (
        <Skeleton height={60} radius="sm" data-registry-select="pending" />
      )}

      {isLookup && registries.error === null && !registries.isPending && (
        <LookupTargetSelect
          label={t('columns.lookupRegistryDefId')}
          description={t('columns.lookupRegistryDefIdHint')}
          disabled={disabled}
          nothingFoundMessage={t('columns.lookupRegistryDefIdEmpty')}
          data={registryOptions}
          // ⚠ Existing columns with an already set (raw) identifier still show the chosen target; if it is not among
          // the loaded targets (the group is deactivated, no right) - a separate "unlisted" option (`lookupTargetSelectData`).
          value={draft.lookupRegistryDefId}
          onChange={(value) => onChange({ ...draft, lookupRegistryDefId: value })}
        />
      )}

      {/* ⛔ The reason the switch below is unavailable must be visible —
          otherwise "does not press" reads as a form breakage. */}
      {styleStateUnknown && styles.error !== null && (
        <ErrorAlert error={styles.error} onRetry={() => void styles.refetch()} />
      )}

      <Switch
        label={t('columns.customStyle')}
        description={t('columns.customStyleHint')}
        disabled={disabled || styleStateUnknown}
        checked={draft.style !== null}
        onChange={(event) => {
          if (event.currentTarget.checked) {
            // ⚠ A style already bound to the column opens WITH ITS
            // values (`existingStyle`), not an empty draft: otherwise
            // saving would silently overwrite the existing style with defaults.
            onChange({
              ...draft,
              style: existingStyle === null ? emptyStyleDraft(`${draft.code}Style`) : styleDraftOf(existingStyle),
            });
          } else {
            // ⛔ Turning the switch off means DETACHING the style from the column, not
            // just collapsing the form: `styleId: null` here and in `columnBody`
            // (`column.ts`) is the same field that goes into the column PUT.
            onChange({ ...draft, style: null, styleId: null });
          }
        }}
      />

      {draft.style !== null && (
        <Suspense fallback={<Skeleton height={220} radius="sm" />}>
          <StyleEditor
            draft={draft.style}
            disabled={disabled}
            onChange={(style) => onChange({ ...draft, style })}
          />
        </Suspense>
      )}

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <DialogFooter>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} data-dialog-primary loading={saving} onClick={onSubmit}>
          {t('columns.save')}
        </Button>
      </DialogFooter>
    </Stack>
  );
}

/** Months for the "Column month" list (PS-P1C). */
const MONTHS: readonly number[] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: ColumnBlocker): string {
  switch (blocker) {
    case 'CodeEmpty':
      return t('columns.errCode');
    case 'CodeInvalid':
      return t('columns.errCodeInvalid');
    case 'Header':
      return t('columns.errHeader');
    case 'Scale':
      return t('columns.errScale');
    case 'Width':
      return t('columns.errWidth');
    case 'Month':
      return t('columns.errMonth');

    /*
     * ⛔ Both style reasons used to fall into `default` and were shown as a BARE
     * code (`StyleCode`, `StyleFontSize`): a person saw a word from the developer's list
     * instead of a sentence about what exactly to fix.
     *
     * ⚠ `default` stays — but now it means exactly "a reason the
     * client does not know yet", and a code in it looks like a gap, not like
     * a normal label.
     */
    case 'StyleCode':
      return t('columns.errStyleCode');
    case 'StyleFontSize':
      return t('columns.errStyleFontSize');
    default:
      return blocker;
  }
}
