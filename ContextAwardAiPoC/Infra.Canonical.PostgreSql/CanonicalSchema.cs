namespace Infra.Canonical.PostgreSql;

/// <summary>
/// Canonical (authoritative) state. Vector stores are derived indexes; permissions are decided here.
/// Every table uses row-level security keyed by the <c>app.tenant_id</c> setting, and receipts/events are append-only.
/// </summary>
public static class CanonicalSchema
{
    public const string AppRole = "rag_app";

    public const string Sql = """
        CREATE TABLE IF NOT EXISTS canonical_documents (
            tenant_id text NOT NULL,
            document_id text NOT NULL,
            version int NOT NULL,
            project_id text NOT NULL,
            owner_user_id text NOT NULL,
            document_type text NOT NULL,
            status int NOT NULL DEFAULT 0,
            access_scope int NOT NULL,
            body text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (tenant_id, document_id, version)
        );

        CREATE TABLE IF NOT EXISTS audit_receipts (
            tenant_id text NOT NULL,
            receipt_id text NOT NULL,
            proposal_id text NOT NULL,
            proposal_hash text NOT NULL,
            policy_passed boolean NOT NULL,
            approval_required boolean NOT NULL,
            decision text NOT NULL,
            actor text NOT NULL,
            recorded_at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, receipt_id)
        );

        CREATE TABLE IF NOT EXISTS ambiguity_events (
            tenant_id text NOT NULL,
            event_id text NOT NULL,
            subject_id text NOT NULL,
            resolution text NOT NULL,
            resolved_by text NOT NULL,
            corrects_event_id text NULL,
            recorded_at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, event_id)
        );

        CREATE OR REPLACE FUNCTION reject_mutation() RETURNS trigger AS $$
        BEGIN
            RAISE EXCEPTION 'append-only table: % is not allowed on %', TG_OP, TG_TABLE_NAME;
        END;
        $$ LANGUAGE plpgsql;

        DROP TRIGGER IF EXISTS audit_receipts_append_only ON audit_receipts;
        CREATE TRIGGER audit_receipts_append_only BEFORE UPDATE OR DELETE ON audit_receipts
            FOR EACH ROW EXECUTE FUNCTION reject_mutation();

        DROP TRIGGER IF EXISTS ambiguity_events_append_only ON ambiguity_events;
        CREATE TRIGGER ambiguity_events_append_only BEFORE UPDATE OR DELETE ON ambiguity_events
            FOR EACH ROW EXECUTE FUNCTION reject_mutation();

        DO $$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['canonical_documents', 'audit_receipts', 'ambiguity_events'] LOOP
                EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY', t);
                EXECUTE format('ALTER TABLE %I FORCE ROW LEVEL SECURITY', t);
                EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON %I', t);
                EXECUTE format(
                    'CREATE POLICY tenant_isolation ON %I USING (tenant_id = current_setting(''app.tenant_id'', true)) WITH CHECK (tenant_id = current_setting(''app.tenant_id'', true))',
                    t);
            END LOOP;
        END $$;

        DO $$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rag_app') THEN
                CREATE ROLE rag_app NOLOGIN NOSUPERUSER NOBYPASSRLS;
            END IF;
        END $$;

        GRANT SELECT, INSERT, UPDATE ON canonical_documents TO rag_app;
        GRANT SELECT, INSERT ON audit_receipts, ambiguity_events TO rag_app;
        """;
}
