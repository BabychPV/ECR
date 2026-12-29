import type { JSX } from 'react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import type { DataSource } from '@/features/integration/dataSourceApi';
import { SourceEntitiesTab } from '@/features/integration/SourceEntitiesTab';
import { SourceEntitiesQueryKey } from '@/features/integration/sourceEntityApi';

/** The setup of a connection's items over the server's list, as the page gives it (F294): the page itself is not needed here. */
export function SetupTab({ source, readOnly = false }: { readonly source: DataSource; readonly readOnly?: boolean }): JSX.Element | null {
  const reads = useQuery({ queryKey: SourceEntitiesQueryKey, queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources') });
  if (reads.data === undefined) return null;

  return <SourceEntitiesTab source={source} rows={reads.data.filter((row) => row.dataSourceId === source.id)} readOnly={readOnly} />;
}
