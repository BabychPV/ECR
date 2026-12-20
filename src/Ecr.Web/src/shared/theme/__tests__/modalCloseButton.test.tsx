import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider, Modal } from '@mantine/core';
import { theme } from '../theme';

/**
 * Audit pass 5: the modal close button had no `aria-label` at all —
 * the screen reader announced only "button", with no hint of the action.
 *
 * ⛔ The string is static, NOT via `t()`: `theme` is created exactly once
 * at module load (FR-14.11), long before the string catalog
 * is loaded from the server. Substitution via `t()` here would freeze forever
 * as `⟦common.close⟧` — the same class of trap that `theme.ts` itself documents.
 */
describe('Modal: кнопка закриття має aria-label', () => {
  it('дефолт теми задає aria-label, а не лишає скрінрідер із голою "кнопкою"', () => {
    render(
      <MantineProvider theme={theme}>
        <Modal opened onClose={() => {}} title="Test">
          content
        </Modal>
      </MantineProvider>,
    );

    expect(screen.getByRole('button', { name: 'Close' })).toBeDefined();
  });
});
