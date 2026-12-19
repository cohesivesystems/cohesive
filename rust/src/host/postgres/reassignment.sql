-- Offline addition to cutover.sql. Preserve the installed generation and
-- carry any outstanding broad invalidation through the first selective pass.
ALTER TABLE cohesive.page_epoch ADD COLUMN IF NOT EXISTS full_since bigint;
UPDATE cohesive.page_epoch SET full_since=epoch WHERE full_since IS NULL;
ALTER TABLE cohesive.page_epoch ALTER COLUMN full_since SET NOT NULL;
ALTER TABLE cohesive.page_keys ADD COLUMN IF NOT EXISTS dirty bigint NOT NULL DEFAULT 0;

CREATE TABLE IF NOT EXISTS cohesive.consumer_control (
    consumer text PRIMARY KEY, paused boolean NOT NULL DEFAULT false
);
INSERT INTO cohesive.consumer_control(consumer) VALUES ('pages'),('reviews') ON CONFLICT DO NOTHING;
CREATE TABLE IF NOT EXISTS cohesive.moves (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    subject text NOT NULL, previous_parent text NOT NULL, current_parent text NOT NULL
);
CREATE TABLE IF NOT EXISTS cohesive.review_pending (id bigint PRIMARY KEY REFERENCES cohesive.moves);
CREATE TABLE IF NOT EXISTS cohesive.reviews (id bigint PRIMARY KEY REFERENCES cohesive.moves);

-- Changes outside the declared child edge (including parent changes and
-- TRUNCATE) still invalidate every page. Keep this watermark across later
-- child writes so a paused publisher cannot miss a broad invalidation.
CREATE OR REPLACE FUNCTION cohesive.invalidate_pages() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    UPDATE cohesive.page_epoch SET epoch=epoch+1, full_since=epoch+1;
    RETURN NULL;
END $$;

-- Source DML owns all three changes. Event identity is per occurrence,
-- whereas page work can be coalesced by taking the latest dirty epoch.
CREATE OR REPLACE FUNCTION cohesive.invalidate_related_pages() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    before_key text;
    after_key text;
    changed bigint;
    occurrence bigint;
BEGIN
    UPDATE cohesive.page_epoch SET epoch=epoch+1 RETURNING epoch INTO STRICT changed;
    IF TG_OP <> 'INSERT' THEN before_key := to_jsonb(OLD)->>TG_ARGV[1]; END IF;
    IF TG_OP <> 'DELETE' THEN after_key := to_jsonb(NEW)->>TG_ARGV[1]; END IF;
    IF TG_OP = 'UPDATE' AND before_key IS DISTINCT FROM after_key THEN
        INSERT INTO cohesive.moves(subject,previous_parent,current_parent)
        VALUES(to_jsonb(NEW)->>TG_ARGV[0],before_key,after_key) RETURNING id INTO occurrence;
        INSERT INTO cohesive.review_pending VALUES(occurrence);
    END IF;

    -- Same-parent rewrites, inserts and deletes also affect page membership.
    -- The two keys may lead to the same page or have no assigned page.
    EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1 WHERE key IN
        (SELECT %I FROM public.%I WHERE %I IN ($2,$3))', TG_ARGV[4],TG_ARGV[2],TG_ARGV[3])
        USING changed,before_key,after_key;
    RETURN NULL;
END $$;

DO $install$
DECLARE
    model jsonb;
    plan jsonb;
    child_table text;
    parent_table text;
BEGIN
    SELECT pin INTO STRICT model FROM cohesive.deployment;
    plan := model->'reassignment';
    SELECT value->>'table' INTO STRICT child_table FROM jsonb_array_elements(model->'readTables')
        WHERE value->'subject' = plan->'subject';
    SELECT value->>'table' INTO STRICT parent_table FROM jsonb_array_elements(model->'readTables')
        WHERE value->'subject' = plan->'parent';
    EXECUTE format('CREATE OR REPLACE TRIGGER cohesive_invalidate
        AFTER INSERT OR UPDATE OR DELETE ON public.%I FOR EACH ROW
        EXECUTE FUNCTION cohesive.invalidate_related_pages(%L,%L,%L,%L,%L)',
        child_table, plan->>'key', plan->>'column', parent_table, plan->>'parentKey',
        model->'pagePublication'->>'column');
END $install$;
