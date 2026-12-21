import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import type { PiColumnRole } from '../piObjectsApi';
import { examplesOf, type PickedObject } from './wizardModel';
import {
  eventTemplatesQuery,
  latestEventsQuery,
  previewQuery,
  sqlPreviewRequest,
  templateNodeQuery,
  viewColumnsQuery,
  viewPreviewRequest,
} from './wizardQueries';

type SourceEvent = components['schemas']['SourceEvent'];

/** A source column before choice: name, type, suggested role. */
export interface SourceColumn {
  readonly name: string;
  readonly dataType: string | null;
  readonly suggestedRole: PiColumnRole;
}

/** What step 2 takes from PI: columns, examples and preview rows (values by column name). */
export interface ColumnSource {
  readonly columns: readonly SourceColumn[];
  readonly examples: ReadonlyMap<string, string | null>;
  readonly rows: readonly ReadonlyMap<string, unknown>[];
}

/** Event fields that an event template always has (key, bounds, name) — the role is suggested the same way as for a view. */
const EventFields: readonly SourceColumn[] = [
  { name: 'ID', dataType: 'guid', suggestedRole: 'Key' },
  { name: 'StartTime', dataType: 'datetime', suggestedRole: 'Start' },
  { name: 'EndTime', dataType: 'datetime', suggestedRole: 'End' },
  { name: 'Name', dataType: 'string', suggestedRole: null },
];

function eventValue(event: SourceEvent, name: string): unknown {
  switch (name) {
    case 'ID':
      return event.eventId;
    case 'StartTime':
      return event.startUtc;
    case 'EndTime':
      return event.endUtc;
    case 'Name':
      return event.name;
    default: {
      const attribute = event.attributes.find((candidate) => candidate.name === name);

      return attribute === undefined ? null : (attribute.valueNumeric ?? attribute.valueString);
    }
  }
}

function rowsByName(names: readonly string[], rows: readonly (readonly unknown[])[]): ReadonlyMap<string, unknown>[] {
  return rows.map((row) => new Map(names.map((name, index) => [name, row[index]])));
}

/**
 * The column source of step 2 by way: a view — ODBC metadata + preview; a query — preview columns; an event template —
 * event fields + template attributes + 5 events; an element template — the element name + attributes from the catalog node.
 */
export function useColumnSource(
  dataSourceId: number,
  picked: PickedObject,
): { readonly data: ColumnSource | null; readonly error: unknown; readonly refetch: () => void } {
  const view = picked.kind === 'TemplateView' && picked.method === 'View';
  const sql = picked.method === 'Sql';
  const events = picked.kind === 'EventTemplate';
  const elements = picked.kind === 'ElementTemplate';

  const viewColumns = useQuery({ ...viewColumnsQuery(dataSourceId, picked.code), enabled: view });
  const preview = useQuery({
    ...previewQuery(dataSourceId, sql ? sqlPreviewRequest(picked.sql ?? '') : viewPreviewRequest(picked.code)),
    enabled: view || sql,
  });
  const templates = useQuery({ ...eventTemplatesQuery(dataSourceId), enabled: events });
  const latest = useQuery({ ...latestEventsQuery(dataSourceId, picked.code), enabled: events });
  const node = useQuery({ ...templateNodeQuery(dataSourceId, picked.code), enabled: elements });

  const data = useMemo((): ColumnSource | null => {
    if (view) {
      if (viewColumns.data === undefined) return null;
      const columns = viewColumns.data.filter((column) => !column.isParameter);
      const names = preview.data?.columns.map((column) => column.name) ?? [];
      const rows = preview.data?.rows ?? [];

      return { columns, examples: examplesOf(names.map((name) => ({ name })), rows), rows: rowsByName(names, rows) };
    }
    if (sql) {
      if (preview.data === undefined) return null;
      const names = preview.data.columns.map((column) => column.name);

      return {
        columns: preview.data.columns,
        examples: examplesOf(preview.data.columns, preview.data.rows),
        rows: rowsByName(names, preview.data.rows),
      };
    }
    if (events) {
      if (templates.data === undefined) return null;
      const template = templates.data.find((candidate) => candidate.templateName === picked.code);
      const columns: SourceColumn[] = [
        ...EventFields,
        ...(template?.attributes ?? [])
          .filter((attribute) => !EventFields.some((field) => field.name === attribute.name))
          .map((attribute) => ({
            name: attribute.name,
            dataType: attribute.sourceUnitSymbol !== null && attribute.dataType !== null
              ? `${attribute.dataType} · ${attribute.sourceUnitSymbol}`
              : attribute.dataType,
            suggestedRole: null,
          })),
      ];
      const sample = latest.data?.events ?? [];
      const rows = sample.map((event) => new Map(columns.map((column) => [column.name, eventValue(event, column.name)])));
      const examples = new Map(
        columns.map((column) => {
          const row = rows.find((candidate) => candidate.get(column.name) !== null && candidate.get(column.name) !== undefined);

          return [column.name, row === undefined ? null : String(row.get(column.name))] as const;
        }),
      );

      return { columns, examples, rows };
    }
    if (node.data === undefined) return null;
    // ✎ all1217-pi-data-flow: attribute value type — from the catalog (the default role for an attribute chosen in the tree).
    const types = new Map<string, string | null>();
    for (const item of node.data.items) {
      if (item.kind !== 'TemplateAttribute' && item.kind !== 'Attribute') continue;
      const name = item.code.slice(item.code.lastIndexOf('|') + 1);
      if (!types.has(name)) types.set(name, item.dataType ?? null);
    }

    return {
      columns: [
        { name: 'Name', dataType: 'string', suggestedRole: 'Key' },
        ...[...types.entries()]
          .filter(([name]) => name !== 'Name')
          .map(([name, dataType]) => ({ name, dataType, suggestedRole: null })),
      ],
      examples: new Map(),
      rows: [],
    };
  }, [view, sql, events, picked.code, viewColumns.data, preview.data, templates.data, latest.data, node.data]);

  const failed = [viewColumns, preview, templates, node].find((query) => query.isError);
  // ⚠ The view preview is not required for columns (metadata is separate): its refusal does not block the step, it only removes the examples.
  const blocking = failed === preview && view ? undefined : failed;

  return {
    data,
    error: blocking?.error ?? null,
    refetch: () => void blocking?.refetch(),
  };
}
