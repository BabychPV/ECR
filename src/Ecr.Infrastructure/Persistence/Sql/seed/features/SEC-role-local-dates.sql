-- SEC-role-local-dates ── ru/kz: P-1201-LIMITS: дати ролі діють за місцевою північчю; екран називає пояс ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'security.roleValidityZone', N'ru', N'Часовой пояс: {zone}'),
    (N'security.roleValidityZone', N'kz', N'Уақыт белдеуі: {zone}'),
    (N'security.roleDatesZoneHint', N'ru', N'Дни считаются от полуночи до полуночи по времени проекта роли; для роли на все проекты — по времени площадки.'),
    (N'security.roleDatesZoneHint', N'kz', N'Күндер рөл жобасының уақыты бойынша түн ортасынан түн ортасына дейін есептеледі; барлық жобаға берілген рөл үшін — алаң уақыты бойынша.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC-role-local-dates ── кінець секції ──
-- SEC-role-local-dates ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'security.roleValidityZone', N'en', N'Time zone: {zone}', 1),
    (N'security.roleDatesZoneHint', N'en', N'Days run from midnight to midnight in the time zone of the role''s project; for a role on all projects, in the site time zone.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC-role-local-dates ── кінець секції ──
