import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider, Modal } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';

/**
 * Live defect 16.12 (`/admin/jobs` → job drawer → «Cancel job»): the confirmation was drawn UNDER the drawer.
 * The drawer and Mantine `Modal` had the same `z-index` (200), and the order is then decided by the portal mounted earlier —
 * the page's `Modal` is mounted immediately, the drawer later, so the drawer lay on top. A dialog opened from the drawer must
 * have a strictly greater `z-index`.
 */

const MantineModalZIndex = 200;

/** Computed `z-index` of the layer root: `--mb-z-index` (Mantine) with `var(--mantine-z-index-modal)` expanded. */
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
