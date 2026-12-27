import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import { waitsForRecalculation } from '../../../e2e/calcIdle';

vi.mock('@playwright/test', () => ({ expect: {} }));

/**
 * The end-to-end specs submit and approve again while the server says that a calculation is still to come. A reason missing in their list ends the
 * spec at the first refusal, and it looks like a fault of the page. The reasons are taken from the server itself, so a new one is not forgotten.
 */
describe('waitsForRecalculation of the end-to-end specs', () => {
  const server = readFileSync(resolve(process.cwd(), '../Ecr.Application/Workflow/SourceCascadePendingCheck.cs'), 'utf8');
  const waiting = [...server.matchAll(/"(err\.ECR-SUB-4221\.\w*(?:Pending|Waiting))"/g)].map((match) => match[1]!);

  it('knows every reason of the server that ends by itself', () => {
    expect(waiting.length).toBeGreaterThan(4);
    expect(waiting.filter((key) => !waitsForRecalculation(JSON.stringify({ messageKey: key })))).toEqual([]);
  });

  it('does not wait for what a person has to put right', () => {
    expect(waitsForRecalculation('{"messageKey":"err.ECR-SUB-4221.validationBlocked"}')).toBe(false);
  });
});
