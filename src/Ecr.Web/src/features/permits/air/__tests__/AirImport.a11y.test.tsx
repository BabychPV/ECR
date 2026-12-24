import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Catalog, Shell, Themes } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import * as airApi from '@/features/permits/air/airApi';
import * as typesApi from '@/features/permits/api/typesApi';
import { AirLimitsTab } from '../AirLimitsTab';
import { AirImportWizard } from '../import/AirImportWizard';
import { MappingStep } from '../import/MappingStep';
import { airPermitType, analysis, card, preview, profile, profiles, result, scopeCodes, scopeFields, tree, xlsx } from './airFixtures';

/**
 * Доступність картки лімітів і майстра імпорту в обох темах (`ФВ-14.16`): картка (згорнута, розкрита, підсумки) і
 * чотири кроки майстра (файл, відповідність з редактором, перегляд із відсутніми НАЕ й заміною чужих дозволів,
 * результат). Підписи - справжні, з `09-seed.sql`; `⟦` у розмітці означає ключ без тексту в каталозі.
 *
 * ⚠ Контраст axe у jsdom не рахує (`test/a11y.ts`); тут перевіряються імена, ролі, `aria-*`, заголовки, таблиці.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/features/permits/air/airApi', () => ({
  getAirLimits: vi.fn(),
  listImportProfiles: vi.fn(),
  getImportProfile: vi.fn(),
  saveImportProfile: vi.fn(),
  analyseAirImport: vi.fn(),
  previewAirImport: vi.fn(),
  applyAirImport: vi.fn(),
  getNaeTree: vi.fn(),
  getAirScopeCodes: vi.fn(),
  getAirScopeFields: vi.fn(),
}));
vi.mock('@/features/permits/api/typesApi', () => ({ getPermitType: vi.fn() }));

const api = vi.mocked(airApi);
const text = (key: string): string => Catalog[key] ?? key;

beforeEach(() => {
  api.getAirLimits.mockResolvedValue(card());
  api.listImportProfiles.mockResolvedValue(profiles);
  api.getImportProfile.mockResolvedValue(profile());
  api.analyseAirImport.mockResolvedValue(analysis());
  api.previewAirImport.mockResolvedValue(preview());
  api.applyAirImport.mockResolvedValue(result());
  api.getNaeTree.mockResolvedValue(tree());
  api.getAirScopeCodes.mockResolvedValue(scopeCodes());
  api.getAirScopeFields.mockResolvedValue(scopeFields());
  vi.mocked(typesApi.getPermitType).mockResolvedValue(airPermitType());
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

async function clean(container: HTMLElement): Promise<void> {
  expect(container.textContent).not.toContain('⟦');
  const found = await findViolations(container);
  expect(found, describeViolations(found)).toHaveLength(0);
}

describe('Air limits - доступність', { timeout: 300_000 }, () => {
  for (const colorScheme of Themes) {
    it(`${colorScheme}: картка - згорнута, розкрита, підсумки`, async () => {
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <AirLimitsTab permitId={5} mayImport />
        </Shell>,
      );
      await screen.findByText('Source 1085');
      await clean(container);

      fireEvent.click(screen.getByRole('button', { name: 'Substances of source 1085' }));
      await clean(container);

      fireEvent.click(screen.getByRole('radio', { name: text('permits.air.view.totals') }));
      await clean(container);
    });

    it(`${colorScheme}: майстер - файл, відповідність, перегляд, результат`, async () => {
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <AirImportWizard permitId={5} typeCode="AIR" permitNumber="KZ09TST00000009" mayImport mayEditProfile />
        </Shell>,
      );
      await screen.findByRole('textbox', { name: new RegExp('^' + text('permits.air.import.region.label')) });
      await clean(container);

      await userEvent.click(screen.getByRole('textbox', { name: new RegExp('^' + text('permits.air.import.region.label')) }));
      await userEvent.click(await screen.findByRole('option', { name: /^Atyrau/ }));
      await userEvent.click(screen.getByRole('textbox', { name: new RegExp('^' + text('permits.air.import.area.label')) }));
      await userEvent.click(await screen.findByRole('option', { name: /^Offshore/ }));
      await clean(container);
      fireEvent.click(screen.getByRole('button', { name: text('wizard.next') }));
      await screen.findByRole('heading', { name: text('permits.air.import.step.file') });
      await clean(container);

      const input = document.querySelector<HTMLInputElement>('input[type="file"]');
      if (input === null) throw new Error('file input');
      await userEvent.upload(input, xlsx());
      fireEvent.click(screen.getByRole('button', { name: text('permits.air.import.analyse') }));
      await screen.findByTestId('air-header-report');
      await clean(container);

      // UX 20.11: the step's disclosures open (where the table is, the columns not imported) and «Change» of a found field.
      fireEvent.click(within(screen.getByTestId('air-layout')).getByText(text('permits.air.import.rows.title'), { exact: false }));
      fireEvent.click(screen.getByText('File columns not imported: 1'));
      fireEvent.click(await screen.findByRole('button', { name: `Change the column of «${text('permits.air.import.field.naeCode')}»` }));
      await screen.findByRole('textbox', { name: `File column for «${text('permits.air.import.field.naeCode')}»` });
      await clean(container);
      // The accessible names of «Change» / «Cancel» start with their visible text (WCAG 2.5.3).
      fireEvent.click(screen.getByRole('button', { name: `Cancel — keep the column of «${text('permits.air.import.field.naeCode')}» as it is` }));

      fireEvent.click(screen.getByRole('button', { name: text('permits.air.import.map.saveProfile') }));
      await screen.findByRole('form', { name: text('permits.air.import.save.title') });
      await clean(container);
      fireEvent.click(screen.getByRole('button', { name: text('permits.air.import.save.changeCode') }));
      await screen.findByRole('textbox', { name: new RegExp(`^${text('permits.air.import.save.code')}`) });
      await clean(container);
      fireEvent.click(within(screen.getByRole('form', { name: text('permits.air.import.save.title') })).getByRole('button', { name: text('common.cancel') }));

      fireEvent.click(await screen.findByRole('button', { name: text('permits.air.import.map.edit') }));
      await screen.findAllByLabelText(text('permits.air.import.map.fieldName'));
      await clean(container);
      fireEvent.click(screen.getByRole('button', { name: text('permits.air.import.map.discard') }));

      fireEvent.click(screen.getByRole('button', { name: text('permits.air.import.toPreview') }));
      await screen.findByText(text('permits.air.import.replace.title'));
      await clean(container);

      fireEvent.click(screen.getByRole('button', { name: 'Skip all undecided (2)' }));
      fireEvent.click(await screen.findByRole('button', { name: text('permits.air.import.rerun') }));
      await waitFor(() => expect(screen.queryByText(text('permits.air.import.stale.title'))).toBeNull());
      fireEvent.click(screen.getByRole('checkbox', { name: text('permits.air.import.replace.confirm') }));
      await clean(container);

      fireEvent.click(screen.getByRole('button', { name: text('permits.air.import.apply') }));
      await screen.findByTestId('air-import-result');
      await clean(container);
    });

    it(`${colorScheme}: відповідність — обов'язкове поле не знайдено (вибір колонки в рядку), необов'язкові згорнуті`, async () => {
      const missing = analysis({
        canContinue: false,
        // As the server answers a missing required column: no row read.
        stats: { parents: 0, children: 0, distinctChildKeys: 0, groupRows: 0, skippedRows: 0 },
        header: {
          headerFromRow: 4,
          headerToRow: 6,
          dataFromRow: 9,
          mapped: [{ column: 7, columnLetter: 'G', field: 'NaeCode', headerText: 'Source number', level: 'Parent' }],
          unmapped: [
            { column: 2, columnLetter: 'B', headerText: 'Shop', hasData: true },
            { column: 27, columnLetter: 'AA', headerText: 'Tonnes a year', hasData: true },
          ],
        },
        issues: [{ severity: 'Error', messageKey: 'err.ECR-IMP-0422.regColumnMissing', field: 'TonsPerYear', args: { field: 'TonsPerYear' } }],
      });
      const withOptional = { ...profile(), spec: { fields: [...(profile().spec.fields ?? []), { name: 'Height', patterns: ['Height'] }] } };
      const noop = (): void => undefined;
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <MappingStep
            analysis={missing}
            profile={withOptional}
            spec={null}
            onSpec={noop}
            onReanalyse={noop}
            reanalysing={false}
            mayEditProfile
            onSaveProfile={noop}
            saving={false}
            savedCode={null}
            onApplySpec={noop}
            mayAddColumn
            onAddColumn={noop}
            addingColumn={false}
          />
        </Shell>,
      );
      await screen.findByTestId('air-mapping-verdict');
      fireEvent.click(within(screen.getByTestId('air-fields-absent')).getByText(/^Optional fields this file does not have/));
      await clean(container);

      // Review 20.11 (M2): taking a column another field reads asks first, in the row.
      const tons = text('permits.air.substances.ty');
      await userEvent.click(screen.getByRole('textbox', { name: `File column for «${tons}»` }));
      await userEvent.click(await screen.findByRole('option', { name: /^G — Source number/ }));
      await screen.findByTestId('air-column-move');
      await clean(container);
    });
  }
});
