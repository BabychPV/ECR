import { useMemo, useState, type JSX } from 'react';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import type { PermitTypeColumn } from '../../api/types';
import { addHeaderField, removeHeaderField, withHeaderFields } from '../draftModel';
import { useTypeEditorApi } from '../editorContext';
import { AddHeaderFieldDialog } from './AddHeaderFieldDialog';
import { HeaderEditor } from './HeaderEditor';
import { HeaderFieldRefusal } from './HeaderFieldRefusal';
import { headerRoleDefs, headerRoleGroups, publishedRolesOf } from './headerRoleDefs';
import { fieldName, roleOf, sameCode } from './headerRoles';
import { headerTypeHint } from './headerTypeHint';
import { useHeaderUsage } from './useHeaderUsage';

export interface HeaderPanelProps {
  readonly editable: boolean;
  readonly selectedCode: string | null;
  readonly onSelect: (code: string | null) => void;
  /** The add dialog that is open: the buttons stand in the heading of the pane. */
  readonly adding: 'field' | 'flag' | null;
  readonly onAdding: (what: 'field' | 'flag' | null) => void;
}

/** "Permit details" of the type editor: the header fields of the draft with what the system uses them for. */
export function HeaderPanel({ editable, selectedCode, onSelect, adding, onAdding }: HeaderPanelProps): JSX.Element {
  const { type, draft, apply } = useTypeEditorApi();
  const usage = useHeaderUsage(type);
  const [refused, setRefused] = useState<{ readonly kind: 'remove' | 'retype'; readonly code: string } | null>(null);
  /** The field of the draft the person is asked about. */
  const [leaving, setLeaving] = useState<string | null>(null);
  const fields = draft.headerFields;
  const roles = headerRoleDefs(type.headerRoles);
  const published = useMemo(() => publishedRolesOf(type.headerRoles), [type.headerRoles]);

  const change = (next: readonly PermitTypeColumn[]): void => apply((current) => withHeaderFields(current, next));
  const patch = (code: string, over: Partial<PermitTypeColumn>): void =>
    apply((current) => withHeaderFields(current, current.headerFields.map((column) => (sameCode(column.code, code) ? { ...column, ...over } : column))));

  const refusedColumn = refused === null ? undefined : fields.find((column) => sameCode(column.code, refused.code));
  const refusedUse = refused === null ? undefined : usage.publishedUse(refused.code);
  const leavingColumn = leaving === null ? undefined : fields.find((column) => sameCode(column.code, leaving));
  const leavingRole = leavingColumn === undefined ? undefined : roleOf(roles, leavingColumn);
  return (
    <>
      <HeaderEditor
        columns={fields}
        roles={roles}
        groups={headerRoleGroups()}
        publishedRoles={published}
        permitCount={usage.permitCount}
        selectedCode={selectedCode}
        readOnly={!editable}
        isNew={(code) => usage.publishedUse(code) === undefined && editable}
        typeHint={(column) => headerTypeHint(column.dataType, usage.publishedUse(column.code), usage.permitCount)}
        onSelect={onSelect}
        onChange={change}
        onRemove={(code) => {
          if (usage.publishedUse(code) !== undefined) {
            setRefused({ kind: 'remove', code });
            return;
          }
          setLeaving(code);
        }}
        onRetype={(code, dataType) => {
          if (usage.publishedUse(code) !== undefined) setRefused({ kind: 'retype', code });
          else patch(code, { dataType });
        }}
      />
      {refused !== null && refusedColumn !== undefined && refusedUse !== undefined && (
        <HeaderFieldRefusal
          kind={refused.kind}
          column={refusedColumn}
          use={refusedUse}
          permitCount={usage.permitCount}
          onMakeOptional={() => {
            patch(refused.code, { required: false });
            setRefused(null);
          }}
          onAddField={() => {
            setRefused(null);
            onAdding('field');
          }}
          onClose={() => setRefused(null)}
        />
      )}
      {leaving !== null && leavingColumn !== undefined && (
        <ConfirmModal
          opened
          title={t('permits.editor.header.refusal.removeTitle', { name: fieldName(leavingColumn) })}
          text={t('permits.editor.header.remove.text', { code: leavingColumn.code })}
          consequences={leavingRole === undefined ? [] : [t('permits.editor.header.remove.role', { role: leavingRole.name })]}
          verb={t('permits.editor.header.remove.verb')}
          onConfirm={() => {
            setLeaving(null);
            onSelect(null);
            apply((current) => removeHeaderField(current, leaving));
          }}
          onClose={() => setLeaving(null)}
        />
      )}
      {adding !== null && editable && (
        <AddHeaderFieldDialog
          flag={adding === 'flag'}
          existingCodes={fields.map((column) => column.code)}
          permitCount={usage.permitCount}
          onApply={(field) => {
            apply((current) => addHeaderField(current, field));
            onSelect(field.code);
          }}
          onClose={() => onAdding(null)}
        />
      )}
    </>
  );
}
