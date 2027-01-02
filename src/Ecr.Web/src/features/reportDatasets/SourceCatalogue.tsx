import { useMemo, useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { ScrollArea, Stack, Text, TextInput, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import { GasLevels, gasLevelText } from './sourceBase';
import type { JoinTargetLists, JoinTargetOption } from './joinTargets';
import type { SourcePick } from './SourceTablePicker';

/** A table of the chosen template, under its sheet. */
export interface CatalogueSheet extends JoinTargetOption {
  readonly tables: readonly JoinTargetOption[];
}

/** What the system has to start a source from. Nothing here is known by its code: every list is what the server answers now. */
export interface CatalogueContent extends JoinTargetLists {
  readonly templates: readonly JoinTargetOption[];
  /** Sheets of the chosen template; those of the others are read when it is chosen. */
  readonly sheets: readonly CatalogueSheet[];
  readonly streams: readonly (JoinTargetOption & { readonly permitType: string | null })[];
}

interface Entry {
  readonly key: string;
  readonly text: string;
  readonly code: string;
  readonly depth: number;
  readonly pressed: boolean;
  /** What is chosen by it. */
  readonly pick: SourcePick;
}

interface EntryGroup {
  readonly key: string;
  readonly title: string;
  readonly note: string | null;
  readonly entries: readonly Entry[];
}

const same = (a: string | null | undefined, b: string): boolean => (a ?? '').trim().toLocaleLowerCase() === b.toLocaleLowerCase();

/** The groups of the catalogue with the present choice marked. The answers about drafts and validity stay when only the thing changes. */
export function catalogueGroups(content: CatalogueContent, value: SourcePick): readonly EntryGroup[] {
  const empty: SourcePick = { templateCode: null, sheetCode: null, tableCode: null, shape: 'Wide' };
  const answers = {
    drafts: value.base?.drafts ?? null,
    notInForce: value.base?.notInForce ?? null,
    inForce: value.base?.inForce ?? null,
    inForceFrom: value.base?.inForceFrom ?? null,
    inForceTo: value.base?.inForceTo ?? null,
  };
  const isTable = value.shape === 'Wide' || value.shape === 'MonthRows' || value.shape === 'PermitFact';
  const shape = isTable ? value.shape : 'Wide';
  const named = (item: JoinTargetOption): { text: string; code: string } => ({ text: item.name === '' ? item.code : item.name, code: item.code });

  return [
    {
      key: 'documents',
      title: t('rds.catalogue.documents'),
      note: content.sheets.length === 0 ? t('rds.catalogue.chooseTemplate') : null,
      entries: content.templates.flatMap((template): Entry[] => {
        const chosen = isTable && value.templateCode === template.code;
        return [
          {
            ...named(template), key: `d/${template.code}`, depth: 0, pressed: chosen && value.tableCode === null,
            pick: { ...empty, shape, templateCode: template.code },
          },
          ...(chosen ? content.sheets : []).flatMap((sheet) =>
            sheet.tables.map((table): Entry => ({
              key: `d/${template.code}/${sheet.code}/${table.code}`,
              text: [named(sheet).text, named(table).text].join(' / '),
              code: `${sheet.code}/${table.code}`,
              depth: 1,
              pressed: value.sheetCode === sheet.code && value.tableCode === table.code,
              pick: { ...empty, shape, templateCode: template.code, sheetCode: sheet.code, tableCode: table.code },
            })),
          ),
        ];
      }),
    },
    {
      key: 'permits',
      title: t('rds.catalogue.permits'),
      note: null,
      entries: content.permitTypes.flatMap((type): Entry[] => [
        {
          ...named(type), key: `p/${type.code}`, depth: 0, pressed: value.shape === 'Permit' && same(value.base?.permitType, type.code),
          pick: { ...empty, shape: 'Permit', base: { ...answers, permitType: type.code } },
        },
        ...type.tables.map((table): Entry => ({
          ...named(table), key: `p/${type.code}/${table.code}`, depth: 1,
          pressed: value.shape === 'PermitTable' && same(value.base?.permitType, type.code) && same(value.base?.table, table.code),
          pick: { ...empty, shape: 'PermitTable', base: { ...answers, permitType: type.code, table: table.code } },
        })),
      ]),
    },
    {
      key: 'registries',
      title: t('rds.catalogue.registries'),
      note: null,
      entries: content.registries.map((item) => ({
        ...named(item), key: `r/${item.code}`, depth: 0, pressed: value.shape === 'Registry' && same(value.base?.registry, item.code),
        pick: { ...empty, shape: 'Registry', base: { ...answers, registry: item.code } },
      })),
    },
    {
      key: 'gas',
      title: t('reportDatasets.shape.gasComposition'),
      note: null,
      entries: GasLevels.map((level, depth) => ({
        key: `g/${level}`, text: gasLevelText(level), code: gasLevelText(level), depth,
        pressed: value.shape === 'GasComposition' && value.base?.gasLevel === level,
        pick: { ...empty, shape: 'GasComposition', base: { ...answers, gasLevel: level } },
      })),
    },
    {
      key: 'streams',
      title: t('rds.catalogue.streams'),
      note: null,
      entries: content.streams.map((item) => ({
        ...named(item), key: `c/${item.code}`, depth: 0, pressed: value.shape === 'CalcSubject' && value.calcSubjectCode === item.code,
        pick: { ...empty, shape: 'CalcSubject', calcSubjectCode: item.code, calcPermitType: item.permitType },
      })),
    },
  ];
}

/** The groups that have the searched text in a name or a code; a found table keeps what it belongs to above it. */
export function searchedGroups(groups: readonly EntryGroup[], search: string): readonly EntryGroup[] {
  const wanted = search.trim().toLocaleLowerCase();
  if (wanted === '') return groups.filter((group) => group.entries.length > 0);
  const has = (text: string): boolean => text.toLocaleLowerCase().includes(wanted);
  return groups.flatMap((group) => {
    const kept = new Set<Entry>();
    let owner: Entry | null = null;
    for (const entry of group.entries) {
      if (entry.depth === 0) owner = entry;
      if (has(entry.text) || has(entry.code)) {
        if (owner !== null) kept.add(owner);
        kept.add(entry);
      }
    }

    return kept.size === 0 ? [] : [{ ...group, entries: group.entries.filter((entry) => kept.has(entry)) }];
  });
}

/**
 * Everything a source can start from, with a search (the picture the owner chose, variant B). One stop of Tab; inside the arrows, Home and End move.
 * The place in the list stays after a choice. A code that is not in a list the author may not read is typed on the right.
 */
export function SourceCatalogue({
  content,
  value,
  onChange,
}: {
  readonly content: CatalogueContent;
  readonly value: SourcePick;
  readonly onChange: (next: SourcePick) => void;
}): JSX.Element {
  const [search, setSearch] = useState('');
  const list = useRef<HTMLDivElement>(null);
  const groups = useMemo(() => searchedGroups(catalogueGroups(content, value), search), [content, value, search]);
  const all = groups.flatMap((group) => group.entries);
  const stop = (all.find((entry) => entry.pressed) ?? all[0])?.key;

  const move = (event: KeyboardEvent<HTMLDivElement>): void => {
    const buttons = [...(list.current?.querySelectorAll<HTMLButtonElement>('button[data-entry]') ?? [])];
    const at = buttons.findIndex((button) => button === document.activeElement);
    const to = { ArrowDown: at + 1, ArrowUp: at - 1, Home: 0, End: buttons.length - 1 }[event.key];
    if (to === undefined || at < 0) return;
    event.preventDefault();
    buttons[Math.min(Math.max(to, 0), buttons.length - 1)]?.focus();
  };

  return (
    <Stack gap="xs" data-dataset-catalogue>
      <TextInput
        label={t('rds.catalogue.title')}
        placeholder={t('rds.catalogue.search')}
        value={search}
        onChange={(event) => setSearch(event.currentTarget.value)}
      />
      <ScrollArea.Autosize mah={380} type="auto" offsetScrollbars>
        <Stack gap="xs" ref={list} onKeyDown={move}>
          {groups.length === 0 && (
            <Text size="sm" c="dimmed" role="status">
              {t('rds.catalogue.nothing')}
            </Text>
          )}
          {groups.map((group) => (
            <div key={group.key} role="group" aria-label={group.title}>
              <Text size="sm" fw={600}>
                {group.title}
              </Text>
              {group.entries.map((entry) => (
                <UnstyledButton
                  key={entry.key}
                  data-entry={entry.key}
                  aria-pressed={entry.pressed}
                  tabIndex={entry.key === stop ? 0 : -1}
                  title={entry.code === entry.text ? undefined : entry.code}
                  onClick={() => onChange(entry.pick)}
                  px="xs"
                  fz="sm"
                  {...(entry.pressed ? { bg: 'var(--mantine-primary-color-light)', fw: 600 } : {})}
                  style={{
                    display: 'block',
                    width: '100%',
                    minHeight: 28,
                    marginInlineStart: `${String(entry.depth)}rem`,
                    maxWidth: `calc(100% - ${String(entry.depth)}rem)`,
                    overflowWrap: 'anywhere',
                    borderRadius: 'var(--mantine-radius-sm)',
                  }}
                >
                  {entry.text}
                </UnstyledButton>
              ))}
              {group.note !== null && (
                <Text size="xs" c="dimmed" px="xs">
                  {group.note}
                </Text>
              )}
            </div>
          ))}
        </Stack>
      </ScrollArea.Autosize>
    </Stack>
  );
}

/** What one row of the chosen source is, and whether its owner stands in several rows; `null` until it is known. */
export function rowSentence(content: CatalogueContent, value: SourcePick): { readonly row: string; readonly more: string | null } | null {
  const name = (items: readonly JoinTargetOption[], code: string | null | undefined): string => {
    const found = items.find((item) => same(code, item.code));
    return found === undefined || found.name === '' ? (code ?? '').trim() : found.name;
  };
  const type = name(content.permitTypes, value.base?.permitType);
  switch (value.shape) {
    case 'Permit':
      return type === '' ? null : { row: t('rds.catalogue.row.permit', { name: type }), more: null };
    case 'PermitTable': {
      const tables = content.permitTypes.find((item) => same(value.base?.permitType, item.code))?.tables ?? [];
      const table = name(tables, value.base?.table);
      return type === '' || table === '' ? null : { row: t('rds.catalogue.row.permitTable', { table, name: type }), more: t('rds.catalogue.more.permitTable') };
    }
    case 'Registry': {
      const registry = name(content.registries, value.base?.registry);
      return registry === '' ? null : { row: t('rds.catalogue.row.registry', { name: registry }), more: null };
    }
    case 'GasComposition':
      switch (value.base?.gasLevel) {
        case 'Flow':
          return { row: t('rds.catalogue.row.flow'), more: null };
        case 'Variant':
          return { row: t('rds.catalogue.row.variant'), more: t('rds.catalogue.more.variant') };
        case 'Component':
          return { row: t('rds.catalogue.row.component'), more: t('rds.catalogue.more.component') };
        default:
          return null;
      }
    case 'CalcSubject': {
      const stream = name(content.streams, value.calcSubjectCode);
      return stream === '' ? null : { row: t('rds.catalogue.row.stream', { name: stream }), more: null };
    }
    default: {
      const table = name(content.sheets.find((sheet) => sheet.code === value.sheetCode)?.tables ?? [], value.tableCode);
      if (table === '') return null;
      return value.shape === 'MonthRows'
        ? { row: t('rds.catalogue.row.month', { name: table }), more: t('rds.catalogue.more.month') }
        : value.shape === 'PermitFact'
          ? { row: t('rds.catalogue.row.fact', { name: table }), more: t('rds.catalogue.more.fact') }
          : { row: t('rds.catalogue.row.table', { name: table }), more: null };
    }
  }
}
