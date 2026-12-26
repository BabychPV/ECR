import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { DocumentSummary, PeriodCalendarDto } from '@/api/types';
import { isYearLayout, yearAnchorOf } from './yearLayout';

/**
 * perf-doc-open-requests: `true` while a "year" document is open on a month that is not its year anchor, or it is not known yet whether it
 * is. The page goes to the anchor by itself (`DocumentPage`, LAND-YEAR L7a), so whatever is read for this month is thrown away: until then
 * nothing but the card and the table list is read, and the page keeps its loading state instead of showing the month for a moment.
 *
 * The calendar is the page's own query (the same key — one request). Its failure, or a calendar without this year, is "not pending":
 * the page then stays on the month, as before. The first month of a year cannot have an earlier anchor, so it does not wait.
 */
export function useAnchorPending(card: DocumentSummary | undefined, periodKey: number): boolean {
  const projectId = card?.projectId ?? null;
  const maybeMonth = card !== undefined && isYearLayout(card.templateLayout, card.periodKind) && periodKey % 100 > 1;
  const calendar = useQuery({
    queryKey: ['periods', projectId],
    queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(projectId ?? 0)}/periods`),
    enabled: maybeMonth && projectId !== null,
  });
  if (!maybeMonth || projectId === null) return false;
  if (calendar.data === undefined) return !calendar.isError;
  const anchor = yearAnchorOf(calendar.data?.periods?.map((period) => period.periodKey), periodKey);

  return anchor !== null && anchor !== periodKey;
}
