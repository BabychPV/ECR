import type { JSX } from 'react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { MyStandInsDialog } from '@/features/standIns/MyStandInsDialog';
import { StandInDialog } from '@/features/standIns/StandInDialog';
import { mantineProviderProps } from '@/shared/theme/provider';
import { Themes } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { answer, mine, standIn } from './fixture';

beforeAll(async () => {
  await import('@/shared/dates/DateInputWithStyles');
});
afterEach(() => vi.unstubAllGlobals());

describe('stand-ins: accessibility', { timeout: 120_000 }, () => {
  for (const colorScheme of Themes) {
    it(`${colorScheme}: the list and the dialog have no blocking violations`, async () => {
      answer([], { mine: mine({ forMe: [standIn(), standIn({ id: 6, state: 'Ended', canChange: false, canEnd: false })] }) });
      const at = (element: JSX.Element): JSX.Element => (
        <MantineProvider {...mantineProviderProps} forceColorScheme={colorScheme}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <MemoryRouter>{element}</MemoryRouter>
          </QueryClientProvider>
        </MantineProvider>
      );
      const page = render(at(<MyStandInsDialog userId={1} onClose={vi.fn()} />));
      await screen.findByTestId('stand-in-table');
      const list = await findViolations(screen.getByRole('dialog'));
      expect(list, describeViolations(list)).toHaveLength(0);
      page.unmount();

      const entry = standIn({ allDocuments: false, documents: [{ id: 42, businessKey: 'NORTH-A' }] });
      render(
        at(
          <StandInDialog
            choices={[{ projectId: 7, projectCode: 'NORTH2027', ownerUserId: 1, ownerName: null, today: '2027-03-01', documentCount: 6, canAllowApproval: true }]}
            entries={[entry]}
            entry={entry}
            onClose={vi.fn()}
          />,
        ),
      );
      await screen.findByLabelText('⟦standIn.dialog.lastDay⟧');
      const dialog = await findViolations(screen.getByRole('dialog'));
      expect(dialog, describeViolations(dialog)).toHaveLength(0);
    });
  }
});
