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
 * Незавершений вибір джерела: кожен наступний рівень скидається зміною попереднього. Форма `CalcSubject` («Зовнішній
 * розрахунок») замість таблиці шаблону обирає потік розрахунку (`calcSubjectCode`, тип дозволу потоку — `calcPermitType`).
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

/** Готове посилання на джерело або `null`, поки вибір не завершено. */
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

/** Підписи полів, яких ще не вибрано (для «Ще потрібно»). */
export function pickMissing(pick: SourcePick): string[] {
  if (pick.shape === 'CalcSubject') {
    // ✎ integ-calc-pi-4: потік без `calcPermitType` (перелік ще не приїхав) — вибір не завершено: інакше набір створився б без
    // приєднання шапки дозволу.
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
 * Вибір потоку розрахунку для джерела «Зовнішній розрахунок» (integ-calc-pi-3): перелік потоків із кодом і назвою;
 * вимкнені — з позначкою (перевірка опису не пропустить їх до публікації).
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
  // ✎ integ-calc-pi-4: потік, обраний наперед посиланням, не має типу дозволу, доки перелік не приїхав, — доповнюємо.
  useEffect(() => {
    const code = value.calcSubjectCode;
    if (code === null || code === undefined || value.calcPermitType !== undefined) return;
    if (subjects.data === undefined) return;
    const found = subjects.data.find((item) => item.code === code);
    // Невідомий (чи видалений) код з адреси — не вибір: скидаємо, і «Ще потрібно» називає потік.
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
 * Вибір джерела набору: форма рядків, далі шаблон → аркуш → таблиця або — для «Зовнішнього розрахунку» — потік
 * розрахунку. Аркуші й таблиці беруться з останньої опублікованої версії шаблону: вʼюху таблиці (`rpt.tbl_…`) має лише
 * опублікована. Потребує `Template.View`.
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
        // Перехід між таблицею шаблону й потоком розрахунку скидає вибір: спільного в них немає.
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
