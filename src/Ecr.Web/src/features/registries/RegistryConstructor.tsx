import { useState, type JSX } from 'react';
import { Link } from 'react-router-dom';
import {
  Anchor,
  Badge,
  Button,
  Checkbox,
  Group,
  Select,
  Stack,
  Table,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import type {
  RegistryDefinitionDto,
  RegistryHistoryEntryDto,
} from '@/api/types';
import {
  RuleKinds,
  Severities,
  canFire,
  hasRuleMessage,
  isFieldComplete,
  isIncompleteBelow,
  isTolerance,
  readsIncompleteBelow,
  saysWhatIsWrong,
  hasLostParameters,
  sumRuleParameters,
  withIncompleteBelow,
  withTolerance,
  type LevelEdits,
  type RoleEdits,
  type LinkEdits,
  type FieldDraft,
  type IncompleteSum,
  type RuleDraft,
  type SumForms,
  type SumRuleParameters,
} from './definition';
import { localized } from '@/shared/i18n/localized';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import type { ListPart } from '@/shared/ui/listPart';
import { FieldRow, FieldRowActions } from '@/shared/ui/FieldRow';
import { DecimalInput } from '@/shared/ui/DecimalInput';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { useListFocus } from '@/shared/a11y/focusHooks';
import { FieldRoleCell } from './FieldRoleCell';
import { RegistryFieldForm } from './RegistryFieldForm';
import { SumRuleForm } from './SumRuleForm';
import './registryConstructor.css';

/**
 * Registry fields (`FR-8.3`, `FR-8.12`).
 *
 * ⛔ EXISTING fields are shown, not edited, and that is a decision (`D2-202`). The code,
 * type and key-ness of an existing field reinterpret already stored values: the code is
 * what expressions and mapping refer to the field by; the type is how the column
 * `dic.RegistryValue` is read; key-ness enters the record's business key. A form that
 * lets them be changed promises what the server does not do (`SaveRegistryDefinitionHandler.ApplyFields`
 * rejects a code/type mismatch for an existing `id` with a separate message).
 *
 * ⚠ ADDING a new field is a different action, and D2-202 does not forbid it: the server already
 * tells "new" from "edit of an existing" by `id === null`
 * (`RegistryFieldSaveDto`), exactly as for the rules below. Before this fix the
 * UI simply had no button that would use it — a registry created
 * through `/admin/registries` could not get a single field, and without a key
 * field the server refuses to save any change of the description at all
 * (`ECR-REG-0422`, "would be left without any key field").
 *
 * ⚠ The "key" flag is shown explicitly: it is the key fields that narrow
 * access (`RoleAssignment.ScopeJson`), and an administrator who cannot see which
 * fields are key cannot explain why the rights scope looks the way it does.
 */
export function RegistryFields({
  definition,
  canEdit,
  newFields,
  registryOptions,
  unitOptions = [],
  entryCount = null,
  levelOptions = [],
  levelEdits = {},
  onChangeLevel,
  roleEdits = {},
  onChangeRole,
  onAddField,
  onChangeField,
  onRemoveField,
  onOpenField,
}: {
  readonly definition: RegistryDefinitionDto;
  readonly canEdit: boolean;

  /** Opens the panel of a published field (who uses it, retire, bring back); without it the code is plain text. */
  readonly onOpenField?: (fieldCode: string) => void;

  /** New fields added in this session — not saved yet (`FieldDraft`). */
  readonly newFields: readonly FieldDraft[];

  /** Registries to choose the target of a `Lookup` field from — code and name. */
  readonly registryOptions: readonly { value: string; label: string }[];

  /** Units of measure (`GET /api/v1/units`) for an `Int`/`Decimal` field and for the labels of existing fields. */
  readonly unitOptions?: readonly { value: string; label: string }[];

  /**
   * How many entries are in the registry (`RegistryDefDto.entryCount`); `0` — a new field may be required,
   * `null`/unknown — no (the server rejects a required new field when entries exist).
   */
  readonly entryCount?: number | null;
  /** Levels of a hierarchical registry (code and name); empty - the registry is flat: no column and no level choice. */
  readonly levelOptions?: readonly { value: string; label: string }[];
  /** Level edits of existing fields, not saved yet. */
  readonly levelEdits?: LevelEdits;
  readonly onChangeLevel?: (fieldId: number, levelCode: string) => void;
  /** Role edits of existing fields, not saved yet. */
  readonly roleEdits?: RoleEdits;
  readonly onChangeRole?: (fieldId: number, role: string) => void;
  readonly onAddField: () => void;
  readonly onChangeField: (index: number, field: FieldDraft) => void;
  readonly onRemoveField: (index: number) => void;
}): JSX.Element {
  const focus = useListFocus(newFields.length);
  const mayBeRequired = entryCount === 0;
  const hasLevels = levelOptions.length > 0;
  const [showRetired, setShowRetired] = useState(false);
  const retiredCount = definition.fields.filter((field) => field.isRetired === true).length;
  const shown = definition.fields.filter((field) => showRetired || field.isRetired !== true);

  // ⚠ The link target and the unit are shown by name, not by a numeric id: a number says nothing
  // to someone who does not keep the registry table in their head. The list is still loading — the number stays.
  const nameOf = (options: readonly { value: string; label: string }[], id: number | null): string =>
    id === null ? '—' : (options.find((option) => option.value === String(id))?.label ?? String(id));

  return (
    <Stack gap="xs" ref={focus.container}>
      <Group justify="space-between" align="center">
        <Title order={2} size="h5">
          {t('registries.tabFields')}
        </Title>

        {/* ⛔ This is the fix: before it, on the whole constructor page there was not
            a single control that added a field — unlike the neighbouring
            `RegistryRules` tab, where "Add rule" works even
            with zero rules. */}
        <Group gap="sm">
          {retiredCount > 0 && (
            <Checkbox
              label={t('registries.field.showRetired', { count: retiredCount })}
              checked={showRetired}
              onChange={(event) => setShowRetired(event.currentTarget.checked)}
            />
          )}
          {canEdit && (
            <Button
              ref={focus.addButton}
              variant="default"
              onClick={() => {
                focus.added();
                onAddField();
              }}
            >
              {t('registries.addField')}
            </Button>
          )}
        </Group>
      </Group>

      {/* The "what is a field" intro is needed only by an empty registry; later it only takes space. */}
      {definition.fields.length === 0 && (
        <Text size="xs" c="dimmed">
          {t('registries.fieldForm.intro')}
        </Text>
      )}

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.code')}</Table.Th>
            <Table.Th>{t('registries.name')}</Table.Th>
            <Table.Th>{t('registries.dataType')}</Table.Th>
            <Table.Th>{t('registries.required')}</Table.Th>
            <Table.Th>{t('registries.keyField')}</Table.Th>
            <Table.Th>{t('registries.lookup')}</Table.Th>
            <Table.Th>{t('registries.unit')}</Table.Th>
            <Table.Th>{t('fieldRoles.label')}</Table.Th>
            {hasLevels && <Table.Th>{t('registries.fieldForm.level')}</Table.Th>}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {/* ⚠ Without this row a registry without fields is bare table headings
              that read as "still loading". */}
          {definition.fields.length === 0 && newFields.length === 0 && (
            <Table.Tr data-registry-fields-empty="">
              <Table.Td colSpan={hasLevels ? 9 : 8}>
                <Text size="sm" c="dimmed">
                  {t('registries.noFields')}
                </Text>
              </Table.Td>
            </Table.Tr>
          )}
          {shown.map((field) => (
            <Table.Tr key={field.id}>
              <Table.Td>
                <Group gap="xs" wrap="nowrap">
                  {onOpenField === undefined ? (
                    field.code
                  ) : (
                    <Anchor component="button" type="button" size="sm" onClick={() => onOpenField(field.code)}>
                      {field.code}
                    </Anchor>
                  )}
                  {field.isRetired === true && (
                    <Badge size="xs" variant="light" color="gray">
                      {t('registries.field.retired')}
                    </Badge>
                  )}
                </Group>
              </Table.Td>
              <Table.Td>{localized(field.nameL10n)}</Table.Td>
              <Table.Td>{field.dataType}</Table.Td>
              <Table.Td>{field.isRequired ? t('registries.yes') : '—'}</Table.Td>
              <Table.Td>{field.isScopeField ? t('registries.yes') : '—'}</Table.Td>
              <Table.Td>{nameOf(registryOptions, field.lookupRegistryDefId)}</Table.Td>
              <Table.Td>{nameOf(unitOptions, field.unitId)}</Table.Td>
              <Table.Td>
                <FieldRoleCell
                  field={field}
                  edited={roleEdits[field.id]}
                  onChange={canEdit && field.isRetired !== true ? onChangeRole : undefined}
                />
              </Table.Td>
              {hasLevels && (
                <Table.Td>
                  {canEdit && onChangeLevel !== undefined && field.isRetired !== true ? (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.fieldLevelFor', { field: field.code })}
                      value={field.id in levelEdits ? (levelEdits[field.id] ?? '') : (field.levelCode ?? '')}
                      data={[{ value: '', label: t('registries.fieldForm.levelAll') }, ...levelOptions]}
                      onChange={(next) => { if (next !== null) onChangeLevel(field.id, next); }}
                    />
                  ) : (
                    (levelOptions.find((option) => option.value === field.levelCode)?.label ?? t('registries.fieldForm.levelAll'))
                  )}
                </Table.Td>
              )}
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>

      {/* ⚠ Only NEW fields — the form is editable. An existing field in the table above stays text, not
          an input: D2-202 concerns exactly them. */}
      {newFields.map((draft, index) => (
        <RegistryFieldForm
          key={`new-${index}`}
          definition={definition}
          draft={draft}
          index={index}
          otherNew={newFields}
          canEdit={canEdit}
          mayBeRequired={mayBeRequired}
          registryOptions={registryOptions}
          unitOptions={unitOptions}
          levelOptions={levelOptions}
          onChange={(field) => onChangeField(index, field)}
          onRemove={() => {
            focus.removed();
            onRemoveField(index);
          }}
        />
      ))}

      {newFields.some((draft) => !isFieldComplete(draft, mayBeRequired)) && (
        <Text size="xs" c="dimmed">
          {t('registries.fieldIncomplete')}
        </Text>
      )}
    </Stack>
  );
}

/**
 * Registry relations (`FR-8.4`).
 *
 * ⚠ Relations are **computed**, not declared: the table `cfg.RegistryRelationDef`
 * does not exist in the schema (`Q-027`). So the label speaks of what is in the data, not
 * of what someone intended: an `Association` with zero relations will not appear here
 * at all, which is more honest than an empty row "configured but not filled".
 */
/** What to do with a published relation that is no longer needed: a required field does not accept an empty value. */
function unneededRelationHints(definition: RegistryDefinitionDto): string[] {
  const linked = new Set(definition.relations.map((relation) => relation.fieldCode));
  const fields = definition.fields.filter((field) => linked.has(field.code));
  const codes = (required: boolean): string => fields.filter((field) => field.isRequired === required).map((field) => field.code).join(', ');
  const [optional, required] = [codes(false), codes(true)];

  return [
    ...(optional === '' ? [] : [t('registries.relationsLeaveEmptyHint', { fields: optional })]),
    ...(required === '' ? [] : [t('registries.relationsRequiredHint', { fields: required })]),
  ];
}

export function RegistryRelations({
  definition,
  canEdit = false,
  registryOptions = [],
  linkEdits = {},
  onChangeLink,
  newFields = [],
  entryCount = null,
  levelOptions = [],
  recordsPath,
  onAddRelation,
  onChangeField,
  onRemoveField,
}: {
  readonly definition: RegistryDefinitionDto;
  /** FR-8.12: whether the link target may be changed (`Registry.EditDefinition`). */
  readonly canEdit?: boolean;
  readonly registryOptions?: readonly { readonly value: string; readonly label: string }[];
  readonly linkEdits?: LinkEdits;
  readonly onChangeLink?: (fieldId: number, target: number | null) => void;
  /** New fields of this session, the same drafts as on the Fields tab; the links among them are shown here. */
  readonly newFields?: readonly FieldDraft[];
  readonly entryCount?: number | null;
  readonly levelOptions?: readonly { value: string; label: string }[];
  /** Where the records of this registry are edited. */
  readonly recordsPath?: string;
  /** Adds a new link field; without it there is no «Add relation». */
  readonly onAddRelation?: () => void;
  readonly onChangeField?: (index: number, field: FieldDraft) => void;
  readonly onRemoveField?: (index: number) => void;
}): JSX.Element {
  const added = newFields.map((draft, index) => ({ draft, index })).filter(({ draft }) => draft.dataType === 'Lookup');
  const focus = useListFocus(added.length);
  const mayAdd = canEdit && onAddRelation !== undefined;

  const heading = (
    <Group justify="space-between" align="center">
      <Title order={2} size="h5">
        {t('registries.tabRelations')}
      </Title>
      {mayAdd && (
        <Button
          ref={focus.addButton}
          variant="default"
          onClick={() => {
            focus.added();
            onAddRelation();
          }}
        >
          {t('registries.addRelation')}
        </Button>
      )}
    </Group>
  );

  // FR-8.12 (ent5 P3-6): non-key `Lookup` fields WITHOUT a link target have no relation — they are not in
  // `relations`, so after "remove the link" and saving there would be nowhere to bring the target back from.
  const unlinked = definition.fields.filter(
    (f) => f.dataType === 'Lookup' && f.lookupRegistryDefId === null && !f.isScopeField
      && !definition.relations.some((r) => r.fieldCode === f.code),
  );

  // A relation is a `Lookup` field, so a new one is the draft of such a field, saved and published with the others.
  const forms = added.length > 0 && onChangeField !== undefined && onRemoveField !== undefined && (
    <>
      {added.map(({ draft, index }) => (
        <RegistryFieldForm
          key={`new-${String(index)}`}
          definition={definition}
          draft={draft}
          index={index}
          otherNew={newFields}
          canEdit={canEdit}
          mayBeRequired={entryCount === 0}
          registryOptions={registryOptions}
          unitOptions={[]}
          levelOptions={levelOptions}
          linkOnly
          onChange={(field) => onChangeField(index, field)}
          onRemove={() => {
            focus.removed();
            onRemoveField(index);
          }}
        />
      ))}
      <Text size="xs" c="dimmed">
        {added.some(({ draft }) => !isFieldComplete(draft, entryCount === 0))
          ? t('registries.fieldIncomplete')
          : t('registries.newRelationHint')}
      </Text>
    </>
  );

  if (definition.relations.length === 0 && unlinked.length === 0 && Object.keys(linkEdits).length === 0) {
    return (
      <Stack gap="xs" ref={focus.container}>
        {heading}
        {added.length === 0 && (
          <>
            <Text c="dimmed">{t('registries.noRelations')}</Text>
            {/* ⚠ Without this row an empty tab read as "the feature was not finished". */}
            <Text size="xs" c="dimmed">
              {mayAdd ? t('registries.relationsEmptyAdd') : t('registries.tabHint.relationsEmpty')}
            </Text>
          </>
        )}
        {forms}
      </Stack>
    );
  }

  return (
    <Stack gap="xs" ref={focus.container}>
      {heading}
      <Text size="xs" c="dimmed">
        {t('registries.relationsHint')}
      </Text>
      {canEdit && (
        <Text size="xs" c="dimmed">
          {[t('registries.relationsEditHint'), t('registries.relationsRemoveHint'), ...unneededRelationHints(definition), ''].join(' ')}
          {recordsPath !== undefined && (
            <Anchor component={Link} to={recordsPath} size="xs">
              {t('registries.relationsOpenRecords')}
            </Anchor>
          )}
        </Text>
      )}

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.relationKind')}</Table.Th>
            <Table.Th>{t('registries.field')}</Table.Th>
            <Table.Th>{t('registries.target')}</Table.Th>
            <Table.Th>{t('registries.relationSource')}</Table.Th>
            <Table.Th>{t('registries.links')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {definition.relations.map((relation) => (
            <Table.Tr key={`${relation.kind}:${relation.fieldCode ?? relation.linkKind ?? ''}`}>
              <Table.Td>
                <Badge variant="light">{relation.kind}</Badge>
              </Table.Td>
              <Table.Td>{relation.fieldCode ?? '—'}</Table.Td>
              <Table.Td>
                {(() => {
                  // ⚠ Only the link/hierarchy of an existing NON-key field is edited: composition and
                  // association are immutable, the key is part of the business key. The server would refuse otherwise too.
                  const field = definition.fields.find((f) => f.code === relation.fieldCode);
                  if (
                    !canEdit || onChangeLink === undefined || field === undefined
                    || relation.kind === 'Composition' || relation.kind === 'Association'
                    || field.isScopeField
                  ) {
                    return relation.targetRegistryCode ?? relation.linkKind ?? '—';
                  }
                  const current = field.id in linkEdits ? linkEdits[field.id] : relation.targetRegistryDefId;
                  // ⛔ AN-94 (L5-08): the server does NOT return the Id or the code of a FORBIDDEN target registry — both `null`, although
                  // a relation exists (a `relations` row exists only for a field with a target). This is not "target not set" (old fields without
                  // a target are separate `unlinked` rows below): there is nothing to change, and the label "choose a registry" would lie.
                  if (
                    !(field.id in linkEdits)
                    && relation.targetRegistryDefId === null
                    && relation.targetRegistryCode === null
                  ) {
                    return (
                      <Text size="sm" c="dimmed" data-relation-target-hidden={field.code}>
                        {t('registries.relationTargetHidden')}
                      </Text>
                    );
                  }
                  // ⚠ The registry list is still loading or was not read: without the current target option `Select`
                  // would show "—", i.e. "no relation", although there is one.
                  const known = current == null || registryOptions.some((o) => o.value === String(current));
                  const options = known
                    ? registryOptions
                    : [
                        ...registryOptions,
                        {
                          value: String(current),
                          label: current === relation.targetRegistryDefId && relation.targetRegistryCode != null
                            ? relation.targetRegistryCode
                            : `#${String(current)}`,
                        },
                      ];
                  // ⚠ A Lookup field without a target (old data before ent6 R1): without a label the choice stayed
                  // empty and unexplained. The label is a disabled option, it cannot be chosen again.
                  const missing = current === null || current === undefined;
                  return (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.relationTargetFor', { field: field.code })}
                      error={missing}
                      value={missing ? '' : String(current)}
                      // ⛔ ent6 R1: there is no "—" (remove the target) here: a Lookup field without a target accepted an entry of
                      // ANY registry, and the server does not accept such a state (`lookupTargetUnknown`).
                      // `options` = the list + the current target, if the list does not contain it yet.
                      data={
                        missing
                          ? [{ value: '', label: t('registries.relationTargetMissing'), disabled: true }, ...options]
                          : options
                      }
                      onChange={(next) => {
                        if (next !== null && next !== '') {
                          onChangeLink(field.id, Number(next));
                        }
                      }}
                    />
                  );
                })()}
              </Table.Td>
              <Table.Td>
                {relation.fieldCode === null ? t('registries.relationSource.data') : t('registries.relationSource.field')}
              </Table.Td>
              <Table.Td>{relation.linkCount ?? '—'}</Table.Td>
            </Table.Tr>
          ))}
          {unlinked.map((field) => {
            const current = field.id in linkEdits ? linkEdits[field.id] : null;
            return (
              <Table.Tr key={`unlinked:${field.code}`} data-unlinked-lookup={field.code}>
                <Table.Td>
                  <Badge variant="light" color="gray">Lookup</Badge>
                </Table.Td>
                <Table.Td>{field.code}</Table.Td>
                <Table.Td>
                  {!canEdit || onChangeLink === undefined ? (
                    '—'
                  ) : (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.relationTargetFor', { field: field.code })}
                      value={current === null || current === undefined ? '' : String(current)}
                      data={[{ value: '', label: '—' }, ...registryOptions]}
                      onChange={(next) => {
                        if (next !== null) onChangeLink(field.id, next === '' ? null : Number(next));
                      }}
                    />
                  )}
                </Table.Td>
                <Table.Td>{t('registries.relationSource.field')}</Table.Td>
                <Table.Td>—</Table.Td>
              </Table.Tr>
            );
          })}
        </Table.Tbody>
      </Table>

      {forms}
    </Stack>
  );
}

/**
 * The condition of a rule. ⛔ If the server writes it from the parameters, it is read-only: what is typed over it would be replaced without a
 * word. The number that people do change is offered beside it.
 */
function RuleCondition({
  rule,
  canEdit,
  isSumOpen,
  limitOf,
  onChange,
}: {
  readonly rule: RuleDraft;
  readonly canEdit: boolean;
  /** The form "Sum of the parts" is open: it replaces what would be typed here. */
  readonly isSumOpen: boolean;
  /** The sum of which the limit of an incomplete sum is read. */
  readonly limitOf: IncompleteSum;
  readonly onChange: (rule: RuleDraft) => void;
}): JSX.Element {
  const sum = sumRuleParameters(rule);
  if (sum === null) {
    return (
      <TextInput
        size="xs"
        flex={1}
        label={t('registries.expression')}
        description={
          !hasLostParameters(rule)
            ? undefined
            : canEdit
              ? t('registries.rules.lostParameters')
              : t('registries.rules.lostParametersRead')
        }
        value={rule.expression}
        disabled={!canEdit || isSumOpen}
        error={canEdit && !canFire(rule) ? t('registries.ruleIncomplete') : undefined}
        onChange={(event) => onChange({ ...rule, expression: event.currentTarget.value })}
      />
    );
  }

  // Nothing reads the limit of another sum: it is not offered there. A wrong one stops the save, so it has to be seen all the same.
  const isLimitRead = readsIncompleteBelow(sum, limitOf);
  const isLimitTaken = isIncompleteBelow(sum);
  return (
    <>
      <TextInput
        size="xs"
        flex={1}
        label={t('registries.expression')}
        description={
          canEdit
            ? t('registries.rules.fromParameters', { child: sum.child, field: sum.field, target: sum.target })
            : t('registries.rules.fromParametersRead', { child: sum.child, field: sum.field, target: sum.target })
        }
        value={rule.expression}
        disabled={!canEdit || isSumOpen}
        readOnly
      />
      <DecimalInput
        size="xs"
        w={150}
        label={t('registries.rules.tolerance')}
        value={sum.tolerance}
        disabled={!canEdit || isSumOpen}
        error={canEdit && !isTolerance(sum.tolerance) ? t('registries.rules.badTolerance') : undefined}
        onValueChange={(next) => onChange(withTolerance(rule, next))}
      />
      {(isLimitRead || !isLimitTaken) && (
        <DecimalInput
          size="xs"
          w={260}
          label={t('registries.rules.incompleteBelow')}
          description={isLimitRead ? t('registries.rules.incompleteBelowHint') : undefined}
          value={sum.incompleteBelow}
          disabled={!canEdit || isSumOpen}
          error={canEdit && !isLimitTaken ? t('registries.rules.badIncompleteBelow', { target: sum.target }) : undefined}
          onValueChange={(next) => onChange(withIncompleteBelow(rule, next))}
        />
      )}
    </>
  );
}

/**
 * Registry rules editor — **four kinds** (`H-10`).
 *
 * ⛔ The rule kind is chosen only at creation: the parameters and predicate mean
 * something different for each kind, and changing the kind with saved parameters would give
 * a rule that is syntactically whole and checks something else. The server rejects this;
 * the form does not show a choice where there is none.
 *
 * ⚠ A disabled rule stays in the list. A rule that once applied is the only
 * explanation of why existing entries look the way they do, and hiding it
 * would leave the administrator without an answer.
 */
export function RegistryRules({
  rules,
  sums,
  canEdit,
  onChange,
  onAdd,
}: {
  readonly rules: readonly RuleDraft[];
  /** The registry of the rules (what a sum rule can add up are its parts) and the open forms. Without it nothing is offered. */
  readonly sums?: {
    readonly registryId: number;
    /** The sum of which the limit of an incomplete sum is read; absent - of none. */
    readonly limitOf?: IncompleteSum | undefined;
    readonly forms: SumForms;
    /** The values of the form of a rule; `null` - it is closed. */
    readonly onChange: (index: number, values: SumRuleParameters | null) => void;
  };
  readonly canEdit: boolean;
  readonly onChange: (index: number, rule: RuleDraft) => void;
  readonly onAdd: () => void;
}): JSX.Element {
  const focus = useListFocus(rules.length);

  return (
    <Stack gap="xs" ref={focus.container}>
      <Group justify="space-between" align="center">
        <Title order={2} size="h5">
          {t('registries.tabRules')}
        </Title>
        {canEdit && (
          <Button
            ref={focus.addButton}
            variant="default"
            onClick={() => {
              focus.added();
              onAdd();
            }}
          >
            {t('registries.addRule')}
          </Button>
        )}
      </Group>

      {/* ⛔ The label names the number "four" directly: a list in which someone
          sees a fifth kind is exactly the defect `H-10` guards against. */}
      <Text size="xs" c="dimmed">
        {t('registries.rulesHint')}
      </Text>
      <Text size="xs" c="dimmed">
        {t('registries.tabHint.rulesExample')}
      </Text>

      {rules.length === 0 && <Text c="dimmed">{t('registries.noRules')}</Text>}

      {rules.map((rule, index) => {
        const form = sums?.forms[index];
        return (
          <Stack key={rule.id ?? `new-${index}`} gap="xs">
            <FieldRow wrap="nowrap" data-focus-row="">
              <TextInput
                size="xs"
                miw={160}
                label={t('registries.ruleCode')}
                value={rule.code}
                disabled={!canEdit || rule.id !== null}
                error={canEdit && sumRuleParameters(rule) !== null && rule.code.trim() === '' ? t('registries.rules.codeRequired') : undefined}
                onChange={(event) => onChange(index, { ...rule, code: event.currentTarget.value })}
              />

              {rule.id === null ? (
                <Select
                  allowDeselect={false}
                  size="xs"
                  miw={150}
                  label={t('registries.ruleKind')}
                  value={rule.ruleKind}
                  data={[...RuleKinds]}
                  onChange={(next) => {
                    if (next !== null) onChange(index, { ...rule, ruleKind: next });
                  }}
                />
              ) : (
                <FieldRowActions size="xs">
                  <Badge variant="light">{rule.ruleKind}</Badge>
                </FieldRowActions>
              )}

              <RuleCondition
                rule={rule}
                canEdit={canEdit}
                isSumOpen={form !== undefined}
                limitOf={sums?.limitOf ?? null}
                onChange={(next) => onChange(index, next)}
              />

              <Select
                allowDeselect={false}
                size="xs"
                miw={120}
                label={t('registries.severity')}
                value={rule.severity}
                data={[...Severities]}
                disabled={!canEdit}
                onChange={(next) => { if (next !== null) onChange(index, { ...rule, severity: next }); }}
              />

              <FieldRowActions size="xs">
                <Checkbox
                  label={t('registries.ruleActive')}
                  checked={rule.isActive}
                  disabled={!canEdit}
                  onChange={(event) => onChange(index, { ...rule, isActive: event.currentTarget.checked })}
                />
              </FieldRowActions>
            </FieldRow>
            <TextInput
              size="xs"
              label={t('registries.rules.message')}
              description={
                <>
                  {t('registries.rules.messageHint')}
                  {/* A saved rule without a message: the save is not stopped, so it is no error of the field. */}
                  {canEdit && hasRuleMessage(rule) && !saysWhatIsWrong(rule) && (
                    <Text span display="block" size="xs" c="var(--ecr-warning)">
                      {t('registries.rules.messageRequired')}
                    </Text>
                  )}
                </>
              }
              placeholder={localized({ values: rule.otherMessages ?? null })}
              value={rule.message}
              disabled={!canEdit}
              error={canEdit && !hasRuleMessage(rule) ? t('registries.rules.messageRequired') : undefined}
              onChange={(event) => onChange(index, { ...rule, message: event.currentTarget.value })}
            />
            {canEdit && sums !== undefined && rule.ruleKind === 'Expression' && (
              form !== undefined ? (
                <SumRuleForm
                  rule={rule}
                  registryId={sums.registryId}
                  values={form}
                  onValues={(next) => sums.onChange(index, next)}
                  onApply={(next) => {
                    onChange(index, next);
                    sums.onChange(index, null);
                  }}
                  onCancel={() => sums.onChange(index, null)}
                />
              ) : (
                <Button
                  size="xs"
                  variant="subtle"
                  style={{ alignSelf: 'start' }}
                  aria-label={`${t('registries.rules.chooseSum')}: ${rule.code}`}
                  onClick={() => sums.onChange(index, sumRuleParameters(rule) ?? { child: '', field: '', target: '', tolerance: '', incompleteBelow: '' })}
                >
                  {t('registries.rules.chooseSum')}
                </Button>
              )
            )}
          </Stack>
        );
      })}
    </Stack>
  );
}

/**
 * Mapping: where the field value comes from (`FR-8.11`).
 *
 * ⛔ Read-only. A mapping is created on the source screen, where a list of
 * tags is next to it; here it is needed to answer the question "where does this
 * field come from" — without it a field filled by an external system looks ordinary,
 * and editing it is pointless.
 *
 * ⚠ BOTH units are shown: a mismatch between the source unit and the target one is
 * "the most frequent source of silent discrepancies in numbers" (`FR-16.9`).
 */
export function RegistryMappings({
  definition,
}: {
  readonly definition: RegistryDefinitionDto;
}): JSX.Element {
  if (definition.mappings.length === 0) {
    return (
      <Stack gap="xs">
        <Title order={2} size="h5">
          {t('registries.tabMapping')}
        </Title>
        <Text c="dimmed">{t('registries.noMappings')}</Text>
      </Stack>
    );
  }

  return (
    <Stack gap="xs">
      <Title order={2} size="h5">
        {t('registries.tabMapping')}
      </Title>

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.field')}</Table.Th>
            <Table.Th>{t('registries.source')}</Table.Th>
            <Table.Th>{t('registries.sourceField')}</Table.Th>
            <Table.Th>{t('registries.transform')}</Table.Th>
            <Table.Th>{t('registries.units')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {definition.mappings.map((mapping) => (
            <Table.Tr key={mapping.fieldMapId}>
              <Table.Td>{mapping.fieldCode}</Table.Td>
              <Table.Td>{mapping.sourceCode}</Table.Td>
              <Table.Td>{mapping.sourceField}</Table.Td>
              <Table.Td>{mapping.transformCode ?? '—'}</Table.Td>
              <Table.Td>
                {(mapping.sourceUnitCode ?? '—') + ' → ' + (mapping.targetUnitCode ?? '—')}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

/**
 * Registry description history (`FR-8.12`).
 *
 * ⛔ The REASON is shown, not a diagnostic diff. The question this screen
 * answers is "why did this field appear here", and the answer is written by the author
 * of the change, not by the system. The `oldJson`/`newJson` snapshots stay in the log for
 * investigation, but on screen they would crowd out the only thing that is readable.
 *
 * ⚠ The author is shown by NAME, not by a bare `changedByUserId` (a sibling fix
 * to what was already skipped in `AuditPage.tsx`): a number by itself
 * answers "who did this" to nobody except whoever keeps the
 * user table in their head. The `userId → displayName` map is built by the page
 * (`RegistryConstructorPage.tsx`, a separate `/api/v1/users` request) — this
 * component stays pure and does not know where the map came from.
 *
 * ⛔ An empty map does NOT crash and does not hide the row: the right to read the user
 * list (`Security.ManageUsers`) is a DIFFERENT right from `Registry.View`, and
 * a viewer without it must still see THIS history entry — just without
 * the author name, with a bare identifier and an "unresolved" badge. The same applies
 * when the user was deleted and is not on the first page of the list.
 */
export function RegistryHistory({
  entries,
  part,
  userNames,
  usersResolved,
}: {
  readonly entries: readonly RegistryHistoryEntryDto[];

  /** The list is a part (the newest changes); absent - whole. */
  readonly part?: ListPart | null | undefined;

  /** Map `userId → displayName` — built by the page from the `/api/v1/users` response. */
  readonly userNames: ReadonlyMap<number, string>;

  /**
   * Whether the user list request has already FINISHED (with success or refusal, including
   * `403`).
   *
   * ⚠ While it is still running, we do NOT show the "unresolved" badge: the map is empty
   * during loading too, and without this flag the badge would flash for a moment
   * even for someone who HAS the right — and vanish as soon as the response arrives.
   */
  readonly usersResolved: boolean;
}): JSX.Element {
  if (entries.length === 0) {
    return (
      <Stack gap="xs">
        <Title order={2} size="h5">
          {t('registries.tabHistory')}
        </Title>
        <Text c="dimmed">{t('registries.noHistory')}</Text>
      </Stack>
    );
  }

  return (
    <Stack gap="xs">
      <Title order={2} size="h5">
        {t('registries.tabHistory')}
      </Title>

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.changedAt')}</Table.Th>
            <Table.Th>{t('registries.operation')}</Table.Th>
            <Table.Th>{t('registries.reason')}</Table.Th>
            <Table.Th>{t('registries.author')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {entries.map((entry) => (
            <Table.Tr key={`${entry.changedAt}:${entry.operation}`}>
              {/* WITHOUT `dateOnly`: `changedAt` is the MOMENT of the change in UTC
                  (`RegistryHistoryEntryDto`, `Format: date-time`), and the hour
                  here is not decoration. The question asked of this column is
                  "which of the two description edits was later"; a calendar day does not
                  answer it, because registry description edits come
                  in batches within one day.

                  ⚠ `precise` is NOT set either: the second decides
                  nothing here — the row key is `changedAt:operation` anyway, and two
                  edits within one minute differ by operation and reason, not
                  by the second. Extra precision on screen reads as
                  importance (see `TimestampProps.precise`). The exact value
                  is not lost — it is in `dateTime`. */}
              <Table.Td>
                <Timestamp value={entry.changedAt} />
              </Table.Td>
              <Table.Td>{entry.operation}</Table.Td>
              <Table.Td>{entry.changeReason ?? '—'}</Table.Td>
              <Table.Td>
                <HistoryAuthor
                  userId={entry.changedByUserId}
                  userNames={userNames}
                  usersResolved={usersResolved}
                />
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <ListPartNote part={part} />
    </Stack>
  );
}

/**
 * One cell of the history entry author — the name, or a bare identifier and
 * a badge when the name is unresolved (`RegistryHistory` above).
 */
function HistoryAuthor({
  userId,
  userNames,
  usersResolved,
}: {
  readonly userId: number;
  readonly userNames: ReadonlyMap<number, string>;
  readonly usersResolved: boolean;
}): JSX.Element {
  const name = userNames.get(userId);
  if (name !== undefined) return <>{name}</>;

  // The user list request is still running: show the bare identifier WITHOUT
  // the badge — otherwise "unresolved" would flash for a moment for everyone who
  // has the right.
  if (!usersResolved) return <>{userId}</>;

  return (
    <Group gap="xs" wrap="nowrap">
      <Text span>{userId}</Text>
      <Badge size="xs" variant="light" color="gray">
        {t('registries.userUnresolved')}
      </Badge>
    </Group>
  );
}



