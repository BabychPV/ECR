import { expect, test, type Browser, type BrowserContext } from '@playwright/test';
import { waitCalcIdle } from './calcIdle';

/**
 * P-1201-SUBMIT-LOCK (людина 01.12; скасовує D-442) проти РЕАЛЬНОГО сервера стенда (`tools/e2e-stand.ps1`, workflow
 * `e2e-stand`, `-Grep approverEditLive`): після `Submit` поданий аркуш не править ніхто.
 *
 *  - `e2e-admin` (Manage на проєкт 1; маршруту в стенді немає — погоджувач той, кому `CanApprove` дозволяє)
 *    подає аркуш; як погоджувач він МОЖЕ вирішувати (`GET …/approver-edit` → true), але PATCH — 403 `DocumentSubmitted`,
 *    і сітка показує комірки «лише читання»;
 *  - `e2e-operator` (Write) — та сама відмова;
 *  - затверджений аркуш — «лише читання» БЕЗ штриховки (`.ecr-sheet-locked`), але із замком у куті (D-128).
 *
 * ⛔ Без стенда файл ПАДАЄ (`beforeAll`), а не пропускається (honesty-guard, `globalSetup.ts`).
 *
 * ⚠ `afterAll` повертає аркуш у `Draft` законною дією `Document.Reopen` — базова лінія для решти файлів.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Operator = { userName: 'e2e-operator', password: 'E2E-Oper8tor-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';

interface DocumentTable {
  sheetDefId: number;
  sheetCode: string;
  tableInstanceId: number;
}

interface Slice {
  tableInstanceId: number;
  periodKey: number;
  columns: { code: string }[];
  rows: { rowKey: string; rowVersion: string }[];
}

async function signedIn(browser: Browser, user: { userName: string; password: string }): Promise<BrowserContext> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', {
    data: { userName: user.userName, password: user.password },
  });
  expect(login.ok(), `вхід ${user.userName}: ${String(login.status())} ${await login.text()}`).toBe(true);

  return context;
}

async function sliceOf(context: BrowserContext, table: DocumentTable): Promise<Slice> {
  const response = await context.request.get(
    `/api/v1/documents/${DocumentId}/tables/${String(table.tableInstanceId)}?periodKey=${PeriodKey}`,
  );
  expect(response.ok(), `GET slice: ${String(response.status())}`).toBe(true);

  return (await response.json()) as Slice;
}

test.describe('approverEdit: поданий аркуш замкнений для всіх на реальному стенді', () => {
  test.beforeAll(() => {
    if (PeriodKey === '' || DocumentId === '') {
      throw new Error('стенда немає: в оточенні немає ECR_E2E_PERIOD/ECR_E2E_DOCUMENT (tools/e2e-stand.ps1)');
    }
  });

  test.describe.configure({ mode: 'serial', timeout: 240_000 });

  let sheetDefId = 0;

  async function reopen(browser: Browser, reason: string): Promise<void> {
    const admin = await signedIn(browser, Admin);
    try {
      const response = await admin.request.post(`/api/v1/documents/${DocumentId}/reopen`, {
        data: { sheetDefId, periodKey: Number(PeriodKey), reason },
      });
      // 204 — повернуто. Аркуш уже не Submitted/Approved (Draft) — це теж базова лінія: сервер відповідає
      // 403 з причиною `BusinessRule` (`EditRules.CanReopen`, живий прогін CI) або 409.
      const text = await response.text();
      const alreadyDraft =
        response.status() === 409 || (response.status() === 403 && text.includes('"reason":"BusinessRule"'));
      expect(response.status() === 204 || alreadyDraft, `reopen: ${String(response.status())} ${text}`).toBe(true);
    } finally {
      await admin.close();
    }
  }

  test.afterAll(async ({ browser }) => {
    if (PeriodKey === '' || DocumentId === '' || sheetDefId === 0) return;
    await reopen(browser, 'e2e: approverEditLive, повернення базової лінії');
  });

  test('поданий аркуш не править ні погоджувач, ні оператор; затверджений — без штриховки, із замком', async ({
    browser,
  }) => {
    const admin = await signedIn(browser, Admin);
    const operator = await signedIn(browser, Operator);

    try {
      // ── 0. Аркуш стенда в Draft і запис від автора ─────────────────────────────
      const tablesResponse = await admin.request.get(`/api/v1/documents/${DocumentId}/tables?periodKey=${PeriodKey}`);
      expect(tablesResponse.ok(), `GET tables: ${String(tablesResponse.status())}`).toBe(true);
      const table = ((await tablesResponse.json()) as DocumentTable[])[0];
      if (table === undefined) throw new Error('у документа стенда немає таблиць');
      sheetDefId = table.sheetDefId;
      await reopen(browser, 'e2e: approverEditLive, базова лінія перед сценарієм');

      const draft = await sliceOf(admin, table);
      const row = draft.rows[0];
      if (row === undefined) throw new Error('у зрізі немає рядків');

      let column = '';
      for (const candidate of draft.columns.slice(0, 12)) {
        const patch = await admin.request.patch(`/api/v1/documents/${DocumentId}/cells`, {
          data: {
            tableInstanceId: draft.tableInstanceId,
            periodKey: draft.periodKey,
            origin: 'UserEdit',
            rows: [{ rowKey: row.rowKey, baseVersion: row.rowVersion, cells: [{ columnCode: candidate.code, value: 101 }] }],
          },
        });
        if (patch.ok()) {
          column = candidate.code;
          break;
        }
      }
      expect(column, 'жодна з перших колонок рядка 0 не прийняла значення (PATCH …/cells)').not.toBe('');

      await waitCalcIdle(admin.request, DocumentId, PeriodKey); // ✎ b48: подання одразу після PATCH — чекаємо кінця тихого перерахунку (422 ECR-SUB-4221)
      const submit = await admin.request.post(`/api/v1/documents/${DocumentId}/submit`, {
        data: { sheetDefId, periodKey: Number(PeriodKey), acknowledgeWarnings: true },
      });
      expect(submit.status(), `submit: ${await submit.text()}`).toBe(204);

      // ── 1. Подане не править ніхто: ні оператор (Write), ні погоджувач (Manage) ─
      for (const [who, context] of [['оператор', operator], ['погоджувач', admin]] as const) {
        const slice = await sliceOf(context, table);
        const current = slice.rows.find((candidate) => candidate.rowKey === row.rowKey);
        const denied = await context.request.patch(`/api/v1/documents/${DocumentId}/cells`, {
          data: {
            tableInstanceId: slice.tableInstanceId,
            periodKey: slice.periodKey,
            origin: 'UserEdit',
            rows: [{ rowKey: row.rowKey, baseVersion: current?.rowVersion ?? null, cells: [{ columnCode: column, value: 999 }] }],
          },
        });
        expect(denied.status(), `PATCH (${who}) на поданому: ${await denied.text()}`).toBe(403);
        expect(JSON.stringify(await denied.json())).toContain('DocumentSubmitted');
      }

      // ── 2. Погоджувач вирішує (Approve/Reject), але сітка — лише читання ─────────
      const decide = await admin.request.get(
        `/api/v1/documents/${DocumentId}/approver-edit?sheetDefId=${String(sheetDefId)}&periodKey=${PeriodKey}`,
      );
      expect(((await decide.json()) as { canApproverEdit: boolean }).canApproverEdit).toBe(true);

      const page = await admin.newPage();
      await page.goto(`/documents/${DocumentId}?periodKey=${PeriodKey}`);
      await expect(page.getByRole('tab', { selected: true })).toContainText('Submitted', { timeout: 30_000 });
      await expect(page.locator('revo-grid [data-cell-state="readOnly"]').first()).toBeVisible({ timeout: 60_000 });

      const approve = await admin.request.post(`/api/v1/documents/${DocumentId}/approve`, {
        data: { sheetDefId, periodKey: Number(PeriodKey), approved: true, reason: null },
      });
      expect(approve.status(), `approve: ${await approve.text()}`).toBe(204);

      // ── 5. Затверджений: «лише читання» без штриховки, замок лишається (D-128) ───
      await page.reload();
      await expect(page.getByRole('tab', { selected: true })).toContainText('Approved', { timeout: 30_000 });
      const locked = page.locator('.ecr-sheet-locked [data-cell-state="readOnly"]').first();
      await expect(locked, 'у затвердженому аркуші немає комірки «лише читання» під .ecr-sheet-locked').toBeVisible({
        timeout: 60_000,
      });

      const look = await locked.evaluate((element) => {
        const own = getComputedStyle(element);
        const lock = getComputedStyle(element, '::after');
        return {
          hatch: own.backgroundImage,
          cursor: own.cursor,
          lockMask: lock.maskImage || lock.getPropertyValue('-webkit-mask-image'),
          lockContent: lock.content,
        };
      });
      expect(look.hatch, 'затверджений аркуш досі заштрихований').toBe('none');
      expect(look.cursor).toBe('not-allowed');
      expect(look.lockContent, 'замок у куті зник — «лише читання» без другого носія (D-128)').not.toBe('none');
      expect(look.lockMask).not.toBe('none');

      await page.close();
    } finally {
      await admin.close();
      await operator.close();
    }
  });
});
