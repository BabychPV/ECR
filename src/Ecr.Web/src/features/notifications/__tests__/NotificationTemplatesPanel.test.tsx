import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { NotificationTemplatesPanel } from '@/features/notifications/NotificationTemplatesPanel';
import type { NotificationChannel, NotificationRuleMatrix } from '@/features/notifications/api';
import { placeholdersOf, TemplatedEvents, templateProblem } from '@/features/notifications/notificationTemplates';
import { renderWithQuery } from '@/test/render';

/**
 * Message templates and event recipients (`CL-6`).
 *
 * ⛔ What the file is for:
 *   1. the states failure / waiting / empty (key not in the catalog) / no permission are different, and none of them
 *      draws a form that would write the wrong string;
 *   2. a translation that does not exist is an EMPTY field with an explanation, not English text posing as
 *      a translation;
 *   3. a placeholder the server will not fill, or a lost `{period}` in a translation, does not reach
 *      `PUT` (the server would answer `422`, and the email would show curly braces);
 *   4. the write goes exactly to the template key of the selected event and language, and only the changed field;
 *   5. "who receives" is derived from the matrix: a disabled rule means "nobody", a threshold above `Info` is stated.
 */

const Refusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'каталог прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-templates-1',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

const Languages = [
  { code: 'en', nameNative: 'English', isDefault: true },
  { code: 'ru', nameNative: 'Русский', isDefault: false },
  { code: 'kz', nameNative: 'Қазақша', isDefault: false },
];

const EnSubject = 'ECR: period {period} opened, project {project}';
const EnBody = 'A new reporting period {period} has opened for project {project}.';

function rows(lang: string): { key: string; reference: string; value: string | null }[] {
  return [
    { key: 'notifications.periodOpened.subject', reference: EnSubject, value: lang === 'en' ? EnSubject : null },
    { key: 'notifications.periodOpened.body', reference: EnBody, value: lang === 'en' ? EnBody : null },
    {
      key: 'notifications.periodGraceStarted.subject',
      reference: 'ECR: period {period} is past its deadline, project {project}',
      value: null,
    },
    {
      key: 'notifications.periodGraceStarted.body',
      reference: 'The deadline of {period} for {project} has passed.',
      value: null,
    },
    { key: 'notifications.sheetSubmitted.subject', reference: SheetSubject, value: lang === 'en' ? SheetSubject : null },
    { key: 'notifications.sheetSubmitted.body', reference: SheetBody, value: lang === 'en' ? SheetBody : null },
  ];
}

const SheetSubject = 'ECR: {document}, sheet {sheet}, period {period} submitted for approval';
const SheetBody = '{by} submitted sheet {sheet} of document {document} for period {period} on {at}. Open: {link}';

const Mail: NotificationChannel = {
  id: 7,
  name: 'Ops mailbox',
  kind: 'Smtp',
  isEnabled: true,
  hasSecret: false,
  modifiedAt: '2026-10-01T10:00:00Z',
  settings: { recipientRoleIds: [3] },
  transportFromConfiguration: true,
  transportConfigured: true,
};

const Teams: NotificationChannel = {
  ...Mail,
  id: 8,
  name: 'Teams ops',
  kind: 'TeamsWebhook',
  settings: {},
  transportConfigured: false,
};

const Matrix: NotificationRuleMatrix = {
  eventKinds: ['PeriodOpened', 'PeriodGraceStarted'],
  rules: [
    { eventKind: 'PeriodOpened', channelId: 7, minSeverity: 'Info', isEnabled: true },
    { eventKind: 'PeriodOpened', channelId: 8, minSeverity: 'Warning', isEnabled: true },
  ],
};

interface Call {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

interface Options {
  readonly permissions?: string[];
  readonly strings?: 'ok' | 'refuse' | 'pending' | 'missing';
  readonly rules?: 'ok' | 'refuse';
  readonly channels?: NotificationChannel[];
  readonly matrix?: NotificationRuleMatrix;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

function mockServer(options: Options = {}): Call[] {
  const calls: Call[] = [];
  const permissions = options.permissions ?? ['System.ManageLocalization', 'Security.ManageRoles'];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const path = url.split('?')[0] ?? '';
      const method = (init?.method ?? 'GET').toUpperCase();
      calls.push({ method, path: url, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });

      if (path === '/api/v1/me') return json({ userId: 1, userName: 'admin', language: 'en', permissions });
      if (path === '/api/v1/languages') return json(Languages);
      if (path === '/api/v1/roles') return json([{ id: 3, code: 'ECOLOGIST' }]);
      if (path === '/api/v1/notifications/channels') {
        return options.rules === 'refuse' ? json(Refusal, 500) : json(options.channels ?? [Mail, Teams]);
      }
      if (path === '/api/v1/notifications/rules') {
        return options.rules === 'refuse' ? json(Refusal, 500) : json(options.matrix ?? Matrix);
      }
      if (path === '/api/v1/ui-strings' && method === 'GET') {
        const lang = new URL(url, 'http://x').searchParams.get('lang') ?? 'en';
        if (options.strings === 'refuse') return json(Refusal, 500);
        if (options.strings === 'pending') return new Promise<Response>(() => undefined);
        if (options.strings === 'missing') return json({ languageCode: lang, items: [] });

        return json({ languageCode: lang, items: rows(lang) });
      }
      if (path.startsWith('/api/v1/ui-strings/') && method === 'PUT') return json({ revision: 42 });

      throw new Error(`Непередбачена адреса: ${method} ${path}`);
    }),
  );

  return calls;
}

function show(): void {
  renderWithQuery(<NotificationTemplatesPanel />);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('NotificationTemplatesPanel: стани', () => {
  it('без права System.ManageLocalization — пояснення, і каталог навіть не питається', async () => {
    const calls = mockServer({ permissions: ['Notification.Manage'] });
    show();

    expect(await screen.findByText('⟦notificationTemplates.noPermission⟧')).toBeDefined();
    expect(calls.some((call) => call.path.startsWith('/api/v1/ui-strings'))).toBe(false);
    expect(screen.queryByLabelText(/notificationTemplates\.subject⟧/)).toBeNull();
  });

  it('очікування — скелет із aria-busy, форми ще немає', async () => {
    mockServer({ strings: 'pending' });
    const { container } = renderWithQuery(<NotificationTemplatesPanel />);

    await waitFor(() =>
      expect(container.querySelector('[data-notification-templates="pending"][aria-busy="true"]')).not.toBeNull(),
    );
    expect(screen.queryByLabelText(/notificationTemplates\.subject⟧/)).toBeNull();
  });

  it('відмова каталогу — alert з повтором, а не порожня форма', async () => {
    mockServer({ strings: 'refuse' });
    show();

    expect(await screen.findByRole('alert')).toBeDefined();
    expect(screen.queryByLabelText(/notificationTemplates\.subject⟧/)).toBeNull();
    expect(screen.queryByText('⟦notificationTemplates.save⟧')).toBeNull();
  });

  it('ключа шаблону немає в каталозі — названо, форми немає', async () => {
    mockServer({ strings: 'missing' });
    show();

    expect(await screen.findByText('⟦notificationTemplates.notInCatalog⟧')).toBeDefined();
    expect(screen.queryByLabelText(/notificationTemplates\.subject⟧/)).toBeNull();
  });
});

describe('NotificationTemplatesPanel: хто отримає', () => {
  it('канали з увімкнених правил, ролі за кодом, межа вище Info і канал без транспорту — словами', async () => {
    mockServer();
    show();

    const mail = await screen.findByText(/Ops mailbox/, {}, { timeout: 5000 });
    await waitFor(() => expect(mail.textContent).toContain('ECOLOGIST'));

    const teams = screen.getByText(/Teams ops/);
    expect(teams.textContent).toContain('⟦notificationTemplates.recipientsFiltered⟧');
    expect(teams.textContent).toContain('⟦notificationTemplates.recipientsNoTransport⟧');
    expect(teams.textContent).toContain('⟦notificationTemplates.recipientsNoRoles⟧');
    expect(mail.textContent).not.toContain('⟦notificationTemplates.recipientsFiltered⟧');
  });

  it('L9-29: вимкнений канал — не адресат, навіть з увімкненим правилом (розсилка його пропускає)', async () => {
    mockServer({ channels: [Mail, { ...Teams, isEnabled: false }] });
    show();

    await screen.findByText(/Ops mailbox/, {}, { timeout: 5000 });
    expect(screen.queryByText(/Teams ops/)).toBeNull();
  });

  it('L9-29: усі канали правил події вимкнені — «ніхто не отримає»', async () => {
    mockServer({ channels: [{ ...Mail, isEnabled: false }, { ...Teams, isEnabled: false }] });
    show();

    expect(await screen.findByText('⟦notificationTemplates.recipientsNone⟧', {}, { timeout: 5000 })).toBeDefined();
    expect(screen.queryByText(/Ops mailbox/)).toBeNull();
  });

  it('подія без жодного увімкненого правила — «ніхто не отримає», а не порожній перелік', async () => {
    mockServer();
    show();

    await screen.findByText(/Ops mailbox/, {}, { timeout: 5000 });
    fireEvent.click(screen.getByLabelText('⟦notificationTemplates.event⟧'));
    fireEvent.click(screen.getByRole('option', { name: '⟦notifications.event.PeriodGraceStarted⟧' }));

    expect(await screen.findByText('⟦notificationTemplates.recipientsNone⟧')).toBeDefined();
    expect(screen.queryByText(/Ops mailbox/)).toBeNull();
  });

  it('відмова матриці не валить редактор: alert у блоці адресатів, поле теми лишається', async () => {
    mockServer({ rules: 'refuse' });
    show();

    const subject = await screen.findByLabelText(/notificationTemplates\.subject⟧/, {}, { timeout: 5000 });
    expect((subject as HTMLInputElement).value).toBe(EnSubject);
    expect(await screen.findByRole('alert')).toBeDefined();
  });
});

describe('NotificationTemplatesPanel: редагування', () => {
  it('зміна теми мовою за замовчуванням — PUT рівно цього ключа, тіло не надсилається', async () => {
    const calls = mockServer();
    show();

    const subject = await screen.findByLabelText(/notificationTemplates\.subject⟧/, {}, { timeout: 5000 });
    fireEvent.change(subject, { target: { value: 'ECR: {project} — period {period} is open' } });
    expect(screen.getByTestId('notification-templates-unsaved')).toBeDefined();

    fireEvent.click(screen.getByText('⟦notificationTemplates.save⟧'));

    await waitFor(() => expect(calls.filter((call) => call.method === 'PUT')).toHaveLength(1));
    const put = calls.find((call) => call.method === 'PUT');
    expect(put?.path).toBe('/api/v1/ui-strings/en/notifications.periodOpened.subject');
    expect(put?.body).toEqual({ value: 'ECR: {project} — period {period} is open', scope: 'Private' });
    await waitFor(() => expect(screen.queryByTestId('notification-templates-unsaved')).toBeNull());
  });

  it('невідомий плейсхолдер — помилка поля, кнопка неактивна, PUT немає', async () => {
    const calls = mockServer();
    show();

    const subject = await screen.findByLabelText(/notificationTemplates\.subject⟧/, {}, { timeout: 5000 });
    fireEvent.change(subject, { target: { value: 'ECR: {period} {site}' } });

    expect(screen.getByText(/notificationTemplates\.problemUnknownPlaceholder/)).toBeDefined();
    const save = screen.getByText('⟦notificationTemplates.save⟧').closest('button');
    expect(save?.disabled).toBe(true);
    fireEvent.click(save as HTMLButtonElement);
    expect(calls.some((call) => call.method === 'PUT')).toBe(false);
  });

  it('казахська без перекладу — порожнє поле і пояснення; загублений {period} не записується', async () => {
    const calls = mockServer();
    show();

    await screen.findByLabelText(/notificationTemplates\.subject⟧/, {}, { timeout: 5000 });
    fireEvent.click(screen.getByLabelText('⟦notificationTemplates.language⟧'));
    fireEvent.click(screen.getByRole('option', { name: 'Қазақша' }));

    expect(await screen.findByText('⟦notificationTemplates.untranslated⟧')).toBeDefined();
    const subject = screen.getByLabelText(/notificationTemplates\.subject⟧/) as HTMLInputElement;
    // ⛔ Not the English reference posing as a translation.
    expect(subject.value).toBe('');

    fireEvent.change(subject, { target: { value: 'ECR: {project} жобасы' } });
    expect(screen.getByText(/err\.ECR-REQ-0422\.placeholderMismatch/)).toBeDefined();
    expect(screen.getByText('⟦notificationTemplates.save⟧').closest('button')?.disabled).toBe(true);

    fireEvent.change(subject, { target: { value: 'ECR: {period} кезеңі ашылды, {project} жобасы' } });
    fireEvent.click(screen.getByText('⟦notificationTemplates.save⟧'));

    await waitFor(() => expect(calls.some((call) => call.method === 'PUT')).toBe(true));
    expect(calls.find((call) => call.method === 'PUT')?.path).toBe(
      '/api/v1/ui-strings/kz/notifications.periodOpened.subject',
    );
  });
});

describe('notificationTemplates: правила сервера', () => {
  it('плейсхолдери — набір без повторів у порядку ordinal, як UiStringResolver.Placeholders', () => {
    expect(placeholdersOf('{project} {period} {project} {Period}')).toEqual(['Period', 'period', 'project']);
  });

  it('L9-31: \\w як у .NET — юнікодний: кириличний плейсхолдер — плейсхолдер (невідомий), а не текст', () => {
    expect(placeholdersOf('{період} {project} {café_1}')).toEqual(['café_1', 'project', 'період']);
    expect(templateProblem('ECR: {період} {project}', EnSubject, true)).toEqual({
      kind: 'unknownPlaceholder',
      names: ['період'],
    });
  });

  it('мова за замовчуванням: порожньо — ні; переклад: порожньо — так (лист піде еталоном)', () => {
    expect(templateProblem('  ', EnSubject, true)).toEqual({ kind: 'empty' });
    expect(templateProblem('', EnSubject, false)).toBeNull();
  });

  it('переклад мусить нести РІВНО набір еталона', () => {
    expect(templateProblem('{period}', EnSubject, false)).toMatchObject({ kind: 'placeholderMismatch' });
    expect(templateProblem('{project} — {period}', EnSubject, false)).toBeNull();
  });
});

/**
 * ✎ D-451: the "Sheet submitted/returned" emails are addressed. Who gets them is stated by the event text, the rule's channel only enables email
 * (its roles and addresses are not used), and the Teams channel does not send at all. Substitutions are specific to each event.
 */
describe('NotificationTemplatesPanel: листи аркуша (D-451)', () => {
  const SheetMatrix: NotificationRuleMatrix = {
    eventKinds: ['PeriodOpened', 'PeriodGraceStarted', 'SheetSubmitted', 'SheetReturned'],
    rules: [
      { eventKind: 'SheetSubmitted', channelId: 7, minSeverity: 'Info', isEnabled: true },
      { eventKind: 'SheetSubmitted', channelId: 8, minSeverity: 'Info', isEnabled: true },
    ],
  };

  it('«подано»: адресати — текстом події; пошта — лише транспорт (без ролей каналу), Teams — не використовується', async () => {
    mockServer({ matrix: SheetMatrix });
    show();

    await screen.findByLabelText(/notificationTemplates\.subject⟧/, {}, { timeout: 5000 });
    fireEvent.click(screen.getByLabelText('⟦notificationTemplates.event⟧'));
    fireEvent.click(screen.getByRole('option', { name: '⟦notifications.event.SheetSubmitted⟧' }));

    expect(await screen.findByText('⟦notificationTemplates.recipientsSheetSubmitted⟧')).toBeDefined();
    const mail = screen.getByText(/Ops mailbox/);
    expect(mail.textContent).toContain('⟦notificationTemplates.recipientsTransportOnly⟧');
    // ⛔ Sheet emails do not get the channel roles — showing them would promise an email that will not be sent.
    expect(mail.textContent).not.toContain('ECOLOGIST');
    expect(screen.getByText(/Teams ops/).textContent).toContain('⟦notificationTemplates.recipientsTeamsIgnored⟧');

    const subject = screen.getByLabelText(/notificationTemplates\.subject⟧/) as HTMLInputElement;
    expect(subject.value).toBe(SheetSubject);
  });

  it('підстановки — набір події: {link} у листі аркуша можна, у листі періоду — ні; {reason} — лише «повернуто»', () => {
    const submitted = TemplatedEvents.find((item) => item.eventKind === 'SheetSubmitted');
    const returned = TemplatedEvents.find((item) => item.eventKind === 'SheetReturned');
    expect(submitted?.addressed).toBe('sheetSubmitted');
    expect(returned?.addressed).toBe('sheetReturned');

    expect(templateProblem('{document} {link}', SheetSubject, true, submitted?.placeholders)).toBeNull();
    expect(templateProblem('{document} {link}', EnSubject, true)).toEqual({
      kind: 'unknownPlaceholder',
      names: ['document', 'link'],
    });
    expect(templateProblem('{reason}', SheetSubject, true, submitted?.placeholders)).toEqual({
      kind: 'unknownPlaceholder',
      names: ['reason'],
    });
    expect(templateProblem('{reason} {link}', SheetSubject, true, returned?.placeholders)).toBeNull();
  });
});
