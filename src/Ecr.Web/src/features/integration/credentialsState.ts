import type { DataSource } from './dataSourceApi';

/** Key of the full text of the state of the credentials (P-1126-SRCCRED); `null` - they are fine. */
export function credentialsStateKeyOf(source: Pick<DataSource, 'credentialsState'>): string | null {
  if (source.credentialsState === 'Rejected') return 'sources.credentialsRejected';
  if (source.credentialsState === 'Unreadable') return 'sources.credentialsUnreadable';

  return null;
}
