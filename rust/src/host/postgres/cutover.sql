-- Offline installation after pinning a page publication. Reinstallation does
-- not reset the active reader, forget enrolled keys or discard pending work.
CREATE TABLE IF NOT EXISTS cohesive.page_epoch (
    singleton boolean PRIMARY KEY CHECK(singleton), epoch bigint NOT NULL,
    generation uuid NOT NULL DEFAULT gen_random_uuid()
);
INSERT INTO cohesive.page_epoch(singleton, epoch) VALUES(true,1) ON CONFLICT DO NOTHING;
CREATE TABLE IF NOT EXISTS cohesive.page_publication (
    singleton boolean PRIMARY KEY CHECK(singleton), published bigint NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS cohesive.page_keys (key text COLLATE "C" PRIMARY KEY);
CREATE SEQUENCE IF NOT EXISTS cohesive.page_attempt;

-- Ignore zero-row backfill polls. A changed row and its epoch commit together.
-- TRUNCATE has no row images and requires its own statement trigger.
CREATE OR REPLACE FUNCTION cohesive.invalidate_pages() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    UPDATE cohesive.page_epoch SET epoch=epoch+1;
    RETURN NULL;
END $$;

-- Retain retired keys so removing or reassigning the last member replaces
-- the previous document with the current (possibly empty) result.
CREATE OR REPLACE FUNCTION cohesive.enroll_page() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    INSERT INTO cohesive.page_keys VALUES(to_jsonb(NEW)->>TG_ARGV[0]) ON CONFLICT DO NOTHING;
    RETURN NULL;
END $$;

DO $install$
DECLARE
    model jsonb;
    plan jsonb;
    source jsonb;
    found_key boolean := false;
BEGIN
    SELECT pin INTO STRICT model FROM cohesive.deployment;
    plan := model->'pagePublication';
    FOR source IN
        SELECT jsonb_build_object('schema','cohesive','table','entities')
        UNION ALL SELECT value || '{"schema":"public"}'::jsonb FROM jsonb_array_elements(model->'readTables')
    LOOP
        IF source->>'schema' <> 'public' OR model->'outboxes'->(source->>'table')->'pages' IS NULL THEN
            EXECUTE format('CREATE OR REPLACE TRIGGER cohesive_invalidate
                AFTER INSERT OR UPDATE OR DELETE ON %I.%I
                FOR EACH ROW EXECUTE FUNCTION cohesive.invalidate_pages()', source->>'schema', source->>'table');
        END IF;
        EXECUTE format('CREATE OR REPLACE TRIGGER cohesive_truncated
            AFTER TRUNCATE ON %I.%I
            FOR EACH STATEMENT EXECUTE FUNCTION cohesive.invalidate_pages()', source->>'schema', source->>'table');
        IF source->'subject' = plan->'subject' THEN
            EXECUTE format('CREATE OR REPLACE TRIGGER cohesive_enroll AFTER INSERT OR UPDATE
                ON public.%I FOR EACH ROW EXECUTE FUNCTION cohesive.enroll_page(%L)',
                source->>'table', plan->>'column');
            EXECUTE format('INSERT INTO cohesive.page_keys SELECT DISTINCT %I FROM public.%I
                ON CONFLICT DO NOTHING',plan->>'column',source->>'table');
            found_key := true;
        END IF;
    END LOOP;
    IF NOT found_key THEN RAISE EXCEPTION 'missing page key source'; END IF;
    UPDATE cohesive.page_epoch SET epoch=epoch+1;
END $install$;
