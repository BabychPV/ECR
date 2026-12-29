import type { JSX, ReactNode } from 'react';
import { EcrApiError } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { mayPass } from '@/shared/ui/failedRead';
import { keptRead } from '@/shared/ui/keptRead';
import { Notice } from './parts';

/** The answer of `GET /api/v1/sources`, as the page has it. */
export interface ReadsQuery {
  readonly data: readonly SourceEntityStatus[] | undefined;
  readonly error: unknown;
  readonly isPending: boolean;
  readonly dataUpdatedAt: number;
  readonly refetch: () => unknown;
}

/**
 * F322: what may be shown of an answer. ⛔ After a refusal nothing: the names and numbers beside the list are from the same reading and go
 * together with it.
 */
export function answered<T>(query: { readonly data: T | undefined; readonly error: unknown }): T | undefined {
  return query.error !== null && !mayPass(query.error) ? undefined : query.data;
}

/** The states of "What is read" that are not the list: loading, a refusal, an error, nothing yet. */
export function ReadsState({
  query,
  empty,
  emptyTitle,
  emptyHint,
  children,
}: {
  readonly query: ReadsQuery;
  readonly empty: boolean;
  readonly emptyTitle: string;
  readonly emptyHint: string;
  readonly children: ReactNode;
}): JSX.Element {
  const { lost, notice } = keptRead(query);
  if (lost !== null) {
    return query.error instanceof EcrApiError && query.error.problem.status === 403 ? (
      <div data-table-state="denied">
        <Notice tone="info">
          <strong>{t('sources.page.noRight')}</strong>
          <br />
          {t('sources.page.noRightHint')}
        </Notice>
        <ErrorAlert error={query.error} />
      </div>
    ) : (
      <div data-table-state="error">{lost}</div>
    );
  }
  if (query.data === undefined) return <LoadingRows />;
  if (empty) {
    return (
      <>
        {notice}
        <div className="ecr-src-empty" data-table-state="empty">
          <h3>{emptyTitle}</h3>
          <p>{emptyHint}</p>
        </div>
      </>
    );
  }

  return (
    <>
      {notice}
      {children}
    </>
  );
}

/** Grey lines in the place of the rows that are being loaded. */
export function LoadingRows(): JSX.Element {
  return (
    <div role="status" aria-label={t('common.loading')} data-table-state="loading">
      {Array.from({ length: 8 }, (_, row) => (
        <div key={row} className="ecr-src-skeleton" aria-hidden="true">
          {Array.from({ length: 5 }, (_unused, cell) => (
            <span key={cell} />
          ))}
        </div>
      ))}
    </div>
  );
}
