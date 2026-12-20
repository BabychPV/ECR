import { describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { CellColorMenu } from '../CellColorMenu';
import { StandardColours, ThemeColours, ThemeShades } from '../userCellStyle';

/**
 * CL-23 (B-9): palette swatches have a human-readable name for the screen reader.
 *
 * ⛔ The button name (`aria-label`) STAYS hex: e2e (`cellColor.spec.ts`, `cellColorLive.spec.ts`) looks up
 * the swatch by `getByRole('button', { name: '#c00000', exact: true })`. The name is in `aria-description`.
 *
 * ⚠ The catalogue is not brought up here, so `t()` returns the marked key: the test proves WHICH key is on
 * the swatch, and the name text is guarded by the seed (`SeedTranslationTests`/`SeedCatalogTextTests`).
 */
async function openFill(): Promise<void> {
  render(
    <MantineProvider>
      <CellColorMenu onApply={vi.fn()} disabled={false} disabledHint={null} />
    </MantineProvider>,
  );
  await userEvent.click(screen.getByTestId('cell-color-fill'));
  await screen.findByRole('button', { name: '#ffff00' });
}

describe('CellColorMenu: назви зразків', () => {
  it('ім’я зразка = hex, назва кольору - в aria-description', async () => {
    await openFill();

    const red = screen.getByRole('button', { name: '#c00000' });

    expect(red.getAttribute('aria-label')).toBe('#c00000');
    expect(red.getAttribute('aria-description')).toContain('grid.cellColor.name.darkRed');
    expect(red.getAttribute('title')).toContain('#c00000');
  });

  it('відтінок теми називає і базовий колір, і ступінь', async () => {
    await openFill();

    // The first shade of white: 80% lighter; the hex matches no swatch of another row.
    const hex = ThemeShades[0]?.[4] ?? '';
    const swatch = screen.getByRole('button', { name: hex });
    const description = swatch.getAttribute('aria-description') ?? '';

    expect(description).toContain('grid.cellColor.name.blue');
    expect(description).toContain('grid.cellColor.shade.lighter80');
  });

  it('кожен зразок палітри має назву', async () => {
    await openFill();

    const all = new Set<string>([...ThemeColours, ...StandardColours, ...ThemeShades.flat()]);

    for (const hex of all) {
      for (const swatch of screen.getAllByRole('button', { name: hex })) {
        expect(swatch.getAttribute('aria-description') ?? '').not.toBe('');
      }
    }
  });
});
