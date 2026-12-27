import { t } from '@/shared/i18n';
import { diffValueLabel, layoutKindLabel, rowModeLabel } from '@/features/templates/enumLabels';
import { catalogMonthName } from '@/shared/format/monthName';

/**
 * A changed property in the preview of a move to another version: its name, what it was and what it becomes.
 *
 * The server sends the property and the words of the code (`VersionMigrationPlanner`), and names a unit and a registry itself. A text a person
 * wrote (a header, a default value) is shown as it came, and so is a property not known here: `migrationChangeText.guard.test.ts` reads the
 * properties from the server's source and is red for one without a text.
 */
export function migrationChangeText(field: string, oldValue: string | null | undefined, newValue: string | null | undefined): string {
  // The server says these itself, "column: was → becomes" one after another.
  if (field === 'RowDefaults') return `${fieldLabel(field)}: ${valueText(field, newValue)}`;
  return `${fieldLabel(field)}: ${valueText(field, oldValue)} → ${valueText(field, newValue)}`;
}

const NAMED_FIELDS: ReadonlySet<string> = new Set(['DefaultValue', 'RowDefaults', 'LookupRegistryDefId']);

function fieldLabel(field: string): string {
  switch (field) {
    case 'Name':
      return t('sheets.name');
    case 'Code':
      return t('columns.code');
    case 'RowMode':
      return t('tableDef.rowMode');
    case 'LayoutKind':
      return t('tableDef.layoutKind');
    case 'MonthPlacement':
      return t('columns.month');
    case 'MonthLink':
      return t('documents.migrateFieldMonthLink');
    case 'IsReadOnly':
      return t('rows.readOnly');
    case 'CellFormulas':
      return t('methodologies.formulas');
    case 'Bindings':
      return t('methodologies.outputCoverageBindings');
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
    case 'RowDefaults':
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
  if (value === null || value === undefined || value === '') return '—';
  // A registry the reader may not see: the server sends this word in place of its name and of the names of its entries (`VersionMigrationItemNames`).
  if (NAMED_FIELDS.has(field)) return value.replaceAll('{noAccess}', () => t('campaign.att.noAccess'));
  switch (field) {
    case 'DataType':
    case 'IsRequired':
      return diffValueLabel('Modified', value);
    case 'RowMode':
      return rowModeLabel(value);
    case 'LayoutKind':
      return layoutKindLabel(value);
    case 'MonthPlacement':
      return value === 'none' ? t('columns.monthNone') : (catalogMonthName(Number(value)) ?? value);
    case 'IsReadOnly':
      return value === 'readOnly' ? t('mapping.yes') : value === 'editable' ? t('mapping.no') : value;
    case 'IsHidden':
    case 'ShowTotal':
      return value === 'True' ? t('mapping.yes') : value === 'False' ? t('mapping.no') : value;
    case 'CellFormula':
      return value === 'input' ? t('documents.migrateValueTyped') : value === 'formula' ? t('enum.dataType.Formula') : value;
    default:
      return value;
  }
}
