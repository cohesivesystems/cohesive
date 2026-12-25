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
    owner_keys text[];
    key_source text;
    key_count bigint;
    owner_rows real;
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

        -- Inspect only immutable transition rows before the epoch fence. Bound
        -- retained key payload to 8 MiB. PostgreSQL can spill the DISTINCT step.
        IF route->>'strategy'='through' THEN
            EXECUTE format('SELECT count(*), bool_or(k IS NULL),
                    array_agg(k) FILTER (WHERE n<=131072 AND octet_length(k)<=64)
                FROM (SELECT k,row_number() OVER () AS n FROM
                    (SELECT DISTINCT k FROM (%s) d) unique_keys) numbered',delta)
                INTO key_count,missing,owner_keys;
            affected := key_count>0;
        ELSE
            EXECUTE format('SELECT count(*)>0,bool_or(k IS NULL) FROM (%s) d',delta)
                INTO affected,missing;
        END IF;
        IF missing THEN RAISE EXCEPTION 'missing impact key'; END IF;
        IF NOT affected THEN CONTINUE; END IF;
        IF changed IS NULL THEN changed := cohesive.page_change(); END IF;
        CASE route->>'strategy'
        WHEN 'direct' THEN
            EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1
                WHERE dirty<>$1 AND key IN (%s)',delta) USING changed;
        WHEN 'through' THEN
            -- Plan after the fence. EXECUTE exposes the actual number of keys
            -- to the planner without changing planner settings for other writes.
            IF cardinality(owner_keys)=key_count THEN
                -- Point writes need no catalog lookup. For larger sets the
                -- estimate affects only query shape, never the set of owners.
                IF key_count>1 THEN
                    SELECT reltuples INTO owner_rows FROM pg_class
                        WHERE oid=to_regclass(format('public.%I',route->>'parent'));
                END IF;
                -- Below 5% offer a scalar-array predicate (including bitmap
                -- access). For dense or unknown inputs let PostgreSQL cost a join.
                -- Keep native equality eligible for the owner's ordinary index.
                -- The second predicate enforces byte identity even if the native
                -- collation equates different keys. Both use the same fenced set.
                IF key_count=1 OR key_count*20 < owner_rows THEN
                    EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1 WHERE dirty<>$1 AND key IN
                        (SELECT p.%1$I FROM public.%2$I p WHERE p.%3$I = ANY($2::text[])
                         AND p.%3$I = ANY($2::text[] COLLATE "C"))',
                        route->>'page',route->>'parent',route->>'key') USING changed,owner_keys;
                    CONTINUE;
                END IF;
                key_source := 'unnest($2::text[])';
            ELSE
                -- Deduplicate the complete delta by byte identity. The derived
                -- column then has the database default, like an unnest parameter,
                -- so native equality adopts the parent index collation.
                key_source := format('(SELECT k COLLATE "default" FROM (%s) keys GROUP BY keys.k)',delta);
            END IF;
            EXECUTE format('UPDATE cohesive.page_keys SET dirty=$1 WHERE dirty<>$1 AND key IN
                (SELECT p.%1$I FROM public.%2$I p JOIN %4$s d(k)
                 ON p.%3$I = d.k AND p.%3$I = d.k COLLATE "C")',
                route->>'page',route->>'parent',route->>'key',key_source) USING changed,owner_keys;
        WHEN 'all' THEN
            UPDATE cohesive.page_epoch SET full_since=changed WHERE full_since<>changed;
            RETURN NULL;
        ELSE RAISE EXCEPTION 'unknown page impact';
        END CASE;
    END LOOP;
    RETURN NULL;
END $$;
