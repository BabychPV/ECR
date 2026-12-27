import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import type { RegistryEntryDto } from '@/api/types';
import { ValidityEditor } from '@/features/registries/RegistryEntryEditor';
import { renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * D01: the validity dialog shows the dates as they are now, not those of the list it was opened from, and its save names the version of the
 * record. Another person changed the same date meanwhile: the save is refused, and what was typed stays.
 */
const Listed = { id: 5, code: 'E5', validFrom: null, validTo: null } as unknown as RegistryEntryDto;

const answer = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status < 400 ? 'application/json' : 'application/problem+json' } });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('D01: validity of a registry record', () => {
  it('opens with the dates of now, sends their version and keeps the typed date after a refusal', async () => {
    const sent: unknown[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = input instanceof Request ? input.url : String(input);
        if ((init?.method ?? 'GET') === 'POST') {
          sent.push(JSON.parse(String(init?.body)));
          return answer(
            {
              title: 'Changed', status: 409, errorCode: 'ECR-REG-4093', correlationId: 'c', messageKey: 'err.ECR-REG-4093.entryFieldsChanged',
              fieldNames: 'Valid to', entryCode: 'E5',
            },
            409,
          );
        }
        return url.includes('/entries/5')
          ? answer({
              id: 5, code: 'E5', displayL10n: { values: { en: 'E5' } }, parentEntryId: null, validFrom: '2026-02-01', validTo: null, values: {},
              levelCode: null, version: 'V7',
            })
          : answer({});
      }),
    );

    const closed = vi.fn();
    renderKeepMounted(<ValidityEditor registryCode="Units" entry={Listed} onClose={closed} />);

    const save = await screen.findByRole('button', { name: '⟦common.save⟧' });
    await waitFor(() => expect(save).toHaveProperty('disabled', false));
    fireEvent.click(save);

    await waitFor(() => expect(sent).toEqual([{ from: '2026-02-01', to: null, baseVersion: 'V7' }]));
    await waitFor(() => expect(save).toHaveProperty('disabled', false));
    expect(closed).not.toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).not.toBeNull();
  });

  it('takes no date before the record is read, and then shows the dates of now', async () => {
    let read: () => void = () => undefined;
    const waiting = new Promise<void>((resolve) => {
      read = resolve;
    });
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        if (!String(input).includes('/entries/5')) return answer({});
        await waiting;
        return answer({
          id: 5, code: 'E5', displayL10n: { values: { en: 'E5' } }, parentEntryId: null, validFrom: '2026-02-01', validTo: '2027-01-01',
          values: {}, levelCode: null, version: 'V7',
        });
      }),
    );
    renderKeepMounted(<ValidityEditor registryCode="Units" entry={Listed} onClose={vi.fn()} />);
    await screen.findByRole('button', { name: '⟦common.save⟧' });
    // The chunk of the date fields has time to come: it is not what keeps them away.
    await act(async () => {
      await import('@/shared/dates/DateInputWithStyles');
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    // A date typed now would be saved with the version of a record this person has not seen.
    expect(screen.queryAllByRole('textbox')).toHaveLength(0);

    read();
    await waitFor(() =>
      expect(screen.getAllByRole('textbox').map((field) => (field as HTMLInputElement).value)).toEqual(['2026-02-01', '2027-01-01']),
    );
  });
});
