import { localized } from '@/shared/i18n/localized';
import type { DataSource } from './dataSourceApi';

/**
 * Connection name in the user's language; none at all — the code.
 *
 * ⚠ `nameL10n` in `DataSourceView` is a FLAT language map, not `{ values }` as
 * in the other `…L10n`; hence the wrapper here, not a change to `localized`.
 *
 * ⚠ A separate module (`D-132`): the connection list and the run log pull only the name, not the connection drawer
 * (`DataSourceDrawer` — a lazy chunk). The drawer re-exports — existing imports and tests unchanged.
 */
export function dataSourceName(source: DataSource): string {
  const name = localized({ values: source.nameL10n });

  return name.length > 0 ? name : source.code;
}
