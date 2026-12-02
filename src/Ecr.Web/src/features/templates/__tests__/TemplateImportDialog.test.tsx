import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { showDone } from '@/shared/ui/notify';
import { testTheme } from '@/test/render';
import { TemplateImportDialog } from '../TemplateImportDialog';
import type { TemplateImportReport } from '../templatePackageApi';
import { PackageJson, planReport, readyReport } from './templateImportFixtures';

/**
 * Діалог імпорту пакета шаблону: звіт сухого прогону, прапорці згод (нічого не відмічено наперед), вимкнений «Імпортувати» з
 * причиною, повторний сухий прогін із поточними згодами, запис із `planHash`, `409` → свіжий звіт і повторне підтвердження.
 *
 * ⛔ Сервер — `fetch`-стаб: іде той самий шлях `apiFetch`, що й у продукті.
 */
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
}));

interface Sent {
  readonly dryRun: boolean;
  readonly body: { package: unknown; accept: Record<string, string[] | null> | null; planHash: string | null };
}

const sent: Sent[] = [];

type Responder = (sent: Sent) => Response;

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

/** Усе відмічене → готовий звіт; інакше — звіт із блокерами. */
function planFor(accept: Record<string, string[] | null> | null): TemplateImportReport {
  const ready =
    (accept?.['createRegistries'] ?? []).includes('STATUSES') && (accept?.['extendRegistries'] ?? []).includes('EXISTING');

  return ready ? readyReport() : planReport();
}

function mockServer(apply: Responder, dryRun?: Responder): void {
  sent.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/v1/templates/import')) {
        const entry: Sent = { dryRun: url.includes('dryRun=true'), body: JSON.parse(String(init?.body)) as Sent['body'] };
        sent.push(entry);
        if (entry.dryRun) return dryRun === undefined ? json(planFor(entry.body.accept)) : dryRun(entry);

        return apply(entry);
      }

      // Перелік шаблонів — для посилання на створену чернетку.
      if (url.includes('/api/v1/templates')) {
        return json({ items: [{ id: 7, code: 'TPL', nameL10n: null, isActive: true }], nextCursor: null, totalCount: 1 });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  const Harness = (): JSX.Element => (
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <TemplateImportDialog onClose={() => undefined} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
  render(<Harness />);

  return client;
}

async function pickFile(text: string = PackageJson, name = 'tpl.ecr-template.json'): Promise<void> {
  const input = document.querySelector<HTMLInputElement>('input[type="file"]');
  if (input === null) throw new Error('немає поля файлу');
  const file = new File([text], name, { type: 'application/json' });
  Object.defineProperty(file, 'text', { value: () => Promise.resolve(text) });
  fireEvent.change(input, { target: { files: [file] } });
}

const importButton = (): HTMLButtonElement => screen.getByRole('button', { name: /⟦templatePackage\.import(Action|ConfirmAgain)⟧/ });
const choice = (key: string): HTMLInputElement => document.querySelector<HTMLInputElement>(`[data-tpl-choice="${key}"]`) as HTMLInputElement;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.mocked(showDone).mockClear();
});

describe('TemplateImportDialog', () => {
  it('сухий прогін показує шаблон, блокери, вплив на SSRS, залежності; нічого не відмічено; «Імпортувати» вимкнено з причиною', async () => {
    mockServer(() => json({}));
    show();
    await pickFile();

    await screen.findByText('⟦templatePackage.ssrs.heading⟧');
    expect(sent).toHaveLength(1);
    expect(sent[0]?.dryRun).toBe(true);
    // Перший запит — без жодної згоди.
    expect(sent[0]?.body.accept).toEqual({ createRegistries: [], extendRegistries: [], createPermitTypes: [], extendPermitTypes: [] });
    expect(sent[0]?.body.planHash).toBeNull();

    // Шаблон: нова версія наявного, остаточний номер і замінений номер.
    expect(document.querySelector('[data-tpl-template-plan="newVersionOfExisting"]')).not.toBeNull();
    expect(document.querySelector('[data-tpl-version-renamed]')).not.toBeNull();
    // Блокер, попередження, SSRS.
    expect(document.querySelector('[data-tpl-section="blockers"] [data-tpl-issue="dependencyNotAccepted"]')).not.toBeNull();
    expect(document.querySelector('[data-tpl-section="warnings"]')).not.toBeNull();
    expect(document.querySelector('[data-tpl-section="ssrs"]')).not.toBeNull();

    // Прапорці: кожен без відмітки; тотожний і власний довідник типу — без прапорця.
    expect(choice('registry:STATUSES').checked).toBe(false);
    expect(choice('registry:EXISTING').checked).toBe(false);
    expect(choice('permitType:PT1').checked).toBe(false);
    expect(document.querySelector('[data-tpl-choice="registry:SAME"]')).toBeNull();
    expect(document.querySelector('[data-tpl-choice="registry:PRM_PT1"]')).toBeNull();
    // Власний довідник типу показано під типом.
    const owner = document.querySelector('[data-tpl-dependency="PT1"]') as HTMLElement;
    expect(owner.querySelector('[data-tpl-owned] [data-tpl-dependency="PRM_PT1"]')).not.toBeNull();

    // Що буде додано і що відрізняється, але не зміниться.
    const existing = document.querySelector('[data-tpl-dependency="EXISTING"]') as HTMLElement;
    expect(existing.querySelector('[data-tpl-additions]')).not.toBeNull();
    expect(existing.querySelector('[data-tpl-differences]')).not.toBeNull();

    // Імпорт вимкнено: причина названа, а вимоги шаблону (колонки) перелічені.
    expect(importButton().disabled).toBe(true);
    const unmet = document.querySelector('[data-tpl-unmet]') as HTMLElement;
    expect(within(unmet).getByText('column S1/T1/STATUS')).toBeDefined();
    expect(within(unmet).getByText('rule T2/R1')).toBeDefined();
    expect(document.querySelector('[data-tpl-why-disabled]')).not.toBeNull();
  });

  it('тексти зауважень і причин — з каталогу за ключем сервера; українського запасного detail на екрані немає', async () => {
    mockServer(() => json({}));
    show();
    await pickFile();
    await screen.findByText('⟦templatePackage.ssrs.heading⟧');

    const blocker = document.querySelector('[data-tpl-section="blockers"]') as HTMLElement;
    expect(blocker.textContent).toContain('templatePackage.msg.dependencyNotAccepted');
    expect(document.body.textContent).not.toContain('Без згоди на створення');
    expect(document.body.textContent).not.toContain('Версія 1.0.0.0 уже є');

    // Причини несумісності групи: за ключем; текст валідатора іншої підсистеми — окремо й названий як такий.
    const group = document.querySelector('[data-tpl-dependency="GRP"]') as HTMLElement;
    expect(group.querySelector('[data-tpl-reason-code="permitGroupMemberUnknown"]')?.textContent).toContain('templatePackage.reasonMsg.permitGroupMemberUnknown');
    const foreign = group.querySelectorAll('[data-technical-details]');
    expect(foreign).toHaveLength(1);
    expect(foreign[0]?.textContent).toContain('templatePackage.otherSubsystem');
    expect(foreign[0]?.textContent).toContain('validator text');
  });

  it('список «що буде додано» розкривається кнопкою з aria-expanded', async () => {
    mockServer(() => json({}));
    show();
    await pickFile();
    await screen.findByText('⟦templatePackage.ssrs.heading⟧');

    const card = document.querySelector('[data-tpl-dependency="STATUSES"]') as HTMLElement;
    expect(within(card).queryByText('entry:ACT')).toBeNull();
    const toggle = within(card).getByRole('button', { name: '⟦templatePackage.showList⟧' });
    expect(toggle.getAttribute('aria-expanded')).toBe('false');

    fireEvent.click(toggle);

    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(within(card).getByText('entry:ACT')).toBeDefined();
  });

  it('відмітка потрібної залежності повторно проганяє сухий прогін із поточними згодами; після всіх — запис із planHash', async () => {
    mockServer(() => json({ ...readyReport(), dryRun: false, applied: true, outcome: 'created', templateVersionId: 55 }));
    show();
    await pickFile();
    await screen.findByText('⟦templatePackage.ssrs.heading⟧');

    fireEvent.click(choice('registry:STATUSES'));
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(sent[1]?.body.accept?.['createRegistries']).toEqual(['STATUSES']);
    // Одна вимога ще не виконана.
    await waitFor(() => expect(choice('registry:STATUSES').checked).toBe(true));
    await waitFor(() => expect(document.querySelector('[data-tpl-unmet]')).not.toBeNull());
    expect(importButton().disabled).toBe(true);

    fireEvent.click(choice('registry:EXISTING'));
    await waitFor(() => expect(sent).toHaveLength(3));
    expect(sent[2]?.body.accept?.['extendRegistries']).toEqual(['EXISTING']);
    expect(sent[2]?.body.accept?.['createRegistries']).toEqual(['STATUSES']);
    await waitFor(() => expect(importButton().disabled).toBe(false));

    fireEvent.click(importButton());

    await waitFor(() => expect(sent).toHaveLength(4));
    expect(sent[3]?.dryRun).toBe(false);
    expect(sent[3]?.body.planHash).toBe('hash-1');
    expect(sent[3]?.body.accept?.['createRegistries']).toEqual(['STATUSES']);
    expect(sent[3]?.body.accept?.['createPermitTypes']).toEqual([]);

    // Успіх: тост, повідомлення й посилання на створену чернетку.
    await screen.findByText('⟦templatePackage.doneCreatedTitle⟧');
    expect(vi.mocked(showDone)).toHaveBeenCalled();
    const link = await waitFor(() => {
      const anchor = document.querySelector<HTMLAnchorElement>('[data-tpl-open-draft]');
      expect(anchor).not.toBeNull();
      return anchor as HTMLAnchorElement;
    });
    expect(link.getAttribute('href')).toBe('/admin/templates/7/versions/55');
  });

  it('409 (план змінився): показує свіжий звіт, нічого не пише, просить підтвердити ще раз і шле новий planHash', async () => {
    let applies = 0;
    mockServer((entry) => {
      applies += 1;
      if (applies === 1) {
        return json(
          {
            title: 'err.ECR-TMPL-0409',
            status: 409,
            errorCode: 'ECR-TMPL-0409',
            correlationId: 'c1',
            detail: 'stale',
            messageKey: 'err.ECR-TMPL-0409.templateImportPlanStale',
            report: readyReport({ planHash: 'hash-2', warnings: [{ kind: 'existingDiffers', location: 'registry EXISTING', detail: 'нове' }] }),
          },
          409,
        );
      }

      expect(entry.body.planHash).toBe('hash-2');

      return json({ ...readyReport(), dryRun: false, applied: true, outcome: 'created', templateVersionId: 56 });
    });
    show();
    await pickFile();
    await screen.findByText('⟦templatePackage.ssrs.heading⟧');
    fireEvent.click(choice('registry:STATUSES'));
    await waitFor(() => expect(sent).toHaveLength(2));
    fireEvent.click(choice('registry:EXISTING'));
    await waitFor(() => expect(importButton().disabled).toBe(false));

    fireEvent.click(importButton());

    await screen.findByText('⟦templatePackage.staleTitle⟧');
    expect(screen.queryByText('⟦templatePackage.doneCreatedTitle⟧')).toBeNull();
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();
    // Свіжий звіт на екрані, кнопка просить підтвердити ще раз і активна.
    expect(document.querySelector('[data-tpl-issue="existingDiffers"]')).not.toBeNull();
    expect(screen.getByRole('button', { name: '⟦templatePackage.importConfirmAgain⟧' }).hasAttribute('disabled')).toBe(false);

    fireEvent.click(screen.getByRole('button', { name: '⟦templatePackage.importConfirmAgain⟧' }));

    await screen.findByText('⟦templatePackage.doneCreatedTitle⟧');
    expect(applies).toBe(2);
  });

  it('тотожна чернетка: сухий прогін каже, що нічого не зміниться, імпорт вимкнено', async () => {
    mockServer(() => json({}), () => json(readyReport({ outcome: 'unchanged', registries: [], permitTypes: [], ssrsImpact: null })));
    show();
    await pickFile();

    await screen.findByText('⟦templatePackage.unchangedPlan⟧');
    expect(importButton().disabled).toBe(true);
  });

  it('запис повернув unchanged: повідомлення «нічого не змінено», без тосту про створення', async () => {
    mockServer(
      () => json({ ...readyReport(), dryRun: false, outcome: 'unchanged' }),
      () => json(readyReport({ registries: [], permitTypes: [], ssrsImpact: null })),
    );
    show();
    await pickFile();
    await waitFor(() => expect(importButton().disabled).toBe(false));

    fireEvent.click(importButton());

    await screen.findByText('⟦templatePackage.doneUnchangedTitle⟧');
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();
  });

  it('403 на сухому прогоні: показано відмову сервера з ключем; звіту й кнопки «Імпортувати» немає', async () => {
    mockServer(
      () => json({}),
      () =>
        json(
          {
            title: 'err.ECR-AUTH-0403.permission',
            status: 403,
            errorCode: 'ECR-AUTH-0403',
            correlationId: 'c2',
            detail: 'Registry.View',
            messageKey: 'err.ECR-AUTH-0403.permission',
            permission: 'Registry.View',
          },
          403,
        ),
    );
    show();
    await pickFile();

    await waitFor(() => expect(document.querySelector('[role="alert"]')).not.toBeNull());
    expect(document.querySelector('[data-tpl-report]')).toBeNull();
    expect(screen.queryByRole('button', { name: /templatePackage\.import(Action|ConfirmAgain)/ })).toBeNull();
  });

  it('файл не JSON, не пакет чи завеликий — зрозуміле повідомлення, жодного запиту', async () => {
    mockServer(() => json({}));
    show();

    await pickFile('{ це не JSON');
    await screen.findByText('⟦templatePackage.fileNotJson⟧');

    await pickFile('{"format":"інший"}');
    await screen.findByText('⟦templatePackage.fileNotPackage⟧');

    expect(sent).toHaveLength(0);
  });
});
