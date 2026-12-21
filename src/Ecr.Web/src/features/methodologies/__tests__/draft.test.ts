import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import type { MethodologyDraftVersionDto } from '@/api/types';
import { createMethodologyVersion } from '@/features/methodologies/api';
import { mayEditContent } from '@/features/methodologies/draft';

/**
 * Methodology editing on the web (`FR-9.15`).
 *
 * ⛔ The requirement speaks exactly of the **web**, and it cannot be covered by server
 * publication checks: before `A7-53` the trait `FR-9.15` already stood on the
 * `MethodologyPublishChecks` tests, while the screen did not exist, and the traceability
 * matrix showed coverage. So what is checked here is what the
 * client does: where it sends the edit, what it puts in the body, and when it shows actions at all.
 *
 * ⚠ Pure modules are tested, not the render: Mantine in jsdom draws this page for
 * minutes, and a test that runs two minutes gets disabled. The render itself stays
 * under the accessibility guard, which walks every route.
 */

function version(over: Partial<MethodologyDraftVersionDto>): MethodologyDraftVersionDto {
  return {
    id: 1,
    versionNumber: '1.0',
    status: 'Published',
    level: 'Configuration',
    effectiveFrom: '2026-01-01',
    numericMode: 'Legacy',
    calendarMode: 'Actual',
    traceLevel: 'ErrorsOnly',
    isEditable: false,
    createdByUserId: 7,
    ...over,
  };
}

describe('Конфігуратор методологій', () => {
  it('ФВ-9.15: дії правки з’являються лише на чернетці й лише з правом', () => {
    const published = version({ id: 1, isEditable: false });
    const draft = version({ id: 2, versionNumber: '2.0', status: 'Draft', isEditable: true });

    // ⛔ The main claim of the screen: a published version is immutable (`FR-13.2`),
    // because its numbers are already in submitted forms. An edit button on it would lead to
    // `ECR-CALC-0409` - i.e. promise an action the system never performs.
    expect(mayEditContent(published, true)).toBe(false);
    expect(mayEditContent(draft, true)).toBe(true);

    // The second condition separately: without the permission the edit gives `403`.
    expect(mayEditContent(draft, false)).toBe(false);
    expect(mayEditContent(undefined, true)).toBe(false);
  });
});

describe('Звернення конфігуратора методологій', () => {
  let calls: { url: string; init: RequestInit | undefined }[];

  beforeEach(() => {
    calls = [];

    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        calls.push({ url: String(input), init });

        return Promise.resolve(
          new Response(JSON.stringify({ id: 1 }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }),
    );
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('ФВ-9.1: клон версії називає джерело, а порожня чернетка — ні', async () => {
    await createMethodologyVersion(4, {
      versionNumber: '2.0',
      copyFromVersionId: 9,
      level: 'Configuration',
      engine: 'Script',
    });

    // ⛔ Without `copyFromVersionId` the server would make an EMPTY draft. For
    // a methodology of forty formulas this is not "almost the same": publishing such
    // a version would stop the calculation, not change one formula.
    expect(JSON.parse(String(calls[0]?.init?.body))).toStrictEqual({
      versionNumber: '2.0',
      copyFromVersionId: 9,
      level: 'Configuration',
      engine: 'Script',
    });

    await createMethodologyVersion(4, {
      versionNumber: '1.0',
      copyFromVersionId: null,
      level: 'Configuration',
      engine: 'Script',
    });

    expect(JSON.parse(String(calls[1]?.init?.body)).copyFromVersionId).toBeNull();
    // ⛔ The engine always goes explicitly (✎ 24.11: only `Script` - the formula engine is removed from the interface).
    expect(JSON.parse(String(calls[1]?.init?.body)).engine).toBe('Script');
  });
});
