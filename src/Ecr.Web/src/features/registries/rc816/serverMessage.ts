import { t } from '@/shared/i18n';

/**
 * A message text whose key came FROM THE SERVER: a batch row error
 * (`RegistryBatchRowError.messageKey`) or a registry rule violation
 * (`RegistryRuleViolationDto.messageKey`).
 *
 * ⚠ One place for the whole master-detail editor — so the guard `EndpointCoverageTests.DynamicKeySites`
 * knows exactly one `t()` call with a variable from this line. The key set is open (record and rule validation
 * on the server), the client does not enumerate it.
 */
export function serverMessage(messageKey: string, params: Readonly<Record<string, string>>): string {
  return t(messageKey, { ...params });
}
