import type { JSX } from 'react';
import { useProjectTemplateApproval } from '@/features/approvalRoutes/ProjectTemplateApproval';
import { ProjectTemplatesSection, type ProjectTemplateRules } from './ProjectTemplatesSection';

/**
 * ✎ 24.11 (human decision "One template table"): the project's Templates tab — the project approval route as one
 * row and ONE template table (version, documents, approval, "Edit exception", "Detach"), and below it
 * "Add template". Previously the same was two almost identical tables on one Settings tab.
 *
 * ⚠ `readOnly` — as before for "Add template"/"Detach" (archive or no `Project.Manage` + Manage grant);
 * `managesProject` — approval (the route row, column, exception), like the former "Approval route" sections and
 * «Templates: approval».
 */
export function ProjectTemplatesTab({
  projectId,
  readOnly,
  managesProject,
  rules,
}: {
  readonly projectId: number;
  readonly readOnly: boolean;
  readonly managesProject: boolean;
  /** ✎ project-window: the template rule on a row (column and editor); without it the table is as before the project window. */
  readonly rules?: ProjectTemplateRules | undefined;
}): JSX.Element {
  const approval = useProjectTemplateApproval(projectId, managesProject);

  return (
    <ProjectTemplatesSection projectId={projectId} readOnly={readOnly} toolbar={approval.toolbar} extension={approval.extension} rules={rules} />
  );
}
