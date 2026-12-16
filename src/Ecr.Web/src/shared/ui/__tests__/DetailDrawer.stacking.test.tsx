import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider, Modal } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';

/**
 * Живий дефект 16.12 (`/admin/jobs` → шторка задачі → «Cancel job»): підтвердження малювалось ПІД шторкою.
 * Шторка й `Modal` Mantine мали однаковий `z-index` (200), а порядок тоді вирішує порталь, змонтований раніше, —
 * `Modal` сторінки змонтований одразу, шторка пізніше, тож шторка лягала зверху. Діалог, відкритий зі шторки, мусить
 * мати суворо більший `z-index`.
 */

const MantineModalZIndex = 200;

/** Обчислений `z-index` кореня шару: `--mb-z-index` (Mantine) із розкриттям `var(--mantine-z-index-modal)`. */
function layerZIndex(root: Element | null): number {
  expect(root).not.toBeNull();
  const raw = (root as HTMLElement).style.getPropertyValue('--mb-z-index').trim();
  if (raw === '' || raw.startsWith('var(')) return MantineModalZIndex;

  return Number(raw);
}

afterEach(cleanup);

describe('шари: діалог поверх шторки', () => {
  it('Modal, відкритий зі шторки, має більший z-index за шторку', () => {
    render(
      <MantineProvider theme={theme}>
        <MemoryRouter initialEntries={['/?panel=job-1']}>
          <Modal opened onClose={() => {}} title="Confirm" data-testid="confirm-modal">
            ok
          </Modal>
          <DetailDrawer panelId="job-1" title="Job" closeLabel="Close panel">
            body
          </DetailDrawer>
        </MemoryRouter>
      </MantineProvider>,
    );

    const drawerRoot = document.querySelector('[data-panel="job-1"]');
    const modalRoot = screen.getByTestId('confirm-modal');

    expect(layerZIndex(modalRoot)).toBeGreaterThan(layerZIndex(drawerRoot));
  });
});
