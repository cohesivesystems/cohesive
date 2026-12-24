-- Check expected owners and exact capture arguments against the pinned plan.
WITH plans AS (
    SELECT p, (n-1)::integer slot, pin->'keyedSources'->((n-1)::integer) sources
    FROM cohesive.deployment,
        jsonb_array_elements(pin->'keyedPublications') WITH ORDINALITY pub(p,n)
), expected AS (
    SELECT slot, src, 'cohesive_keyed_dirty_'||slot AS name, 60 AS events,
        'cohesive.invalidate_keyed()'::regprocedure AS proc,
        convert_to(slot::text,'UTF8')||decode('00','hex') AS args
    FROM plans, jsonb_array_elements(sources) src
    UNION ALL
    SELECT slot, src, 'cohesive_keyed_enroll_'||slot, 21,
        'cohesive.enroll_keyed()'::regprocedure,
        convert_to(slot::text,'UTF8')||decode('00','hex')||
        convert_to(p::text,'UTF8')||decode('00','hex')
    FROM plans, jsonb_array_elements(sources) src WHERE (src->>2)::boolean
)
SELECT (SELECT count(*) FROM plans)=(SELECT count(*) FROM cohesive.keyed_state)
    AND NOT EXISTS (
        SELECT FROM plans p LEFT JOIN cohesive.keyed_state s USING(slot)
        WHERE s.owner IS DISTINCT FROM p.p#>>'{computation,target,id}')
    AND EXISTS (SELECT FROM expected)
    AND NOT EXISTS (
        SELECT FROM expected e WHERE NOT EXISTS (
            SELECT FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
            JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=e.src->>0 AND c.relname=e.src->>1
              AND c.relkind='r' AND c.relpersistence='p'
              AND t.tgname=e.name AND t.tgtype=e.events AND t.tgfoid=e.proc
              AND t.tgenabled IN ('O','A') AND t.tgqual IS NULL AND t.tgargs=e.args))
