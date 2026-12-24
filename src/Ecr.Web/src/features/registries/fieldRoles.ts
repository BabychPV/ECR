import { t } from '@/shared/i18n';

/**
 * Roles of a field: what it means for the application, whatever its code is (integ-registry-field-roles). The same lists are on
 * the server (`RegistryFieldRoles.Allowed`, `DocumentHeaderRoles.Allowed`), which refuses anything else.
 */
interface FieldRole {
  readonly role: string;
  readonly types: readonly string[];
  readonly label: () => string;
}

const RegistryRoles: readonly FieldRole[] = [
  { role: 'substance.code', types: ['String', 'Int', 'Decimal'], label: () => t('fieldRoles.substanceCode') },
  { role: 'nae.code', types: ['String'], label: () => t('fieldRoles.naeCode') },
];

const HeaderRoles: readonly FieldRole[] = [
  { role: 'document.facility', types: ['String', 'Lookup'], label: () => t('fieldRoles.facility') },
];

function options(roles: readonly FieldRole[], dataType: string, current: string): { value: string; label: string }[] {
  return [
    { value: '', label: t('fieldRoles.none') },
    // The current role stays in the list even when the type no longer fits, so that it can be seen and removed.
    ...roles
      .filter((item) => item.types.includes(dataType) || item.role === current)
      .map((item) => ({ value: item.role, label: item.label() })),
  ];
}

/** Choices for a registry field of this type; the first one is "No role". */
export function registryRoleOptions(dataType: string, current: string): { value: string; label: string }[] {
  return options(RegistryRoles, dataType, current);
}

/** Choices for a document header field of this type; the first one is "No role". */
export function headerRoleOptions(dataType: string, current: string): { value: string; label: string }[] {
  return options(HeaderRoles, dataType, current);
}

/** Name of a role; an unknown one - as is. */
export function roleLabel(role: string | null | undefined): string {
  if (role === null || role === undefined || role === '') return '—';
  return [...RegistryRoles, ...HeaderRoles].find((item) => item.role === role)?.label() ?? role;
}
