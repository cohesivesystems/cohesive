-- Offline installer for a new stream set. Pin and validate source contracts
-- before enabling writers. Installing the same contract preserves all receipts.
CREATE TABLE IF NOT EXISTS cohesive.consumer_control (
    consumer text PRIMARY KEY, paused boolean NOT NULL DEFAULT false
);
CREATE TABLE IF NOT EXISTS cohesive.stream_events (
    stream text NOT NULL, id bigint GENERATED ALWAYS AS IDENTITY,
    payload jsonb NOT NULL, PRIMARY KEY(stream,id)
);
-- A publication is identified by the receipt and its original one-based
-- emission ordinal. Row triggers leave these fields null. Keep payloads once.
ALTER TABLE cohesive.stream_events
    ADD COLUMN IF NOT EXISTS instance text COLLATE "C",
    ADD COLUMN IF NOT EXISTS step bigint,
    ADD COLUMN IF NOT EXISTS ordinal bigint;
CREATE UNIQUE INDEX IF NOT EXISTS stream_emission ON cohesive.stream_events(instance,step,ordinal)
    WHERE instance IS NOT NULL;
CREATE TABLE IF NOT EXISTS cohesive.stream_pending (
    stream text, id bigint, PRIMARY KEY(stream,id),
    FOREIGN KEY(stream,id) REFERENCES cohesive.stream_events
);
CREATE TABLE IF NOT EXISTS cohesive.stream_receipts (
    stream text, id bigint, PRIMARY KEY(stream,id),
    FOREIGN KEY(stream,id) REFERENCES cohesive.stream_events
);

-- Capture only selected fields. Identities are allocated per occurrence
-- even for identical payloads. A failed source transaction publishes nothing.
CREATE OR REPLACE FUNCTION cohesive.capture_update() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    spec jsonb := TG_ARGV[0]::jsonb;
    stream_id text := spec->'target'->>'id';
    prior jsonb := to_jsonb(OLD);
    current_row jsonb := to_jsonb(NEW);
    watched text := spec->>'changed';
    item jsonb;
    val jsonb;
    result jsonb := '{}';
    occurrence bigint;
BEGIN
    IF jsonb_typeof(prior->watched) IS DISTINCT FROM 'string'
        OR jsonb_typeof(current_row->watched) IS DISTINCT FROM 'string' THEN
        RAISE EXCEPTION 'invalid change selector';
    END IF;
    IF prior->watched = current_row->watched THEN RETURN NULL; END IF;
    FOR item IN SELECT value FROM jsonb_array_elements(spec->'columns') LOOP
        val := (CASE item->>'image' WHEN 'before' THEN prior WHEN 'after' THEN current_row END)
               ->(item->>'field');
        IF jsonb_typeof(val) IS DISTINCT FROM 'string' THEN RAISE EXCEPTION 'invalid change field'; END IF;
        result := result || jsonb_build_object(item->>'label',val);
    END LOOP;
    INSERT INTO cohesive.stream_events(stream,payload) VALUES(stream_id,result) RETURNING id INTO occurrence;
    INSERT INTO cohesive.stream_pending VALUES(stream_id,occurrence);
    RETURN NULL;
END $$;

DO $install$
DECLARE
    model jsonb;
    spec jsonb;
    source_table text;
    slot integer := 0;
BEGIN
    SELECT pin INTO STRICT model FROM cohesive.deployment;
    INSERT INTO cohesive.consumer_control(consumer)
        SELECT 'stream:'||(value->'target'->>'id')
        FROM jsonb_array_elements(model->'eventStreams') ON CONFLICT DO NOTHING;
    FOR spec IN SELECT value FROM jsonb_array_elements(model->'changeStreams') LOOP
        slot := slot + 1;
        SELECT value->>'table' INTO STRICT source_table FROM jsonb_array_elements(model->'readTables')
            WHERE value->'subject' = spec->'subject';
        INSERT INTO cohesive.consumer_control(consumer) VALUES ('stream:'||(spec->'target'->>'id'))
            ON CONFLICT DO NOTHING;
        EXECUTE format('CREATE OR REPLACE TRIGGER %I AFTER UPDATE ON public.%I
            FOR EACH ROW EXECUTE FUNCTION cohesive.capture_update(%L)',
            'cohesive_stream_'||slot, source_table, spec::text);
    END LOOP;
END $install$;
