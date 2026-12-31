import { t } from '@/shared/i18n';
import type { DatasetSpec } from './draftModel';

type Source = DatasetSpec['sources'][number];

/** The kind of a source that starts from a permit, a registry or the gas composition (F399); `null` - a table or a calculation. */
export function baseShapeText(source: Pick<Source, 'shape'>): string | null {
  switch (source.shape) {
    case 'Permit':
      return t('reportDatasets.shape.permit');
    case 'PermitTable':
      return t('reportDatasets.shape.permitTable');
    case 'Registry':
      return t('reportDatasets.shape.registry');
    case 'GasComposition':
      return t('reportDatasets.shape.gasComposition');
    default:
      return null;
  }
}

function startText(source: Source): string {
  const start = source.base;
  switch (start?.gasLevel) {
    case 'Flow':
      return t('reportDatasets.gasLevel.flow');
    case 'Variant':
      return t('reportDatasets.gasLevel.variant');
    case 'Component':
      return t('reportDatasets.gasLevel.component');
    default:
      return [start?.permitType, start?.table, start?.registry].filter((code) => (code ?? '') !== '').join(' / ');
  }
}

/** The kind and what the source starts from, for example «Permit: TYPE_A»; `null` - a table or a calculation. */
export function baseTitle(source: Source): string | null {
  const shape = baseShapeText(source);
  return shape === null ? null : `${shape}: ${startText(source)}`;
}
