import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ b27: роки фільтра «Year» переліку документів — одним запитом (`GET /documents/years`, лише видимі проєкти), без календаря
 * кожного проєкту. Окремий файл, а не `documents/api.ts`: той спільний з маршрутом DocumentPage, що стоїть біля межі 250 КБ.
 */
export function listDocumentYears(): Promise<number[]> {
  return apiFetch<components['schemas']['DocumentYearsResponse']>('/api/v1/documents/years').then((response) => [...response.years]);
}

/** Роки зі сервера + обраний (з адреси), від новішого; поки запит у дорозі — лише обраний. */
export function withSelectedYear(years: readonly number[] | undefined, selected: number | null): number[] {
  const all = new Set(years);
  if (selected !== null) all.add(selected);

  return [...all].sort((a, b) => b - a);
}
