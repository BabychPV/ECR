import { expect, test, type APIRequestContext, type Page } from '@playwright/test';

/**
 * C10 on the real stand (workflow `e2e-stand`, `grep: registryDraftRow`): in the registry designer the field "Reason" and the buttons
 * beside it have the same upper and lower edge, whatever stands under the field, and a button that is off says why.
 *
 * ⛔ Without the stand the file FAILS (sign-in, API), it is not skipped.
 */
test.describe.configure({ mode: 'serial', timeout: 300_000 });

const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Registry = `E2E_C10_${String(Date.now()).slice(-9)}`;
const Draft = `/api/v1/registries/${Registry}/definition/draft`;
const Buttons = {
  none: ['save-draft', 'save-and-publish'],
  draft: ['save-draft', 'discard-draft', 'publish-definition'],
} as const;

let admin: APIRequestContext;

async function prefer(what: 'language' | 'theme', value: string): Promise<void> {
  const response = await admin.put(`/api/v1/me/preferences/${what}`, { data: JSON.stringify(value), headers: { 'Content-Type': 'application/json' } });
  expect([200, 204], `${what}: ${String(response.status())}`).toContain(response.status());
}

async function signIn(page: Page): Promise<void> {
  const login = await page.request.post('/api/v1/login/local', { data: { userName: Admin.user, password: Admin.password } });
  expect(login.ok(), `sign-in: ${String(login.status())}`).toBe(true);
}

test.beforeAll(async ({ playwright }, info) => {
  const baseURL = info.project.use.baseURL;
  admin = await playwright.request.newContext(baseURL === undefined ? {} : { baseURL });
  const login = await admin.post('/api/v1/login/local', { data: { userName: Admin.user, password: Admin.password } });
  expect(login.ok()).toBe(true);
  const made = await admin.post('/api/v1/registries', { data: { code: Registry, nameL10n: { en: `E2E draft row ${Registry}` }, isTemporal: false } });
  expect(made.status(), await made.text()).toBe(201);
});

test.afterAll(async () => {
  await prefer('language', 'en');
  await prefer('theme', 'light');
  await admin.dispose();
});

/** Edges of the field, of the buttons, of the hint and of what stands around, in one frame. */
async function measure(page: Page, buttons: readonly string[]) {
  return page.evaluate((names) => {
    const edges = (node: Element | null | undefined) => {
      if (node === null || node === undefined) throw new Error('not on the page');
      const box = node.getBoundingClientRect();

      return { top: box.top, bottom: box.bottom, left: box.left, right: box.right };
    };
    const panel = document.querySelector('[data-registry-draft]');
    const input = panel?.querySelector('input');
    const wrapper = input?.closest('.mantine-InputWrapper-root');

    return {
      input: edges(input),
      hint: edges(wrapper?.querySelector('.mantine-InputWrapper-description')),
      field: edges(wrapper),
      buttons: names.map((name) => ({ name, ...edges(panel?.querySelector(`[data-${name}]`)) })),
      panelBottom: edges(panel).bottom,
      tabsTop: edges(document.querySelector('[role="tablist"]')).top,
      sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
    };
  }, buttons);
}

for (const state of ['none', 'draft'] as const) {
  test(`registryDraftRow: edges of the field and of the buttons, ${state === 'none' ? 'without a draft' : 'with a draft'}`, async ({ page }, info) => {
    if (state === 'draft') {
      const now = (await (await admin.get(`/api/v1/registries/${Registry}/definition`)).json()) as { definitionVersion: number };
      const saved = await admin.put(Draft, {
        headers: { 'If-Match': `"${String(now.definitionVersion)}"` },
        data: {
          fields: [{ id: null, code: 'Title', nameL10n: { values: { en: 'Title' } }, dataType: 'String', ordinal: 1, isRequired: false, isKey: false, lookupRegistryDefId: null, unitId: null }],
          rules: [],
          reason: 'e2e: registryDraftRow',
          rowVersion: null,
        },
      });
      expect(saved.status(), await saved.text()).toBeLessThan(300);
    }
    await signIn(page);

    for (const language of ['en', 'ru', 'kz']) {
      for (const theme of ['light', 'dark']) {
        await prefer('language', language);
        await prefer('theme', theme);
        for (const width of [1366, 1600]) {
          await page.setViewportSize({ width, height: 900 });
          await page.goto(`/admin/registries/${Registry}/definition`);
          await expect(page.locator(`[data-${Buttons[state].at(-1) ?? ''}]`)).toBeVisible({ timeout: 30_000 });
          await expect(page.getByRole('tablist')).toBeVisible();
          const at = `${state} ${language} ${theme} ${String(width)}`;
          await page.screenshot({ path: info.outputPath(`${at.replaceAll(' ', '-')}.png`) });

          const seen = await measure(page, Buttons[state]);
          for (const button of seen.buttons) {
            expect.soft(Math.abs(button.top - seen.input.top), `${at}: upper edge of ${button.name}`).toBeLessThanOrEqual(1);
            expect.soft(Math.abs(button.bottom - seen.input.bottom), `${at}: lower edge of ${button.name}`).toBeLessThanOrEqual(1);
            expect.soft(button.left, `${at}: ${button.name} beside the field`).toBeGreaterThanOrEqual(seen.field.right);
          }
          expect.soft(seen.hint.top, `${at}: the hint under the field`).toBeGreaterThanOrEqual(seen.input.bottom);
          expect.soft(seen.tabsTop, `${at}: the tabs under the panel`).toBeGreaterThanOrEqual(seen.panelBottom);
          expect.soft(seen.sideways, `${at}: no sideways scroll`).toBeLessThanOrEqual(0);
        }
      }
    }
  });
}

test('registryDraftRow: a button that is off is reached with the keyboard and says why', async ({ page }) => {
  await prefer('language', 'en');
  await admin.get(Draft).then(async (response) => {
    const { draft } = (await response.json()) as { draft: { rowVersion: string } | null };
    if (draft !== null) await admin.delete(`${Draft}?rowVersion=${encodeURIComponent(draft.rowVersion)}`);
  });
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  await page.goto(`/admin/registries/${Registry}/definition`);

  const save = page.locator('[data-save-draft]');
  await expect(save).toBeVisible({ timeout: 30_000 });
  await page.locator('[data-registry-draft] input').focus();
  await page.keyboard.press('Tab');
  await expect(save).toBeFocused();
  await expect(page.getByText(/^Nothing has been changed yet/).filter({ visible: true })).toBeVisible();
});
