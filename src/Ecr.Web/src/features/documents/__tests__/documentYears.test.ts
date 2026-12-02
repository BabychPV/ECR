import { describe, expect, it, vi, beforeEach } from 'vitest';
import { listDocumentYears, withSelectedYear } from '../documentYears';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', () => ({ apiFetch }));

describe('documentYears (b27)', () => {
  beforeEach(() => apiFetch.mockReset());

  it('listDocumentYears: один запит GET /documents/years, роки як є', async () => {
    apiFetch.mockResolvedValue({ years: [2027, 2026] });

    await expect(listDocumentYears()).resolves.toEqual([2027, 2026]);
    expect(apiFetch).toHaveBeenCalledTimes(1);
    expect(apiFetch).toHaveBeenCalledWith('/api/v1/documents/years');
  });

  it('withSelectedYear: від новішого; обраний рік лишається, навіть якщо сервер його не віддав', () => {
    expect(withSelectedYear([2024, 2026], null)).toEqual([2026, 2024]);
    expect(withSelectedYear([2026], 2025)).toEqual([2026, 2025]);
  });

  it('withSelectedYear: поки запит у дорозі — лише обраний рік (список повний після відповіді, без очікування календарів)', () => {
    expect(withSelectedYear(undefined, 2026)).toEqual([2026]);
    expect(withSelectedYear(undefined, null)).toEqual([]);
  });
});
