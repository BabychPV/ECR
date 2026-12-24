import { useCallback, useEffect, useRef, useState, type JSX, type Ref } from 'react';
import type { PermitTypeColumn } from '../../api/types';
import { HeaderFieldInspector } from './HeaderFieldInspector';
import { HeaderFieldsTable } from './HeaderFieldsTable';
import { findColumn, holderOf, sameCode, withRole, type HeaderRoleDef, type HeaderRoleGroup, type PublishedRoles } from './headerRoles';
import { RolesStrip } from './RolesStrip';
import type { PendingMove } from './RoleSlot';
import './headerEditor.css';

export interface HeaderEditorProps {
  /** The header fields of the permit type (any number; `systemRole` says which role a field holds). */
  readonly columns: readonly PermitTypeColumn[];
  /** The roles the application and reports look for: type, required or not, text key. Any number. */
  readonly roles: readonly HeaderRoleDef[];
  /** Folded groups of roles (optional). */
  readonly groups?: readonly HeaderRoleGroup[] | undefined;
  /** Role → field in the published version; without it nothing counts as moved (a type never published). */
  readonly publishedRoles?: PublishedRoles | undefined;
  /** Permits of the type, for the sentences about what changes after publishing. */
  readonly permitCount: number;
  readonly selectedCode: string | null;
  readonly readOnly?: boolean | undefined;
  readonly onSelect: (code: string | null) => void;
  /** The whole new list of fields. */
  readonly onChange: (next: PermitTypeColumn[]) => void;
  /** Whether the field exists only in this draft (a tag in the list). */
  readonly isNew?: ((code: string) => boolean) | undefined;
  /** The line under "Type" in the inspector; `null` - nothing to say about the field. */
  readonly typeHint?: ((column: PermitTypeColumn) => string | null) | undefined;
  /** "Remove field…": the owner removes it or says why it stays. Without it there is no button. */
  readonly onRemove?: ((code: string) => void) | undefined;
  /** Another type was chosen. Without it the type is only shown. */
  readonly onRetype?: ((code: string, dataType: string) => void) | undefined;
}

const NoGroups: readonly HeaderRoleGroup[] = [];

/** The nearest ancestor that scrolls, if any. */
function scrollParentOf(element: HTMLElement): HTMLElement | null {
  for (let node = element.parentElement; node !== null; node = node.parentElement) {
    const overflow = getComputedStyle(node).overflowY;
    if ((overflow === 'auto' || overflow === 'scroll') && node.scrollHeight > node.clientHeight) return node;
  }
  return null;
}

/**
 * Keeps what the person reads in place: when the strip changes height (a warning appears) while it is wholly
 * above the visible part of the scrolling area, the area scrolls by the same amount, so the table does not jump.
 * When the strip is in view the warning simply opens under the selector the person just used.
 */
function useKeepTableInPlace(strip: { readonly current: HTMLElement | null }): void {
  useEffect(() => {
    const element = strip.current;
    if (element === null || typeof ResizeObserver === 'undefined') return undefined;
    let last = element.offsetHeight;
    const observer = new ResizeObserver(() => {
      const delta = element.offsetHeight - last;
      last = element.offsetHeight;
      if (delta === 0) return;
      const parent = scrollParentOf(element);
      if (parent === null) return;
      if (element.getBoundingClientRect().bottom <= parent.getBoundingClientRect().top) parent.scrollTop += delta;
    });
    observer.observe(element);
    return () => observer.disconnect();
  }, [strip]);
}

/**
 * The header of a permit type: the strip "What the system uses" on top, the table of fields under it, the inspector
 * of the selected field beside. Everything comes from the props; changes go out through `onChange`.
 */
export function HeaderEditor({
  columns,
  roles,
  groups = NoGroups,
  publishedRoles,
  permitCount,
  selectedCode,
  readOnly = false,
  onSelect,
  onChange,
  isNew,
  typeHint,
  onRemove,
  onRetype,
}: HeaderEditorProps): JSX.Element {
  const [open, setOpen] = useState(false);
  const [openGroups, setOpenGroups] = useState<readonly string[]>([]);
  const [pending, setPending] = useState<PendingMove | null>(null);
  const [focusRole, setFocusRole] = useState<string | null>(null);
  const selects = useRef(new Map<string, HTMLSelectElement>());
  const stripWrap = useRef<HTMLDivElement>(null);
  useKeepTableInPlace(stripWrap);

  const selectRef = useCallback(
    (roleCode: string): Ref<HTMLSelectElement> =>
      (element) => {
        if (element === null) selects.current.delete(roleCode);
        else selects.current.set(roleCode, element);
      },
    [],
  );

  // Focus goes back to the selector of the role once the warning or the strip has been drawn.
  useEffect(() => {
    if (focusRole === null) return;
    const select = selects.current.get(focusRole);
    if (select === undefined) return;
    select.focus({ preventScroll: true });
    select.scrollIntoView?.({ block: 'nearest' });
    setFocusRole(null);
  }, [focusRole, open, openGroups, pending]);

  const choose = (roleCode: string, fieldCode: string | null): void => {
    if (readOnly || sameCode(holderOf(columns, roleCode)?.code, fieldCode)) return;
    // A strip that opened by itself (something needed attention) does not fold up under the person who has just solved it.
    setOpen(true);
    const was = publishedRoles?.[roleCode];
    if (was !== undefined && !sameCode(fieldCode, was)) setPending({ roleCode, to: fieldCode });
    else onChange(withRole(columns, roleCode, fieldCode));
  };
  const confirm = (): void => {
    if (pending === null) return;
    onChange(withRole(columns, pending.roleCode, pending.to));
    setFocusRole(pending.roleCode);
    setPending(null);
  };
  const cancel = (): void => {
    if (pending === null) return;
    setFocusRole(pending.roleCode);
    setPending(null);
  };
  const undo = (roleCode: string): void => {
    const was = publishedRoles?.[roleCode];
    if (was === undefined) return;
    setOpen(true);
    onChange(withRole(columns, roleCode, findColumn(columns, was)?.code ?? null));
    setFocusRole(roleCode);
  };
  const jumpToRole = (roleCode: string): void => {
    setOpen(true);
    const group = roles.find((role) => role.code === roleCode)?.group;
    if (group !== undefined) setOpenGroups((now) => (now.includes(group) ? now : [...now, group]));
    setFocusRole(roleCode);
  };

  const selected = selectedCode === null ? undefined : findColumn(columns, selectedCode);
  return (
    <div className={selected === undefined ? 'ph-editor' : 'ph-editor ph-with-aside'}>
      <div className="ph-main">
        <div ref={stripWrap}>
          <RolesStrip
            columns={columns}
            roles={roles}
            groups={groups}
            published={publishedRoles}
            pending={pending}
            permitCount={permitCount}
            readOnly={readOnly}
            open={open}
            openGroups={openGroups}
            onToggle={() => setOpen((now) => !now)}
            onToggleGroup={(code) => setOpenGroups((now) => (now.includes(code) ? now.filter((x) => x !== code) : [...now, code]))}
            selectRef={selectRef}
            onChoose={choose}
            onConfirm={confirm}
            onCancel={cancel}
            onUndo={undo}
          />
        </div>
        <HeaderFieldsTable columns={columns} roles={roles} selectedCode={selectedCode} compact={selected !== undefined} isNew={isNew} onSelect={onSelect} onChangeRole={jumpToRole} />
      </div>
      {selected !== undefined && (
        <HeaderFieldInspector
          column={selected}
          roles={roles}
          readOnly={readOnly}
          typeHint={typeHint?.(selected)}
          onChange={(next) => onChange(columns.map((column) => (column === selected ? next : column)))}
          onClose={() => onSelect(null)}
          onChangeRole={jumpToRole}
          onRemove={onRemove === undefined ? undefined : () => onRemove(selected.code)}
          onRetype={onRetype === undefined ? undefined : (dataType) => onRetype(selected.code, dataType)}
        />
      )}
    </div>
  );
}
