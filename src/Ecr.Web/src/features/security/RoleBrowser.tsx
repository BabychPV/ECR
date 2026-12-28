import { Suspense, useState, type JSX } from 'react';
import { Button, Checkbox, SegmentedControl } from '@mantine/core';
import type { PermissionCatalogItem, RoleView } from '@/api/types';
import { PermissionCaption } from '@/features/security/PermissionCaption';
import { RoleActions } from '@/features/security/RoleActions';
import { SecurityIcon } from '@/features/security/securityIcons';
import {
  groupPermissions,
  permissionGroupLabel,
  roleHas,
  type PermissionGroup,
} from '@/features/security/permissionGroups';
import { roleLabel } from '@/features/security/roleLabel';
import { permissionLabel } from '@/features/security/permissionLabel';
import { Banner } from '@/shared/ui/Banner';
import { useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import './securityRoles.css';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * Role comparison — behind `import()`: opened rarely, and it is the largest
 * table of the screen (rights × roles). The roles tab shows a single
 * role by default, and every visitor should not pay for the matrix (`D-132`).
 */
const RoleMatrix = lazyPart(async () => ({
  default: (await import('@/features/security/RoleMatrix')).RoleMatrix,
}));

/** Impact preview and saving — as a separate chunk: opened only after editing rights. */
const RolePermissionsReview = lazyPart(async () => ({
  default: (await import('@/features/security/RolePermissionsReview')).RolePermissionsReview,
}));

interface RoleBrowserProps {
  readonly roles: RoleView[];
  /** Full catalogue of rights, sorted by code; the reference is stable. */
  readonly permissions: PermissionCatalogItem[];
  readonly canManage: boolean;
}

/**
 * The "Roles" tab: role list on the left, the chosen role on the right with its rights in
 * expandable groups; the second view — "Compare roles" (UI-37, mockup
 * `docs/design/hybrid/screens-ops.js` `secRoles`, `KIT.md` §6 `Segmented`,
 * `Collapsible`, `Banner`).
 *
 * ⚠ The chosen role and view are in the URL (`?role=<code>`, `?view=compare`), as in the
 * mockup: "look at Approver's rights" is a link, not an instruction.
 *
 * ✎ (v) human decision 08.11: the rights of the role's OWN are edited with checkboxes, as in the mockup (`paintDetail`, `edit`):
 * "Edit permissions" → checkboxes → unsaved-changes bar → "Review and save…" — first the impact on holders
 * (`RolePermissionsReview`), separate confirmation of dangerous rights, `PUT /roles/{id}/permissions` with `If-Match`.
 * A built-in role — a lock and the reason as text (banner), no edit button; the server also refuses (409).
 *
 * ⚠ What was not carried over from the mockup because it is absent from the `GET /roles` response:
 * the role description (`description`), the "N users have this role" counter, the explanation
 * WHY a right is dangerous (`DANGER_WHY`). Instead of a description under the name — the role code.
 */
export function RoleBrowser({ roles, permissions, canManage }: RoleBrowserProps): JSX.Element {
  const [rawView, setView] = useUrlState('view');
  const view = rawView === 'compare' ? 'compare' : 'role';

  return (
    <>
      <div className="ecr-sec-viewbar">
        <SegmentedControl
          aria-label={t('security.viewLabel')}
          value={view}
          onChange={(next) => setView(next === 'compare' ? 'compare' : null)}
          data={[
            { value: 'role', label: t('security.viewOne') },
            { value: 'compare', label: t('security.viewCompare') },
          ]}
        />
      </div>

      {view === 'compare' ? (
        <Suspense fallback={null}>
          <RoleMatrix roles={roles} permissions={permissions} />
        </Suspense>
      ) : (
        <RolePair roles={roles} permissions={permissions} canManage={canManage} />
      )}
    </>
  );
}

function RolePair({ roles, permissions, canManage }: RoleBrowserProps): JSX.Element {
  const [rawRole, setRole] = useUrlState('role');
  // ⚠ An unknown code in the URL (role deleted, link stale) — the first role,
  // not an empty right part: the list on the left shows what is chosen anyway.
  const selected = roles.find((role) => role.code === rawRole) ?? roles[0];
  const catalog = new Set(permissions.map((permission) => permission.code));

  return (
    <div className="ecr-sec-roles">
      <ul className="ecr-sec-role-list" aria-label={t('security.roles')}>
        {roles.map((role) => {
          const current = role.id === selected?.id;
          const dangerous = dangerousOf(role, permissions);

          return (
            <li
              key={role.id}
              className="ecr-sec-role-row"
              data-current={String(current)}
              data-role-item={role.code}
            >
              <button
                type="button"
                className="ecr-sec-role"
                aria-current={current ? 'true' : undefined}
                onClick={() => setRole(role.code)}
              >
                <span className="ecr-sec-nm">{roleLabel(role)}</span>
                {/* ⛔ Without a name `roleLabel` already gives the code — the same code a second time is noise. */}
                {roleLabel(role) !== role.code && <span className="ecr-sec-ds">{role.code}</span>}
                <RoleTags role={role} />
              </button>

              {/* ⚠ The shield is the number of dangerous rights (ФВ-6.12, `D-40`), not a
                  button: the list of these rights is visible on the right anyway with the
                  "Dangerous" marker next to each. */}
              {dangerous > 0 && (
                <span
                  className="ecr-sec-shield"
                  role="img"
                  aria-label={t('security.dangerous', { count: dangerous })}
                  title={t('security.dangerous', { count: dangerous })}
                >
                  <SecurityIcon name="shieldAlert" />
                  {dangerous}
                </span>
              )}
            </li>
          );
        })}
      </ul>

      {selected !== undefined && (
        <RoleDetail role={selected} permissions={permissions} canManage={canManage} catalog={catalog} />
      )}
    </div>
  );
}

/** Dangerous rights of a role: from the server response plus those that the catalogue marks as dangerous. */
function dangerousOf(role: RoleView, permissions: readonly PermissionCatalogItem[]): number {
  const codes = new Set(role.dangerousPermissions);
  for (const permission of permissions) {
    if (permission.isDangerous && roleHas(role, permission.code)) codes.add(permission.code);
  }
  return codes.size;
}

function RoleTags({ role }: { readonly role: RoleView }): JSX.Element {
  return (
    <span className="ecr-sec-tags">
      <span className="ecr-sec-tag">
        <SecurityIcon name={role.isBuiltIn ? 'lock' : 'pencil'} size={12} />
        {role.isBuiltIn ? t('security.builtIn') : t('security.custom')}
      </span>

      {/* ⛔ `opacity` is invisible to a screen reader — inactivity in words (UX audit, finding 2/3).
          ⚠ With a word marker, not a grey `Badge variant="outline"`: that one on the
          list surface does not reach AA (axe `color-contrast`, 06.10). */}
      {!role.isActive && (
        <span className="ecr-sec-tag" data-tone="inactive">
          {t('security.inactive')}
        </span>
      )}

      {/* ⛔ A role without any right would otherwise look the same as a "deliberately
          narrow role" (UI audit, lane 1). */}
      {role.permissions.length === 0 && role.dangerousPermissions.length === 0 && (
        <span className="ecr-sec-tag" data-tone="warning">
          {t('security.noPermissions')}
        </span>
      )}
    </span>
  );
}

interface RoleDetailProps {
  readonly role: RoleView;
  readonly permissions: PermissionCatalogItem[];
  readonly canManage: boolean;
  readonly catalog: ReadonlySet<string>;
}

/** Role rights draft: what we started from (for comparison with the preview) and what is currently marked. */
interface PermissionDraft {
  readonly roleId: number;
  readonly base: readonly string[];
  readonly perms: ReadonlySet<string>;
}

/** Added and removed rights of the draft relative to its base. */
export function draftDiff(draft: PermissionDraft): { added: string[]; removed: string[] } {
  const base = new Set(draft.base);

  return {
    added: [...draft.perms].filter((code) => !base.has(code)).sort(),
    removed: [...draft.base].filter((code) => !draft.perms.has(code)).sort(),
  };
}

function RoleDetail({ role, permissions, canManage, catalog }: RoleDetailProps): JSX.Element {
  // ⚠ A role right that is not in the catalogue (catalogue older than the role or vice versa)
  // is not lost: a separate "Other" group at the bottom. Otherwise the role would be shown
  // narrower than it is.
  const unknown = role.permissions.filter((code) => !catalog.has(code));
  const groups = groupPermissions(permissions);
  const dangerousCodes = new Set(permissions.filter((p) => p.isDangerous).map((p) => p.code));

  const [stored, setDraft] = useState<PermissionDraft | null>(null);
  const [reviewing, setReviewing] = useState(false);
  // ⚠ The draft belongs to the role it started from: switched role — an edit of another is not shown.
  const draft = stored !== null && stored.roleId === role.id ? stored : null;
  const editable = canManage && !role.isBuiltIn;
  const diff = draft === null ? null : draftDiff(draft);
  const changes = diff === null ? 0 : diff.added.length + diff.removed.length;
  const addedDangerous = diff === null ? [] : diff.added.filter((code) => dangerousCodes.has(code));

  const startEditing = (): void => {
    const base = [...new Set([...role.permissions, ...role.dangerousPermissions])].sort();
    setDraft({ roleId: role.id, base, perms: new Set(base) });
  };

  const toggle = (code: string, on: boolean): void => {
    if (draft === null) return;
    const perms = new Set(draft.perms);
    if (on) perms.add(code);
    else perms.delete(code);
    setDraft({ ...draft, perms });
  };

  return (
    <section className="ecr-sec-detail" aria-label={roleLabel(role)} data-testid="role-detail">
      <div className="ecr-sec-head">
        <div className="ecr-sec-grow">
          <div className="ecr-sec-title">
            <h2>{roleLabel(role)}</h2>
            {roleLabel(role) !== role.code && <code className="ecr-sec-code">{role.code}</code>}
            <RoleTags role={role} />
          </div>
          {!role.isBuiltIn && <p className="ecr-sec-muted">{t('security.customReadOnly')}</p>}
        </div>

        {editable && draft === null && (
          <Button
            variant="default"
            leftSection={<SecurityIcon name="pencil" size={14} />}
            onClick={startEditing}
            data-testid="role-edit-permissions"
          >
            {t('security.editPermissions')}
          </Button>
        )}
        {canManage && <RoleActions role={role} placement="header" />}
      </div>

      {draft !== null && diff !== null && (
        <Banner
          tone="info"
          testId="role-permissions-dirty"
          title={
            changes === 0 ? t('security.editingPermissionsTitle') : t('security.unsavedPermissionChanges', { count: changes })
          }
          text={
            changes === 0
              ? t('security.editingPermissionsHint')
              : [
                  [...diff.added.map((code) => `+ ${permissionLabel(code)}`), ...diff.removed.map((code) => `− ${permissionLabel(code)}`)].join(' · '),
                  addedDangerous.length > 0 ? t('security.unsavedDangerousNote', { count: addedDangerous.length }) : '',
                ]
                  .filter((part) => part !== '')
                  .join(' — ')
          }
          actions={[
            { label: t('security.discardPermissionChanges'), onClick: () => setDraft(null) },
            ...(changes === 0
              ? []
              : [{ label: t('security.reviewAndSave'), onClick: () => setReviewing(true), variant: 'filled' as const }]),
          ]}
        />
      )}

      {draft !== null && reviewing && (
        <Suspense fallback={null}>
          <RolePermissionsReview
            role={role}
            base={draft.base}
            next={[...draft.perms]}
            onClose={() => setReviewing(false)}
            onSaved={() => {
              setReviewing(false);
              setDraft(null);
            }}
          />
        </Suspense>
      )}

      {role.isBuiltIn && (
        <Banner
          tone="info"
          icon={<SecurityIcon name="lock" size={16} />}
          title={t('security.builtInReadOnlyTitle')}
          text={t('security.builtInReadOnlyText')}
          testId="role-builtin-banner"
        />
      )}

      {groups.map((group) => (
        <PermissionGroupBlock
          key={`${role.id}:${group.group}`}
          role={role}
          group={group}
          draft={draft}
          onToggle={toggle}
        />
      ))}

      {unknown.length > 0 && (
        <PermissionGroupBlock
          key={`${role.id}:other`}
          role={role}
          group={{
            group: '',
            items: unknown.map((code) => ({ code, group: '', isDangerous: role.dangerousPermissions.includes(code) })),
          }}
          draft={draft}
          onToggle={toggle}
        />
      )}
    </section>
  );
}

function PermissionGroupBlock({
  role,
  group,
  draft,
  onToggle,
}: {
  readonly role: RoleView;
  readonly group: PermissionGroup;
  readonly draft: PermissionDraft | null;
  readonly onToggle: (code: string, on: boolean) => void;
}): JSX.Element {
  const has = (code: string): boolean => (draft === null ? roleHas(role, code) : draft.perms.has(code));
  const granted = group.items.filter((item) => has(item.code));
  const dangerous = granted.filter((item) => item.isDangerous).length;
  // ⚠ Groups where the role has something are expanded by default: empty groups
  // are collapsed so that what is granted is visible without scrolling (the mockup expands one).
  const [open, setOpen] = useState(granted.length > 0);
  const id = `role-group-${role.id}-${group.group || 'other'}`;
  const title = group.group === '' ? t('security.domainOther') : permissionGroupLabel(group.group);

  return (
    <div className="ecr-sec-group" data-permission-group={group.group}>
      <button
        type="button"
        className="ecr-sec-group-h"
        aria-expanded={open}
        aria-controls={id}
        onClick={() => setOpen((value) => !value)}
      >
        <SecurityIcon name="chevronR" />
        <span>{title}</span>
        <small>
          {t('security.groupSummary', { granted: granted.length, total: group.items.length })}
          {dangerous > 0 && ` · ${t('security.groupDangerous', { count: dangerous })}`}
        </small>
      </button>

      {open && (
        <ul className="ecr-sec-group-b" id={id}>
          {group.items.map((item) => {
            const granted = has(item.code);

            if (draft !== null) {
              return (
                <li
                  key={item.code}
                  className="ecr-sec-perm"
                  data-editing="true"
                  data-granted={String(granted)}
                  data-permission={item.code}
                >
                  <Checkbox
                    checked={granted}
                    aria-label={permissionLabel(item.code)}
                    onChange={(event) => onToggle(item.code, event.currentTarget.checked)}
                  />
                  <PermissionCaption code={item.code} />
                  {item.isDangerous ? (
                    <span className="ecr-sec-danger">
                      <SecurityIcon name="shieldAlert" />
                      {t('security.dangerousMark')}
                    </span>
                  ) : (
                    <span />
                  )}
                  <span />
                </li>
              );
            }

            return (
              <li key={item.code} className="ecr-sec-perm" data-granted={String(granted)} data-permission={item.code}>
                <SecurityIcon name={granted ? 'check' : 'minus'} />
                <PermissionCaption code={item.code} />
                {item.isDangerous ? (
                  <span className="ecr-sec-danger">
                    <SecurityIcon name="shieldAlert" />
                    {t('security.dangerousMark')}
                  </span>
                ) : (
                  <span />
                )}
                <span className="ecr-sec-sr">{granted ? t('security.granted') : t('security.notGranted')}</span>
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}
