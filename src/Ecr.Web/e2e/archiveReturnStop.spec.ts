import { execFile, execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse } from '@playwright/test';

/**
 * H14 on the real stand (workflow `e2e-stand`, `grep: archiveReturnStop`): a year whose return from the archive runs as a job. The person
 * returns it, sees it run, also after a reload, presses "Stop the return" and the project stays in the archive; the next return opens it.
 *
 * Invented data only. The project is made through the API; `tools/e2e/archived-return.sql` puts it into the archive and holds the job at its
 * first lock, so that there is something to stop. Nobody has the right `Project.Unarchive` by default: the test makes a role and a person of
 * its own.
 *
 * ⛔ Without the stand the file FAILS, it is not skipped.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Running = '[data-unarchive-return="Queued"], [data-unarchive-return="Running"]';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.ok(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBe(true);

  return (body === '' ? null : JSON.parse(body)) as T;
}

/** An active project of the last year with an empty template. */
async function arrange(request: APIRequestContext, stamp: string): Promise<{ projectId: number; code: string }> {
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EAR${stamp}`, nameL10n: { en: `E2E archive ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Pumps' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, { data: { nameL10n: { en: 'Hours' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 5 } }), 'table');
  await ok(await request.put(`${base}/tables/${String(table.id)}/columns/VAL`, {
    data: {
      headerL10n: { en: 'Value' }, ordinal: 0, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2,
      defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
    },
  }), 'column');
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: return from the archive' } }), 'publish');
  const policies = await ok<{ id: number; code: string }[]>(await request.get('/api/v1/projects/period-policies'), 'policies');
  const policy = policies.find((item) => item.code === 'ECR-Standard') ?? policies[0];
  const code = `E2EARP${stamp}`;
  const project = await ok<{ projectId: number }>(await request.post('/api/v1/projects', {
    data: {
      documentAccessMode: 'Legacy', code, nameL10n: { en: `E2E archive ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
      templateVersionId: version.versionId, periodPolicyId: policy?.id, year: new Date().getUTCFullYear() - 1,
    },
  }), 'project');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');

  return { projectId: project.projectId, code };
}

function sqlcmd(step: 'archive' | 'hold' | 'held' | 'release' | 'forget', projectId: number): string[] {
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  expect(database, 'ECR_E2E_SQL_DATABASE (tools/e2e-stand.ps1)').not.toBe('');

  return [
    '-S', process.env['ECR_E2E_SQL_SERVER'] ?? '', ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', database,
    '-i', path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'archived-return.sql'), '-v', `Step=${step}`, `ProjectId=${String(projectId)}`,
  ];
}

/** Runs a step; `null` - done, otherwise what the database has said. */
function sql(step: 'archive' | 'held' | 'release' | 'forget', projectId: number): string | null {
  try {
    execFileSync('sqlcmd', sqlcmd(step, projectId), { encoding: 'utf8', stdio: 'pipe' });

    return null;
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string; message: string };

    return `${step}: ${failure.stdout ?? ''} ${failure.stderr ?? ''} ${failure.message}`;
  }
}

test('archiveReturnStop: a return that runs as a job is stopped, the project stays in the archive, the next one opens it', async ({ page, playwright }, info) => {
  test.setTimeout(240_000);
  const stamp = `${Date.now().toString(36)}${randomBytes(2).toString('hex')}`.toUpperCase();
  const person = { userName: `e2e-ar-${stamp.toLowerCase()}`, issued: `Aa1!${randomBytes(9).toString('hex')}`, password: `Bb2!${randomBytes(9).toString('hex')}` };
  const baseURL = info.project.use.baseURL;
  const admin = await playwright.request.newContext(baseURL === undefined ? {} : { baseURL });
  const made = { projectId: 0, roleId: 0, userId: 0 };
  try {
    await ok(await admin.post('/api/v1/login/local', { data: Admin }), 'sign-in');
    const { projectId, code } = await arrange(admin, stamp);
    made.projectId = projectId;

    // `Period.Configure` opens the pages of a project at all.
    const role = await ok<{ roleId: number }>(await admin.post('/api/v1/roles', {
      data: { code: `E2EAR${stamp}`, nameL10n: { en: 'E2E return from the archive' }, permissionCodes: ['Document.View', 'Period.Configure', 'Project.Manage', 'Project.Unarchive'] },
    }), 'role');
    made.roleId = role.roleId;
    const grants = await admin.get(`/api/v1/roles/${String(role.roleId)}/grants`);
    await ok(await admin.put(`/api/v1/roles/${String(role.roleId)}/grants`, {
      headers: { 'If-Match': grants.headers()['etag'] ?? '' },
      data: { grants: [{ resourceKind: 'Project', resourceId: projectId, level: 'Manage', isDeny: false }] },
    }), 'grant');
    const user = await ok<{ userId: number }>(await admin.post('/api/v1/users', {
      data: { userName: person.userName, provider: 'Local', sid: null, displayName: 'E2E archive keeper', initialPassword: person.issued, roleCodes: [`E2EAR${stamp}`] },
    }), 'person');
    made.userId = user.userId;
    await ok(await page.request.post('/api/v1/login/local', { data: { userName: person.userName, password: person.issued } }), 'first sign-in');
    await ok(await page.request.post('/api/v1/auth/change-password', { data: { currentPassword: person.issued, newPassword: person.password } }), 'password');
    await page.context().clearCookies();
    await ok(await page.request.post('/api/v1/login/local', { data: { userName: person.userName, password: person.password } }), 'sign-in of the person');

    expect(sql('archive', projectId)).toBeNull();
    execFile('sqlcmd', sqlcmd('hold', projectId), () => undefined);
    await expect.poll(() => sql('held', projectId) ?? 'free', { timeout: 30_000 }).toContain('1222');

    await page.setViewportSize({ width: 1366, height: 900 });
    await page.goto(`/projects/${String(projectId)}/lifecycle`);
    const returnIt = page.getByRole('button', { name: 'Return from archive…', exact: true });
    const confirm = page.getByRole('dialog').locator('[data-dialog-primary]');
    // What the page still waits for, said when the dialog does not close.
    const asked = new Set<string>();
    page.on('request', (request) => asked.add(`${request.method()} ${new URL(request.url()).pathname}`));
    for (const over of ['requestfinished', 'requestfailed'] as const) {
      page.on(over as 'requestfinished', (request) => asked.delete(`${request.method()} ${new URL(request.url()).pathname}`));
    }
    const press = async (reason: string): Promise<void> => {
      await returnIt.click({ timeout: 60_000 });
      await expect(page.locator('[data-unarchive-dialog]')).toBeVisible({ timeout: 30_000 });
      await expect(confirm, 'without a reason').toBeDisabled();
      await page.getByRole('dialog').getByRole('textbox', { name: /^Reason/ }).fill(reason);
      const [answer] = await Promise.all([
        page.waitForResponse((r) => r.request().method() === 'POST' && r.url().endsWith(`/projects/${String(projectId)}/unarchive`), { timeout: 60_000 }),
        confirm.click(),
      ]);
      const answered = Date.now();
      const told = await answer.text();
      expect(answer.status(), `the press is answered at once by a job: ${told.slice(0, 800)}`).toBe(202);
      expect(told).toContain('Returning');
      await expect
        .poll(async () => ((await page.locator('[data-unarchive-dialog]').count()) === 0 ? 'closed' : `open, still asked: ${[...asked].join(', ')}`), { timeout: 5_000, intervals: [100] })
        .toBe('closed');
      info.annotations.push({ type: 'closed after the answer, ms', description: String(Date.now() - answered) });
      console.log(`archiveReturnStop: the dialog closed ${String(Date.now() - answered)} ms after the answer; still asked: ${[...asked].join(', ') || 'nothing'}`);
    };

    // 1. It runs, and "Stop" is asked about before it is done.
    await press('e2e: one more month to correct');
    await expect(page.locator(Running)).toBeVisible();
    await expect(page.locator(Running), 'the keyboard goes on from the progress').toBeFocused();
    await page.screenshot({ path: info.outputPath('running.png') });
    await expect(returnIt, 'a second return cannot be started').toBeDisabled();
    await page.locator('[data-unarchive-stop]').click({ timeout: 10_000 });
    const question = page.getByRole('dialog', { name: `Stop the return of project ${code} from the archive?` });
    await expect(question).toBeVisible();
    await page.screenshot({ path: info.outputPath('stop-asked.png') });
    await question.getByRole('button', { name: 'Stop the return', exact: true }).click();

    // 2. Stopped: the page says so, also after a reload, and the project is where it was.
    await expect(page.locator('[data-unarchive-return="Cancelled"]')).toBeVisible({ timeout: 30_000 });
    await page.reload();
    await expect(page.locator('[data-unarchive-return="Cancelled"]')).toContainText('was stopped before its end', { timeout: 30_000 });
    await page.screenshot({ path: info.outputPath('stopped.png') });
    const stateOf = async (): Promise<string | undefined> =>
      (await ok<{ items: { id: number; status: string }[] }>(await page.request.get('/api/v1/projects?limit=100'), 'projects')).items.find((item) => item.id === projectId)?.status;
    expect(await stateOf()).toBe('Archived');

    // 3. Nothing holds it any more: the next return opens the project.
    expect(sql('release', projectId)).toBeNull();
    await expect.poll(() => sql('held', projectId) ?? 'free', { timeout: 30_000 }).toBe('free');
    await press('e2e: again, now to the end');
    await expect.poll(stateOf, { timeout: 60_000 }).toBe('Active');
    await expect(page.locator('[data-unarchive-return]')).toHaveCount(0, { timeout: 30_000 });
    await expect(returnIt).toHaveCount(0);
  } finally {
    if (made.projectId !== 0) {
      sql('release', made.projectId);
      sql('forget', made.projectId);
    }
    // The API does not delete people: without a role this one can do nothing.
    if (made.userId !== 0) await admin.put(`/api/v1/users/${String(made.userId)}/roles`, { data: { roleCodes: [] } });
    if (made.roleId !== 0) await admin.delete(`/api/v1/roles/${String(made.roleId)}`);
    await admin.dispose();
  }
});
