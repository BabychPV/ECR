import { execFileSync } from 'node:child_process';
import { expect, test } from '@playwright/test';
import { createMultiSheetDocument, signIn } from './multiSheet';

/**
 * F390: "My tasks" shows what the person started, whoever queued the job first, and leaves out what a save started and finished.
 * The jobs are written into the journal of the stand; the list, its rules and its texts are the stand's own.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

/** The shots of a build before F390 are taken with `false`: it has no table of requests and another list. */
const Expected = true;

const Recalculation = 'Ecr.Application.Ports.IRecalculationJob';
const Formulas = 'Ecr.Application.Ports.IFormulaRecalculationJob';

/** What each job is, who queued it (`mine` or the system), whether the person asked for it, and whether it is to be seen. */
const Jobs = [
  { id: 'joined', code: Recalculation, state: 'Succeeded', mine: false, asked: true, seen: true },
  { id: 'permit-rows', code: Formulas, state: 'Succeeded', mine: true, asked: true, seen: true },
  { id: 'save-failed', code: Formulas, state: 'Failed', mine: true, asked: false, seen: true },
  { id: 'header-saved', code: Recalculation, state: 'Succeeded', mine: true, asked: false, seen: false },
  { id: 'cell-saved', code: Formulas, state: 'Succeeded', mine: true, asked: false, seen: false },
] as const;

function sql(text: string): void {
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  try {
    execFileSync(
      'sqlcmd',
      ['-S', process.env['ECR_E2E_SQL_SERVER'] ?? '', ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-I', '-d', process.env['ECR_E2E_SQL_DATABASE'] ?? '', '-Q', text],
      { encoding: 'utf8', stdio: 'pipe' },
    );
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string };
    throw new Error(`sqlcmd: ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

test.describe('myTasksAsked: what a person started is shown with its result', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');

  test('joined and quiet jobs are there, those of a save are not', async ({ page }) => {
    test.setTimeout(240_000);
    await page.setViewportSize({ width: 1366, height: 768 });
    await signIn(page);
    const { documentId } = await createMultiSheetDocument(page, 1, 1);
    const prefix = `e2e-asked-${String(documentId)}-`;
    const user = "(SELECT Id FROM sec.[User] WHERE UserName = N'e2e-admin')";
    Jobs.forEach((job, i) => {
      const at = `DATEADD(MINUTE, -${String(i + 1)}, SYSUTCDATETIME())`;
      sql(`INSERT INTO itg.JobProgress (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, CreatedByUserId, DocumentId)
           SELECT N'${prefix}${job.id}', N'${job.code}', N'${job.state}', 100, ${at}, ${at}, ${at}, ${at}, ${job.mine ? user : 'NULL'}, ${String(documentId)};`);
      if (job.asked) {
        sql(`IF OBJECT_ID(N'itg.JobRequest') IS NOT NULL
             EXEC(N'INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt) SELECT Id, N''${prefix}${job.id}'', SYSUTCDATETIME() FROM sec.[User] WHERE UserName = N''e2e-admin''');`);
      }
    });

    try {
      for (const language of ['en', 'ru', 'kz'] as const) {
        const saved = await page.request.put('/api/v1/me/preferences/language', {
          data: JSON.stringify(language), headers: { 'Content-Type': 'application/json' },
        });
        expect(saved.ok(), `language ${String(saved.status())}`).toBe(true);
        for (const colorScheme of ['light', 'dark'] as const) {
          await page.emulateMedia({ colorScheme });
          await page.goto('/');
          await page.getByRole('button', { name: /^(My tasks|Мои задачи|Менің тапсырмаларым)/ }).first().click();
          await expect(page.locator(`[data-my-task][data-job-id="${prefix}save-failed"]`)).toBeVisible({ timeout: 30_000 });
          await page.waitForTimeout(600);
          await page.screenshot({ path: test.info().outputPath(`my-tasks-${language}-${colorScheme}.png`) });
          if (Expected) {
            for (const job of Jobs) {
              await expect.soft(page.locator(`[data-my-task][data-job-id="${prefix}${job.id}"]`), job.id).toHaveCount(job.seen ? 1 : 0);
            }
          }
        }
      }
    } finally {
      await page.request.delete('/api/v1/me/preferences/language');
      sql(`IF OBJECT_ID(N'itg.JobRequest') IS NOT NULL EXEC(N'DELETE FROM itg.JobRequest WHERE JobId LIKE N''${prefix}%''');
           DELETE FROM itg.JobProgress WHERE JobId LIKE N'${prefix}%';`);
    }
  });
});
