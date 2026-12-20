import { useMemo, useState, type JSX } from 'react';
import { Alert, Button, Group, NumberInput, Select, Stack, Textarea, TextInput } from '@mantine/core';
import type { OutOfWindowBehavior, PeriodAccessRuleKind, RowKind, TemplateStructureDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { outOfWindowLabel, periodRuleKindLabel, rowKindLabel } from './enumLabels';
import {
  OutOfWindowBehaviors,
  PeriodAccessRuleKinds,
  RowKinds,
  whyCannotCreatePeriodAccessRule,
  type CreatePeriodAccessRuleDraft,
  type PeriodAccessRuleBlocker,
  type UpdatePeriodAccessRuleDraft,
} from './periodAccessRule';

/** A role in the choice list; `null` in the prop — the role list is unavailable. */
export interface RoleOption {
  readonly id: number;
  readonly label: string;
}

interface Option {
  readonly value: string;
  readonly label: string;
}

/**
 * Choice options for the sheet, table and source column from the version structure
 * (X-15, fourth UX round).
 *
 * ⛔ Before this, all four rule bindings were entered as RAW identifiers:
 * a person had to know a `SheetDefId` or `ColumnDefId` that the structure screen never
 * shows. Now — name and code, and the identifier stays an internal
 * matter of the form.
 *
 * ⚠ Tables are narrowed by the chosen sheet: a rule with a sheet and a table of ANOTHER
 * sheet would apply nowhere, while the server would accept it silently.
 */
export function structureOptions(
  structure: TemplateStructureDto | undefined,
  sheetDefId: number | null,
): { sheets: Option[]; tables: Option[]; lookupColumns: Option[] } {
  const sheets = [...(structure?.sheets ?? [])].sort((a, b) => a.ordinal - b.ordinal);

  return {
    sheets: sheets.map((sheet) => ({
      value: String(sheet.id),
      label: `${localized(sheet.nameL10n) || sheet.code} (${sheet.code})`,
    })),
    tables: sheets
      .filter((sheet) => sheetDefId === null || sheet.id === sheetDefId)
      .flatMap((sheet) =>
        sheet.tables.map((table) => ({
          value: String(table.id),
          label: `${sheet.code} · ${localized(table.nameL10n) || table.code} (${table.code})`,
        })),
      ),
    lookupColumns: sheets.flatMap((sheet) =>
      sheet.tables.flatMap((table) =>
        table.columns
          .filter((column) => column.dataType === 'Lookup')
          .map((column) => ({
            value: String(column.id),
            label: `${table.code}.${column.code} — ${localized(column.headerL10n) || column.code}`,
          })),
      ),
    ),
  };
}

const toId = (value: string | null): number | null => (value === null ? null : Number(value));
const fromId = (id: number | null): string | null => (id === null ? null : String(id));

/**
 * The rule binding — sheet, table, role — the same for both forms.
 *
 * ⚠ Roles: `null` — the role list is unavailable (no `Security.ManageRoles`
 * right or the request was refused). Then a numeric field with the
 * same label stays: worse than a choice, but not a dead end.
 */
function TargetFields({
  structure,
  roles,
  disabled,
  sheetDefId,
  tableDefId,
  roleId,
  withHints,
  onChange,
}: {
  structure: TemplateStructureDto | undefined;
  roles: readonly RoleOption[] | null;
  disabled: boolean;
  sheetDefId: number | null;
  tableDefId: number | null;
  roleId: number | null;
  withHints: boolean;
  onChange: (next: { sheetDefId: number | null; tableDefId: number | null; roleId: number | null }) => void;
}): JSX.Element {
  const options = useMemo(() => structureOptions(structure, sheetDefId), [structure, sheetDefId]);
  const roleOptions = useMemo(
    () => (roles ?? []).map((role) => ({ value: String(role.id), label: role.label })),
    [roles],
  );

  return (
    <>
      <Select
        label={t('periodRules.sheet')}
        description={withHints ? t('periodRules.sheetDefIdHint') : undefined}
        disabled={disabled}
        searchable
        clearable
        data={options.sheets}
        value={fromId(sheetDefId)}
        onChange={(value) => {
          const nextSheet = toId(value);
          // ⚠ The table of another sheet is reset together with the sheet change — see
          // `structureOptions`.
          const keepTable =
            tableDefId !== null &&
            nextSheet !== null &&
            (structure?.sheets.find((s) => s.id === nextSheet)?.tables.some((tb) => tb.id === tableDefId) ?? false);
          onChange({ sheetDefId: nextSheet, tableDefId: nextSheet === null || keepTable ? tableDefId : null, roleId });
        }}
      />

      <Select
        label={t('periodRules.table')}
        description={withHints ? t('periodRules.tableDefIdHint') : undefined}
        disabled={disabled}
        searchable
        clearable
        data={options.tables}
        value={fromId(tableDefId)}
        onChange={(value) => onChange({ sheetDefId, tableDefId: toId(value), roleId })}
      />

      {roles === null ? (
        <NumberInput
          label={t('periodRules.roleId')}
          description={withHints ? t('periodRules.roleIdHint') : undefined}
          disabled={disabled}
          value={roleId ?? ''}
          onChange={(value) => onChange({ sheetDefId, tableDefId, roleId: typeof value === 'number' ? value : null })}
        />
      ) : (
        <Select
          label={t('periodRules.role')}
          description={withHints ? t('periodRules.roleIdHint') : undefined}
          disabled={disabled}
          searchable
          clearable
          data={roleOptions}
          value={fromId(roleId)}
          onChange={(value) => onChange({ sheetDefId, tableDefId, roleId: toId(value) })}
        />
      )}
    </>
  );
}

/**
 * The form of a new period access rule (`FR-2.15`, W5.4) — modelled on
 * `SheetEditor`.
 *
 * ⚠ The rule kind (`RuleKind`) and its specific parameter are set ONLY here,
 * at creation: `PUT …/{id}` (see `PeriodAccessRuleManager` below) does not
 * accept them — the same split as in `SheetEditor` between the code (immutable) and
 * the other fields.
 */
export function PeriodAccessRuleEditor({
  draft,
  structure,
  roles,
  disabled,
  saving,
  onChange,
  onSubmit,
}: {
  draft: CreatePeriodAccessRuleDraft;
  structure: TemplateStructureDto | undefined;
  roles: readonly RoleOption[] | null;
  disabled: boolean;
  saving: boolean;
  onChange: (next: CreatePeriodAccessRuleDraft) => void;
  onSubmit: () => void;
}): JSX.Element {
  const blocker = whyCannotCreatePeriodAccessRule(draft);
  const { lookupColumns } = useMemo(() => structureOptions(structure, null), [structure]);

  return (
    <Stack gap="sm">
      <Select
        allowDeselect={false}
        label={t('periodRules.kind')}
        description={t('periodRules.kindHint')}
        data={PeriodAccessRuleKinds.map((kind) => ({ value: kind, label: periodRuleKindLabel(kind) }))}
        disabled={disabled}
        value={draft.ruleKind}
        onChange={(next) => {
          if (next !== null) onChange({ ...draft, ruleKind: next as PeriodAccessRuleKind });
        }}
      />

      <Select
        allowDeselect={false}
        label={t('periodRules.outOfWindow')}
        description={t('periodRules.outOfWindowHint')}
        data={OutOfWindowBehaviors.map((b) => ({ value: b, label: outOfWindowLabel(b) }))}
        disabled={disabled}
        value={draft.onOutOfWindow}
        onChange={(next) => {
          if (next !== null) onChange({ ...draft, onOutOfWindow: next as Exclude<OutOfWindowBehavior, 'Hide'> });
        }}
      />

      <TargetFields
        structure={structure}
        roles={roles}
        disabled={disabled}
        sheetDefId={draft.sheetDefId}
        tableDefId={draft.tableDefId}
        roleId={draft.roleId}
        withHints
        onChange={(target) => onChange({ ...draft, ...target })}
      />

      <Select
        allowDeselect={false}
        label={t('periodRules.rowKind')}
        description={t('periodRules.rowKindHint')}
        data={[
          { value: '', label: t('periodRules.rowKindAny') },
          ...RowKinds.map((k) => ({ value: k, label: rowKindLabel(k) })),
        ]}
        disabled={disabled}
        value={draft.rowKind ?? ''}
        onChange={(next) => {
          if (next !== null) onChange({ ...draft, rowKind: next === '' ? null : (next as RowKind) });
        }}
      />

      {draft.ruleKind === 'EditablePeriodOnly' && (
        <Group grow>
          <NumberInput
            label={t('periodRules.fromSequence')}
            disabled={disabled}
            value={draft.fromSequence ?? ''}
            onChange={(value) =>
              onChange({ ...draft, fromSequence: typeof value === 'number' ? value : null })
            }
          />
          <NumberInput
            label={t('periodRules.toSequence')}
            disabled={disabled}
            value={draft.toSequence ?? ''}
            onChange={(value) => onChange({ ...draft, toSequence: typeof value === 'number' ? value : null })}
          />
        </Group>
      )}

      {draft.ruleKind === 'SourceWindow' && (
        <Select
          label={t('periodRules.sourceColumn')}
          description={t('periodRules.sourceColumnDefIdHint')}
          disabled={disabled}
          searchable
          clearable
          nothingFoundMessage={t('periodRules.sourceColumnEmpty')}
          data={lookupColumns}
          value={fromId(draft.sourceColumnDefId)}
          onChange={(value) => onChange({ ...draft, sourceColumnDefId: toId(value) })}
        />
      )}

      {draft.ruleKind === 'RelativeWindow' && (
        <NumberInput
          label={t('periodRules.relativeOffset')}
          description={t('periodRules.relativeOffsetHint')}
          disabled={disabled}
          value={draft.relativeOffset ?? ''}
          onChange={(value) =>
            onChange({ ...draft, relativeOffset: typeof value === 'number' ? value : null })
          }
        />
      )}

      {draft.ruleKind === 'Expression' && (
        <Textarea
          label={t('periodRules.condition')}
          description={t('periodRules.conditionHint')}
          autosize
          minRows={2}
          disabled={disabled}
          value={draft.conditionExpr}
          onChange={(event) => onChange({ ...draft, conditionExpr: event.currentTarget.value })}
        />
      )}

      {blocker !== null && <Alert color="statusWarning">{createBlockerLabel(blocker)}</Alert>}

      <Group justify="flex-end">
        <Button disabled={disabled || blocker !== null} loading={saving} onClick={onSubmit}>
          {t('periodRules.add')}
        </Button>
      </Group>
    </Stack>
  );
}

/**
 * The edit and delete form of an EXISTING rule by its `id`.
 *
 * ⛔ Without this form `PUT`/`DELETE …/period-access-rules/{id}` would stay
 * unreachable from the UI: the server does not yet return the list of ready rules of the
 * version (only the access matrix — `AccessMatrix` — and a per-cell assessment, not
 * the rows themselves with their `id`). So the `id` is entered by the person here: shown right
 * after creating the rule above or taken from the structural change log.
 * This is an honest degradation, not an invented structure: when a rule list
 * appears, this form will be addressed from it, not by a text field.
 *
 * ⛔ X-15/R-06 (fourth UX round): "Remove rule" and "Save rule" shared ONE
 * `loading` — both buttons spun, whichever was pressed — and deletion
 * went at once, without confirmation. Now each button has its own state, and
 * deletion asks.
 */
export function PeriodAccessRuleManager({
  ruleId,
  draft,
  structure,
  roles,
  disabled,
  saving,
  deleting,
  onRuleIdChange,
  onChange,
  onSave,
  onDelete,
}: {
  ruleId: number | null;
  draft: UpdatePeriodAccessRuleDraft;
  structure: TemplateStructureDto | undefined;
  roles: readonly RoleOption[] | null;
  disabled: boolean;
  saving: boolean;
  deleting: boolean;
  onRuleIdChange: (id: number | null) => void;
  onChange: (next: UpdatePeriodAccessRuleDraft) => void;
  onSave: () => void;
  onDelete: () => void;
}): JSX.Element {
  const [confirming, setConfirming] = useState(false);
  const busy = saving || deleting;

  return (
    <Stack gap="sm">
      <TextInput
        label={t('periodRules.manageId')}
        description={t('periodRules.manageIdHint')}
        value={ruleId ?? ''}
        disabled={disabled}
        onChange={(event) => {
          // ⛔ Audit 2026-09-16 §10.8: here stood `Number(value)`, and non-numeric
          // input became `NaN`. The availability of the buttons below asks `ruleId === null`,
          // and `NaN === null` is `false`: "Save" and "Delete" became
          // active with an identifier that does not exist, and led to
          // `PUT/DELETE …/period-access-rules/NaN` — an address to which the server
          // answers 400/404. The button promised an action that cannot be performed.
          //
          // ⚠ A strictly POSITIVE INTEGER is required: `12.5` and `0` are not
          // identifiers either, and letting them through would only postpone the same
          // server refusal. Non-numeric input is erased from the field at once — for
          // a field where an ID is entered this is more honest than "NaN" on screen.
          const parsed = Number(event.currentTarget.value.trim());

          onRuleIdChange(Number.isInteger(parsed) && parsed > 0 ? parsed : null);
        }}
      />

      <Select
        allowDeselect={false}
        label={t('periodRules.outOfWindow')}
        data={OutOfWindowBehaviors.map((b) => ({ value: b, label: outOfWindowLabel(b) }))}
        disabled={disabled || ruleId === null}
        value={draft.onOutOfWindow}
        onChange={(next) => {
          if (next !== null) onChange({ ...draft, onOutOfWindow: next as Exclude<OutOfWindowBehavior, 'Hide'> });
        }}
      />

      <TargetFields
        structure={structure}
        roles={roles}
        disabled={disabled || ruleId === null}
        sheetDefId={draft.sheetDefId}
        tableDefId={draft.tableDefId}
        roleId={draft.roleId}
        withHints={false}
        onChange={(target) => onChange({ ...draft, ...target })}
      />

      <Group justify="flex-end">
        <Button
          variant="outline"
          color="statusError"
          disabled={disabled || ruleId === null || saving}
          loading={deleting}
          onClick={() => setConfirming(true)}
        >
          {t('periodRules.delete')}
        </Button>
        <Button disabled={disabled || ruleId === null || deleting} loading={saving} onClick={onSave}>
          {t('periodRules.save')}
        </Button>
      </Group>

      <ConfirmModal
        opened={confirming && ruleId !== null}
        title={t('periodRules.deleteTitle', { id: ruleId ?? '' })}
        text={t('periodRules.deleteText')}
        verb={t('periodRules.delete')}
        isPending={deleting}
        confirmDisabled={busy && !deleting}
        onConfirm={() => {
          onDelete();
        }}
        onClose={() => setConfirming(false)}
      />
    </Stack>
  );
}

/** The label of the reason why a new rule cannot be created yet. */
function createBlockerLabel(blocker: PeriodAccessRuleBlocker): string {
  switch (blocker) {
    case 'Target':
      return t('periodRules.errTarget');
    case 'SourceColumn':
      return t('periodRules.errSourceColumn');
    case 'RelativeOffset':
      return t('periodRules.errRelativeOffset');
    case 'Condition':
      return t('periodRules.errCondition');
    default:
      return blocker;
  }
}
