import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CreateMappingModal } from '@/features/mapping/CreateMappingModal';
import { testTheme } from '@/test/render';

/**
 * Audit 2026-09-16, §10.4: `targetId` was not cleared when `targetKind` changed.
 *
 * ⛔ Defect scenario: the user picks Kind=Column, enters ID `42`,
 * switches to RegistryField WITHOUT clearing the ID field. `canSubmit` checks
 * only `targetId !== ''`, so the button stays active, and the request goes out with
 * `targetRegistryFieldDefId: 42` - a number from a FOREIGN namespace. It was never checked
 * against registry fields, and may accidentally coincide with an
 * unrelated entity: the mapping silently points to the wrong target.
 *
 * ✎ Here `Select` and `NumberInput` used to be replaced with light stubs - supposedly
 * because "the real Mantine fields in jsdom need a real layout".
 * The cause was different and has been eliminated: mutual recursion jsdom ↔ nwsapi on
 * state pseudo-classes (comment in `src/test/setup.ts`). Now the form
 * is filled in the real components - the same ones a human sees.
 */

/** Bodies of `POST /entity-field-maps` requests, in the order sent. */
const sent: Record<string, unknown>[] = [];

function mockServer(): void {
  sent.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (_url: string, init?: RequestInit) => {
      sent.push(JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>);

      return new Response(JSON.stringify({ id: 1 }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <CreateMappingModal
          sourceEntityId={5}
          opened
          onClose={() => {}}
          onCreated={() => {}}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Form fields by their label keys (the catalog is not loaded in tests). */
const FieldLabel = '⟦mapping.createField⟧';
const KindLabel = '⟦mapping.createKind⟧';
const TargetIdLabel = '⟦mapping.createTargetId⟧';

/**
 * Switches the target kind in the real `Select`.
 *
 * ⚠ Options are rendered in a portal outside the modal - hence `screen`.
 */
async function pickKind(option: string): Promise<void> {
  fireEvent.click(screen.getByLabelText(KindLabel));
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

const RegistryFieldOption = '⟦mapping.createKindRegistry⟧';

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('CreateMappingModal: зміна виду цілі скидає ID (§10.4)', () => {
  it('ID, введений для Column, НЕ переїжджає в RegistryField', async () => {
    mockServer();
    show();

    fireEvent.change(screen.getByLabelText(FieldLabel), { target: { value: 'Flare_01_CO' } });
    fireEvent.change(screen.getByLabelText(TargetIdLabel), { target: { value: '42' } });

        // Switching the target kind is exactly the action after which the defect fired.
    await pickKind(RegistryFieldOption);

        // ⛔ Mutation proof (RED before the fix): the field kept `42`, and this very
        // number went into `targetRegistryFieldDefId`.
    expect((screen.getByLabelText(TargetIdLabel) as HTMLInputElement).value).toBe('');
  });

  it('після перемикання виду кнопка заблокована, доки ID не введено заново', async () => {
    mockServer();
    show();

    fireEvent.change(screen.getByLabelText(FieldLabel), { target: { value: 'Flare_01_CO' } });
    fireEvent.change(screen.getByLabelText(TargetIdLabel), { target: { value: '42' } });

    const submit = screen.getByRole('button', { name: '⟦mapping.createSubmit⟧' });
    expect(submit).not.toHaveProperty('disabled', true);

    await pickKind(RegistryFieldOption);

        // ⛔ `canSubmit` looks only at `targetId !== ''` - before the fix the button
        // stayed active, and a request with a foreign ID could be sent with one
        // click.
    expect(submit).toHaveProperty('disabled', true);
    expect(sent).toHaveLength(0);
  });

  it('заново введений ID іде вже в поле реєстрового поля, і лише в нього', async () => {
    mockServer();
    show();

    fireEvent.change(screen.getByLabelText(FieldLabel), { target: { value: 'Flare_01_CO' } });
    fireEvent.change(screen.getByLabelText(TargetIdLabel), { target: { value: '42' } });
    await pickKind(RegistryFieldOption);
    fireEvent.change(screen.getByLabelText(TargetIdLabel), { target: { value: '7' } });
    fireEvent.click(screen.getByRole('button', { name: '⟦mapping.createSubmit⟧' }));

    await waitFor(() => {
      expect(sent).toHaveLength(1);
    });

    expect(sent[0]?.targetRegistryFieldDefId).toBe(7);
    expect(sent[0]?.targetColumnDefId).toBeNull();
  });
});
