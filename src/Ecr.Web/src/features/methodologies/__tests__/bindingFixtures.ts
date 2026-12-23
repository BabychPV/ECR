import type {
  BindingCountsDto,
  BindingIssueDto,
  BindingPageDto,
  BindingRowDto,
  BindingState,
  BindingSummaryDto,
  BindingTemplateVersionDto,
} from '@/api/types';

/** Answers of the two binding reads for the tests of the methodology page. The names are invented. */
export const SummaryUrl = '/api/v1/methodologies/1/bindings/summary';
export const ListUrl = '/api/v1/methodologies/1/bindings/page?';

const nothing: BindingCountsDto = { tables: 0, outputs: 0, pairs: 0, columns: 0 };

export function issue(
  state: BindingState,
  tableCodes: string[],
  outputCodes: string[],
  columns: number,
  months: number[] = [],
): BindingIssueDto {
  return {
    state,
    tableCodes,
    outputCodes,
    counts: { tables: tableCodes.length, outputs: outputCodes.length, pairs: tableCodes.length * outputCodes.length, columns },
    months,
  };
}

export function templateVersion(id: number, over: Partial<BindingTemplateVersionDto> = {}): BindingTemplateVersionDto {
  return {
    templateVersionId: id,
    templateCode: 'PLANT',
    templateNameL10n: { values: { en: 'Plant' } },
    version: `1.${String(id)}`,
    status: 'Published',
    isCurrent: true,
    automatic: nothing,
    issues: [],
    ...over,
  };
}

export function summary(total: number, templateVersions: BindingTemplateVersionDto[]): BindingSummaryDto {
  return { scriptVersion: 'V7', total, templateVersions };
}

export function row(id: number, state: BindingState = 'Automatic', over: Partial<BindingRowDto['binding']> = {}): BindingRowDto {
  return {
    binding: {
      id,
      tableDefId: 1,
      columnDefId: id,
      methodologyId: 1,
      outputCode: `OUT_${String(id)}`,
      matchJson: '{}',
      isActive: state !== 'SwitchedOff',
      tableCode: 'T_MAIN',
      tableNameL10n: null,
      columnCode: `C_${String(id)}`,
      ...over,
    },
    state,
    templateCode: 'PLANT',
    templateVersion: '1.4',
    isCurrentVersion: true,
  };
}

/** The server's page: search and kind over all rows, then the cursor. */
export function pageOf(rows: readonly BindingRowDto[], url: string): BindingPageDto {
  const query = new URL(url, 'http://localhost').searchParams;
  const search = (query.get('search') ?? '').toLowerCase();
  const state = query.get('state');
  const found = rows.filter(
    (item) =>
      (state === null || item.state === state) &&
      [item.binding.tableCode, item.binding.columnCode, item.binding.outputCode].some((code) =>
        (code ?? '').toLowerCase().includes(search),
      ),
  );
  const from = Number(query.get('cursor') ?? '0');
  const next = from + Number(query.get('limit'));

  return { items: found.slice(from, next), nextCursor: next < found.length ? String(next) : null, totalCount: found.length };
}
