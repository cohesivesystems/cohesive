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
    -- Both logical coordinates default to capture time in this local
    -- profile. Neither claims commit order or a producer business time.
    ADD COLUMN IF NOT EXISTS captured_us bigint NOT NULL DEFAULT
        ((extract(epoch FROM statement_timestamp()) * 1000000)::bigint),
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

-- Input evidence and the command result or durable workflow admission
-- commit with dequeue. Materialization receipts leave these columns null.
ALTER TABLE cohesive.stream_receipts
    ADD COLUMN IF NOT EXISTS flow_input jsonb,
    ADD COLUMN IF NOT EXISTS flow_result jsonb;

-- The original unnamed subscription shared its source ID. Upgrade both
-- ledgers in place, including in-flight work. The FK still identifies the
-- immutable payload once, independently of how many consumers receive it.
DO $upgrade$
DECLARE rel regclass;
BEGIN
    FOREACH rel IN ARRAY ARRAY['cohesive.stream_pending'::regclass,'cohesive.stream_receipts'::regclass] LOOP
        IF NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid=rel AND attname='subscriber' AND NOT attisdropped) THEN
            EXECUTE format('ALTER TABLE %s ADD COLUMN subscriber text',rel);
            EXECUTE format('UPDATE %s SET subscriber=stream',rel);
            EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I, ADD PRIMARY KEY(subscriber,id)',
                rel,(SELECT conname FROM pg_constraint WHERE conrelid=rel AND contype='p'));
        END IF;
    END LOOP;
END $upgrade$;

-- External feeds have no local producer transaction to populate pending.
-- Offset gaps never acknowledge missing or concurrently committing rows.
CREATE TABLE IF NOT EXISTS cohesive.stream_seen (
    subscriber text NOT NULL, id bigint NOT NULL CHECK (id>0), PRIMARY KEY(subscriber,id)
);

CREATE OR REPLACE FUNCTION cohesive.subscribers(source text) RETURNS SETOF text
LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
    SELECT source WHERE NOT EXISTS (SELECT FROM cohesive.deployment WHERE pin ? 'subscriptions')
    UNION ALL
    SELECT item->'target'->>'id' FROM cohesive.deployment,
        jsonb_array_elements(pin->'subscriptions') item WHERE item->>'source'=source
$$;

-- One projector for locally captured updates and inherited before/after
-- images. SQL NULL denotes an absent image. Malformed facts abort the batch.
CREATE OR REPLACE FUNCTION cohesive.project_update(spec jsonb, prior jsonb, current_row jsonb)
RETURNS jsonb LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
DECLARE
    watched text := spec->>'changed';
    item jsonb;
    val jsonb;
    result jsonb := '{}';
BEGIN
    IF prior IS NULL AND current_row IS NULL THEN RAISE EXCEPTION 'missing both row images'; END IF;
    IF prior IS NULL OR current_row IS NULL THEN RETURN NULL; END IF;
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
    RETURN result;
END $$;

CREATE OR REPLACE FUNCTION cohesive.capture_update() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    spec jsonb := TG_ARGV[0]::jsonb;
    stream_id text := spec->'target'->>'id';
    result jsonb := cohesive.project_update(spec,to_jsonb(OLD),to_jsonb(NEW));
    occurrence bigint;
BEGIN
    IF result IS NULL THEN RETURN NULL; END IF;
    INSERT INTO cohesive.stream_events(stream,payload) VALUES(stream_id,result) RETURNING id INTO occurrence;
    INSERT INTO cohesive.stream_pending(stream,id,subscriber)
        SELECT stream_id,occurrence,subscriber FROM cohesive.subscribers(stream_id) subscriber;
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
        SELECT 'stream:'||subscriber FROM jsonb_array_elements(
            coalesce(model->'eventStreams','[]') || coalesce(model->'changeStreams','[]') ||
            coalesce(model->'externalStreams','[]')) item,
            cohesive.subscribers(item->'target'->>'id') subscriber ON CONFLICT DO NOTHING;
    FOR spec IN SELECT value FROM jsonb_array_elements(model->'changeStreams') LOOP
        slot := slot + 1;
        SELECT value->>'table' INTO STRICT source_table FROM jsonb_array_elements(model->'readTables')
            WHERE value->'subject' = spec->'subject';
        EXECUTE format('CREATE OR REPLACE TRIGGER %I AFTER UPDATE ON public.%I
            FOR EACH ROW EXECUTE FUNCTION cohesive.capture_update(%L)',
            'cohesive_stream_'||slot, source_table, spec::text);
    END LOOP;
END $install$;
