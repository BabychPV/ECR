import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ScopeFields, EmptyScope } from '@/features/security/roleScope';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';

/**
 * fx-security-ux (07.12, live screenshots b50): AC-0 - "Sheets", "Periods from", "to" - ONE grid row (not `Group wrap`,
 * where "to" fell onto a separate row); AC-1 - in the permissions editing, the column for the flag is by its width, not 16px.
 * jsdom does not measure layout, so here is the structure and the CSS contract; the 1366/1600 measurements are screenshots from the e2e stand.
 *
 * ⛔ Mutations: `miw` and `Group wrap` back → the first test turns red; `16px` in the editing column → the second turns red.
 */
const css = (name: string): string => readFileSync(resolve(__dirname, '..', name), 'utf8');

describe('ScopeFields: розкладка ряду', () => {
  it('аркуші, період від і до — в одному ряду; проєкти — окремо', () => {
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <ScopeFields
          value={{ ...EmptyScope, projects: [5] }}
          onChange={() => undefined}
          projects={[{ id: 5, code: 'P5', nameL10n: { values: { en: 'Flare' } } }]}
          sheets={[]}
          suffix="Approver"
        />
      </MantineProvider>,
    );

    const row = screen.getByTestId('scope-row');
    const fields = screen.getByTestId('scope-fields');

    expect(row.parentElement).toBe(fields);
    for (const name of [/scopeSheets/, /scopePeriodFrom/, /scopePeriodTo/]) {
      expect(row.contains(screen.getByLabelText(name))).toBe(true);
    }
    expect(row.contains(screen.getByLabelText(/scopeProjects/))).toBe(false);
  });

  it('CSS: ряд — три колонки сітки, підпис в один рядок, без container-type', () => {
    const text = css('scopeFields.css');

    expect(text).toMatch(/\.ecr-scope-row\s*\{[^}]*display:\s*grid;[^}]*grid-template-columns:\s*minmax\(0, 1.5fr\) minmax\(0, 1fr\) minmax\(0, 1fr\)/s);
    expect(text).not.toMatch(/^\s*container-type:/m);
    expect(text).toMatch(/\.ecr-scope-row \.mantine-InputWrapper-label\s*\{[^}]*white-space:\s*nowrap/s);
  });
});

describe('Права ролі в редагуванні: прапорець не накриває підпис', () => {
  it('CSS: колонка прапорця — auto, не 16px', () => {
    const text = css('securityRoles.css');
    const rule = /\.ecr-sec-perm\[data-editing='true'\]\s*\{([^}]*)\}/.exec(text);

    expect(rule).not.toBeNull();
    expect(rule?.[1]).toMatch(/grid-template-columns:\s*auto minmax\(0, 1fr\) auto/);
    expect(rule?.[1]).not.toMatch(/16px/);
  });
});
