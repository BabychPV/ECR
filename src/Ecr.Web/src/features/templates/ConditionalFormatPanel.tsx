import { useEffect, useRef, useState, type JSX } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Alert,
  Box,
  Button,
  ColorInput,
  Divider,
  Group,
  Loader,
  Select,
  Stack,
  Switch,
  Text,
  TextInput,
  useComputedColorScheme,
} from '@mantine/core';
import type { TemplateHeaderGroupDto } from '@/api/types';
import { useListFocus } from '@/shared/a11y/focusHooks';
import { t } from '@/shared/i18n';
import { themeSurface } from '@/shared/theme/theme';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import {
  ConditionOperators,
  emptyRule,
  firstMatchingRule,
  operandCount,
  isScopedWire,
  ruleFromWire,
  ruleToWire,
  whyRuleIncomplete,
  type ConditionOperator,
  type ConditionalRule,
} from './conditionalFormat';
import {
  conditionalFormatsKey,
  getConditionalFormats,
  isStaleConditionalFormats,
  saveConditionalFormats,
  type ConditionalFormatRuleDto,
  type ConditionalFormatSet,
} from './conditionalFormatApi';
import { cellLook } from './tablePreviewModel';
import { templateColumnTitles, titleText } from './templateColumnTitles';

/**
 * The operator label. ⚠ Each key is a literal, without a template string: the guard
 * `EndpointCoverageTests` checks that every catalog key is visible in the code.
 */
function operatorLabel(operator: ConditionOperator): string {
  switch (operator) {
    case 'gt':
      return t('conditionalFormat.op.gt');
    case 'ge':
      return t('conditionalFormat.op.ge');
    case 'lt':
      return t('conditionalFormat.op.lt');
    case 'le':
      return t('conditionalFormat.op.le');
    case 'eq':
      return t('conditionalFormat.op.eq');
    case 'ne':
      return t('conditionalFormat.op.ne');
    case 'between':
      return t('conditionalFormat.op.between');
    case 'empty':
      return t('conditionalFormat.op.empty');
    case 'notEmpty':
      return t('conditionalFormat.op.notEmpty');
  }
}

/** The version rules query key: the editor of every table reads the same set. */
const rulesKey = conditionalFormatsKey;

/**
 * The draft baseline: the rules of THIS table, the rules of the other columns of the version
 * (`PUT` replaces the VERSION set entirely — they must be sent back unchanged) and
 * the set version the edit started from (`If-Match`).
 */
interface Seed {
  readonly own: readonly ConditionalRule[];
  readonly others: readonly ConditionalFormatRuleDto[];
  readonly etag: string | null;
  /**
   * The original set order: `'own'` — the place of this table's rule, otherwise — a foreign/scoped rule as it was.
   * The order among the rules of one column is their priority (Ordinal), so `PUT` must keep it.
   */
  readonly layout: readonly ('own' | ConditionalFormatRuleDto)[];
}

/**
 * The set for `PUT`: foreign rules and rules with a scope — in their places, the table's own rules — in their
 * slots by order (new ones — at the end). Without this the foreign/scoped rules would go BEFORE the column's own rules
 * and quietly change the priority (P2-3, CELL-STYLE L6).
 */
export function mergeForSave(
  layout: Seed['layout'],
  own: readonly ConditionalRule[],
): ConditionalFormatRuleDto[] {
  const queue = own.map(ruleToWire);
  const result: ConditionalFormatRuleDto[] = [];

  for (const slot of layout) {
    if (slot === 'own') {
      const next = queue.shift();
      if (next !== undefined) result.push(next);
    } else {
      result.push(slot);
    }
  }

  return [...result, ...queue];
}

/**
 * @param versionCodes codes of ALL version columns (L9-22). A rule of a code the version does not have (the column was deleted)
 *   is an "orphan": sending it back would block saving the whole version set. Without it (`null`)
 *   no cutoff is done.
 */
export function seedOf(
  set: ConditionalFormatSet,
  codes: ReadonlySet<string>,
  versionCodes: ReadonlySet<string> | null = null,
): Seed {
  const own: ConditionalRule[] = [];
  const others: ConditionalFormatRuleDto[] = [];
  const layout: ('own' | ConditionalFormatRuleDto)[] = [];

  for (const wire of set.rules) {
    // ⛔ L6 (P1-1): a rule with a scope (`"*"` — "all table columns" — is not a column code; table/rows/source) is NOT
    // an "orphan": a filter by column codes would silently drop it, while PUT replaces the set entirely. Scope orphans
    // (a deleted table/column/row) are dropped by the server.
    const scoped = isScopedWire(wire);
    if (!scoped && versionCodes !== null && !versionCodes.has(wire.columnCode) && !codes.has(wire.columnCode)) {
      continue;
    }

    const rule = codes.has(wire.columnCode) ? ruleFromWire(wire) : null;
    // ⚠ A rule with an unknown operator is not lost: it goes back as it was.
    if (rule === null) {
      others.push(wire);
      layout.push(wire);
    } else {
      own.push(rule);
      layout.push('own');
    }
  }

  return { own, others, etag: set.etag, layout };
}

/** The canonical view of the table set: what will go to the server. */
function canonical(rules: readonly ConditionalRule[]): string {
  return JSON.stringify(rules.map(ruleToWire));
}

/**
 * Conditional formatting of a template table (`FR-2.7`).
 *
 * The rules are read and saved on the server (`conditionalFormatApi.ts`), and
 * checked on a sample value by the same `firstMatchingRule` that the document
 * grid applies them with.
 *
 * ⛔ `PUT` replaces the VERSION set, while the editor is open for ONE table: the rules
 * of the other columns are sent back as they were read (`Seed.others`).
 *
 * ⛔ The set version (`If-Match`) is the one this draft started from. A `409`
 * refusal (someone saved rules after opening): the set is re-read, the draft
 * stays, above the buttons — an explanation and "Discard my changes"; the next
 * "Save" is a conscious replacement of someone else's rules. The same pattern as
 * `GrantsPanel.tsx`.
 *
 * ⚠ A lazy chunk: the version page loads it only when the dialog is opened.
 */
export function ConditionalFormatPanel({
  templateVersionId,
  columns,
  headerGroups,
  canEdit,
  versionColumnCodes,
}: {
  readonly templateVersionId: number;
  /** Codes of all version columns (L9-22): rules of other codes — "orphans" — do not go back to the server. */
  readonly versionColumnCodes?: readonly string[] | undefined;
  /** Table columns: code and label, and the group of headers they stand under. */
  readonly columns: readonly { readonly code: string; readonly label: string; readonly headerGroupId?: number | null | undefined }[];
  /** The groups of the table: told beside a name, or the columns of all months would read alike. */
  readonly headerGroups?: readonly TemplateHeaderGroupDto[] | undefined;
  /** The version draft and the `Template.Edit` right; otherwise — view only. */
  readonly canEdit: boolean;
}): JSX.Element {
  const firstColumn = columns[0]?.code ?? '';
  const queryClient = useQueryClient();
  const [seed, setSeed] = useState<Seed | null>(null);
  const [rules, setRules] = useState<readonly ConditionalRule[]>([]);
  const [conflict, setConflict] = useState(false);
  const [sampleColumn, setSampleColumn] = useState(firstColumn);
  const [sample, setSample] = useState('');
  const scheme = useComputedColorScheme('light');

  const focus = useListFocus(rules.length);

  const codes = new Set(columns.map((column) => column.code));
  const versionKey = versionColumnCodes === undefined ? null : versionColumnCodes.join('\u001f');
  const versionCodes = versionColumnCodes === undefined ? null : new Set(versionColumnCodes);
  const dirty = seed !== null && canonical(rules) !== canonical(seed.own);

  // ⚠ A snapshot for the effect: it reads the current draft, not the one at declaration time.
  const latest = useRef({ rules, dirty, seed });
  useEffect(() => {
    latest.current = { rules, dirty, seed };
  });

  const loaded = useQuery({
    queryKey: rulesKey(templateVersionId),
    queryFn: () => getConditionalFormats(templateVersionId),
  });

  const columnKey = columns.map((column) => column.code).join('\u001f');

  /*
   * ⛔ The server response fills the draft only when there is nothing in it
   * to lose: not yet filled or not changed. A changed draft is NOT overwritten by a background
   * re-request (window focus, invalidation).
   */
  useEffect(() => {
    if (loaded.data === undefined) return;

    const next = seedOf(
      loaded.data,
      new Set(columnKey.split('\u001f')),
      versionKey === null ? null : new Set(versionKey.split('\u001f')),
    );
    if (latest.current.seed !== null && latest.current.dirty) return;

    setSeed(next);
    setRules(next.own);
    setConflict(false);
  }, [loaded.data, columnKey, versionKey]);

  const save = useMutation({
    mutationFn: (next: { own: readonly ConditionalRule[]; base: Seed }) =>
      saveConditionalFormats(
        templateVersionId,
        mergeForSave(next.base.layout, next.own),
        next.base.etag,
      ),
    onSuccess: (saved) => {
      // ⚠ The saved becomes the new baseline BEFORE the re-read — otherwise the draft
      // would stay "changed" until the background request arrives.
      const next = seedOf(saved, codes, versionCodes);
      setSeed(next);
      setRules(next.own);
      setConflict(false);
      queryClient.setQueryData(rulesKey(templateVersionId), saved);
      showDone(t('conditionalFormat.saved'));
    },
    onError: async (error) => {
      showApiError(error);
      if (!isStaleConditionalFormats(error)) return;

      // ⚠ Re-read the set, but do NOT touch the draft: it is the person's work.
      // If the re-read failed — the refusal is shown by `ErrorAlert` above the editor (the query state), and
      // the draft stays in place.
      let fresh: ConditionalFormatSet;
      try {
        fresh = await queryClient.fetchQuery({
          queryKey: rulesKey(templateVersionId),
          queryFn: () => getConditionalFormats(templateVersionId),
          staleTime: 0,
        });
      } catch {
        return;
      }
      const next = seedOf(fresh, codes, versionCodes);
      setSeed(next);
      setConflict(canonical(latest.current.rules) !== canonical(next.own));
    },
  });

  if (loaded.isPending) return <Loader size="sm" aria-label={t('common.loading')} />;
  /*
   * ⛔ L9-26: a refusal INSTEAD of the editor — only while there is no draft yet (the first read). A refusal
   * of a later re-read (window focus, re-read after `409`) leaves the data in the cache and the draft
   * in the state; before that `isError` hid the editor entirely together with unsaved rules and without "Retry".
   * Now — `ErrorAlert` above the editor, and the editor with the draft stays.
   */
  if (loaded.isError && seed === null) {
    return <ErrorAlert error={loaded.error} onRetry={() => void loaded.refetch()} />;
  }

  const update = (index: number, next: ConditionalRule): void =>
    setRules((previous) => previous.map((rule, i) => (i === index ? next : rule)));

  const incomplete = rules.some((rule) => whyRuleIncomplete(rule) !== null);
  const readOnly = !canEdit || save.isPending;
  const matched = firstMatchingRule(rules, sampleColumn, sample);
  const titles = templateColumnTitles(columns.map((column) => ({ ...column, header: column.label })), headerGroups);
  const columnOptions = columns.map((column) => ({ value: column.code, label: titleText(titles.get(column.code)) }));
  const operatorOptions = ConditionOperators.map((operator) => ({
    value: operator,
    label: operatorLabel(operator),
  }));

  return (
    <Stack gap="sm" ref={focus.container}>
      {loaded.isError && <ErrorAlert error={loaded.error} onRetry={() => void loaded.refetch()} />}

      {!canEdit && (
        <Alert data-testid="conditional-format-read-only">
          {t('conditionalFormat.readOnly')}
        </Alert>
      )}

      {rules.length === 0 && (
        <Text size="sm" c="dimmed">
          {t('conditionalFormat.none')}
        </Text>
      )}

      {rules.map((rule, index) => {
        const blocker = whyRuleIncomplete(rule);
        const operands = operandCount(rule.operator);
        const position = index + 1;

        return (
          <Box
            key={index}
            role="group"
            aria-label={t('conditionalFormat.rule', { position })}
            data-focus-row=""
          >
            <Group grow align="flex-start">
              <Select
                label={t('conditionalFormat.column')}
                data={columnOptions}
                value={rule.columnCode === '' ? null : rule.columnCode}
                allowDeselect={false}
                disabled={readOnly}
                onChange={(value) => update(index, { ...rule, columnCode: value ?? '' })}
              />
              <Select
                label={t('conditionalFormat.operator')}
                data={operatorOptions}
                value={rule.operator}
                allowDeselect={false}
                disabled={readOnly}
                onChange={(value) =>
                  update(index, { ...rule, operator: (value ?? 'gt') as ConditionOperator })
                }
              />
              {operands >= 1 && (
                <TextInput
                  label={t('conditionalFormat.value')}
                  value={rule.value}
                  disabled={readOnly}
                  error={blocker === 'Value' ? t('conditionalFormat.blocker.Value') : undefined}
                  onChange={(event) => update(index, { ...rule, value: event.currentTarget.value })}
                />
              )}
              {operands === 2 && (
                <TextInput
                  label={t('conditionalFormat.valueTo')}
                  value={rule.valueTo}
                  disabled={readOnly}
                  error={blocker === 'ValueTo' ? t('conditionalFormat.blocker.ValueTo') : undefined}
                  onChange={(event) => update(index, { ...rule, valueTo: event.currentTarget.value })}
                />
              )}
            </Group>
            <Group grow align="flex-end" mt="xs">
              <ColorInput
                label={t('styles.background')}
                format="hex"
                value={rule.backgroundHex}
                disabled={readOnly}
                onChange={(value) => update(index, { ...rule, backgroundHex: value })}
              />
              <ColorInput
                label={t('styles.foreground')}
                format="hex"
                value={rule.foregroundHex}
                disabled={readOnly}
                onChange={(value) => update(index, { ...rule, foregroundHex: value })}
              />
              <Switch
                label={t('styles.bold')}
                checked={rule.isBold}
                disabled={readOnly}
                onChange={(event) => update(index, { ...rule, isBold: event.currentTarget.checked })}
              />
              {canEdit && (
                <Button
                  variant="subtle"
                  color="statusError"
                  disabled={save.isPending}
                  onClick={() => {
                    focus.removed();
                    setRules((previous) => previous.filter((_, i) => i !== index));
                  }}
                >
                  {t('conditionalFormat.remove', { position })}
                </Button>
              )}
            </Group>
            {blocker === 'Color' && (
              <Text size="xs" c="statusError" mt="xs">
                {t('conditionalFormat.blocker.Color')}
              </Text>
            )}
            {blocker === 'Style' && (
              <Text size="xs" c="dimmed" mt="xs">
                {t('conditionalFormat.blocker.Style')}
              </Text>
            )}
          </Box>
        );
      })}

      {canEdit && (
        <Group>
          <Button
            ref={focus.addButton}
            variant="default"
            disabled={save.isPending}
            onClick={() => {
              focus.added();
              setRules((previous) => [...previous, emptyRule(firstColumn)]);
            }}
          >
            {t('conditionalFormat.add')}
          </Button>
        </Group>
      )}

      <Divider label={t('conditionalFormat.preview')} />

      <Group grow align="flex-end">
        <Select
          label={t('conditionalFormat.column')}
          data={columnOptions}
          value={sampleColumn === '' ? null : sampleColumn}
          allowDeselect={false}
          onChange={(value) => setSampleColumn(value ?? '')}
        />
        <TextInput
          label={t('conditionalFormat.sample')}
          value={sample}
          onChange={(event) => setSample(event.currentTarget.value)}
        />
      </Group>
      <Box
        data-conditional-preview={matched === null ? 'none' : 'match'}
        p="xs"
        bd="1px solid var(--mantine-color-default-border)"
        // ⛔ L9-24: the look is `cellLook`, as in the table preview (`TablePreview`) and in the grid
        // (`cellAppearance.ts`, `X-10`): the author’s text colour only when it is readable on the fill,
        // otherwise — the theme colour with more contrast. Before that the sample painted with raw `bg`/`c` and showed
        // an unreadable combination that the document will not show.
        style={cellLook(matched, themeSurface[scheme].body)}
      >
        {sample.length === 0 ? t('conditionalFormat.sampleEmpty') : sample}
      </Box>
      <Text size="sm" aria-live="polite">
        {matched === null
          ? t('conditionalFormat.noMatch')
          : t('conditionalFormat.matched', { position: rules.indexOf(matched) + 1 })}
      </Text>

      {conflict && (
        <Alert color="statusWarning" title={t('conditionalFormat.conflictTitle')} data-testid="conditional-format-conflict">
          {t('conditionalFormat.conflict')}
        </Alert>
      )}

      {canEdit && (
        <>
          <Group justify="flex-end">
            {(dirty || conflict) && (
              <Button
                variant="default"
                disabled={save.isPending}
                onClick={() => {
                  if (seed === null) return;
                  setRules(seed.own);
                  setConflict(false);
                }}
              >
                {t('conditionalFormat.discard')}
              </Button>
            )}
            <Button
              loading={save.isPending}
              disabled={seed === null || incomplete || !(dirty || conflict)}
              aria-describedby={incomplete ? 'conditional-format-save-hint' : undefined}
              onClick={() => {
                if (seed !== null) save.mutate({ own: rules, base: seed });
              }}
            >
              {t('conditionalFormat.save')}
            </Button>
          </Group>
          {incomplete && (
            <Text id="conditional-format-save-hint" size="xs" c="dimmed">
              {t('conditionalFormat.incomplete')}
            </Text>
          )}
        </>
      )}
    </Stack>
  );
}
