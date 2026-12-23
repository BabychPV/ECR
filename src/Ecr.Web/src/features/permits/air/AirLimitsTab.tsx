import { Fragment, useMemo, useState, type JSX } from 'react';
import { Button, SegmentedControl, Text, TextInput, Title } from '@mantine/core';
import { Link } from 'react-router-dom';
import { language, t } from '@/shared/i18n';
import { formatDateTime } from '@/shared/format/datetime';
import { formatNumber, type DecimalGrouping } from '@/shared/format/number';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Banner } from '@/shared/ui/Banner';
import { permitImportPath } from '../shell/permitPaths';
import {
  addedColumnsOf,
  addedRaw,
  addedText,
  cell,
  columnTitle,
  filterSources,
  groupingOf,
  initialValues,
  isNumericColumn,
  num,
  numTitle,
  scopeLabel,
  scopeNamesOf,
  type ScopeNames,
  sourceEditFields,
  sourceKey,
  sourceTypeLabel,
  sourceTypeShort,
  substanceEditFields,
} from './airCardModel';
import { AirRowEditor, type AirEditTarget } from './AirRowEditor';
import type { AirAddedColumn, AirLimitsPermit, AirSource, AirSubstance, AirTotal } from './airTypes';
import { useAirLimits, useAirScopeFields } from './useAirLimits';
import './air.css';
import './airCard.css';

type View = 'sources' | 'totals';

/** Columns added to the tables and row edits (`null` — no write right or a card without registries). */
interface CardContext {
  readonly sourceColumns: readonly AirAddedColumn[];
  readonly substanceColumns: readonly AirAddedColumn[];
  readonly lang: string;
  /** Names of the region / area entries: the «Region / area» column shows the name with the code. */
  readonly scopeNames: ScopeNames;
  readonly onEditSource: ((source: AirSource) => void) | null;
  readonly onEditSubstance: ((source: AirSource, substance: AirSubstance) => void) | null;
}

function AddedHeaders({ columns, lang }: { readonly columns: readonly AirAddedColumn[]; readonly lang: string }): JSX.Element {
  return (
    <>
      {columns.map((column) => (
        <th key={column.code} scope="col" className={isNumericColumn(column) ? 'pa-num' : undefined} data-column={column.code}>
          {columnTitle(column, lang)}
        </th>
      ))}
    </>
  );
}

function AddedCells({
  columns,
  values,
  grouping,
}: {
  readonly columns: readonly AirAddedColumn[];
  readonly values: AirSource['added'];
  readonly grouping: (code: string) => DecimalGrouping;
}): JSX.Element {
  return (
    <>
      {columns.map((column) => (
        <td key={column.code} className={isNumericColumn(column) ? 'pa-num' : undefined}>
          {addedText(values, column, grouping(column.code))}
        </td>
      ))}
    </>
  );
}

function EditButton({ label, onClick }: { readonly label: string; readonly onClick: () => void }): JSX.Element {
  return (
    <Button size="xs" variant="subtle" aria-label={label} onClick={onClick}>
      {t('permits.air.edit.button')}
    </Button>
  );
}

function SubstancesTable({ source, id, context }: { readonly source: AirSource; readonly id: string; readonly context: CardContext }): JSX.Element {
  const { substanceColumns, lang, onEditSubstance } = context;
  // Thousands grouping — one per column (card number-format-consistent).
  const rows = source.substances;
  const g = {
    gs: groupingOf(rows, (row) => row.gramsPerSecond),
    mg: groupingOf(rows, (row) => row.mgPerNm3),
    ty: groupingOf(rows, (row) => row.tonsPerYear),
  };
  const added = (code: string): DecimalGrouping => groupingOf(rows, (row) => addedRaw(row.added, code));

  return (
    <table className="pa-sub" id={id} aria-label={t('permits.air.substances.aria', { nae: source.naeCode })}>
      <thead>
        <tr>
          <th scope="col">{t('permits.air.substances.code')}</th>
          <th scope="col">{t('permits.air.substances.name')}</th>
          <th scope="col" className="pa-num">
            {t('permits.air.substances.gs')}
          </th>
          <th scope="col" className="pa-num">
            {t('permits.air.substances.mg')}
          </th>
          <th scope="col" className="pa-num">
            {t('permits.air.substances.ty')}
          </th>
          <AddedHeaders columns={substanceColumns} lang={lang} />
          {onEditSubstance !== null && (
            <th scope="col" className="pa-actions">
              <span className="pa-sr">{t('permits.air.edit.column')}</span>
            </th>
          )}
        </tr>
      </thead>
      <tbody>
        {source.substances.map((substance) => (
          <tr key={substance.id} data-testid="air-substance-row">
            <td className="pa-code">{substance.substanceCode}</td>
            <td>{cell(substance.substanceName)}</td>
            <td className="pa-num" title={numTitle(substance.gramsPerSecond, g.gs)}>{num(substance.gramsPerSecond, g.gs)}</td>
            <td className="pa-num" title={numTitle(substance.mgPerNm3, g.mg)}>{num(substance.mgPerNm3, g.mg)}</td>
            <td className="pa-num" title={numTitle(substance.tonsPerYear, g.ty)}>{num(substance.tonsPerYear, g.ty)}</td>
            <AddedCells columns={substanceColumns} values={substance.added} grouping={added} />
            {onEditSubstance !== null && (
              <td className="pa-actions">
                <EditButton
                  label={t('permits.air.edit.substance', { code: substance.substanceCode, nae: source.naeCode })}
                  onClick={() => onEditSubstance(source, substance)}
                />
              </td>
            )}
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function SourcesTable({ sources, context }: { readonly sources: readonly AirSource[]; readonly context: CardContext }): JSX.Element {
  const { sourceColumns, lang, onEditSource, scopeNames } = context;
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  // The first column (expand) stays empty in the substance row; the rest — under the substance table.
  const spanned = 13 + sourceColumns.length + (onEditSource === null ? 0 : 1);
  // Thousands grouping — one per column (card number-format-consistent).
  const g = useMemo(
    () => ({
      quantity: groupingOf(sources, (row) => row.quantity),
      hours: groupingOf(sources, (row) => row.hoursPerYear),
      height: groupingOf(sources, (row) => row.height),
      diameter: groupingOf(sources, (row) => row.diameter),
      velocity: groupingOf(sources, (row) => row.velocity),
      volume: groupingOf(sources, (row) => row.volume),
      temperature: groupingOf(sources, (row) => row.temperature),
    }),
    [sources],
  );
  const added = (code: string): DecimalGrouping => groupingOf(sources, (row) => addedRaw(row.added, code));

  const toggle = (key: string): void =>
    setOpen((current) => {
      const next = new Set(current);
      if (next.has(key)) next.delete(key);
      else next.add(key);

      return next;
    });

  return (
    <div className="pa-scroll" role="region" aria-label={t('permits.air.sources.aria')} tabIndex={0}>
      <table className="pa-table">
        <thead>
          <tr>
            <th scope="col" className="pa-toggle">
              <span className="pa-sr">{t('permits.air.sources.toggle')}</span>
            </th>
            <th scope="col">{t('permits.air.sources.nae')}</th>
            <th scope="col">{t('permits.air.sources.scope')}</th>
            <th scope="col">{t('permits.air.sources.source')}</th>
            <th scope="col">{t('permits.air.sources.point')}</th>
            <th scope="col">{t('permits.air.sources.type')}</th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.quantity')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.hours')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.height')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.diameter')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.velocity')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.volume')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.temperature')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.sources.substances')}
            </th>
            <AddedHeaders columns={sourceColumns} lang={lang} />
            {onEditSource !== null && (
              <th scope="col" className="pa-actions">
                <span className="pa-sr">{t('permits.air.edit.column')}</span>
              </th>
            )}
          </tr>
        </thead>
        <tbody>
          {sources.map((source) => {
            const key = sourceKey(source);
            const expanded = open.has(key);
            const panel = `pa-sub-${key}`;

            return (
              <Fragment key={key}>
                <tr data-open={expanded} data-testid="air-source-row">
                  <td className="pa-toggle">
                    <button
                      type="button"
                      className="pa-expander"
                      aria-expanded={expanded}
                      aria-controls={expanded ? panel : undefined}
                      aria-label={t('permits.air.sources.expand', { nae: source.naeCode })}
                      onClick={() => toggle(key)}
                    >
                      <span aria-hidden="true">{expanded ? '▾' : '▸'}</span>
                    </button>
                  </td>
                  <th scope="row" className="pa-code">
                    {source.naeCode}
                  </th>
                  <td className="pa-code pa-nowrap" data-testid="air-source-scope">
                    {scopeLabel(source, scopeNames)}
                  </td>
                  <td>{cell(source.sourceName)}</td>
                  <td>{cell(source.emissionPointName)}</td>
                  <td title={sourceTypeLabel(source.sourceType)}>{sourceTypeShort(source.sourceType)}</td>
                  <td className="pa-num" title={numTitle(source.quantity, g.quantity)}>{num(source.quantity, g.quantity)}</td>
                  <td className="pa-num" title={numTitle(source.hoursPerYear, g.hours)}>{num(source.hoursPerYear, g.hours)}</td>
                  <td className="pa-num" title={numTitle(source.height, g.height)}>{num(source.height, g.height)}</td>
                  <td className="pa-num" title={numTitle(source.diameter, g.diameter)}>{num(source.diameter, g.diameter)}</td>
                  <td className="pa-num" title={numTitle(source.velocity, g.velocity)}>{num(source.velocity, g.velocity)}</td>
                  <td className="pa-num" title={numTitle(source.volume, g.volume)}>{num(source.volume, g.volume)}</td>
                  <td className="pa-num" title={numTitle(source.temperature, g.temperature)}>{num(source.temperature, g.temperature)}</td>
                  <td className="pa-num">{formatNumber(source.substances.length)}</td>
                  <AddedCells columns={sourceColumns} values={source.added} grouping={added} />
                  {onEditSource !== null && (
                    <td className="pa-actions">
                      <EditButton label={t('permits.air.edit.source', { nae: source.naeCode })} onClick={() => onEditSource(source)} />
                    </td>
                  )}
                </tr>
                {expanded && (
                  <tr className="pa-subrow">
                    <td />
                    <td colSpan={spanned}>
                      <SubstancesTable source={source} id={panel} context={context} />
                    </td>
                  </tr>
                )}
              </Fragment>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

function TotalsTable({ totals }: { readonly totals: readonly AirTotal[] }): JSX.Element {
  const gs = groupingOf(totals, (row) => row.gramsPerSecond);
  const ty = groupingOf(totals, (row) => row.tonsPerYear);
  return (
    <div className="pa-scroll" role="region" aria-label={t('permits.air.totals.aria')} tabIndex={0}>
      <table className="pa-table">
        <thead>
          <tr>
            <th scope="col">{t('permits.air.substances.code')}</th>
            <th scope="col">{t('permits.air.substances.name')}</th>
            <th scope="col" className="pa-num">
              {t('permits.air.totals.sources')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.substances.gs')}
            </th>
            <th scope="col" className="pa-num">
              {t('permits.air.substances.ty')}
            </th>
          </tr>
        </thead>
        <tbody>
          {totals.map((total) => (
            <tr key={total.substanceCode}>
              <th scope="row" className="pa-code">
                {total.substanceCode}
              </th>
              <td>{cell(total.substanceName)}</td>
              <td className="pa-num">{formatNumber(total.sources)}</td>
              <td className="pa-num" title={numTitle(total.gramsPerSecond, gs)}>{num(total.gramsPerSecond, gs)}</td>
              <td className="pa-num" title={numTitle(total.tonsPerYear, ty)}>{num(total.tonsPerYear, ty)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function Card({ data, permitId, mayImport }: { readonly data: AirLimitsPermit; readonly permitId: number; readonly mayImport: boolean }): JSX.Element {
  const [view, setView] = useState<View>('sources');
  const [query, setQuery] = useState('');
  const [editing, setEditing] = useState<AirEditTarget | null>(null);
  const scopeFields = useAirScopeFields(data.typeCode);
  const shown = useMemo(() => filterSources(data.sources, query), [data.sources, query]);
  const empty = data.sources.length === 0;
  const lang = language();
  // A failed or slow read only leaves the codes in the column (the same query as the import wizard's first step).
  const scopeNames = useMemo(() => scopeNamesOf(scopeFields.data), [scopeFields.data]);
  const sourcesRegistry = data.sourcesRegistryCode ?? null;
  const substancesRegistry = data.substancesRegistryCode ?? null;
  const context: CardContext = {
    sourceColumns: addedColumnsOf(data, 'sources'),
    substanceColumns: addedColumnsOf(data, 'substances'),
    lang,
    scopeNames,
    onEditSource:
      mayImport && sourcesRegistry !== null
        ? (source) => {
            const fields = sourceEditFields(data, lang);
            setEditing({
              title: t('permits.air.edit.source', { nae: source.naeCode }),
              registryCode: sourcesRegistry,
              id: source.id,
              version: source.version ?? null,
              fields,
              initial: initialValues(fields, source, 'sources'),
            });
          }
        : null,
    onEditSubstance:
      mayImport && substancesRegistry !== null
        ? (source, substance) => {
            const fields = substanceEditFields(data, lang);
            setEditing({
              title: t('permits.air.edit.substance', { code: substance.substanceCode, nae: source.naeCode }),
              registryCode: substancesRegistry,
              id: substance.id,
              version: substance.version ?? null,
              fields,
              initial: initialValues(fields, substance, 'substances'),
            });
          }
        : null,
  };

  return (
    <div className="pa-card">
      <div className="pa-head">
        <Title order={2} size="h4">
          {t('permits.air.title')}
        </Title>
        <Text size="sm" c="dimmed" data-testid="air-counts">
          {t('permits.air.counts', { sources: formatNumber(data.sources.length), rows: formatNumber(data.substanceRows) })}
        </Text>
        {/* D-569 (P-1123-1): the last uploaded table is the only current one — the card names it. */}
        {data.currentTable != null && (
          <Text size="sm" data-testid="air-current-table">
            {t('permits.air.currentTable', {
              file: data.currentTable.fileName ?? t('permits.air.currentTableNoName'),
              date: formatDateTime(data.currentTable.importedAt),
              user: data.currentTable.importedBy ?? '—',
            })}
          </Text>
        )}
        {mayImport && (
          <Button component={Link} to={permitImportPath(permitId)} className="pa-import">
            {t('permits.air.import')}
          </Button>
        )}
      </div>
      {empty ? (
        <Banner
          tone="info"
          title={t('permits.air.empty.title')}
          text={mayImport ? t('permits.air.empty.text') : t('permits.air.empty.readOnly')}
        />
      ) : (
        <>
          <div className="pa-tools">
            <SegmentedControl
              value={view}
              onChange={(value) => setView(value === 'totals' ? 'totals' : 'sources')}
              aria-label={t('permits.air.view.aria')}
              data={[
                { value: 'sources', label: t('permits.air.view.sources') },
                { value: 'totals', label: t('permits.air.view.totals') },
              ]}
            />
            {view === 'sources' && (
              <TextInput
                className="pa-filter"
                aria-label={t('permits.air.filter.label')}
                placeholder={t('permits.air.filter.placeholder')}
                value={query}
                onChange={(event) => setQuery(event.currentTarget.value)}
              />
            )}
          </div>
          {view === 'totals' ? (
            <TotalsTable totals={data.totals} />
          ) : shown.length === 0 ? (
            <Text size="sm" role="status">
              {t('permits.air.filter.none')}
            </Text>
          ) : (
            <SourcesTable sources={shown} context={context} />
          )}
        </>
      )}
      {editing !== null && <AirRowEditor target={editing} permitId={permitId} onClose={() => setEditing(null)} />}
    </div>
  );
}

export interface AirLimitsTabProps {
  readonly permitId: number;
  /**
   * The `Registry.EditData` right and not simulation: without it there are no import buttons and row "Edit" (the screen only reads).
   */
  readonly mayImport: boolean;
}

/**
 * "Air limits" tab of the permit card (layout "Permit"): sources (NAE) with expandable substances, totals by substance,
 * search, "Import from Excel…".
 */
export function AirLimitsTab({ permitId, mayImport }: AirLimitsTabProps): JSX.Element {
  const query = useAirLimits(permitId);

  return (
    <AsyncBoundary<AirLimitsPermit>
      isPending={query.isPending}
      error={query.error}
      data={query.data}
      skeleton="table"
      onRetry={() => void query.refetch()}
    >
      {(data) => <Card data={data} permitId={permitId} mayImport={mayImport} />}
    </AsyncBoundary>
  );
}
