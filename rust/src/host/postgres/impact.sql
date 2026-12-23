-- Offline upgrade of cutover.sql. Preserve any outstanding broad invalidation.
CREATE TABLE IF NOT EXISTS cohesive.consumer_control (
    consumer text PRIMARY KEY, paused boolean NOT NULL DEFAULT false
);
INSERT INTO cohesive.consumer_control(consumer) VALUES ('pages') ON CONFLICT DO NOTHING;
ALTER TABLE cohesive.page_epoch ADD COLUMN IF NOT EXISTS full_since bigint;
UPDATE cohesive.page_epoch SET full_since=epoch WHERE full_since IS NULL;
ALTER TABLE cohesive.page_epoch ALTER COLUMN full_since SET NOT NULL;
ALTER TABLE cohesive.page_keys ADD COLUMN IF NOT EXISTS dirty bigint NOT NULL DEFAULT 0;

-- Only the transaction holding the epoch row may see its own marker. Clear it
-- before commit so backup/restore cannot copy a reusable transaction identity.
-- Immediate constraint mode shortens the window and safely does more work.
ALTER TABLE cohesive.page_epoch ADD COLUMN IF NOT EXISTS writer xid8;
CREATE OR REPLACE FUNCTION cohesive.finish_page_batch() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    UPDATE cohesive.page_epoch SET writer=NULL WHERE writer=NEW.writer;
    RETURN NULL;
END $$;
DROP TRIGGER IF EXISTS cohesive_finish_batch ON cohesive.page_epoch;
CREATE CONSTRAINT TRIGGER cohesive_finish_batch AFTER UPDATE OF writer ON cohesive.page_epoch
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.writer IS NOT NULL)
    EXECUTE FUNCTION cohesive.finish_page_batch();

CREATE OR REPLACE FUNCTION cohesive.page_change() RETURNS bigint
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    changed bigint;
BEGIN
    SELECT epoch INTO changed FROM cohesive.page_epoch WHERE writer=pg_current_xact_id();
    IF NOT FOUND THEN
        UPDATE cohesive.page_epoch SET epoch=epoch+1, writer=pg_current_xact_id()
            RETURNING epoch INTO STRICT changed;
    END IF;
    RETURN changed;
END $$;

-- The publisher must remember a broad invalidation across later selective
-- changes, including when a mutable parent changes in the same transaction.
CREATE OR REPLACE FUNCTION cohesive.invalidate_pages() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    PERFORM cohesive.page_change();
    UPDATE cohesive.page_epoch SET full_since=epoch WHERE full_since<>epoch;
    RETURN NULL;
END $$;

CREATE OR REPLACE FUNCTION cohesive.invalidate_related_pages() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    route jsonb := TG_ARGV[0]::jsonb;
    before_key text;
    after_key text;
    changed bigint;
    scale jsonb := route->'scaled';
    previous jsonb;
    current_row jsonb;
    field_name text;
    equivalent boolean;
BEGIN
    -- Compare the admitted snapshot, after writer hooks and before the epoch
    -- lock. Old standalone bindings lack a field list and compare every column.
    IF TG_OP='UPDATE' AND (route ? 'fields' OR scale IS NOT NULL) THEN
        previous := to_jsonb(OLD);
        current_row := to_jsonb(NEW);
        IF scale IS NOT NULL THEN
            field_name := scale->>'field';
            equivalent := COALESCE((previous->>(scale->>'precise'))::bigint,
                (previous->>field_name)::bigint * (scale->>'factor')::bigint)
                = COALESCE((current_row->>(scale->>'precise'))::bigint,
                (current_row->>field_name)::bigint * (scale->>'factor')::bigint);
        ELSE
            equivalent := true;
        END IF;
        IF equivalent THEN
            IF route ? 'fields' THEN
                FOR field_name IN SELECT jsonb_array_elements_text(route->'fields') LOOP
                    CONTINUE WHEN field_name = scale->>'field';
                    IF previous->field_name IS DISTINCT FROM current_row->field_name THEN
                        equivalent := false;
                        EXIT;
                    END IF;
                END LOOP;
            ELSE
                equivalent := previous - (scale->>'precise') - (scale->>'field')
                    = current_row - (scale->>'precise') - (scale->>'field');
            END IF;
            IF equivalent THEN RETURN NULL; END IF;
        END IF;
    END IF;
    changed := cohesive.page_change();
    IF TG_OP <> 'INSERT' THEN before_key := to_jsonb(OLD)->>(route->>'column'); END IF;
    IF TG_OP <> 'DELETE' THEN after_key := to_jsonb(NEW)->>(route->>'column'); END IF;
    IF (TG_OP <> 'INSERT' AND before_key IS NULL) OR (TG_OP <> 'DELETE' AND after_key IS NULL) THEN
        RAISE EXCEPTION 'missing impact key';
    END IF;
    CASE route->>'strategy'
    WHEN 'direct' THEN
        UPDATE cohesive.page_keys SET dirty=changed WHERE dirty<>changed AND key IN (before_key,after_key);
    WHEN 'through' THEN
        EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1 WHERE dirty<>$1 AND key IN
            (SELECT %I FROM public.%I WHERE %I IN ($2,$3))',
            route->>'page',route->>'parent',route->>'key') USING changed,before_key,after_key;
    ELSE RAISE EXCEPTION 'unknown page impact';
    END CASE;
    RETURN NULL;
END $$;

-- Route each image by logical root. Only roots absent from the complete
-- query catalog can be ignored. Serialize with owner edits before lookup.
CREATE OR REPLACE FUNCTION cohesive.invalidate_entity_pages() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    routes jsonb := TG_ARGV[0]::jsonb;
    route jsonb;
    changed bigint;
    image_key text;
    image_root text;
    prior_root text;
    prior_key text;
    i integer;
BEGIN
    -- The page snapshot consumes the complete validated body, identity,
    -- placement and ordering. Version and physical metadata are not inputs.
    -- Compare serialized jsonb too strictly rather than equating 1 and 1.0.
    IF TG_OP='UPDATE' AND OLD.root=NEW.root AND OLD.key=NEW.key
       AND OLD.route=NEW.route AND OLD.ordinal=NEW.ordinal
       AND OLD.body::text COLLATE "C" = NEW.body::text COLLATE "C" THEN
        RETURN NULL;
    END IF;
    FOR i IN 1..2 LOOP
        IF i=1 THEN
            IF TG_OP='INSERT' THEN CONTINUE; END IF;
            image_root := OLD.root;
            image_key := OLD.key;
            prior_root := OLD.root;
            prior_key := OLD.key;
        ELSE
            IF TG_OP='DELETE' THEN CONTINUE; END IF;
            image_root := NEW.root;
            image_key := NEW.key;
            IF prior_root=image_root AND prior_key=image_key THEN CONTINUE; END IF;
        END IF;
        route := routes->image_root;
        IF route IS NULL THEN CONTINUE; END IF;
        IF changed IS NULL THEN
            changed := cohesive.page_change();
        END IF;
        CASE route->>'strategy'
        WHEN 'direct' THEN
            UPDATE cohesive.page_keys SET dirty=changed WHERE dirty<>changed AND key=image_key;
        WHEN 'through' THEN
            EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1 WHERE dirty<>$1 AND key IN
                (SELECT %I FROM public.%I WHERE %I=$2)',
                route->>'page',route->>'parent',route->>'key') USING changed,image_key;
        WHEN 'all' THEN
            UPDATE cohesive.page_epoch SET full_since=changed WHERE full_since<>changed;
            RETURN NULL;
        ELSE RAISE EXCEPTION 'unknown entity impact';
        END CASE;
    END LOOP;
    RETURN NULL;
END $$;

DO $install$
DECLARE
    routes jsonb;
    source_table text;
    scale jsonb;
    route jsonb;
BEGIN
    -- Reinstalling the standalone row policy must also remove statement observers.
    DROP TRIGGER IF EXISTS cohesive_invalidate_insert ON cohesive.entities;
    DROP TRIGGER IF EXISTS cohesive_invalidate_delete ON cohesive.entities;
    SELECT pin->'entityImpact' INTO STRICT routes FROM cohesive.deployment;
    IF routes IS NOT NULL THEN
        EXECUTE format('CREATE OR REPLACE TRIGGER cohesive_invalidate
            AFTER INSERT OR UPDATE OR DELETE ON cohesive.entities FOR EACH ROW
            EXECUTE FUNCTION cohesive.invalidate_entity_pages(%L)',routes::text);
    END IF;
    SELECT pin->'pageImpact' INTO STRICT routes FROM cohesive.deployment;
    IF routes IS NULL THEN RAISE EXCEPTION 'missing impact plan'; END IF;
    FOR source_table,route IN SELECT * FROM jsonb_each(routes) LOOP
        EXECUTE format('DROP TRIGGER IF EXISTS cohesive_invalidate_insert ON public.%I',source_table);
        EXECUTE format('DROP TRIGGER IF EXISTS cohesive_invalidate_delete ON public.%I',source_table);
        -- A pre-existing subscriber supplies dirty keys for this source.
        -- Keep the TRUNCATE fence. Do not install a second row observer.
        IF (SELECT pin->'pageInboxes'->source_table IS NOT NULL FROM cohesive.deployment) THEN
            EXECUTE format('DROP TRIGGER IF EXISTS cohesive_invalidate ON public.%I',source_table);
            CONTINUE;
        END IF;
        IF route->>'strategy' = 'all'  THEN CONTINUE; END IF;
        -- Multiple bindings to one table are classified as broad above.
        SELECT input->'scaled' INTO STRICT scale FROM cohesive.deployment d
            CROSS JOIN LATERAL jsonb_array_elements(d.pin->'readTables') AS input
            WHERE input->>'table'=source_table;
        IF scale IS NOT NULL THEN
            route := route || jsonb_build_object('scaled',scale);
        END IF;
        EXECUTE format('CREATE OR REPLACE TRIGGER cohesive_invalidate
            AFTER INSERT OR UPDATE OR DELETE ON public.%I FOR EACH ROW
            EXECUTE FUNCTION cohesive.invalidate_related_pages(%L)', source_table,route::text);
    END LOOP;
END $install$;
