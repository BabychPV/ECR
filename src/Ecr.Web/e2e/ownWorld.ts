import { randomBytes } from 'node:crypto';
import { expect, type APIRequestContext, type APIResponse, type Browser, type Page } from '@playwright/test';

/**
 * People, a role, a template and a project of one run on the live stand, made through the API and taken away at the end: for specs that must depend
 * neither on the data of the stand nor on what other specs leave in it. `{run}` is in every name.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

export async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** A page with the session of this person: the sign-in goes through the API, the cookie stays in the context of the page. */
async function signedIn(browser: Browser, who: { readonly userName: string; readonly password: string }): Promise<Page> {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
  await ok(await context.request.post('/api/v1/login/local', { data: { userName: who.userName, password: who.password } }), `sign-in ${who.userName}`);

  return context.newPage();
}

export const signedInAsAdmin = (browser: Browser): Promise<Page> => signedIn(browser, Admin);

export interface Grant {
  readonly resourceKind: 'Project' | 'Table';
  readonly resourceId: number;
  readonly level: 'Read';
  readonly isDeny: boolean;
}

export interface OwnVersion {
  readonly templateId: number;
  readonly versionId: number;
  /** Address of the version in the API. */
  readonly base: string;
}

export class OwnWorld {
  readonly run = String(Date.now());
  private readonly projects: { id: number; code: string }[] = [];
  private readonly versions: number[] = [];
  private readonly roles: number[] = [];
  private readonly users: number[] = [];

  constructor(
    private readonly browser: Browser,
    private readonly api: APIRequestContext,
    /** Short, in every code of this world. */
    private readonly tag: string,
  ) {}

  /** An empty template with a draft of its first version. */
  async template(): Promise<OwnVersion> {
    const created = await ok<{ templateId: number }>(
      await this.api.post('/api/v1/templates', { data: { code: `E2E${this.tag}${this.run}`, nameL10n: { en: `E2E ${this.tag} ${this.run}` } } }), 'template');

    return this.version(created.templateId, '1.0.0.0', null);
  }

  /** A draft of the next version, the same as that one. */
  async copyOf(from: OwnVersion): Promise<OwnVersion> {
    return this.version(from.templateId, '1.1.0.0', from.versionId);
  }

  private async version(templateId: number, versionNumber: string, cloneFromVersionId: number | null): Promise<OwnVersion> {
    const { versionId } = await ok<{ versionId: number }>(
      await this.api.post(`/api/v1/templates/${String(templateId)}/versions`, { data: { versionNumber, cloneFromVersionId } }), `version ${versionNumber}`);
    this.versions.push(versionId);

    return { templateId, versionId, base: `/api/v1/template-versions/${String(versionId)}` };
  }

  async publish(base: string): Promise<void> {
    await ok(await this.api.post(`${base}/publish`, { data: { reason: `e2e: ${this.tag} ${this.run}` } }), 'publish');
  }

  /**
   * An active project on the version, with one document of all its sheets. The month is the first open one of this year; `lastMonth` - the month
   * before this one, which is still open and is over: what is valid today and a few days more was valid in the whole of it.
   */
  async document(versionId: number, lastMonth = false): Promise<{ projectId: number; documentId: number; periodKey: number; sheetDefId: number }> {
    const today = new Date();
    const month = new Date(Date.UTC(today.getUTCFullYear(), today.getUTCMonth() - (lastMonth ? 1 : 0), 1));
    const policies = await ok<{ id: number; code: string }[]>(await this.api.get('/api/v1/projects/period-policies'), 'period policies');
    const code = `E2E${this.tag}Prj${this.run}`;
    const { projectId } = await ok<{ projectId: number }>(
      await this.api.post('/api/v1/projects', {
        data: {
          documentAccessMode: 'Legacy', code, nameL10n: { en: `E2E ${this.tag} project ${this.run}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
          templateVersionId: versionId, periodPolicyId: (policies.find((one) => one.code === 'ECR-Standard') ?? policies[0])?.id, year: month.getUTCFullYear(),
        },
      }), 'project');
    this.projects.push({ id: projectId, code });
    await ok(await this.api.post(`/api/v1/projects/${String(projectId)}/activate`), 'activation');
    const { sheets } = await ok<{ sheets: { id: number }[] }>(await this.api.get(`/api/v1/template-versions/${String(versionId)}/structure`), 'structure');
    const { documentId } = await ok<{ documentId: number }>(
      await this.api.post('/api/v1/documents', { data: { projectId, sheetDefIds: sheets.map((sheet) => sheet.id), templateVersionId: versionId } }), 'document');
    const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(await this.api.get(`/api/v1/projects/${String(projectId)}/periods`), 'periods');
    const asked = month.getUTCFullYear() * 100 + month.getUTCMonth() + 1;
    const periodKey = calendar.periods.find((one) => (lastMonth ? one.periodKey === asked && one.state !== 'Closed' : one.state === 'Open'))?.periodKey;
    if (periodKey === undefined) throw new Error('the new project has no open period');

    return { projectId, documentId, periodKey, sheetDefId: sheets[0]?.id ?? 0 };
  }

  async role(name: string, permissionCodes: readonly string[]): Promise<{ id: number; code: string }> {
    const code = `test_${this.tag}_${name}_${this.run}`;
    await ok(await this.api.post('/api/v1/roles', { data: { code, nameL10n: { en: `Test ${name} ${this.run}` }, permissionCodes } }), `role ${name}`);
    const id = (await ok<{ id: number; code: string }[]>(await this.api.get('/api/v1/roles'), 'roles')).find((role) => role.code === code)?.id;
    if (id === undefined) throw new Error(`the role ${code} is not in the list`);
    this.roles.push(id);

    return { id, code };
  }

  /** Replaces all grants of the role. */
  async grant(roleId: number, grants: readonly Grant[]): Promise<void> {
    const address = `/api/v1/roles/${String(roleId)}/grants`;
    const etag = (await this.api.get(address)).headers()['etag'] ?? '';
    await ok(await this.api.put(address, { headers: { 'If-Match': etag }, data: { grants } }), 'grants');
  }

  /** A new person with this role only, signed in. */
  async person(name: string, roleCode: string): Promise<Page> {
    const userName = `test-${this.tag.toLowerCase()}-${name}-${this.run}`;
    const secret = (): string => `${randomBytes(12).toString('base64url')}-aA7!`;
    const [issued, password] = [secret(), secret()];
    const { userId } = await ok<{ userId: number }>(
      await this.api.post('/api/v1/users', {
        data: { userName, provider: 'Local', sid: null, displayName: `Test ${name} ${this.run}`, initialPassword: issued, roleCodes: [roleCode] },
      }), `user ${name}`);
    this.users.push(userId);
    const first = await signedIn(this.browser, { userName, password: issued });
    await ok(await first.request.post('/api/v1/auth/change-password', { data: { currentPassword: issued, newPassword: password } }), `password of ${name}`);
    await first.context().close();

    return signedIn(this.browser, { userName, password });
  }

  /**
   * Takes away what the API lets go: roles, the project with its document and data. A user can't be deleted (left without roles and locked), nor a
   * published version (taken out of use).
   */
  async remove(): Promise<void> {
    const problems: string[] = [];
    const check = async (what: string, request: Promise<APIResponse>): Promise<void> => {
      const response = await request;
      if (!response.ok()) problems.push(`${what}: ${String(response.status())} ${(await response.text()).slice(0, 500)}`);
    };
    const reason = `e2e: end of run ${this.run}`;
    for (const id of this.users) {
      await check('roles of a user', this.api.put(`/api/v1/users/${String(id)}/roles`, { data: { roleCodes: [] } }));
      await check('lock of a user', this.api.post(`/api/v1/users/${String(id)}/lock`, { data: { reason } }));
    }
    for (const id of this.roles) {
      // A role with grants isn't deleted.
      await this.grant(id, []);
      await check('role', this.api.delete(`/api/v1/roles/${String(id)}`));
    }
    for (const { id, code } of this.projects) await check('project', this.api.post(`/api/v1/projects/${String(id)}/purge`, { data: { code, reason } }));
    for (const id of this.versions) await check('version', this.api.post(`/api/v1/template-versions/${String(id)}/deprecate`, { data: { reason } }));
    // Soft: a problem here fails the case, but doesn't hide why it stopped.
    expect.soft(problems, 'cleanup').toEqual([]);
  }
}
