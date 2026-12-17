import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, waitFor } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import { PiSourceWizard } from '../PiSourceWizard';
import { previewAttributes } from '../TemplateValues';

/**
 * ✎ all1217-pi-data-flow (PI-FLOW v2, людина 17.12): адмін → «Add PI data» → шаблони AF → дерево (шаблон → атрибути й
 * елементи → атрибути елемента) → обране закріплене вгорі з власником і повним шляхом AF → реальні значення → крок 2 з
 * уже позначеним атрибутом. Дані — форми живого Flert_real 17.12 (два елементи «1300-EDV-001» у різних гілках).
 */

const A = 'd8460e62-f5a5-11f1-b85a-ac675d0aac34';
const B = 'de3c5271-f5a5-11f1-b85a-ac675d0aac34';

const Root = [
  { code: 'FlareValve_EDV', displayName: null, path: '?template=FlareValve_EDV', kind: 'ElementTemplate', dataType: null, unitSymbol: null },
  { code: 'FlareEventFull_Manual', displayName: null, path: null, kind: 'EventTemplate', dataType: null, unitSymbol: null },
];

const TemplateNode = [
  { code: 'FlareValve_EDV|Area', displayName: 'FlareValve_EDV › Area', path: null, kind: 'TemplateAttribute', dataType: 'String', unitSymbol: null },
  { code: 'FlareValve_EDV|CalculatedFlow', displayName: 'FlareValve_EDV › CalculatedFlow', path: null, kind: 'TemplateAttribute', dataType: 'Double', unitSymbol: 'm3/h' },
  { code: '1300-EDV-001', displayName: 'FlareValve_EDV › 1300-EDV-001', path: `?element=${A}`, kind: 'Element', dataType: 'Element', unitSymbol: null },
  { code: '1300-EDV-001', displayName: 'FlareValve_EDV › 1300-EDV-001', path: `?element=${B}`, kind: 'Element', dataType: 'Element', unitSymbol: null },
];

const ElementNode = [
  { code: '1300-EDV-001|Area', displayName: 'FlareValve_EDV › 1300-EDV-001 › Area', path: '1300-EDV-001|Area', kind: 'Attribute', dataType: 'String', unitSymbol: null },
  { code: '1300-EDV-001|CalculatedFlow', displayName: 'FlareValve_EDV › 1300-EDV-001 › CalculatedFlow', path: '1300-EDV-001|CalculatedFlow', kind: 'Attribute', dataType: 'Double', unitSymbol: 'm3/h' },
];

interface Call {
  readonly method: string;
  readonly path: string;
  readonly search: string;
  readonly body: unknown;
}

let calls: Call[] = [];

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function stub(): void {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const method = init?.method ?? 'GET';
      calls.push({ method, path: url.pathname, search: url.search, body: init?.body === undefined ? null : JSON.parse(String(init.body)) });
      const p = url.pathname;
      if (p === '/api/v1/me') {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Integration.Manage'], simulatedForUserId: null, userId: 1, userName: 't' });
      }
      if (p.endsWith('/catalog')) {
        const path = url.searchParams.get('path');
        if (path === '?template=FlareValve_EDV') return json({ items: TemplateNode, nextCursor: null });
        if (path === `?element=${A}`) return json({ items: ElementNode, nextCursor: null });
        return json({ items: Root, nextCursor: null });
      }
      if (p.endsWith('/objects/element-paths')) {
        return json({ elementId: A, paths: ['\\Flaring\\A Island - HP Flare\\A-Island\\Production Header A1\\1300-EDV-001', '\\Flaring_Aggregate\\A Island - HP Flare\\1300-EDV-001'] });
      }
      if (p.endsWith('/objects/preview')) {
        return json({
          columns: [
            { name: 'Element', dataType: 'String', suggestedRole: null },
            { name: 'CalculatedFlow', dataType: 'Double', suggestedRole: null },
            { name: 'Area', dataType: 'String', suggestedRole: null },
          ],
          rows: [['1300-EDV-001', 12.5, 'A-Island']],
          truncated: false,
          elapsedMs: 9700,
        });
      }
      if (p.endsWith('/event-templates')) return json([]);
      return json({});
    }),
  );
}

async function found(selector: string): Promise<HTMLElement> {
  return waitFor(() => {
    const node = document.querySelector<HTMLElement>(selector);
    if (node === null) throw new Error(`немає ${selector}`);
    return node;
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('PI wizard — дерево AF (PI-FLOW v2)', () => {
  it('шаблон → елемент → атрибут: обране вгорі з повним шляхом, реальні значення, атрибут позначено на кроці 2', async () => {
    stub();
    renderWithQuery(<PiSourceWizard dataSourceId={2} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} />);

    fireEvent.click(await found('[data-wizard-way="Template"]'));
    expect((await found('[data-wizard-chosen-empty]')).textContent).not.toBe('');

    // Розгорнути шаблон: атрибути шаблону раз, обидва однойменні елементи (за ID), позначка «ім'я повторюється».
    fireEvent.click(await found('[data-af-toggle="FlareValve_EDV"]'));
    await found('[data-af-item="template-attribute:CalculatedFlow"]');
    expect(document.querySelector(`[data-af-item="element:${A}"]`)).not.toBeNull();
    expect(document.querySelector(`[data-af-item="element:${B}"]`)).not.toBeNull();
    expect(document.querySelector(`[data-af-item="element:${A}"] [title]`)?.getAttribute('title')).toMatch(/1300-EDV-001 ·/);

    // Розгорнути елемент і обрати атрибут: один запит вузла елемента за ID.
    fireEvent.click(document.querySelectorAll<HTMLElement>('[data-af-toggle="1300-EDV-001"]')[0] as HTMLElement);
    fireEvent.click(await found('[data-af-element] [data-af-item="attribute:CalculatedFlow"]'));

    expect((await found('[data-wizard-chosen-chain]')).textContent).toBe('FlareValve_EDV › 1300-EDV-001 › CalculatedFlow');
    await waitFor(() =>
      expect(document.querySelector('[data-wizard-chosen-path]')?.textContent).toBe(
        '\\Flaring\\A Island - HP Flare\\A-Island\\Production Header A1\\1300-EDV-001|CalculatedFlow',
      ),
    );
    expect(document.querySelector('[data-wizard-chosen-also]')?.textContent).toContain('Flaring_Aggregate');
    expect(calls.filter((c) => c.path.endsWith('/element-paths')).map((c) => c.search)).toEqual([`?elementId=${A}`]);

    // Реальні значення: той самий запит за шаблоном, обраний атрибут першим, лише обраний елемент.
    await found('[data-wizard-preview="template"]');
    const previews = calls.filter((c) => c.path.endsWith('/objects/preview'));
    expect(previews).toHaveLength(1);
    const preview = previews[0];
    expect(preview?.body).toMatchObject({ template: 'FlareValve_EDV', attributes: ['CalculatedFlow', 'Area'], elementId: A, view: null, sql: null });

    // Вузол шаблону читається з PI один раз (дерево, перевірка і крок 2 беруть його з кешу).
    expect(calls.filter((c) => c.path.endsWith('/catalog') && c.search.includes('template%3DFlareValve_EDV'))).toHaveLength(1);

    // Крок 2: заводиться ШАБЛОН (атрибут не ходить сам), обраний атрибут уже позначено.
    const next = document.querySelector<HTMLElement>('[data-wizard-next]') as HTMLElement;
    await waitFor(() => expect(next).toHaveProperty('disabled', false));
    fireEvent.click(next);
    await found('[data-wizard-columns-table]');
    const flow = await found('[data-wizard-column="CalculatedFlow"]');
    expect(flow.querySelector<HTMLInputElement>('input[type="checkbox"]')?.checked).toBe(true);
    const area = await found('[data-wizard-column="Area"]');
    expect(area.querySelector<HTMLInputElement>('input[type="checkbox"]')?.checked).toBe(false);

    expect(calls.filter((c) => c.path.endsWith('/catalog') && c.search.includes('template%3DFlareValve_EDV'))).toHaveLength(1);

    // Жодного запису: лише читання до «Create».
    expect(calls.filter((c) => c.method !== 'GET' && !c.path.endsWith('/objects/preview'))).toEqual([]);
  });

  it('«Clear» знімає обране', async () => {
    stub();
    renderWithQuery(<PiSourceWizard dataSourceId={2} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} />);
    fireEvent.click(await found('[data-wizard-way="Template"]'));
    fireEvent.click(await found('[data-wizard-item="FlareValve_EDV"]'));
    expect((await found('[data-wizard-chosen-chain]')).textContent).toBe('FlareValve_EDV');
    fireEvent.click(await found('[data-wizard-chosen-clear]'));
    await found('[data-wizard-chosen-empty]');
  });
});

describe('previewAttributes', () => {
  it('обраний — першим, без повтору, у межах стелі', () => {
    expect(previewAttributes(['A', 'B', 'C'], 'c', 2)).toEqual(['c', 'A']);
    expect(previewAttributes(['A', 'B'], null, 6)).toEqual(['A', 'B']);
  });
});
