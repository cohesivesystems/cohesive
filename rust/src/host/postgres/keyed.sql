-- Slots are assigned in canonical materialization-ID order. The deployment
-- pin covers that order, the exact programs and every column mapping.
CREATE TABLE cohesive.keyed_state(
    slot integer PRIMARY KEY, owner text COLLATE "C" UNIQUE NOT NULL,
    generation uuid NOT NULL DEFAULT gen_random_uuid(),
    epoch bigint NOT NULL DEFAULT 1, published bigint
);
CREATE TABLE cohesive.keyed_inputs(
    slot integer REFERENCES cohesive.keyed_state, key text COLLATE "C" NOT NULL,
    PRIMARY KEY(slot,key)
);
CREATE SEQUENCE cohesive.page_attempt;

-- A JSON object preserves scalar types and component boundaries. Use the same
-- projection for the baseline and every later enrollment. Never forget old keys.
CREATE FUNCTION cohesive.keyed_argument(plan jsonb, image jsonb) RETURNS text
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
    SELECT CASE WHEN plan ? 'keyFields' THEN
        (SELECT jsonb_object_agg(f->>0,image->(f->>1))::text
         FROM jsonb_array_elements(plan->'keyFields') f)
    ELSE image->>(plan->>'column') END
$$;
CREATE FUNCTION cohesive.enroll_keyed() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    INSERT INTO cohesive.keyed_inputs VALUES (TG_ARGV[0]::integer,
        cohesive.keyed_argument(TG_ARGV[1]::jsonb,to_jsonb(NEW))) ON CONFLICT DO NOTHING;
    RETURN NULL;
END $$;
CREATE FUNCTION cohesive.invalidate_keyed() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    UPDATE cohesive.keyed_state SET epoch=epoch+1 WHERE slot=TG_ARGV[0]::integer;
    RETURN NULL;
END $$;

-- Only watch inputs of the attached query. Include the shared entity ledger
-- when any input is a local entity. Invalidate a whole bounded key set per
-- statement until a narrower route is proven for the complete tuple.
DO $install$
DECLARE
    model jsonb;
    p jsonb;
    src jsonb;
    n integer := 0;
    tab text;
BEGIN
    SELECT pin INTO STRICT model FROM cohesive.deployment;
    FOR p IN SELECT value FROM jsonb_array_elements(model->'keyedPublications') LOOP
        INSERT INTO cohesive.keyed_state(slot,owner) VALUES(n,p#>>'{computation,target,id}');
        FOR src IN SELECT value FROM jsonb_array_elements(model->'keyedSources'->n) LOOP
            tab := format('%I.%I',src->>0,src->>1);
            EXECUTE format('CREATE TRIGGER %I AFTER INSERT OR DELETE OR UPDATE OR TRUNCATE ON %s
              FOR EACH STATEMENT EXECUTE FUNCTION cohesive.invalidate_keyed(%L)',
              'cohesive_keyed_dirty_'||n,tab,n);
            IF (src->>2)::boolean THEN
                EXECUTE format('CREATE TRIGGER %I AFTER INSERT OR UPDATE ON %s
                    FOR EACH ROW EXECUTE FUNCTION cohesive.enroll_keyed(%L,%L)',
                    'cohesive_keyed_enroll_'||n,tab,n,p);
                EXECUTE format('INSERT INTO cohesive.keyed_inputs
                    SELECT $1,cohesive.keyed_argument($2,to_jsonb(r)) FROM %s r
                    ON CONFLICT DO NOTHING',tab) USING n,p;
            END IF;
        END LOOP;
        n := n+1;
    END LOOP;
END $install$;
