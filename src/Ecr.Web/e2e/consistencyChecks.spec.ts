import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ 24.11 (аудит «Consistency issues»): після прогону перевірки екран називає КОЖНЕ правило проходу з кількістю
 * знахідок, клік по правилу фільтрує журнал, порожній журнал каже, скільки перевірок виконано.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

/**
 * Rules the pass writes (`ConsistencyCheckJob.KnownRules`), read from the client list `ConsistencyRuleCodes` with the same
 * pattern as the `ConsistencyRuleCatalogTests` guard, which keeps it equal to the server list: adding a rule needs no edit here.
 */
const KnownRules = readRuleCodes();

/** Integrity rules (integ-data-integrity-invariants, human 20.12) - must be in the block. */
const IntegrityRules = [
  'CALC_DUPLICATE_CURRENT_RESULT',
  'CALC_CURRENT_RUN_NOT_SUCCEEDED',
  'CALC_UNMARKED_INPUT_CHANGE',
  'CALC_PERIOD_MIXED_RUNS',
  'CALC_ORPHAN_CURRENT_RESULT',
  'CALC_DUPLICATE_SOURCE_ROW',
  'CALC_SUBJECT_FAILED_AFTER_CURRENT',
  'APPROVED_MONTH_CHANGED',
];

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

test.describe('Consistency issues: перевірки останнього прогону', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('прогін на вимогу → блок правил, фільтр за правилом, посилання знахідок', async ({ page }) => {
    test.setTimeout(240_000);
    await signIn(page, Admin.user, Admin.password);
    await page.goto('/admin/consistency');

    await page.getByRole('button', { name: /Run check now/i }).first().click();
    await page.getByRole('dialog').getByRole('textbox').fill('e2e: consistency checks block');
    await page.getByRole('dialog').getByRole('button', { name: /Run check now/i }).click();
    await expect(page.locator('[role="status"][data-outcome="succeeded"]'), 'прогін не завершився успіхом').toBeVisible({
      timeout: 180_000,
    });

    const block = page.locator('[data-checks-performed]');
    await expect(block, 'немає блоку «перевірки останнього прогону»').toBeVisible({ timeout: 30_000 });
    await expect(block.getByRole('listitem')).toHaveCount(KnownRules.length);
    for (const rule of IntegrityRules) {
      expect(KnownRules, `client list misses ${rule}`).toContain(rule);
      await expect(block.locator(`[data-rule="${rule}"]`)).toBeVisible();
    }
    await expect(block.locator('[data-rule="CALC_RESULT_VERSION_NOT_EFFECTIVE"]')).toBeVisible();

    // Клік по правилу — фільтр журналу за ним (у адресі й у кнопці).
    await block.locator('[data-rule="EFFECTIVE_VERSION_FORMULAS"]').getByRole('button').click();
    await expect(page).toHaveURL(/ruleCode=EFFECTIVE_VERSION_FORMULAS/);
    await expect(block.locator('[data-rule="EFFECTIVE_VERSION_FORMULAS"]').getByRole('button')).toHaveAttribute(
      'aria-pressed',
      'true',
    );

    // Повторний клік знімає фільтр; знахідка з документом (якщо є) веде на документ за період.
    await block.locator('[data-rule="EFFECTIVE_VERSION_FORMULAS"]').getByRole('button').click();
    await expect(page).not.toHaveURL(/ruleCode=/);
    const links = page.locator('[data-finding-links] a[href^="/documents/"]');
    if ((await links.count()) > 0) {
      await expect(links.first()).toHaveAttribute('href', /^\/documents\/\d+\?periodKey=\d{4}0?([1-9]|1[0-2])&focusMonth=\1$/);
    }
  });
});

function readRuleCodes(): string[] {
  const source = readFileSync(
    fileURLToPath(new URL('../src/features/consistency/consistencyRules.ts', import.meta.url)),
    'utf8',
  );
  const body = /ConsistencyRuleCodes = \[(?<body>[^\]]*)\]/.exec(source)?.groups?.['body'] ?? '';
  const codes = [...body.matchAll(/'([A-Z_]+)'/g)].map((m) => m[1] ?? '');
  if (codes.length === 0) {
    throw new Error('ConsistencyRuleCodes not found in consistencyRules.ts');
  }
  return codes;
}

async function signIn(page: Page, user: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(user);
  // ⚠ Роль, а не підпис: `getByLabel(/Password|Пароль/i)` резолвиться і в кнопку-тумблер видимості пароля (Q-260).
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}
