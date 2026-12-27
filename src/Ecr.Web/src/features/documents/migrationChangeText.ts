import { t } from '@/shared/i18n';
import { diffValueLabel } from '@/features/templates/enumLabels';

/**
 * A changed property in the preview of a move to another version: its name, what it was and what it becomes.
 *
 * The server sends the property and the words of the code (`VersionMigrationPlanner`). A property not known here, and a text a person wrote
 * (a header, a default value), are shown as they came.
 */
export function migrationChangeText(field: string, oldValue: string | null | undefined, newValue: string | null | undefined): string {
  return `${fieldLabel(field)}: ${valueText(field, oldValue)} → ${valueText(field, newValue)}`;
}

function fieldLabel(field: string): string {
  switch (field) {
    case 'DataType':
      return t('columns.dataType');
    case 'IsRequired':
      return t('columns.required');
    case 'HeaderL10n':
      return t('columns.header');
    case 'LabelL10n':
      return t('rows.label');
    case 'Ordinal':
      return t('columns.ordinal');
    case 'DisplayFormat':
      return t('columns.displayFormat');
    case 'DefaultValue':
      return t('columns.defaultValue');
    case 'Precision':
      return t('columns.precision');
    case 'Scale':
      return t('columns.scale');
    case 'UnitId':
      return t('columns.unit');
    case 'LookupRegistryDefId':
      return t('columns.lookupRegistryDefId');
    case 'IsHidden':
      return t('columns.hidden');
    case 'ShowTotal':
      return t('columns.showTotal');
    case 'CellFormula':
      return t('enum.dataType.Formula');
    default:
      return field;
  }
}

function valueText(field: string, value: string | null | undefined): string {
  if (value === null || value === undefined) return '—';
  switch (field) {
    case 'DataType':
    case 'IsRequired':
      return diffValueLabel('Modified', value);
    case 'IsHidden':
    case 'ShowTotal':
      return value === 'True' ? t('mapping.yes') : value === 'False' ? t('mapping.no') : value;
    case 'CellFormula':
      return value === 'input' ? t('documents.migrateValueTyped') : value === 'formula' ? t('enum.dataType.Formula') : value;
    default:
      return value;
  }
}
