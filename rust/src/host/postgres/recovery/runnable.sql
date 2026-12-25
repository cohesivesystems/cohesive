-- Only parents are dispatched. Sleep while every unfinished member of the
-- current round is waiting, unless a fault or fail-fast exit needs closure.
SELECT instance,workflow,input,history,
CASE WHEN cancellation ? 'barrier' THEN 'settling' ELSE cancel_state END,cancellation->>'reconcile' FROM cohesive.invocations i
WHERE i.request_id<>'' AND i.outcome IS NULL AND NOT i.failed AND cancel_state<>'cancelled'
AND ((cancel_state='requested' AND NOT (cancellation ? 'reconcile') AND NOT (cancellation ? 'barrier')) OR (
    NOT EXISTS (
        SELECT FROM cohesive.effect_outbox q
        WHERE q.instance=i.instance AND ordinal=0 AND NOT done
          AND (i.cancel_state<>'active' OR expires_at>statement_timestamp())
    )
    AND NOT EXISTS (
        SELECT FROM cohesive.partition_children p
        JOIN cohesive.invocations c ON c.instance=p.child
        LEFT JOIN cohesive.effect_outbox q ON q.instance=c.instance AND q.ordinal=0 AND NOT q.done
        WHERE p.owner=i.instance AND p.history_index=jsonb_array_length(i.history)
        GROUP BY p.owner
        HAVING bool_or(p.group_kind IN ('settlement','scope') AND q.step=0)
           OR bool_or(c.outcome IS NULL AND (p.group_kind IS DISTINCT FROM 'scope' OR NOT c.failed))
           AND bool_and(c.outcome IS NOT NULL OR (coalesce(p.group_kind IN ('race','settlement','scope'),false) AND c.failed) OR q.instance IS NOT NULL)
           AND NOT bool_or((c.failed AND p.group_kind IS NULL) OR coalesce(c.outcome=p.stop_on,false)
               OR p.cancel_command IS NOT NULL
               OR coalesce(p.deadline_ms <= floor(extract(epoch FROM statement_timestamp())*1000)::bigint,false))
    )
))
ORDER BY (cancel_state='requested') DESC,arrival LIMIT 1
