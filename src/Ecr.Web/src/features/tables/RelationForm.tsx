import type { JSX } from 'react';
import {
  Alert,
  Button,
  Checkbox,
  Group,
  NativeSelect,
  Stack,
  Textarea,
  TextInput,
} from '@mantine/core';
import { t } from '@/shared/i18n';
import {
  OnSourceChangeValues,
  RelationKinds,
  whyCannotSave,
  type RelationBlocker,
  type RelationDraft,
  type TableOption,
} from './relation';
import type { TableRelationKind } from '@/api/types';

/**
 * Relation form between tables — what `FR-2.13` is implemented with.
 *
 * ⛔ `NativeSelect`, not Mantine `Select`. The reason is not taste: `Select`
 * renders in jsdom for minutes (`D1-12`), so the form on it would be left without
 * a test — and the test on the form is the proof that a relation is configured
 * on the web. A native `<select>` also works from the keyboard and with a screen reader
 * without any code of ours.
 *
 * ⚠ The form decides nothing about version state. Whether editing is allowed is told by the server
 * (`isEditable` in the DTO), and the domain rejects (`ECR-TMPL-0409`); here only
 * `disabled`, so a person does not fill in what will not be saved anyway.
 */
export function RelationForm({
  draft,
  tables,
  disabled,
  saving,
  onChange,
  onSubmit,
}: {
  draft: RelationDraft;
  tables: readonly TableOption[];
  disabled: boolean;
  saving: boolean;
  onChange: (next: RelationDraft) => void;
  onSubmit: () => void;
}): JSX.Element {
  const blocker = whyCannotSave(draft);

  // ⛔ D-230: for `Check` `MapJson` is REQUIRED (`left`/`right` of the columns —
  // `RelationSpecParser.ParseCheck`, otherwise 422 `mapMissingField`). Audit pass 8
  // once disabled this field for `Check` as «not applicable» — and a relation of this
  // kind became impossible to create from the web form. The field stays active, and for
  // `Check` it shows its own format hint.
  const isCheck = draft.relationKind === 'Check';

  // ⚠ The empty option comes first and has an empty value: without it
  // a native `<select>` shows the first table as «chosen», though the user
  // chose nothing — and the relation would silently go to the wrong place.
  const options = [
    { value: '', label: t('tables.pickTable') },
    ...tables.map((table) => ({ value: String(table.id), label: table.label })),
  ];

  return (
    <Stack gap="sm">
      <TextInput
        label={t('tables.relationCode')}
        description={t('tables.relationCodeHint')}
        value={draft.code}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      <NativeSelect
        label={t('tables.sourceTable')}
        description={t('tables.sourceTableHint')}
        data={options}
        disabled={disabled}
        value={draft.sourceTableDefId === null ? '' : String(draft.sourceTableDefId)}
        onChange={(event) =>
          onChange({
            ...draft,
            sourceTableDefId:
              event.currentTarget.value === '' ? null : Number(event.currentTarget.value),
          })
        }
      />

      <NativeSelect
        label={t('tables.targetTable')}
        description={t('tables.targetTableHint')}
        data={options}
        disabled={disabled}
        value={draft.targetTableDefId === null ? '' : String(draft.targetTableDefId)}
        onChange={(event) =>
          onChange({
            ...draft,
            targetTableDefId:
              event.currentTarget.value === '' ? null : Number(event.currentTarget.value),
          })
        }
      />

      <NativeSelect
        label={t('tables.relationKind')}
        description={t('tables.relationKindHint')}
        data={RelationKinds.map((kind) => ({ value: kind, label: kindLabel(kind) }))}
        disabled={disabled}
        value={draft.relationKind}
        onChange={(event) =>
          onChange({ ...draft, relationKind: event.currentTarget.value as TableRelationKind })
        }
      />

      <Textarea
        label={t('tables.matchJson')}
        description={t('tables.matchJsonHint')}
        autosize
        minRows={2}
        disabled={disabled}
        value={draft.matchJson}
        onChange={(event) => onChange({ ...draft, matchJson: event.currentTarget.value })}
      />

      <Textarea
        label={t('tables.mapJson')}
        description={isCheck ? t('tables.mapJsonCheckHint') : t('tables.mapJsonHint')}
        autosize
        minRows={2}
        disabled={disabled}
        value={draft.mapJson}
        onChange={(event) => onChange({ ...draft, mapJson: event.currentTarget.value })}
      />

      <NativeSelect
        label={t('tables.onSourceChange')}
        description={t('tables.onSourceChangeHint')}
        data={OnSourceChangeValues.map((value) => ({
          value: String(value),
          label: onSourceChangeLabel(value),
        }))}
        disabled={disabled}
        value={String(draft.onSourceChange)}
        onChange={(event) =>
          onChange({ ...draft, onSourceChange: Number(event.currentTarget.value) })
        }
      />

      <Checkbox
        label={t('tables.isActive')}
        description={t('tables.isActiveHint')}
        disabled={disabled}
        checked={draft.isActive}
        onChange={(event) => onChange({ ...draft, isActive: event.currentTarget.checked })}
      />

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <Group>
        <Button disabled={disabled || blocker !== null} loading={saving} onClick={onSubmit}>
          {t('tables.saveRelation')}
        </Button>
      </Group>
    </Stack>
  );
}

/**
 * Relation kind label.
 *
 * ⛔ A `switch` with explicit keys, not an assembled `t(\`tables.kind.${kind}\`)`:
 * an assembled key is invisible to the catalog guard, and a new relation kind would have appeared
 * on screen as `⟦tables.kind.…⟧` (`D2-172`).
 */
function kindLabel(kind: TableRelationKind): string {
  switch (kind) {
    case 'Mirror':
      return t('tables.kindMirror');
    case 'Rollup':
      return t('tables.kindRollup');
    case 'Reference':
      return t('tables.kindReference');
    case 'Cascade':
      return t('tables.kindCascade');
    case 'Check':
      return t('tables.kindCheck');
    case 'Copy':
      return t('tables.kindCopy');
    default:
      return kind;
  }
}

/** Label of the reason why saving is not yet possible. */
function blockerLabel(blocker: RelationBlocker): string {
  switch (blocker) {
    case 'CodeEmpty':
      return t('tables.errCode');
    case 'CodeInvalid':
      return t('tables.errCodeInvalid');
    case 'Source':
      return t('tables.errSource');
    case 'Target':
      return t('tables.errTarget');
    case 'Self':
      return t('tables.errSelf');
    case 'Match':
      return t('tables.errMatch');
    case 'MatchSyntax':
      return t('tables.errMatchSyntax');
    default:
      return blocker;
  }
}

/** Label of the source-change reaction; the same argument as for relation kinds. */
export function onSourceChangeLabel(value: number): string {
  switch (value) {
    case 1:
      return t('tables.onChangeWarn');
    case 2:
      return t('tables.onChangeBlock');
    default:
      return t('tables.onChangeRecalc');
  }
}

export { kindLabel };
