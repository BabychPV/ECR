import { cleanup, fireEvent, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { apiFetch } from '@/api/client';
import { renderWithQuery } from '@/test/render';
import { AreaSelect } from '../AreaSelect';

vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch: vi.fn() }));

/** Район NAE - вибір зі списку `AIR_AREA` (людина 04.11), порожній варіант - «без району». */
describe('AreaSelect', () => {
  beforeEach(() => {
    vi.mocked(apiFetch).mockReset();
    // ✎ no-hardcode-templates PR9: код довідника районів — від сервера за роллю `air.area`.
    vi.mocked(apiFetch).mockImplementation((path: string) =>
      Promise.resolve(
        path === '/api/v1/registries/system-codes'
          ? [{ role: 'air.area', code: 'AREAS_X' }]
          : {
              items: [{ id: 11, code: 'OFFSHORE', display: 'Offshore' }, { id: 12, code: 'ONSHORE', display: 'Onshore' }],
              nextCursor: null,
              totalCount: 2,
            },
      ),
    );
  });
  afterEach(cleanup);

  it('читає довідник ролі air.area (код від сервера), дає порожній варіант і віддає код вибраного запису', async () => {
    const onChange = vi.fn();
    renderWithQuery(<AreaSelect label="Area" value="" onChange={onChange} />);

    const select = (await screen.findByRole('textbox', { name: 'Area' })) as HTMLInputElement;
    await waitFor(() => expect(select.disabled).toBe(false));
    fireEvent.click(select);
    await waitFor(() => expect(screen.getAllByRole('option')).toHaveLength(3));
    // Код із відповіді сервера, а не з коду клієнта: інший код ролі — інший довідник.
    expect(vi.mocked(apiFetch).mock.calls.some(([path]) => String(path).includes('/registries/AREAS_X/rows'))).toBe(true);
    // Перший варіант - порожній («без району»).
    expect(screen.getAllByRole('option')[0]?.textContent).toMatch(/permits\.nae\.manual\.areaNone/);
    fireEvent.click(screen.getByRole('option', { name: /Onshore/ }));
    expect(onChange).toHaveBeenCalledWith('ONSHORE');
  });

  it('значення, якого немає в довіднику (старі дані), лишається видимим, а не підміняється', async () => {
    renderWithQuery(<AreaSelect label="Area" value="_____" onChange={vi.fn()} />);

    const select = (await screen.findByRole('textbox', { name: 'Area' })) as HTMLInputElement;
    await waitFor(() => expect(select.disabled).toBe(false));
    fireEvent.click(select);
    await waitFor(() => expect(screen.getAllByRole('option')).toHaveLength(4));
    expect(select.value).toBe('_____');
  });
});