import { useEffect, type JSX } from 'react';
import { Select, SimpleGrid } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateStructureDto } from '@/api/types';
import { templatesListQuery, templateVersionsQuery } from '@/features/templates/templateQueries';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { calcSubjectsQuery } from './api';
import { calcSubjectRef, type DatasetSourceShape, type SourceRef } from './draftModel';

/**
 * An incomplete source choice: each next level is reset by a change of the previous one. The `CalcSubject` form («External
 * calculation») chooses a calculation flow instead of a template table (`calcSubjectCode`, the flow permit type — `calcPermitType`).
 */
export interface SourcePick {
  readonly templateCode: string | null;
  readonly sheetCode: string | null;
  readonly tableCode: string | null;
  readonly shape: DatasetSourceShape;
  readonly calcSubjectCode?: string | null;
  readonly calcPermitType?: string | null;
}

export const EmptySourcePick: SourcePick = { templateCode: null, sheetCode: null, tableCode: null, shape: 'Wide' };

/** A ready source reference or `null` until the choice is complete. */
export function pickRef(pick: SourcePick): SourceRef | null {
  if (pick.shape === 'CalcSubject') {
    return pick.calcSubjectCode !== null && pick.calcSubjectCode !== undefined && pick.calcSubjectCode.length > 0
      ? calcSubjectRef(pick.calcSubjectCode)
      : null;
  }

  return pick.templateCode !== null && pick.sheetCode !== null && pick.tableCode !== null
    ? { templateCode: pick.templateCode, sheetCode: pick.sheetCode, tableCode: pick.tableCode, shape: pick.shape }
    : null;
}

/** Labels of fields not yet chosen (for «Still needed»). */
export function pickMissing(pick: SourcePick): string[] {
  if (pick.shape === 'CalcSubject') {
    // ✎ integ-calc-pi-4: a flow without `calcPermitType` (the list has not arrived yet) — the choice is incomplete: otherwise the dataset would be created without
    // the permit header join.
    return pick.calcSubjectCode === null ||
      pick.calcSubjectCode === undefined ||
      pick.calcSubjectCode.length === 0 ||
      pick.calcPermitType === undefined
      ? [t('reportDatasets.pick.calcSubject')]
      : [];
  }

  const needed: string[] = [];
  if (pick.templateCode === null) {
    needed.push(t('reportDatasets.pick.template'));
  }

  if (pick.sheetCode === null) {
    needed.push(t('reportDatasets.pick.sheet'));
  }

  if (pick.tableCode === null) {
    needed.push(t('reportDatasets.pick.table'));
  }

  return needed;
}

const SHAPES: readonly DatasetSourceShape[] = ['Wide', 'MonthRows', 'PermitFact', 'CalcSubject'];

function nameWithCode(name: string, code: string): string {
  return name.length > 0 && name !== code ? `${name} (${code})` : code;
}

function loadError(cause: unknown): string | undefined {
  if (cause === null || cause === undefined) {
    return undefined;
  }

  const forbidden = cause instanceof EcrApiError && cause.problem.status === 403;
  return forbidden ? t('reportDatasets.pick.forbidden') : t('reportDatasets.pick.loadFailed');
}

/**
 * Choosing a calculation flow for the «External calculation» source (integ-calc-pi-3): the list of flows with code and name;
 * disabled ones — marked (the description check will not let them through to publication).
 */
function CalcSubjectPicker({
  value,
  onChange,
}: {
  readonly value: SourcePick;
  readonly onChange: (next: SourcePick) => void;
}): JSX.Element {
  const subjects = useQuery(calcSubjectsQuery);
  const items = subjects.data ?? [];
  // ✎ integ-calc-pi-4: a flow chosen in advance by a link has no permit type until the list arrives — we supplement it.
  useEffect(() => {
    const code = value.calcSubjectCode;
    if (code === null || code === undefined || value.calcPermitType !== undefined) return;
    if (subjects.data === undefined) return;
    const found = subjects.data.find((item) => item.code === code);
    // An unknown (or deleted) code from the address is not a choice: we reset it, and «Still needed» names the flow.
    onChange(found === undefined ? { ...value, calcSubjectCode: null } : { ...value, calcPermitType: found.permitTypeCode ?? null });
  }, [subjects.data, value, onChange]);
  return (
    <Select
      label={t('reportDatasets.pick.calcSubject')}
      description={t('reportDatasets.pick.calcSubjectHint')}
      inputWrapperOrder={['label', 'input', 'description', 'error']}
      searchable
      nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
      data={items.map((item) => ({
        value: item.code,
        label: item.isActive
          ? nameWithCode(item.name, item.code)
          : t('reportDatasets.pick.calcSubjectInactive', { name: nameWithCode(item.name, item.code) }),
      }))}
      value={value.calcSubjectCode ?? null}
      error={
        loadError(subjects.error) ??
        (subjects.data !== undefined && items.length === 0 ? t('reportDatasets.pick.calcSubjectNone') : undefined)
      }
      onChange={(code) =>
        onChange({
          ...value,
          calcSubjectCode: code,
          calcPermitType: items.find((item) => item.code === code)?.permitTypeCode ?? null,
        })
      }
    />
  );
}

/**
 * Dataset source choice: the row form, then template → sheet → table or — for «External calculation» — the calculation
 * flow. Sheets and tables come from the last published template version: the table view (`rpt.tbl_…`) exists only for a
 * published one. Requires `Template.View`.
 */
export function SourceTablePicker({
  value,
  onChange,
}: {
  readonly value: SourcePick;
  readonly onChange: (next: SourcePick) => void;
}): JSX.Element {
  const templates = useQuery(templatesListQuery);
  const template = (templates.data?.items ?? []).find((item) => item.code === value.templateCode);

  const versions = useQuery({ ...templateVersionsQuery(template?.id), enabled: template !== undefined });
  const versionId = (versions.data?.items ?? [])
    .filter((version) => version.status === 'Published')
    .reduce<number | null>((best, version) => (best === null || version.id > best ? version.id : best), null);

  const structure = useQuery({
    queryKey: queryKeys.templates.version(versionId ?? 0),
    queryFn: () => apiFetch<TemplateStructureDto>(`/api/v1/template-versions/${String(versionId)}/structure`),
    enabled: versionId !== null,
  });

  const sheets = structure.data?.sheets ?? [];
  const sheet = sheets.find((item) => item.code === value.sheetCode);
  const noPublished = template !== undefined && versions.data !== undefined && versionId === null;

  const shapeSelect = (
    <Select
      label={t('reportDatasets.pick.shape')}
      description={t('reportDatasets.pick.shapeHint')}
      inputWrapperOrder={['label', 'input', 'description', 'error']}
      allowDeselect={false}
      data={[
        { value: 'Wide', label: t('reportDatasets.shape.wide') },
        { value: 'MonthRows', label: t('reportDatasets.shape.monthRows') },
        { value: 'PermitFact', label: t('reportDatasets.shape.permitFact') },
        { value: 'CalcSubject', label: t('reportDatasets.shape.calcSubject') },
      ]}
      value={value.shape}
      onChange={(shape) => {
        const next = SHAPES.find((item) => item === shape) ?? 'Wide';
        // Switching between a template table and a calculation flow resets the choice: they have nothing in common.
        onChange(
          (next === 'CalcSubject') === (value.shape === 'CalcSubject') ? { ...value, shape: next } : { ...EmptySourcePick, shape: next },
        );
      }}
    />
  );

  if (value.shape === 'CalcSubject') {
    return (
      <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
        <CalcSubjectPicker value={value} onChange={onChange} />
        {shapeSelect}
      </SimpleGrid>
    );
  }

  return (
    <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
      <Select
        label={t('reportDatasets.pick.template')}
        searchable
        nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
        data={[
          ...(templates.data?.items ?? [])
            .filter((item) => !item.isArchived)
            .map((item) => ({ value: item.code, label: nameWithCode(localized(item.nameL10n), item.code) })),
          ...truncatedOption(templates.data),
        ]}
        value={value.templateCode}
        error={loadError(templates.error) ?? (noPublished ? t('reportDatasets.pick.noPublished') : undefined)}
        onChange={(code) => onChange({ ...EmptySourcePick, shape: value.shape, templateCode: code })}
      />
      <Select
        label={t('reportDatasets.pick.sheet')}
        searchable
        disabled={versionId === null}
        nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
        data={sheets.map((item) => ({ value: item.code, label: nameWithCode(localized(item.nameL10n), item.code) }))}
        value={value.sheetCode}
        error={loadError(versions.error ?? structure.error)}
        onChange={(code) => onChange({ ...value, sheetCode: code, tableCode: null })}
      />
      <Select
        label={t('reportDatasets.pick.table')}
        searchable
        disabled={sheet === undefined}
        nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
        data={(sheet?.tables ?? []).map((item) => ({ value: item.code, label: nameWithCode(localized(item.nameL10n), item.code) }))}
        value={value.tableCode}
        onChange={(code) => onChange({ ...value, tableCode: code })}
      />
      {shapeSelect}
    </SimpleGrid>
  );
}
