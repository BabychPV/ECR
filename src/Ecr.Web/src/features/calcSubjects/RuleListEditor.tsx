import type { JSX } from 'react';
import { Autocomplete, Button, Group, NumberInput, Paper, Select, Stack, Switch, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { OPS } from './streamModel';

/** Description of a rule row field. All stream rule lists (methodologies, permit, project filter) are one component. */
export type RuleField =
  | { readonly kind: 'column'; readonly key: string; readonly label: string }
  | { readonly kind: 'op'; readonly key: string; readonly label: string }
  | { readonly kind: 'bool'; readonly key: string; readonly label: string }
  | { readonly kind: 'text'; readonly key: string; readonly label: string }
  | { readonly kind: 'number'; readonly key: string; readonly label: string }
  | {
      readonly kind: 'select';
      readonly key: string;
      readonly label: string;
      readonly numeric?: boolean;
      readonly options: readonly { value: string; label: string }[];
    };

type Row = Record<string, unknown>;

/** Label of a rule operation — keys as literals. */
export function opText(op: string): string {
  switch (op) {
    case 'Equals':
      return t('extcalc.op.Equals');
    case 'StartsWith':
      return t('extcalc.op.StartsWith');
    case 'Contains':
      return t('extcalc.op.Contains');
    case 'IsEmpty':
      return t('extcalc.op.IsEmpty');
    default:
      return t('extcalc.op.Any');
  }
}

interface RuleListEditorProps<T extends Row> {
  readonly rows: readonly T[];
  readonly onChange: (rows: T[]) => void;
  readonly fields: readonly RuleField[];
  readonly newRow: () => T;
  readonly addLabel: string;
  readonly emptyLabel: string;
  /** Column hints (from the view preview); another one can be typed too — for example an unpack slot. */
  readonly columnHints: readonly string[];
  readonly testId: string;
  readonly disabled?: boolean;
  /** Nested content under the row fields (for example, a project filter); `update` replaces the whole row. */
  readonly renderExtra?: ((row: T, update: (next: T) => void) => JSX.Element) | undefined;
}

/** Ordered list of rules: the first match wins. Order is the row order. */
export function RuleListEditor<T extends Row>({
  rows,
  onChange,
  fields,
  newRow,
  addLabel,
  emptyLabel,
  columnHints,
  testId,
  disabled = false,
  renderExtra,
}: RuleListEditorProps<T>): JSX.Element {
  const set = (index: number, key: string, value: unknown): void =>
    onChange(rows.map((row, i) => (i === index ? { ...row, [key]: value } : row)));
  return (
    <Stack gap="xs" data-testid={testId}>
      {rows.length === 0 && (
        <Text size="sm" c="dimmed">
          {emptyLabel}
        </Text>
      )}
      {rows.map((row, index) => (
        <Paper key={index} withBorder p="xs" data-rule-index={index}>
          <Group justify="space-between" align="center" wrap="nowrap" mb="xs">
            <Text size="sm" fw={600} aria-hidden>
              {index + 1}.
            </Text>
            <Group gap="xs" wrap="nowrap">
              <Button size="xs" variant="default" disabled={disabled || index === 0} onClick={() => onChange(move(rows, index, -1))}>
                {t('extcalc.rule.up')}
              </Button>
              <Button
                size="xs"
                variant="default"
                disabled={disabled || index === rows.length - 1}
                onClick={() => onChange(move(rows, index, 1))}
              >
                {t('extcalc.rule.down')}
              </Button>
              <Button size="xs" variant="default" disabled={disabled} onClick={() => onChange(rows.filter((_, i) => i !== index))}>
                {t('extcalc.rule.remove')}
              </Button>
            </Group>
          </Group>
          <Group align="flex-end" wrap="wrap" gap="sm">
            {fields.map((field) => {
              const value = row[field.key];
              const label = `${field.label} ${String(index + 1)}`;
              switch (field.kind) {
                case 'column':
                  return (
                    <Autocomplete
                      key={field.key}
                      flex={1}
                      miw={160}
                      size="sm"
                      label={field.label}
                      aria-label={label}
                      data={[...columnHints]}
                      value={typeof value === 'string' ? value : ''}
                      disabled={disabled}
                      onChange={(v) => set(index, field.key, v)}
                    />
                  );
                case 'op':
                  return (
                    <Select
                      key={field.key}
                      miw={150}
                      size="sm"
                      label={field.label}
                      aria-label={label}
                      allowDeselect={false}
                      data={OPS.map((op) => ({ value: op, label: opText(op) }))}
                      value={typeof value === 'string' ? value : 'Equals'}
                      disabled={disabled}
                      onChange={(v) => set(index, field.key, v ?? 'Equals')}
                    />
                  );
                case 'bool':
                  return (
                    <Switch
                      key={field.key}
                      label={field.label}
                      aria-label={label}
                      checked={value === true}
                      disabled={disabled}
                      onChange={(event) => set(index, field.key, event.currentTarget.checked)}
                    />
                  );
                case 'number':
                  return (
                    <NumberInput
                      key={field.key}
                      miw={120}
                      size="sm"
                      label={field.label}
                      aria-label={label}
                      value={typeof value === 'number' ? value : 0}
                      disabled={disabled}
                      onChange={(v) => set(index, field.key, typeof v === 'number' ? v : 0)}
                    />
                  );
                case 'select':
                  return (
                    <Select
                      key={field.key}
                      flex={1}
                      miw={180}
                      size="sm"
                      searchable
                      label={field.label}
                      aria-label={label}
                      data={[...field.options]}
                      value={value === null || value === undefined ? null : String(value)}
                      disabled={disabled}
                      onChange={(v) => set(index, field.key, v === null ? null : field.numeric === true ? Number(v) : v)}
                    />
                  );
                default:
                  return (
                    <TextInput
                      key={field.key}
                      flex={1}
                      miw={160}
                      size="sm"
                      label={field.label}
                      aria-label={label}
                      value={typeof value === 'string' ? value : ''}
                      disabled={disabled}
                      onChange={(event) => set(index, field.key, event.currentTarget.value === '' ? null : event.currentTarget.value)}
                    />
                  );
              }
            })}
          </Group>
          {renderExtra?.(row, (next) => onChange(rows.map((r, i) => (i === index ? next : r))))}
        </Paper>
      ))}
      <Group>
        <Button size="xs" variant="default" disabled={disabled} onClick={() => onChange([...rows, newRow()])}>
          {addLabel}
        </Button>
      </Group>
    </Stack>
  );
}

function move<T>(rows: readonly T[], index: number, delta: number): T[] {
  const next = [...rows];
  const target = index + delta;
  if (target < 0 || target >= next.length) return next;
  const [item] = next.splice(index, 1);
  if (item !== undefined) next.splice(target, 0, item);
  return next;
}
