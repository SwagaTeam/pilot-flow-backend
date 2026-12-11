-- Corrected interpretation of MR-11-2026. Historic rules and fixed snapshots stay immutable.
INSERT INTO pilot.rule_set (version, status, specification)
VALUES ('fck-2026-mr11-v2', 'proposed',
    '{"source":"МР-11-2026, редакция 2: п. 6.1, таблица 2, приложение 2","laborRank":"descending","documentedOmissions":"missingReason; empty value and score; sum available scores","rankMethod":"dense","growth10Score":1,"zeroMarginScoreAfterMaximum":1.5}');

-- The migrator holds an exclusive table lock inside its transaction. The identity guard is
-- suspended only for this bounded draft upgrade and restored before the transaction commits.
-- A failed migration rolls back both the data changes and the temporary trigger state.
ALTER TABLE pilot.analysis_version DISABLE TRIGGER version_guard;

DELETE FROM pilot.selection AS selection
USING pilot.analysis_version AS version
WHERE selection.version_id = version.id
  AND version.state = 'draft' AND version.rules_version = 'fck-2026-tz-v1';

UPDATE pilot.analysis_version
SET rules_version = 'fck-2026-mr11-v2', revision = revision + 1, updated_at = clock_timestamp()
WHERE state = 'draft' AND rules_version = 'fck-2026-tz-v1';

-- Flush the deferred fixed_has_decision checks before changing trigger state.
SET CONSTRAINTS ALL IMMEDIATE;
ALTER TABLE pilot.analysis_version ENABLE TRIGGER version_guard;
SET CONSTRAINTS ALL DEFERRED;
