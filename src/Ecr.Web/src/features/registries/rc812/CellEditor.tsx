import { Suspense, useEffect, useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { Select, TextInput } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { formatDateOnly, parseDateOnly } from '@/shared/format';
import { t } from '@/shared/i18n';
import { unitNames } from '@/features/units/unitChoice';
import { lookupLabel, useLookupOptions, useUnits } from './data';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import type { RegistryField } from './rowModel';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * The date field — behind `import()`, as on `PeriodsPage`: `@mantine/dates` pulls `dayjs`, and not everyone
 * who opened the registry edits a date.
 */
const DateInput = lazyPart(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }), DateNotLoaded);

/** In the cell, with the focus the field would have: Esc leaves the cell as from the field. */
function DateNotLoaded({ onRetry, again = false, part }: { readonly onRetry: () => void; readonly again?: boolean; readonly part: { readonly onBlur?: unknown } }): JSX.Element {
  const box = useRef<HTMLSpanElement>(null);
  useEffect(() => box.current?.querySelector('button')?.focus(), []);

  return (
    <span
      ref={box}
      onKeyDown={(event) => {
        if (event.key === 'Escape' && typeof part.onBlur === 'function') commitKeys(event, () => undefined, part.onBlur as () => void);
      }}
    >
      <InlineNotLoaded onRetry={onRetry} again={again} />
    </span>
  );
}

/** Where to go after confirming: `Enter` — down, `Tab` — right/left. */
export type CommitMove = 'down' | 'right' | 'left' | 'none';

export interface CellEditorProps {
  readonly field: RegistryField;
  /** The label for the screen reader: the field name and the row number. */
  readonly label: string;
  readonly value: string | null;
  readonly display: string;
  /** The target registry code for `Lookup`; `null` — the target is unknown. */
  readonly lookupCode: string | null;
  readonly asOf: string | null;
  readonly onCommit: (value: string | null, display: string | undefined, move: CommitMove) => void;
  readonly onCancel: () => void;
}

/**
 * A typed cell editor (§8.4 "Typed editors"): a number (the comma — by the server rules,
 * `normalizeCellInput`),
 * yes/no, a date, a `Lookup` picker with search (shows the name, not the id), a unit.
 */
export function CellEditor(props: CellEditorProps): JSX.Element {
  switch (props.field.dataType) {
    case 'Lookup':
      return <LookupEditor {...props} />;
    case 'Unit':
      return <UnitEditor {...props} />;
    case 'Bool':
      return (
        <ChoiceEditor
          {...props}
          data={[
            { value: 'true', label: t('registries.yes') },
            { value: 'false', label: t('registries.data.no') },
          ]}
        />
      );
    case 'Date':
      return <DateEditor {...props} />;
    default:
      return <TextEditor {...props} />;
  }
}

/** Confirm/cancel keys shared by all editors. */
function commitKeys(
  event: KeyboardEvent,
  commit: (move: CommitMove) => void,
  cancel: () => void,
): void {
  if (event.key === 'Escape') {
    event.preventDefault();
    event.stopPropagation();
    cancel();
  } else if (event.key === 'Enter') {
    event.preventDefault();
    event.stopPropagation();
    commit('down');
  } else if (event.key === 'Tab') {
    event.preventDefault();
    event.stopPropagation();
    commit(event.shiftKey ? 'left' : 'right');
  }
}

function TextEditor({ field, label, value, onCommit, onCancel }: CellEditorProps): JSX.Element {
  const [text, setText] = useState(value ?? '');
  const numeric = field.dataType === 'Int' || field.dataType === 'Decimal';

  // ⚠ Exactly one confirmation: `Enter` closes the editor, and the `blur` when it is removed must not
  // write the same value a second time (the second write after the move — already into the neighbouring cell).
  const done = useRef(false);
  const commit = (move: CommitMove): void => {
    if (done.current) return;
    done.current = true;
    onCommit(text, undefined, move);
  };

  return (
    <TextInput
      size="xs"
      autoFocus
      aria-label={label}
      value={text}
      inputMode={numeric ? 'decimal' : undefined}
      onChange={(event) => setText(event.currentTarget.value)}
      onKeyDown={(event) =>
        commitKeys(event, commit, () => {
          done.current = true;
          onCancel();
        })
      }
      onBlur={() => commit('none')}
    />
  );
}

function ChoiceEditor({
  label,
  value,
  onCommit,
  onCancel,
  data,
}: CellEditorProps & { readonly data: { value: string; label: string }[] }): JSX.Element {
  return (
    <Select
      size="xs"
      autoFocus
      defaultDropdownOpened
      aria-label={label}
      data={data}
      value={value}
      clearable
      onChange={(next) => onCommit(next, next === null ? undefined : data.find((d) => d.value === next)?.label, 'none')}
      onKeyDown={(event) => {
        if (event.key === 'Escape' || event.key === 'Tab') commitKeys(event, () => onCancel(), onCancel);
      }}
      onBlur={onCancel}
    />
  );
}

function UnitEditor(props: CellEditorProps): JSX.Element {
  const units = useUnits(true);
  const nameOf = unitNames(units.data ?? []);
  const data = (units.data ?? []).map((unit) => ({ value: String(unit.id), label: nameOf(unit) }));
  if (props.value !== null && !data.some((d) => d.value === props.value)) {
    data.unshift({ value: props.value, label: props.display || props.value });
  }

  return <ChoiceEditor {...props} data={data} />;
}

function LookupEditor({ label, value, display, lookupCode, asOf, onCommit, onCancel }: CellEditorProps): JSX.Element {
  const [search, setSearch] = useState('');
  const [debounced] = useDebouncedValue(search, 250);
  const options = useLookupOptions(lookupCode, debounced, asOf);

  const data = (options.data?.items ?? []).map((row) => ({ value: String(row.id), label: lookupLabel(row) }));
  if (value !== null && !data.some((d) => d.value === value)) data.unshift({ value, label: display || value });

  return (
    <Select
      size="xs"
      autoFocus
      defaultDropdownOpened
      searchable
      clearable
      // ⛔ Enter on a highlighted CURRENT value does not clear it (Mantine clears by default): clearing — only with the cross.
      allowDeselect={false}
      aria-label={label}
      data={[...data, ...truncatedOption(options.data)]}
      value={value}
      // The server filters (`q`), not the Select: otherwise the search would go only over the first 50.
      filter={({ options: all }) => all}
      searchValue={search}
      onSearchChange={setSearch}
      nothingFoundMessage={options.isFetching ? t('common.loading') : t('registries.searchNoMatches')}
      onChange={(next) => onCommit(next, next === null ? undefined : data.find((d) => d.value === next)?.label, 'none')}
      onKeyDown={(event) => {
        if (event.key === 'Escape' || event.key === 'Tab') commitKeys(event, () => onCancel(), onCancel);
      }}
      onBlur={onCancel}
    />
  );
}

function DateEditor({ label, value, onCommit, onCancel }: CellEditorProps): JSX.Element {
  return (
    <Suspense fallback={null}>
      <DateInput
        size="xs"
        autoFocus
        aria-label={label}
        clearable
        defaultValue={parseDateOnly(value)}
        onChange={(next) => onCommit(formatDateOnly(next), undefined, 'none')}
        onKeyDown={(event) => {
          if (event.key === 'Escape') commitKeys(event, () => onCancel(), onCancel);
        }}
        onBlur={onCancel}
      />
    </Suspense>
  );
}
