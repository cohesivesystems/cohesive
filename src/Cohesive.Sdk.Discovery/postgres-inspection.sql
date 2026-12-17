-- Export public schema metadata only. Run in a read-only session on a trusted development database.
-- Review definitions for literals before sharing. No table contents or function bodies are exported.
SELECT jsonb_build_object('version', 1, 'source', 'PostgreSQL public schema', 'fixtures', '{}'::jsonb,
    'relations', coalesce(jsonb_object_agg(format('%I.%I', n.nspname, c.relname),
        jsonb_strip_nulls(jsonb_build_object(
            'kind', CASE c.relkind WHEN 'v' THEN 'view' WHEN 'm' THEN 'materialized view' ELSE 'table' END,
            'columns', (SELECT jsonb_agg(a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                || CASE WHEN a.attnotnull THEN ' NOT NULL' ELSE '' END ORDER BY a.attnum)
                FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped),
            'constraints', (SELECT jsonb_agg(pg_get_constraintdef(oid) ORDER BY conname)
                FROM pg_constraint WHERE conrelid = c.oid),
            'indexes', (SELECT jsonb_agg(pg_get_indexdef(indexrelid) ORDER BY indexrelid::regclass::text)
                FROM pg_index WHERE indrelid = c.oid),
            'triggers', (SELECT jsonb_agg(pg_get_triggerdef(oid) ORDER BY tgname)
                FROM pg_trigger WHERE tgrelid = c.oid AND NOT tgisinternal),
            'definition', CASE WHEN c.relkind IN ('v','m') THEN pg_get_viewdef(c.oid, true) END
        ))), '{}'::jsonb))
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = 'public' AND c.relkind IN ('r','p','v','m');
