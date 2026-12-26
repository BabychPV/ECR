import type { JSX } from 'react';
import { Code } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * Human name of the dependent object kind (`UsageItemDto.kind`) — shared by
 * both "where used" views: lookups (`BE-24`) and units (`BE-15`).
 *
 * ⚠ The list is exactly `UsageKinds.All` on the server (`Ecr.Application/Common/UsageKinds.cs`).
 * That each kind has a branch here and a row in the seed is guarded by
 * `UsageKindCatalogTests`: a new kind on the server without a name — red with its name.
 *
 * ⚠ Keys are literals in each branch, not a template from `kind`: this is how the
 * catalog guard (`EndpointCoverageTests`) sees them and requires a seed row.
 *
 * ⛔ An unknown value (a new kind on the server before the client) — the raw value
 * in `Code`, not empty and not an invented name: a person must see WHAT exactly
 * depends on the object, even if there is no name yet.
 */
export function UsageKindLabel({ kind }: { kind: string }): JSX.Element {
  switch (kind) {
    case 'templateColumn':
      return <>{t('usageKind.templateColumn')}</>;
    case 'templateHeaderField':
      return <>{t('usageKind.templateHeaderField')}</>;
    case 'templateRow':
      return <>{t('usageKind.templateRow')}</>;
    case 'registryField':
      return <>{t('usageKind.registryField')}</>;
    case 'methodologySubstance':
      return <>{t('usageKind.methodologySubstance')}</>;
    case 'sourceEntity':
      return <>{t('usageKind.sourceEntity')}</>;
    case 'methodologyConstant':
      return <>{t('usageKind.methodologyConstant')}</>;
    case 'methodologyFormula':
      return <>{t('usageKind.methodologyFormula')}</>;
    case 'methodologyOutput':
      return <>{t('usageKind.methodologyOutput')}</>;
    case 'fieldMap':
      return <>{t('usageKind.fieldMap')}</>;
    case 'unitConversion':
      return <>{t('usageKind.unitConversion')}</>;
    case 'derivedUnit':
      return <>{t('usageKind.derivedUnit')}</>;
    case 'dimensionBase':
      return <>{t('usageKind.dimensionBase')}</>;
    case 'data':
      return <>{t('usageKind.data')}</>;
    case 'templateFormula':
      return <>{t('usageKind.templateFormula')}</>;
    case 'calculationBinding':
      return <>{t('usageKind.calculationBinding')}</>;
    case 'methodologyRule':
      return <>{t('usageKind.methodologyRule')}</>;
    case 'methodologyIndirectRead':
      return <>{t('usageKind.methodologyIndirectRead')}</>;
    case 'methodologyPossibleRead':
      return <>{t('usageKind.methodologyPossibleRead')}</>;
    case 'methodologyRowFilter':
      return <>{t('usageKind.methodologyRowFilter')}</>;
    case 'methodologyRequiredInput':
      return <>{t('usageKind.methodologyRequiredInput')}</>;
    case 'rowWindowMap':
      return <>{t('usageKind.rowWindowMap')}</>;
    case 'validationRule':
      return <>{t('usageKind.validationRule')}</>;
    case 'registryRule':
      return <>{t('usageKind.registryRule')}</>;
    case 'document':
      return <>{t('usageKind.document')}</>;
    case 'calcStreamRule':
      return <>{t('usageKind.calcStreamRule')}</>;
    case 'permitBinding':
      return <>{t('usageKind.permitBinding')}</>;
    case 'reportDataset':
      return <>{t('usageKind.reportDataset')}</>;
    default:
      return <Code>{kind}</Code>;
  }
}
