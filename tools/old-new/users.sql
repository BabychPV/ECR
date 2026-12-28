-- Test people of the measurement; the password hash is that of the test bootstrap account of this throwaway database.
SET NOCOUNT ON; SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE 'EcrMeas%' THROW 50000, 'Only on EcrMeas databases.', 1;
DECLARE @now datetime2 = '2026-12-01';
INSERT sec.[User] (UserName, DisplayName, Provider, PasswordHash, SecurityStamp, MustChangePassword, CreatedAt)
SELECT n.u, n.u, 1, b.PasswordHash, CONVERT(nvarchar(36), NEWID()), 0, @now FROM (VALUES ('meas_admin'), ('meas_reader'), ('meas_months'), ('meas_owner')) n(u) CROSS JOIN sec.[User] b
 WHERE b.UserName = 'bootstrap' AND NOT EXISTS (SELECT 1 FROM sec.[User] x WHERE x.UserName = n.u);
INSERT sec.RoleAssignment (RoleId, UserId, ScopeJson)
SELECT r.Id, u.Id, x.scope FROM (VALUES ('meas_admin','SystemAdministrator',NULL),('meas_admin','DataEntry',NULL),('meas_admin','Approver',NULL),('meas_admin','PeriodAdministrator',NULL),
 ('meas_reader','Viewer',NULL),('meas_months','Viewer','{"projects":[1],"periods":{"from":202604,"to":202606}}'),('meas_owner','DataEntry','{"projects":[1]}')) x(u, role, scope)
 JOIN sec.[User] u ON u.UserName = x.u JOIN sec.Role r ON r.Code = x.role
 WHERE NOT EXISTS (SELECT 1 FROM sec.RoleAssignment a WHERE a.UserId = u.Id AND a.RoleId = r.Id);
INSERT sec.ResourceGrant (RoleId, ResourceKind, ResourceId, Level)
SELECT r.Id, 0, p.Id, g.lvl FROM (VALUES ('Viewer', 1), ('DataEntry', 3), ('Approver', 4), ('SystemAdministrator', 5)) g(role, lvl) JOIN sec.Role r ON r.Code = g.role CROSS JOIN doc.Project p
 WHERE NOT EXISTS (SELECT 1 FROM sec.ResourceGrant x WHERE x.RoleId = r.Id AND x.ResourceKind = 0 AND x.ResourceId = p.Id);
UPDATE doc.Project SET OwnerUserId = (SELECT Id FROM sec.[User] WHERE UserName = 'meas_owner') WHERE Id = 1;
SELECT CONCAT(UserName, ' ', Id) FROM sec.[User];
