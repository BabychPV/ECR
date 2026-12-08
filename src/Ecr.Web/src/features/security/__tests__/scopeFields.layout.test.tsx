import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ScopeFields, EmptyScope } from '@/features/security/roleScope';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';

/**
 * fx-security-ux (07.12, скрини live b50): AC-0 — «Sheets», «Periods from», «to» — ОДИН ряд сітки (а не `Group wrap`,
 * де «to» падав окремим рядком); AC-1 — у редагуванні прав колонка під прапорець за його шириною, а не 16px.
 * jsdom не вимірює розкладку, тож тут — структура й контракт CSS; виміри 1366/1600 — знімки з e2e-стенда.
 *
 * ⛔ Мутації: `miw` і `Group wrap` назад → червоніє перший тест; `16px` у колонці редагування → червоніє другий.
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
