-- Published rule sets are immutable. This row selects the default for new analysis versions.
CREATE TABLE pilot.active_scoring_rules (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    rules_version varchar(100) NOT NULL REFERENCES pilot.rule_set(version)
);

INSERT INTO pilot.active_scoring_rules (rules_version) VALUES ('fck-2026-mr11-v2');

-- Local installations may use the owner role and provision pilot_app later.
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname = 'pilot_app') THEN
        GRANT INSERT ON pilot.rule_set TO pilot_app;
        GRANT SELECT, UPDATE (rules_version) ON pilot.active_scoring_rules TO pilot_app;
    END IF;
END $$;
