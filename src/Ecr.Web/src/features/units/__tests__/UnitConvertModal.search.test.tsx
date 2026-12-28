import { expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import UnitConvertModal from '@/features/units/UnitConvertModal';
import type { UnitRef } from '@/api/types';
import { testTheme } from '@/test/render';

const units = [
  { id: 1, code: 'Sm3', dimensionId: 1 },
  { id: 2, code: 't', dimensionId: 2, symbolL10n: { en: 't' } },
  { id: 3, code: 'tonne_uk', dimensionId: 2, symbolL10n: { en: 't' } },
] as unknown as UnitRef[];

/** The converter lists units by symbol: the code still finds one, and two with one symbol do not look alike. */
it('finds a unit by its code and tells apart two units with one symbol', async () => {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient()}>
        <UnitConvertModal units={units} initialFrom={null} onClose={() => undefined} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  const from = await screen.findByRole('textbox', { name: /units\.from/ });
  fireEvent.click(from);
  expect((await screen.findAllByRole('option')).map((option) => option.textContent)).toEqual(['Sm³', 't [t]', 't [tonne_uk]']);

  fireEvent.change(from, { target: { value: 'sm3' } });
  expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['Sm³']);
});
