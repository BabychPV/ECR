import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { RegistryConstructorPage } from '@/pages/admin/RegistryConstructorPage';
import { language, setLanguage } from '@/shared/i18n';
import { LanguageSwitcher, resetLanguageCoverage } from '@/shared/ui/LanguageSwitcher';
import { hasUnsavedChanges } from '@/shared/ui/unsavedSources';
import { testTheme } from '@/test/render';

/**
 * F225: what is typed here is lost with the page, so the page must be known as one with unsaved changes. Without that a change of the language
 * drops it without a word, and so does a link to another page.
 *
 * Mutations: do not register the page - red "language" and "each kind"; count a saved draft as unsaved - red "a draft that is only read" and
 * "after the save"; leave the form "Sum of the parts" out - red "each kind".
 */
const text = (en: string) => ({ values: { en } });
const rule = (messageEn: string) => ({
  id: 1, code: 'FIRST', ruleKind: 'Expression', expression: '[NAME] > 0', severity: 'Warning', messageL10n: text(messageEn), parametersJson: null, isActive: true,
});
const Definition = {
  id: 4, code: 'WHOLE', nameL10n: text('Whole'), isTemporal: false, sourceKind: 'Local', definitionVersion: 3, dataRevision: 1,
  fields: [{ id: 41, code: 'NAME', nameL10n: text('NAME'), dataType: 'Decimal', isRequired: false, isScopeField: false, lookupRegistryDefId: null, unitId: null }],
  relations: [], rules: [rule('first')], mappings: [],
};
const Session = {
  denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, simulatedForUserId: null, userId: 9, userName: 'tester',
  permissions: ['Registry.View', 'Registry.EditDefinition', 'Registry.Publish'],
};
const Languages = [
  { code: 'en', nameNative: 'English', isDefault: true, hasTranslations: true },
  { code: 'kz', nameNative: 'Kazakh', isDefault: false, hasTranslations: true },
];

let stored: Record<string, unknown> | null;
/** Holds back the answer to a save. */
let held: Promise<void>;

/** The server keeps what a save sends and gives it back, as the real one does. */
function answer(path: string, init: RequestInit | undefined): unknown {
  if (path.includes('/ui-strings/')) return { languageCode: path.endsWith('/kz') ? 'kz' : 'en', revision: 1, strings: {} };
  if (path.endsWith('/definition/draft')) {
    if (init?.method !== 'PUT') return { definitionVersion: 3, draft: stored };
    stored = { ...(JSON.parse(String(init.body)) as Record<string, unknown>), rowVersion: 'AAAB', baseDefinitionVersion: 3 };
    return stored;
  }
  const answers: readonly (readonly [string, unknown])[] = [
    ['/api/v1/me', Session],
    ['/api/v1/languages', Languages],
    ['/api/v1/users', { items: [], totalCount: 0 }],
    ['/WHOLE/definition', Definition],
    ['/history', { items: [] }],
    ['/api/v1/registries', [Definition]],
  ];
  return answers.find(([end]) => path.endsWith(end))?.[1] ?? null;
}

const show = (): ReturnType<typeof render> =>
  render(
    <MantineProvider theme={testTheme}>
      <Notifications />
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/registries/WHOLE/definition']}>
          <LanguageSwitcher />
          <Routes>
            <Route path="/admin/registries/:code/definition" element={<RegistryConstructorPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

beforeEach(() => {
  stored = null;
  held = Promise.resolve();
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    if (init?.method === 'PUT') await held;
    return new Response(JSON.stringify(answer(String(input).split('?')[0] ?? '', init)), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
});

afterEach(() => {
  notifications.clean();
  vi.unstubAllGlobals();
  resetLanguageCoverage();
  localStorage.clear();
  setLanguage('en');
});

const reason = (): Promise<HTMLInputElement> => screen.findByRole<HTMLInputElement>('textbox', { name: /registries\.reason/ });
const rulesTab = async (): Promise<void> => {
  fireEvent.click(await screen.findByRole('tab', { name: /registries\.tabRules/ }));
  await screen.findByRole('textbox', { name: /registries\.expression/ });
};
const typeCondition = async (): Promise<void> => {
  await rulesTab();
  fireEvent.change(screen.getByRole('textbox', { name: /registries\.expression/ }), { target: { value: '[NAME] > 1' } });
};

const save = async (): Promise<void> => {
  const button = await waitFor(() => {
    const found = document.querySelector<HTMLButtonElement>('[data-save-draft]');
    if (found === null || found.disabled) throw new Error('the draft cannot be saved yet');
    return found;
  });
  fireEvent.click(button);
};

describe('RegistryConstructorPage: what is not saved', () => {
  it('a change of the language is held back with a word, and the input stays', async () => {
    show();
    fireEvent.change(await reason(), { target: { value: 'why' } });
    fireEvent.click(within(await screen.findByLabelText(/profile\.language/)).getByRole('radio', { name: 'Kazakh' }));

    expect(await screen.findByText(/profile\.languageUnsavedBlocked/)).toBeDefined();
    expect(language()).toBe('en');
    expect((await reason()).value).toBe('why');
  });

  it.each<readonly [string, () => Promise<void>]>([
    ['the reason', async () => void fireEvent.change(await reason(), { target: { value: 'why' } })],
    ['a rule', typeCondition],
    ['an open form "Sum of the parts"', async () => {
      await rulesTab();
      fireEvent.click(await screen.findByRole('button', { name: /registries\.rules\.chooseSum/ }));
    }],
  ])('each kind of input counts: %s', async (_, type) => {
    const page = show();
    await reason();
    expect(hasUnsavedChanges()).toBe(false);
    await type();

    expect(hasUnsavedChanges()).toBe(true);
    page.unmount();
    expect(hasUnsavedChanges()).toBe(false);
  });

  it('control: input taken back is no unsaved input', async () => {
    show();
    fireEvent.change(await reason(), { target: { value: 'why' } });
    fireEvent.change(await reason(), { target: { value: '' } });

    expect(hasUnsavedChanges()).toBe(false);
  });

  it('control: a draft that is only read is saved work', async () => {
    stored = { fields: [], rules: [{ ...rule('first'), expression: '[NAME] > 5' }], reason: 'earlier', rowVersion: 'AAAA', baseDefinitionVersion: 3 };
    show();
    await waitFor(async () => expect((await reason()).value).toBe('earlier'));

    expect(hasUnsavedChanges()).toBe(false);
  });

  it('control: after the save nothing is unsaved', async () => {
    show();
    await typeCondition();
    fireEvent.change(await reason(), { target: { value: 'why' } });
    expect(hasUnsavedChanges()).toBe(true);
    await save();

    await waitFor(() => expect(hasUnsavedChanges()).toBe(false));
    expect((await reason()).value).toBe('why');
  });

  // Mutation: count the form as edited because of the open sum - red. The last two lines are the control: a later edit does count.
  it('a form "Sum of the parts" opened during the save and cancelled leaves nothing unsaved', async () => {
    let release = (): void => undefined;
    held = new Promise((resolve) => { release = resolve; });
    show();
    await typeCondition();
    fireEvent.change(await reason(), { target: { value: 'why' } });
    await save();
    fireEvent.click(await screen.findByRole('button', { name: /registries\.rules\.chooseSum/ }));
    release();
    await screen.findByText(/registries\.draftSaved/);
    expect(hasUnsavedChanges()).toBe(true);
    fireEvent.click(await screen.findByRole('button', { name: /common\.cancel/ }));

    await waitFor(() => expect(hasUnsavedChanges()).toBe(false));
    fireEvent.change(await reason(), { target: { value: 'why else' } });
    expect(hasUnsavedChanges()).toBe(true);
  });
});
