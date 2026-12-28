SET NOCOUNT ON;
IF NOT EXISTS (SELECT 1 FROM cfg.PermitTypeDef WHERE Code='MEAS')
 INSERT cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt, PublishedByUserId) SELECT 'MEAS', N'{"en":"Measurement"}', 1, Id, 1, '2026-12-01', 2 FROM cfg.RegistryDef WHERE Code='MEAS_PERMITS';
UPDATE STATISTICS cfg.PermitTypeDef;
SELECT CONCAT('types ',COUNT(*)) FROM cfg.PermitTypeDef;
SELECT CONCAT('rows ',COUNT_BIG(*)) FROM rpt.v_DocumentNumbersByPermit WHERE PeriodKey=202603 AND DocumentId=1;
