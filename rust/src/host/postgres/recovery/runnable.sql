-- Only parents are dispatched. Sleep while every unfinished member of the
-- current round is waiting, unless a fault or fail-fast exit needs closure.
SELECT instance,workflow,input,history FROM cohesive.invocations i
WHERE i.request_id<>'' AND i.outcome IS NULL AND NOT i.failed
AND NOT EXISTS (SELECT FROM cohesive.effect_outbox q
    WHERE q.instance=i.instance AND ordinal=0 AND NOT done)
AND NOT EXISTS (
    SELECT FROM cohesive.partition_children p
    JOIN cohesive.invocations c ON c.instance=p.child
    LEFT JOIN cohesive.effect_outbox q ON q.instance=c.instance AND q.ordinal=0 AND NOT q.done
    WHERE p.owner=i.instance AND p.history_index=jsonb_array_length(i.history)
    GROUP BY p.owner
    HAVING bool_or(c.outcome IS NULL)
       AND bool_and(c.outcome IS NOT NULL OR q.instance IS NOT NULL)
       AND NOT bool_or(c.failed OR coalesce(c.outcome=p.stop_on,false))
)
ORDER BY arrival LIMIT 1
