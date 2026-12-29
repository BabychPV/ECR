import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { RegistryDefDto } from '@/api/types';
import { CollectionScheduleTab } from '@/features/integration/CollectionScheduleTab';
import { RulesMatrixPanel } from '@/features/notifications/RulesMatrixPanel';
import { SmtpSettingsPanel } from '@/features/notifications/SmtpSettingsPanel';
import { PeriodPolicyManager } from '@/features/projects/PeriodPolicyManager';
import { RegistryEntryEditor } from '@/features/registries/RegistryEntryEditor';
import { UnitEditModal } from '@/features/units/UnitEditModal';
import { testTheme } from '@/test/render';

/** F322: the server restarts while a person types. What was typed stays, and nothing old is written where the server could not refuse it. */
const Registry = {
  id: 11, code: 'PLACES', nameL10n: { values: { en: 'Places' } }, isHierarchical: false, isTemporal: false, sourceKind: 'Local',
  fields: [{ id: 1, code: 'TITLE', dataType: 'String', isRequired: false, isScopeField: false, lookupRegistryDefId: null, nameL10n: { values: { en: 'Title' } }, unitId: null }],
} as unknown as RegistryDefDto;

const Answers: readonly (readonly [string, unknown])[] = [
  ['/languages', [{ code: 'en', nameNative: 'English', isDefault: true }]],
  ['/value-readers', { total: 0, mayRead: 0, namesShown: true, items: [] }],
  ['/entries/7', { id: 7, code: 'P1', displayL10n: { values: { en: 'Place' } }, parentEntryId: null, validFrom: null, validTo: null, values: { TITLE: 'Old' }, version: 'v1' }],
  ['/units/5', { id: 5, code: 'lb', symbolL10n: { en: 'lb' }, nameL10n: { en: 'Pound' }, dimensionId: 1, isBase: true, factorToBase: '1', offsetToBase: '0', limits: { min: null, max: null }, rowVersion: 'v1' }],
  ['/notifications/smtp', { host: 'smtp.example', port: 587, encryptionMode: 'StartTls', fromAddress: 'a@b.example', fromName: 'A', authMode: 'None', userName: '', hasPassword: false, isEnabled: true, source: 'database', configured: true, updatedAt: null }],
  ['/notifications/rules', { eventKinds: ['JobFailed'], rules: [] }],
  ['/notifications/channels', [{ id: 7, name: 'Mail', kind: 'Smtp', isEnabled: true, hasSecret: false, modifiedAt: '2026-09-01T10:00:00Z', settings: {}, transportFromConfiguration: true, transportConfigured: true }]],
  ['schedules', [{ id: 7, sourceEntityId: 42, sourceEntityCode: 'S', sourceEntityName: 'S', dataSourceId: 3, dataSourceCode: 'PI', cron: '0 15 2 * * ?', isEnabled: true, lastRunAt: null, lastError: null, lastErrorAt: null, rowVersion: 'v1', lookbackDays: 7 }]],
  ['period-policies', [{ id: 1, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 }]],
];

const answer = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let status = 200;

function show(screenUnderTest: JSX.Element): () => Promise<void> {
  status = 200;
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    if (status !== 200) return answer({ title: 'Ill', status, errorCode: 'ECR-SYS-0500', correlationId: 'c' }, status);
    const url = String(input).split('?')[0] ?? '';

    return answer(Answers.find(([part]) => url.endsWith(part))?.[1] ?? []);
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}><MemoryRouter>{screenUnderTest}</MemoryRouter></QueryClientProvider>
    </MantineProvider>,
  );

  return () => act(() => client.refetchQueries());
}

const button = (name: RegExp): HTMLButtonElement => screen.getByRole('button', { name });
const notices = (): number => document.querySelectorAll('[data-not-read-again]').length;

afterEach(() => {
  vi.unstubAllGlobals();
});

const type = async (label: RegExp, text: string): Promise<() => boolean> => {
  const field = (await screen.findAllByLabelText(label))[0] as HTMLInputElement;
  fireEvent.change(field, { target: { value: text } });

  // The same element, not a new one with the same text: focus and the cursor stay too.
  return () => field.isConnected && field.value === text;
};

const Screens: readonly {
  readonly name: string;
  readonly element: JSX.Element;
  readonly open?: () => void;
  readonly edit: () => Promise<() => boolean>;
  readonly save: RegExp;
  /** The server compares versions, so a save over old data is refused there. */
  readonly versioned: boolean;
}[] = [
  { name: 'record of a registry', element: <RegistryEntryEditor registry={Registry} entry={{ id: 7, code: 'P1', display: 'Place', parentEntryId: null, validFrom: null, validTo: null }} opened onClose={() => undefined} />, edit: () => type(/^Title/, 'Mine'), save: /common\.save⟧/, versioned: true },
  { name: 'unit', element: <UnitEditModal unitId={5} code="lb" onClose={() => undefined} />, edit: () => type(/units\.symbol/, 'pnd'), save: /common\.save⟧/, versioned: true },
  { name: 'schedule', element: <CollectionScheduleTab sourceEntityId={42} dataSource="PI" />, edit: () => type(/schedule\.cron⟧/, '0 0 3 * * ?'), save: /common\.save⟧/, versioned: true },
  { name: 'mail server', element: <SmtpSettingsPanel />, edit: () => type(/smtp\.host/, 'mail.example'), save: /smtp\.save⟧/, versioned: false },
  {
    name: 'rules of notifications', element: <RulesMatrixPanel />, save: /notifications\.saveRules/, versioned: false,
    edit: async () => {
      const box = await screen.findByRole<HTMLInputElement>('checkbox');
      fireEvent.click(box);

      return () => box.isConnected && box.checked;
    },
  },
  {
    name: 'period policy', element: <PeriodPolicyManager />, save: /common\.save⟧/, versioned: false,
    open: () => fireEvent.click(button(/periods\.managePolicies/)),
    edit: async () => {
      const field = (await screen.findAllByRole<HTMLInputElement>('textbox')).find((input) => input.value === '15');
      if (field === undefined) throw new Error('no offset');
      fireEvent.change(field, { target: { value: '20' } });

      return () => field.isConnected && field.value === '20';
    },
  },
];

describe('F322: a new reading fails while a person types', () => {
  it.each(Screens)('$name: what was typed stays, once with the notice', async ({ element, open, edit, save, versioned }) => {
    const again = show(element);
    open?.();
    const kept = await edit();
    await waitFor(() => expect(button(save).disabled).toBe(false));

    status = 503;
    await again();
    await waitFor(() => expect(notices()).toBeGreaterThan(0));
    expect(kept()).toBe(true);
    expect(button(save).disabled).toBe(!versioned);

    status = 200;
    await again();
    await waitFor(() => expect(notices()).toBe(0));
    expect(kept()).toBe(true);
    expect(button(save).disabled).toBe(false);
  });

  it('a refusal takes the content away as before', async () => {
    const again = show(<SmtpSettingsPanel />);
    const kept = await type(/smtp\.host/, 'mail.example');
    status = 403;
    await again();

    await waitFor(() => expect(kept()).toBe(false));
    expect(notices()).toBe(0);
    expect(screen.getByRole('alert').textContent).toContain('ECR-SYS-0500');
  });

  it('period policy: one Close, not a second one next to the editor', async () => {
    const again = show(<PeriodPolicyManager />);
    fireEvent.click(button(/periods\.managePolicies/));
    await screen.findByRole('button', { name: /common\.save⟧/ });
    const closes = (): number => screen.getAllByRole('button', { name: '⟦common.close⟧' }).length;
    const before = closes();
    status = 503;
    await again();

    await waitFor(() => expect(notices()).toBe(1));
    expect(closes()).toBe(before);
  });
});
