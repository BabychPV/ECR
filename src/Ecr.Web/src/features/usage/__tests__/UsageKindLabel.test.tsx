import { describe, expect, it } from 'vitest';
import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { UsageKindLabel } from '@/features/usage/UsageKindLabel';
import { testTheme } from '@/test/render';

/**
 * Shared dependent kind name (`usageKind.*`) for lookups and units.
 *
 * ⚠ The catalog is not loaded: `t()` returns the key in `⟦…⟧`, so exactly the key
 * that the branch requests is checked.
 *
 * ⚠ The list is a copy of `UsageKinds.All` on the server. That it does not lag behind the server is
 * guarded by `UsageKindCatalogTests` (architecture tests); here — that each branch
 * requests ITS OWN key, not a neighbour's.
 */
const Kinds = [
  'templateColumn',
  'registryField',
  'methodologySubstance',
  'sourceEntity',
  'methodologyConstant',
  'methodologyFormula',
  'methodologyOutput',
  'fieldMap',
  'unitConversion',
  'derivedUnit',
  'dimensionBase',
  'data',
  // FR-8.14: "where used" of a methodology constant and a template column.
  'templateFormula',
  'calculationBinding',
  'methodologyIndirectRead',
  'methodologyPossibleRead',
  'methodologyRowFilter',
  'methodologyRule',
  'methodologyRequiredInput',
  // HSE301 U2: PI binding by row window — the target's or source's unit.
  'rowWindowMap',
  // FR-8.14: validation rule (column) and lookup rule (lookup).
  'validationRule',
  'registryRule',
  // FR-8.14: a document where a lookup entry stands.
  'document',
  // A permit rule of a calculation stream reads a field of its permit header.
  'calcStreamRule',
  // A binding of a permit table to a sheet and a report data set read a field too.
  'permitBinding',
  'reportDataset',
] as const;

function label(kind: string): HTMLElement {
  const { container } = render(
    <MantineProvider theme={testTheme}>
      <span data-testid="kind">
        <UsageKindLabel kind={kind} />
      </span>
    </MantineProvider>,
  );
  const span = container.querySelector('[data-testid="kind"]');
  if (span === null) throw new Error('немає обгортки');
  return span as HTMLElement;
}

describe('UsageKindLabel', () => {
  it.each(Kinds)('%s — ключ каталогу usageKind.<вид>', (kind) => {
    const span = label(kind);
    expect(span.textContent).toBe(`⟦usageKind.${kind}⟧`);
    expect(span.querySelector('code')).toBeNull();
  });

  it('невідомий вид — сире значення в <code>, не порожньо й не вигадана назва', () => {
    const span = label('futureThing');
    expect(span.querySelector('code')?.textContent).toBe('futureThing');
    expect(span.textContent).not.toContain('usageKind');
  });
});
