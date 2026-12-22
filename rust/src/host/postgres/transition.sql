-- Each statement exposes one or both transition relations. No ordering or
-- positional pairing of the old and new relations is assumed.
CREATE OR REPLACE FUNCTION cohesive.invalidate_page_set() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
    plan jsonb := TG_ARGV[0]::jsonb;
    ledger boolean := TG_TABLE_SCHEMA='cohesive';
    subject text;
    route jsonb;
    scale jsonb;
    selector text;
    projection text;
    filter_sql text;
    delta text;
    affected boolean;
    missing boolean;
    changed bigint;
BEGIN
    FOR subject, route IN SELECT * FROM jsonb_each(
        CASE WHEN ledger THEN plan ELSE jsonb_build_object('',plan) END)
    LOOP
        IF ledger THEN
            selector := 'r.key';
            filter_sql := format(' WHERE r.root=%L',subject);
            projection := 'r.route,r.ordinal,r.body::text COLLATE "C"';
        ELSE
            selector := format('r.%I::text COLLATE "C"',route->>'column');
            filter_sql := '';
            IF TG_OP='UPDATE' THEN
                -- Read only the verified fields, using the same widened fallback as the snapshot.
                scale := route->'scaled';
                SELECT 'jsonb_build_array(' || string_agg(
                    CASE WHEN name=scale->>'field' THEN
                        format('COALESCE(r.%I,r.%I::bigint * %L::bigint)',
                            scale->>'precise',name,scale->>'factor')
                    ELSE format('r.%I',name) END, ',' ORDER BY name COLLATE "C") || ')'
                INTO STRICT projection FROM jsonb_array_elements_text(route->'fields') AS fields(name);
            END IF;
        END IF;
        IF TG_OP='UPDATE' THEN
            -- Cancel equal projected rows with their multiplicity. Preserve
            -- both owners of a move and any imbalance on either side.
            delta := format('SELECT k FROM (
                SELECT %1$s AS k, ROW(%2$s) AS image, -1 AS weight FROM old_rows r%3$s
                UNION ALL
                SELECT %1$s, ROW(%2$s), 1 FROM new_rows r%3$s
            ) images GROUP BY k,image HAVING sum(weight)<>0',selector,projection,filter_sql);
        ELSE
            delta := format('SELECT %s AS k FROM %I r%s',selector,
                CASE TG_OP WHEN 'INSERT' THEN 'new_rows' ELSE 'old_rows' END,filter_sql);
        END IF;

        -- Probe only the immutable transition relations before taking the fence.
        -- Re-read the delta instead of building an unbounded array of keys.
        EXECUTE format('SELECT count(*)>0,bool_or(k IS NULL) FROM (%s) d',delta)
            INTO affected,missing;
        IF missing THEN RAISE EXCEPTION 'missing impact key'; END IF;
        IF NOT affected THEN CONTINUE; END IF;
        IF changed IS NULL THEN changed := cohesive.page_change(); END IF;
        CASE route->>'strategy'
        WHEN 'direct' THEN
            EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1
                WHERE dirty<>$1 AND key IN (%s)',delta) USING changed;
        WHEN 'through' THEN
            -- Resolve owners in a fresh statement after serialization with competing moves.
            EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1 WHERE dirty<>$1 AND key IN
                (SELECT p.%I FROM public.%I p WHERE p.%I IN (%s))',
                route->>'page',route->>'parent',route->>'key',delta) USING changed;
        WHEN 'all' THEN
            UPDATE cohesive.page_epoch SET full_since=changed WHERE full_since<>changed;
            RETURN NULL;
        ELSE RAISE EXCEPTION 'unknown page impact';
        END CASE;
    END LOOP;
    RETURN NULL;
END $$;
