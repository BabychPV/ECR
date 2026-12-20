import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { apiFetch } from '@/api/client';
import type { SimulationResultDto } from '@/api/types';
import { renderWithQuery } from '@/test/render';
import { TestCaseRunner } from '../TestCaseRunner';

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => key,
}));

/**
 * B21: a test verdict without mismatches does not yet mean "green". A table row must show the colour of the server
 * VERDICT: until now it looked only at the length of the mismatch list and would have painted a red
 * verdict without mismatches green.
 *
 * Proof: return an unconditional green badge for `mismatches.length === 0` in `TestCaseRunner.tsx` — the
 * first test goes red.
 */
const result = (testCases: SimulationResultDto['testCases'], isGreen: boolean): SimulationResultDto => ({
  outputs: {},
  diffWithPublished: {},
  trace: [],
  testCases,
  isGreen,
});

let reply: SimulationResultDto;

beforeEach(() => {
  vi.mocked(apiFetch).mockReset();
  vi.mocked(apiFetch).mockImplementation(() => Promise.resolve(reply));
});

async function runAndGetRow(code: string): Promise<HTMLElement> {
  renderWithQuery(<TestCaseRunner methodologyId={11} methodologyVersionId={80} periodKey={202609} />);
  await userEvent.click(screen.getByRole('button', { name: 'expressions.runTests' }));
  const cell = await screen.findByRole('cell', { name: code });

  return cell.closest('tr') as HTMLElement;
}

describe('TestCaseRunner — тест без очікувань', () => {
  it('червоний вердикт без розбіжностей показано червоним, а не зеленим', async () => {
    reply = result([{ code: 'PARITY_1', isGreen: false, mismatches: [] }], false);

    const row = await runAndGetRow('PARITY_1');

    expect(within(row).getByText('expressions.testsRed')).toBeTruthy();
    expect(within(row).queryByText('expressions.testsGreen')).toBeNull();
  });

  it('зелений вердикт і далі зелений', async () => {
    reply = result([{ code: 'GOLD_P1', isGreen: true, mismatches: [] }], true);

    const row = await runAndGetRow('GOLD_P1');

    expect(within(row).getByText('expressions.testsGreen')).toBeTruthy();
    expect(within(row).queryByText('expressions.testsRed')).toBeNull();
  });

  /**
   * B54: the "why red" hint — only when the set is red while every case is green (nothing was expected).
   * Mutation: remove the `every(isGreen)` condition or show the hint always — the second/third test goes red.
   */
  it('показує підказку, коли набір червоний лише через відсутність очікувань', async () => {
    reply = result([{ code: 'PARITY_1', isGreen: true, mismatches: [] }], false);

    await runAndGetRow('PARITY_1');

    expect(screen.getByText('expressions.noExpectationsHint')).toBeTruthy();
  });

  it('не показує підказку, коли набір зелений', async () => {
    reply = result([{ code: 'GOLD_P1', isGreen: true, mismatches: [] }], true);

    await runAndGetRow('GOLD_P1');

    expect(screen.queryByText('expressions.noExpectationsHint')).toBeNull();
  });

  it('не показує підказку, коли червоний через справжню розбіжність', async () => {
    reply = result(
      [
        {
          code: 'GOLD_P1',
          isGreen: false,
          mismatches: [{ outputCode: 'OUT', expected: '1', actual: '2', tolerance: '0', substanceEntryId: null }],
        },
      ],
      false,
    );

    await runAndGetRow('GOLD_P1');

    expect(screen.queryByText('expressions.noExpectationsHint')).toBeNull();
  });
});
